export default {
  id: 'relations',
  title: 'Довідники й зв’язки без N+1',
  icon: '🔗',
  intro: `Ціни лежать в одній довгій таблиці (7,8 мільйона рядків), а продукти й умови — окремі довідники: 95 тисяч продуктів Франкфурта (\`products\`) і 26 кодів умов (\`terms\`). Бібліотека з’єднує їх трьома способами залежно від того, що просить клієнт: **\`LEFT JOIN\` у тому самому SQL** (зв’язок «до одного» з \`Join = true\`: \`Price.product\`, \`Price.term\`), **окремим пакетним запитом** на всю сторінку батьків (\`WHERE sku IN (…)\`: \`Product.prices\`, \`Term.prices\`) і **агрегатом по дочірніх рядках** (\`stats\`: кількість і підсумки на кожного батька одним \`GROUP BY\`).

У кожному запиті нижче дивіться вкладку «SQL і статистика»: кількість запитів до Athena і їхній текст показують, який із способів обрано. Лічильник запитів у цих прикладах удвічі більший за справжній, бо \`explain: true\` теж виконує запит (EXPLAIN).

Одна чесна особливість даних: довідник продуктів є лише для Франкфурта, а в таблиці цін — 2,26 мільйона SKU з усіх регіонів. Для SKU інших регіонів \`product\` дорівнює \`null\`, а сама ціна нікуди не зникає (\`LEFT JOIN\`).`,
  items: [
    {
      id: 'relation-join',
      title: 'Ціна, продукт і умова одним запитом (зв’язок у тому ж SQL)',
      features: ['SRC-02', 'SRC-09'],
      summary: 'Годинні ціни двох SKU з розшифровкою умови й атрибутами продукту: один запит замість трьох, а для SKU поза Франкфуртом product = null',
      explanation: `Поля \`product\` і \`term\` типу \`Price\` оголошено як \`[AthenaRelation(..., Join = true)]\`. Для зв’язку «до одного» це означає, що колонки довідника, які просить клієнт, читаються \`LEFT JOIN\`-ом у *тому самому* SQL (SRC-09): окремого запиту за довідником немає, а в \`SELECT\` лише ті колонки довідника, які клієнт назвав (\`instanceType\`, \`operatingSystem\`, \`vcpu\`, \`memory\`; \`label\`, \`leaseYears\`…).

Довідник приєднується підзапитом із \`row_number() ... = 1\`: якщо в довіднику раптом буде дубль ключа, рядки цін не розмножаться. Без \`Join\` бібліотека читала б довідник окремим пакетним запитом \`WHERE id IN (…)\` на всю сторінку (DataLoader, SRC-01): так працюють \`prices\` і \`stats\` у наступних прикладах.

Два SKU: \`CDA6QD7A4Z7R84MV\` — це m6i.xlarge з Linux у Франкфурті (продукт є), а \`BKFHCQZ4Q34WPCEY\` узято з файлу цін: у довіднику продуктів його немає, тож \`product: null\`, хоча ціна й умова на місці. Ціну в такому SKU можна прочитати, а що це за інстанс і в якому регіоні — файл цін не каже.

Умова \`term\` береться з довідника \`terms\`, який зробила демо: для on-demand у нього немає класу, строку й способу оплати (\`null\`), а для резервування (тут \`BPH4J8HBKS\`) клас, строк і спосіб оплати **розшифровано з даних**, а не з документа. Файл цін сам каже про умову лише код.

Скан: фільтр за \`sku\` змушує рушій прочитати майже весь файл цін, бо в ньому лише 781 дуже дрібна група рядків: вибір меншої кількості колонок байтів не економить. У статистиці цього запиту близько 109 МБ: це файл цін разом із довідником продуктів.`,
      query: `query PriceWithRelations @athena(statistics: true, explain: true) {
  prices(
    where: {
      sku: { in: ["CDA6QD7A4Z7R84MV", "BKFHCQZ4Q34WPCEY"] }
      termKey: { in: ["JRTCKXETXF", "BPH4J8HBKS"] }
      charge: { eq: "Hourly" }
    }
    order: [{ sku: DESC }, { priceUsd: DESC }]
  ) {
    sku
    termKey
    priceUsd
    product { instanceType operatingSystem vcpu memory }
    term { label offeringClass leaseYears paymentOption }
  }
}`,
      notes: ['У відповіді чотири рядки: по два на SKU (on-demand і 3 роки Standard, No Upfront). У двох останніх рядках `product` дорівнює `null`: цього SKU немає серед 95 тисяч продуктів Франкфурта.'],
    },
    {
      id: 'filter-by-relation',
      title: 'Фільтр і сортування цін за полем продукту й умови',
      features: ['SRC-08', 'SRC-09', 'SRC-13', 'SRC-07'],
      summary: 'Годинні ставки на 3 роки Standard, No Upfront для типів серії m6i, від найменшого розміру: умова на продукт, умова на term і сортування за vCPU продукту',
      explanation: `Клієнт фільтрує (\`product: { series: { eq: "m6i" }, … }\`, \`term: { leaseYears: { eq: 3 }, … }\`) і сортує (\`product: { vcpu: ASC }\`) ціни за колонками *іншої таблиці*. У SQL фільтр довідника стає \`EXISTS (SELECT 1 FROM products WHERE sku = prices.sku AND …)\` (SRC-08), а сортування йде за приєднаною колонкою (\`ORDER BY athena_j1_vcpu\`, SRC-13). Так ціни відбираються й упорядковуються на боці рушія, ще до \`LIMIT\`: пакетним \`IN\` після читання сторінки це зробити неможливо.

Серед умов на продукт є й обчислювана колонка \`series\` (серія типу: \`m6i\` для \`m6i.xlarge\`): це \`regexp_extract\` над \`instancetype\`, який оголосив сервер (SRC-07), а клієнт фільтрує за нею, як за звичайною колонкою.

Файл зберігає \`vcpu\` текстом, а сутність читає його через \`TRY_CAST\`, тому сортування за ним числове: 2, 4, 8, 16, 32, 48, 64, 96, 128. За текстом \`"128"\` пішло б раніше за \`"16"\`, а \`"16"\` раніше за \`"2"\`.

Умови, потрібні для чистого порівняння типів (Linux, Shared, Used, без вбудованого ПЗ), лишають по одному SKU на тип, тому у відповіді дев’ять типів серії m6i, по одній ціні кожен. Поле \`monthlyUsd\` — теж обчислювана колонка (ставка × 730 годин).

Умова на довідник проходить ті самі перевірки безпеки, що й умова на основну таблицю (авторизація колонок, ліміти складності фільтра).`,
      query: `query FilterByRelations @athena(statistics: true, explain: true) {
  prices(
    where: {
      priceKey: { eq: "6YS6EN2CT7" }
      product: {
        series: { eq: "m6i" }
        operatingSystem: { eq: "Linux" }
        tenancy: { eq: "Shared" }
        capacityStatus: { eq: "Used" }
        preInstalledSoftware: { eq: "NA" }
      }
      term: { leaseYears: { eq: 3 }, offeringClass: { eq: "Standard" }, paymentOption: { eq: "No Upfront" } }
    }
    order: [{ product: { vcpu: ASC } }]
    take: 20
  ) {
    priceUsd
    monthlyUsd
    product { instanceType vcpu memoryGib }
    term { label }
  }
}`,
      notes: ['Замініть `ASC` на `DESC` у `order`, щоб почати з найбільшого типу, або змініть `leaseYears` на 1: умова на `term` лишається в тому самому SQL.'],
    },
    {
      id: 'product-prices',
      title: 'Від продукту до його цін: скільки цін і які найбільші разові платежі',
      features: ['SRC-03', 'SRC-04', 'MIX-03', 'AGG-23'],
      summary: 'Вісім продуктів m6i.xlarge: кількість цін кожного, і два найбільші разові платежі з назвою умови, один запит на всіх батьків',
      explanation: `Тип \`Product\` — довідник, і його поле \`prices\` повертає ціни цього продукту. Аргументи (\`where\`, \`order\`, \`take: 2\`) діють *на кожен продукт окремо*: \`row_number() OVER (PARTITION BY sku ORDER BY priceperunit_usd DESC) <= 2\` у SQL (SRC-03), а не \`LIMIT 2\` на все. Тому «два найбільші платежі кожного з восьми продуктів» — це один запит, а не вісім. Фільтр і сортування клієнта доходять до дочірнього запиту (SRC-04), а \`term { label }\` усередині — той самий \`LEFT JOIN\`, що й раніше.

Поле \`stats\` (\`[AthenaRelationAggregate]\`, MIX-03) — кількість і підсумки цін цього продукту, пораховані одним \`GROUP BY sku\`. \`count(where: …)\` додає \`FILTER (WHERE …)\` (AGG-23): за один прохід видно всі ціни продукту, годинні ставки й разові платежі. У Linux-продукту це 21 ціна: 13 годинних (on-demand і 12 резервувань) та 8 разових платежів (Partial Upfront і All Upfront для чотирьох поєднань класу й строку).

Що видно в даних:
- У Ubuntu Pro лише одна ціна, on-demand: разових платежів немає, \`prices\` порожній.
- Windows тут тричі, бо в нього три моделі ліцензії: «Bring your own license» (11 цін, платіж 3 роки Standard All Upfront такий самий, як у Linux, 2386), «License Included - Infrastructure» (одна ціна, on-demand, як в Ubuntu Pro: разових платежів немає) і «No License required» (ліцензія в ціні, платіж 7222). Коли порівнюєте системи, фільтруйте \`licenseModel\`.

Три запити до Athena (продукти, \`stats\`, \`prices\`) обслуговують усіх батьків сторінки, скільки б їх не було: без пакетування було б 1 + 8 + 8. Кожне з двох читань таблиці цін читає майже весь її файл.`,
      query: `query ProductPrices @athena(statistics: true, explain: true) {
  products(
    where: {
      instanceType: { eq: "m6i.xlarge" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      preInstalledSoftware: { eq: "NA" }
    }
    order: [{ operatingSystem: ASC }, { licenseModel: ASC }]
  ) {
    sku
    operatingSystem
    licenseModel
    stats {
      rows: count
      hourly: count(where: { charge: { eq: "Hourly" } })
      upfront: count(where: { charge: { eq: "Upfront" } })
    }
    prices(where: { charge: { eq: "Upfront" } }, order: [{ priceUsd: DESC }], take: 2) {
      priceUsd
      term { label }
    }
  }
}`,
      notes: ['Разовий платіж — це повна сума за строк, а не ціна години; годинна ставка в рядку All Upfront дорівнює нулю. Для порівняння резервувань із on-demand див. блок про резервування.'],
    },
    {
      id: 'term-prices',
      title: 'Від умови до її цін: скільки разових платежів і яка найбільша ціна',
      features: ['SRC-03', 'MIX-03', 'AGG-23'],
      summary: 'Дванадцять розшифрованих умов резервування: кількість, середній і найбільший разовий платіж та SKU з найбільшим платежем',
      explanation: `\`Term\` — теж довідник із полями \`prices\` і \`stats\`. Тут \`stats(where: { charge: { eq: "Upfront" } })\` рахує лише разові платежі кожної умови (кількість, середнє, максимум), а \`prices(take: 1, order: [{ priceUsd: DESC }, { sku: ASC }])\` бере по одному найбільшому платежу *на кожну умову* (\`row_number() OVER (PARTITION BY termkey …) <= 1\`). Другий ключ сортування \`sku\` потрібен для однозначності: кілька SKU можуть мати однакову ціну, і без нього відповідь могла б щоразу називати іншого.

Умови тут — дванадцять основних резервувань, **розшифрованих з даних** (за кількістю SKU й за ціною порівняно з on-demand того самого SKU): Standard або Convertible, 1 чи 3 роки, No / Partial / All Upfront. Файл цін сам називає їх лише кодами. Решта 12 резервних кодів і код on-demand \`A429C66SYZ\` не розшифровані (\`decoded = false\`) і тут відфільтровані.

Що видно:
- У умов No Upfront разових платежів немає: \`payments\` дорівнює 0, а решта функцій дає \`null\`, як відповідає Athena для порожньої групи. Батько без дочірніх рядків не зникає з відповіді.
- Платіж All Upfront майже вдвічі більший за Partial Upfront тієї ж умови: для 3 років Standard середнє 172 007 $ проти 86 644 $.
- Найбільший платіж у даних — 14 056 428 $ (3 роки, Convertible, All Upfront). Таку суму мають два SKU, і другий ключ сортування лишає у відповіді перший за SKU, \`2JM6Y5VN6QFB6JXJ\`; жодного з двох немає серед продуктів Франкфурта: \`product\` порожній, тож що це за тип, дані не кажуть.

Це повні ціни за прайсом, а не чиїсь витрати. Обидва зв’язки (\`stats\` і \`prices\`) читають таблицю цін по разу, у відповідь іде 12 рядків умов.`,
      query: `query TermPrices @athena(statistics: true, explain: true) {
  terms(
    where: { termType: { eq: "Reserved" }, decoded: { eq: true } }
    order: [{ leaseYears: ASC }, { offeringClass: ASC }, { paymentOption: ASC }]
  ) {
    termKey
    label
    stats(where: { charge: { eq: "Upfront" } }) {
      payments: count
      avgPayment: avg { priceUsd }
      maxPayment: max { priceUsd }
    }
    prices(where: { charge: { eq: "Upfront" } }, order: [{ priceUsd: DESC }, { sku: ASC }], take: 1) {
      sku
      priceUsd
      product { instanceType }
    }
  }
}`,
    },
    {
      id: 'entity-lookup',
      title: 'Сутність за ключем і списки без коду (HC-02, HC-08)',
      features: ['HC-02', 'HC-08'],
      summary: 'product(sku), term(termKey) і productsAggregate згенеровано з C#-класів однією реєстрацією; три product(sku) об’єднуються в один запит',
      explanation: `У \`Program.cs\` для двох довідників зроблено лише \`AddAthenaEntity<Product>("products")\` і \`AddAthenaEntity<Term>("terms")\` (з \`SingularName\`, щоб поле за ключем називалося \`product\`, а не \`products\`). Бібліотека сама додає в схему поля: список із фільтром і сортуванням (\`products\`, \`terms\`), сторінки за зсувом (\`productsPage\`, \`termsPage\`) і за курсором (\`productsConnection\`, \`termsConnection\`), агрегацію (\`productsAggregate\`, \`termsAggregate\`), а також пошук за ключем (\`product(sku: …)\`, \`term(termKey: …)\`). Усе це видно в провіднику схеми.

Запити за ключем з різних частин запиту об’єднуються в один \`WHERE sku IN (…)\` (HC-08): три аліаси \`linux\`, \`suse\` і \`windows\` просять однакові поля, тому в SQL їх один запит на три SKU, а не три. Аліас \`reserved\` — інша таблиця, а \`families\` — агрегація: разом три запити до Athena, не п’ять (у лічильнику шість: три запити й три EXPLAIN).

Агрегація довідника рахує продукти Франкфурта за сімействами: 95 079 продуктів, від 35 325 у Memory optimized до 158 в FPGA. Довідники маленькі: усі три запити разом читають близько 11 МБ (див. статистику).`,
      query: `query GeneratedFields @athena(statistics: true, explain: true) {
  linux: product(sku: "CDA6QD7A4Z7R84MV") { sku instanceType operatingSystem vcpu memoryGib }
  suse: product(sku: "NNW6PUJQ5JNJWU26") { sku instanceType operatingSystem vcpu memoryGib }
  windows: product(sku: "HQY577J5VZMGWT9R") { sku instanceType operatingSystem vcpu memoryGib }
  reserved: term(termKey: "BPH4J8HBKS") { termKey label offeringClass leaseYears paymentOption decoded }
  families: productsAggregate(groupBy: [FAMILY], order: [{ key: FAMILY, direction: ASC }]) {
    keys { family }
    count
  }
}`,
      chart: { type: 'bar', x: 'keys.family', y: ['count'], source: 'families' },
    },
    {
      id: 'parents-by-children',
      title: 'Продукти за їхніми цінами: фільтр батьків за дочірніми рядками',
      features: ['SRC-08', 'MIX-03'],
      summary: 'Які Linux-продукти без вбудованого ПЗ мають разовий платіж понад 100 тисяч доларів: умова на ціни всередині where продукту',
      explanation: `Фільтр продуктів може спиратися на *їхні ціни*: \`prices: { some: { charge: { eq: "Upfront" }, priceUsd: { gt: 100000 } } }\`. Бібліотека перетворює його на \`WHERE EXISTS (SELECT 1 FROM prices AS athena_r WHERE sku = products.sku AND …)\` (SRC-08): відбір відбувається в рушії до \`ORDER BY\` і \`LIMIT\`, а не після читання сторінки продуктів. Умова об’єднується з умовами на самі колонки продукту (Linux, Shared, Used, без SQL Server).

Сортування \`vcpu: DESC\` числове (колонка читається через \`TRY_CAST\`), тому першими йдуть типи з 896 vCPU, а серед них за назвою — \`u7i-12tb.224xlarge\`. Його найбільший разовий платіж за списком цін — 1 450 936 $. Поле \`memoryGib\` — обчислювана колонка продукту (число з тексту \`"12288 GiB"\`).

\`stats(where: …)\` додає до кожного з восьми продуктів кількість разових платежів і найбільший: \`GROUP BY sku\` лише за SKU цієї сторінки.

Запит важчий за інші в блоці: перевірка \`EXISTS\` і \`stats\` читають таблицю цін по разу, разом близько 178 МБ: \`stats\` читає майже весь файл цін, а \`EXISTS\` разом із продуктами — близько 74 МБ.

Щодо самого порогу: серед усіх продуктів Франкфурта (будь-яка система, оренда й статус місткості) разовий платіж понад 100 000 $ мають 1 152 продукти без SQL Server і ще 2 672 із SQL Server: Enterprise 1 174, Standard 938, Web 560. Тож ліцензія СУБД — не єдина причина великих сум.`,
      query: `query ParentsByChildren @athena(statistics: true, explain: true) {
  products(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      preInstalledSoftware: { eq: "NA" }
      prices: { some: { charge: { eq: "Upfront" }, priceUsd: { gt: 100000 } } }
    }
    order: [{ vcpu: DESC }, { instanceType: ASC }]
    take: 8
  ) {
    instanceType
    vcpu
    memoryGib
    stats(where: { charge: { eq: "Upfront" } }) {
      payments: count
      maxPayment: max { priceUsd }
    }
  }
}`,
      notes: ['Лічильники за `preInstalledSoftware` у поясненні отримано окремим запитом `productsAggregate(where: { prices: { some: … } }, groupBy: [PRE_INSTALLED_SOFTWARE])`: спробуйте його у пісочниці.'],
    },
  ],
};
