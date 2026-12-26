export default {
  id: 'graphql',
  title: 'GraphQL у повній силі',
  icon: '🧩',
  intro: `Тут запити, які показують не окрему можливість бібліотеки, а те, що GraphQL дозволяє *поверх* неї: фрагменти, змінні (у тому числі цілі об'єкти фільтра), аліаси, директиви \`@include\` / \`@skip\`, кілька кореневих полів в одному запиті, документи з кількома операціями, introspection і аналіз вартості до виконання.

Для бібліотеки це не декорація: кожне поле, яке клієнт виключив директивою або не запросив, у SQL не потрапляє й нічого не коштує, а кожне кореневе поле й кожен різний набір аргументів — окремий запит до Athena (лічильник «SQL» у результаті). Ціна цих запитів різна: таблиця \`offers\` (95 тисяч SKU Франкфурта) читається за ≈ 2,2 МБ, а будь-який агрегат по \`prices\` (7,8 мільйона цін) — майже весь файл, ≈ 99 МБ, бо файл складається з дуже дрібних частин. Тому в пунктах нижче скрізь названо, скільки запитів і мегабайтів дає кожне поле.`,
  items: [
    {
      id: 'dashboard-fragments',
      title: 'Панель прайс-листа одним запитом: фрагменти й аліаси',
      features: ['GQL-03', 'AGG-02'],
      summary: 'Чотири кореневі поля, три іменовані фрагменти, аліаси та __typename — один round trip замість чотирьох',
      explanation: `Людині, яка вибирає інстанси, потрібні одразу підсумок прайс-листа, розбивка за родинами, найдешевші типи за ціною vCPU і типи з найбільшою знижкою від 3-річної резервації. У REST це були б чотири виклики; у GraphQL — один запит, де кожне поле має свій аліас (\`kpi\`, \`byFamily\`, \`cheapest\`, \`bestSaving\`).

Три іменовані фрагменти — один опис полів для кількох місць: \`Rates\` (кількість SKU, середня ціна години, середня ціна vCPU) і \`Savings\` (середня знижка резервації на 1 і 3 роки та медіана) вжито і в \`kpi\`, і в \`byFamily\`; \`TypeLine\` — у обох списках типів. Систему й тип оренди задають змінні \`$os\` і \`$tenancy\`, тож та сама панель працює для Windows чи Dedicated: змінюються лише значення на вкладці «Змінні».

Порівняння «чисте»: \`capacityStatus = Used\`, \`software = NA\`, \`licenseModel = No License required\` і \`onDemand > 0\`; SKU з нульовою ціною (вже оплачена резервація місткості) виключено, інакше вони тягнуть середнє вниз. Для Linux на Shared це 1 093 SKU, по одному на тип, середня знижка 3-річної резервації Standard No Upfront ≈ 56%, медіана ≈ 57%. Це знижка *погодинної ставки* за прайсом (колонки \`saving1y\` і \`saving3y\`), а не повна вартість з урахуванням разових платежів; у родини FPGA резервацій немає, тож її знижка \`null\`.

Кожне кореневе поле — окремий SQL до Athena: чотири запити, разом ≈ 9 МБ, бо це таблиця \`offers\`. Результат кожного кешується окремо на 10 хвилин, тож повторний запуск бере все з кешу.`,
      query: `query Dashboard($os: String!, $tenancy: String!) @athena(statistics: true) {
  kpi: offersAggregate(
    where: {
      operatingSystem: { eq: $os }
      tenancy: { eq: $tenancy }
      licenseModel: { eq: "No License required" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
  ) {
    ...Rates
    ...Savings
  }
  byFamily: offersAggregate(
    where: {
      operatingSystem: { eq: $os }
      tenancy: { eq: $tenancy }
      licenseModel: { eq: "No License required" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    groupBy: [FAMILY]
    order: [{ function: AVG, field: PRICE_PER_VCPU, direction: ASC }]
  ) {
    keys { family }
    ...Rates
    ...Savings
  }
  cheapest: offers(
    where: {
      operatingSystem: { eq: $os }
      tenancy: { eq: $tenancy }
      licenseModel: { eq: "No License required" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ pricePerVcpu: ASC }]
    take: 3
  ) {
    ...TypeLine
  }
  bestSaving: offers(
    where: {
      operatingSystem: { eq: $os }
      tenancy: { eq: $tenancy }
      licenseModel: { eq: "No License required" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
      saving3y: { gt: 0 }
    }
    order: [{ saving3y: DESC }]
    take: 3
  ) {
    ...TypeLine
  }
}

fragment Rates on OfferAggregate {
  __typename
  skus: count
  avgHour: avg { onDemand }
  avgVcpu: avg { pricePerVcpu }
}

fragment Savings on OfferAggregate {
  save1y: avg { saving1y }
  save3y: avg { saving3y }
  median3y: approxPercentile(percentile: 0.5) { saving3y }
}

fragment TypeLine on Offer {
  __typename
  instanceType
  vcpu
  memoryGib
  onDemand
  pricePerVcpu
  saving3y
}`,
      variables: { os: 'Linux', tenancy: 'Shared' },
      notes: ['Змініть `os` на `Windows` або `tenancy` на `Dedicated`: текст запиту той самий, дані інші.'],
    },
    {
      id: 'compare-slices',
      title: 'Порівняння двох зрізів: Linux проти Windows одним запитом',
      features: ['GQL-03', 'AGG-02'],
      summary: 'Аліаси first / second для одного поля offersAggregate: система — змінні, серії — спільний список, підсумки — спільний фрагмент',
      explanation: `Аліас дозволяє викликати *те саме поле двічі з різними аргументами*: \`first\` рахує шість серій для системи \`$a\` (Linux), \`second\` — ті самі серії для \`$b\` (Windows). Системи й сам список серій (\`$series\`, зі значенням за замовчуванням) приходять змінними, тож один текст запиту працює для будь-якої пари; підсумки описує спільний фрагмент \`Rates\`.

Бібліотека перетворює кожен аліас на окремий SQL зі своїм \`WHERE\` (відрізняється лише умова на систему); у статистиці це два запити, а разом з EXPLAIN — чотири. Скановано ≈ 4,4 МБ: два проходи по \`offers\` по ≈ 2,2 МБ.

Чому серії, а не родини: у Windows менше типів, ніж у Linux (у базі порівняння 772 проти 1 093), тож середнє по родині порівнювало б різні набори типів. Шість серій (c6i, c7i, m6i, m7i, r6i, r7i) мають по 9 розмірів в обох системах (\`types\` = 9), тому порівняння чесне. Умова \`licenseModel = No License required\` потрібна, бо Windows має ще й SKU «Bring your own license» з іншою ціною.

Що видно в ціні за прайсом: різниця між Windows і Linux у кожній з цих серій однакова — 0,046 $ за vCPU-годину (c6i: 0,0485 → 0,0945; r6i: 0,076 → 0,122). У відсотках це від +95% у c6i до +58% в r7i, бо Windows додає фіксовану плату за vCPU, а не відсоток. Тип за типом, а не за середніми, показує готове поле \`osPremiums\`.`,
      query: `query CompareSystems(
  $a: String!
  $b: String!
  $series: [String!] = ["m6i", "c6i", "r6i", "m7i", "c7i", "r7i"]
) @athena(statistics: true, explain: true) {
  first: offersAggregate(
    where: {
      operatingSystem: { eq: $a }
      licenseModel: { eq: "No License required" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      series: { in: $series }
    }
    groupBy: [SERIES]
    order: [{ key: SERIES, direction: ASC }]
  ) {
    keys { series }
    ...Rates
  }
  second: offersAggregate(
    where: {
      operatingSystem: { eq: $b }
      licenseModel: { eq: "No License required" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      series: { in: $series }
    }
    groupBy: [SERIES]
    order: [{ key: SERIES, direction: ASC }]
  ) {
    keys { series }
    ...Rates
  }
}

fragment Rates on OfferAggregate {
  types: count
  avgHour: avg { onDemand }
  avgVcpu: avg { pricePerVcpu }
  cheapest: min { onDemand }
}`,
      variables: { a: 'Linux', b: 'Windows' },
      notes: ['Змініть `b` на `RHEL` або `SUSE`: ті самі шість серій мають по 9 типів і в цих системах, а надбавка за vCPU інша.'],
    },
    {
      id: 'conditional-fields',
      title: 'Умовні поля: @include, @skip і значення змінних за замовчуванням',
      features: ['GQL-03', 'GQL-01', 'SRC-09'],
      summary: 'Картка одного SKU, де назви термінів, атрибути й підсумок цін вмикаються змінними; вимкнене поле не доходить до Athena',
      explanation: `Картка одного SKU (за замовчуванням \`m6i.xlarge\`, Linux, Shared): атрибути продукту, чотири найбільші платежі за резервації і, на вимогу, підсумок усіх цін цього SKU. Частини відповіді вмикають змінні: \`@include(if: $withTerms)\` на \`term { label }\` (назва терміну), \`@skip(if: $brief)\` на \`operatingSystem\` і \`tenancy\`, безіменний вбудований фрагмент \`... @include(if: $withTotals) { … }\` на підсумку \`totals\`. Змінні мають значення за замовчуванням (\`$withTerms = true\`, \`$withTotals = false\`, \`$brief = false\`, \`$top = 4\`), тож лише \`$sku\` обов'язкова.

Головне — ціна, і її видно в «SQL і статистика» (в запиті вже є \`explain: true\`, тож кожен запит рахується двічі):

- \`withTerms: false\` — з SQL цін зникає \`LEFT JOIN\` довідника термінів: \`term\` — зв'язок «до одного», який читається тим самим запитом, що й ціни.
- \`brief: true\` — із \`SELECT\` продукту зникають колонки \`operatingsystem\` і \`tenancy\`: поле, виключене директивою, у SQL не потрапляє.
- \`withTotals: true\` — з'являється ще один запит, \`product.totals\`: він рахує всі ціни SKU по таблиці \`prices\` і читає її наскрізь, ≈ 102 МБ. Без нього вся картка скановує ≈ 11 МБ, з ним — ≈ 113 МБ.

Усі ціни тут — ціни за прайсом (знімок), а не витрати: найбільші платежі — разові (All Upfront та Partial Upfront), три з чотирьох за 3-річні резервації.`,
      query: `query SkuCard(
  $sku: String!
  $withTerms: Boolean = true
  $withTotals: Boolean = false
  $brief: Boolean = false
  $top: Int = 4
) @athena(statistics: true, explain: true) {
  product(sku: $sku) {
    sku
    instanceType
    operatingSystem @skip(if: $brief)
    tenancy @skip(if: $brief)
    prices(where: { termType: { eq: "Reserved" } }, order: [{ priceUsd: DESC }], take: $top) {
      termKey
      charge
      priceUsd
      term @include(if: $withTerms) { label }
    }
    ... @include(if: $withTotals) {
      totals: stats {
        count
        max { priceUsd }
      }
    }
  }
}`,
      variables: { sku: 'CDA6QD7A4Z7R84MV', withTerms: true, withTotals: false, brief: false, top: 4 },
      notes: ['Поставте `"withTotals": true` і виконайте ще раз: з’явиться поле `totals` і ще один запит `product.totals` (+ ≈ 102 МБ скану).', 'Поставте `"withTerms": false` і `"brief": true` і порівняйте SQL: зникають `LEFT JOIN` термінів і дві колонки продукту.'],
    },
    {
      id: 'filter-variable',
      title: 'Цілий фільтр і сортування як змінні',
      features: ['GQL-03', 'FLT-01'],
      summary: 'Типи OfferFilterInput і OfferSortInput передаються змінними: застосунок будує фільтр об’єктом і не склеює текст запиту',
      explanation: `Справжній застосунок не склеює GraphQL із рядків: він тримає *один* текст запиту й передає фільтр об'єктом у змінній \`$where\` типу \`OfferFilterInput!\`, сортування — \`$order\`, напрям — змінною-переліком \`$dir\`. Це безпечніше (нічого не екранується вручну) і дозволяє кешувати та зберігати запит.

Питання тут таке: найдешевші за ціною vCPU типи поточного покоління в родинах General purpose і Memory optimized, з 8–16 vCPU і від 32 ГіБ пам'яті, Linux, Shared. Фільтр — дерево \`and\` / \`or\` з діапазоном vCPU і порівнянням пам'яті; сортування за обчислюваною колонкою \`pricePerVcpu\` для клієнта нічим не відрізняється від звичайної, а в SQL виглядає як \`ORDER BY ("on_demand" / NULLIF("vcpu", 0))\`. Те саме дерево використано двічі через аліаси: \`cheapest\` (порядок зі змінної \`$order\`) і \`dearest\` (за \`onDemand\` у напрямку \`$dir\`). Два запити, разом ≈ 4,4 МБ: таблиця \`offers\`.

Нюанс аналізу вартості: змінна з фільтром оцінюється статично як *найгірший* фільтр свого типу, тому цей запит «коштує» 3 515 умовних одиниць, хоч сам читає 4,4 МБ (див. «Вартість запиту до виконання» нижче). Для демо стелю \`MaxFieldCost\` піднято до 10 000.`,
      query: `query Filtered(
  $where: OfferFilterInput!
  $order: [OfferSortInput!]
  $dir: SortEnumType = DESC
) @athena(statistics: true, explain: true) {
  cheapest: offers(where: $where, order: $order, take: 5) {
    instanceType
    vcpu
    memoryGib
    onDemand
    pricePerVcpu
    saving3y
  }
  dearest: offers(where: $where, order: [{ onDemand: $dir }], take: 2) {
    instanceType
    onDemand
  }
}`,
      variables: {
        where: {
          and: [
            { operatingSystem: { eq: 'Linux' } },
            { tenancy: { eq: 'Shared' } },
            { capacityStatus: { eq: 'Used' } },
            { software: { eq: 'NA' } },
            { currentGeneration: { eq: true } },
            { vcpu: { gte: 8, lte: 16 } },
            { memoryGib: { gte: 32 } },
            { or: [{ family: { eq: 'General purpose' } }, { family: { eq: 'Memory optimized' } }] },
          ],
        },
        order: [{ pricePerVcpu: 'ASC' }, { instanceType: 'ASC' }],
        dir: 'DESC',
      },
    },
    {
      id: 'parent-by-child',
      title: 'Продукти за умовою на їхні ціни',
      features: ['SRC-08', 'SRC-03'],
      summary: 'GPU-типи, за якими резервація вимагає разового платежу вище порогу, і самі платежі — одним запитом з тією самою умовою',
      explanation: `\`products(where: { prices: { some: { … } } })\` вибирає *продукти за умовою на їхні ціни*: у SQL це \`EXISTS (SELECT 1 FROM prices WHERE sku = products.sku AND …)\`, і рушій відкидає продукти без таких цін ще до \`LIMIT\`. Далі вкладене \`biggest: prices(where: …)\` читає самі ціни (не більше двох на продукт), а змінна \`$min\` гарантує, що обидві умови збігаються.

Питання: які GPU-типи Франкфурта (Linux, Shared) вимагають за резервацію разового платежу понад 300 000 $ і за якими термінами? Відповідь за прайсом: три типи, g6e.48xlarge, p4d.24xlarge і p4de.24xlarge; найбільший платіж — 558 861 $ (3 роки, Convertible, All Upfront) для p4de.24xlarge. Це ціни прайс-листа, а не чиїсь витрати.

Кванти \`some\`, \`all\`, \`none\`, \`any\` є для кожного зв'язку «один до багатьох» (тут \`Product.prices\`). Скановано ≈ 80 МБ: \`EXISTS\` проходить по \`prices\` (≈ 74 МБ разом з \`products\`), а запит \`products.biggest\` за цінами знайдених SKU читає лише ≈ 6 МБ. Назву терміну \`term { label }\` додає \`JOIN\` у тому самому запиті.`,
      query: `query ProductsWithBigUpfront($min: Float!) @athena(statistics: true, explain: true) {
  products(
    where: {
      family: { eq: "GPU instance" }
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      preInstalledSoftware: { eq: "NA" }
      prices: { some: { charge: { eq: "Upfront" }, priceUsd: { gt: $min } } }
    }
    order: [{ instanceType: ASC }]
    take: 5
  ) {
    instanceType
    vcpu
    biggest: prices(
      where: { charge: { eq: "Upfront" }, priceUsd: { gt: $min } }
      order: [{ priceUsd: DESC }]
      take: 2
    ) {
      priceUsd
      term { label }
    }
  }
}`,
      variables: { min: 300000 },
      notes: ['Змініть `min` на `1000000`: у прайсі є разові платежі й вище, але жоден GPU-тип з Linux на Shared їх не вимагає, тож список порожній, а запит `products.biggest` не виконується (немає батьків).'],
    },
    {
      id: 'alias-relations',
      title: 'Те саме поле зв’язку двічі з різними умовами',
      features: ['SRC-03', 'SRC-04', 'MIX-03'],
      summary: 'Для кожного з трьох типів: найнижчі ненульові ставки, найбільші разові платежі та підсумки погодинних ставок і платежів',
      explanation: `Аліаси працюють і для вкладених полів-зв'язків: \`cheapestHourly\` і \`biggestUpfront\` — це одне поле \`prices\` з різними \`where\` і порядком, а \`hourlyRates\` і \`upfrontPayments\` — одне поле \`stats\` (агрегат дочірніх рядків) з різними умовами. Бібліотека групує їх за *аргументами*: кожна різна комбінація — окремий пакетний запит на всі продукти (\`WHERE sku IN (…)\`, віконна \`row_number() OVER (PARTITION BY sku …)\` для \`take\`), а не по запиту на продукт.

Питання: для трьох типів з 4 vCPU (c6i, m6i і r6i xlarge, Linux, Shared) — найнижчі ненульові погодинні ставки (це ставки 3-річних резервацій Partial Upfront: 0,04074 $ у c6i.xlarge проти 0,194 $ on-demand), найбільші разові платежі, і скільки в кожного таких цін. За прайсом, у кожного з трьох типів по 9 ненульових погодинних ставок (1 on-demand і 8 резервацій) і по 8 разових платежів.

Підрахуйте запити у статистиці: п'ять (продукти, \`cheapestHourly\`, \`biggestUpfront\`, \`hourlyRates\`, \`upfrontPayments\`) — стільки, скільки різних полів, а не скільки продуктів (їх тут три). Ціна в мегабайтах інша: продукти читаються за ≈ 5 МБ, а кожен із чотирьох запитів до \`prices\` — ≈ 103–110 МБ, разом ≈ 431 МБ. Аліас зв'язку «до багатьох» — це ще один прохід по великій таблиці, тому дорожчий за аліас кореневого поля над \`offers\`. Якщо ввімкнено «SQL і статистика», до п'яти запитів додаються запити \`EXPLAIN\`, і лічильник подвоюється.`,
      query: `query AliasedRelations @athena(statistics: true) {
  products(
    where: {
      instanceType: { in: ["m6i.xlarge", "c6i.xlarge", "r6i.xlarge"] }
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      preInstalledSoftware: { eq: "NA" }
    }
    order: [{ instanceType: ASC }]
  ) {
    instanceType
    cheapestHourly: prices(
      where: { charge: { eq: "Hourly" }, priceUsd: { gt: 0 } }
      order: [{ priceUsd: ASC }]
      take: 2
    ) {
      priceUsd
      term { label }
    }
    biggestUpfront: prices(
      where: { charge: { eq: "Upfront" } }
      order: [{ priceUsd: DESC }]
      take: 2
    ) {
      priceUsd
      term { label }
    }
    hourlyRates: stats(where: { charge: { eq: "Hourly" }, priceUsd: { gt: 0 } }) {
      count
      min { priceUsd }
      max { priceUsd }
    }
    upfrontPayments: stats(where: { charge: { eq: "Upfront" } }) {
      count
      min { priceUsd }
      max { priceUsd }
    }
  }
}`,
    },
    {
      id: 'multi-operation',
      title: 'Документ із кількома операціями',
      features: ['GQL-03'],
      summary: 'Дві іменовані операції в одному тексті: виконується та, у якій стоїть курсор, а решта нічого не коштує',
      explanation: `У GraphQL-документі може бути кілька операцій; клієнт у запиті каже, яку виконати (\`operationName\`). Інтерфейс вибирає операцію, всередині якої стоїть *курсор редактора* (а якщо курсор поза ними — першу). Поставте курсор у \`Cheap\` або в \`Heavy\` і натисніть «Виконати»: невибрана операція не виконується й не читає жодного байта.

Різниця в ціні тут велика. \`Cheap\` — довідник термінів: один запит до крихітної таблиці \`terms\` (≈ 2 КБ). \`Heavy\` — агрегат по всій таблиці цін: дві операції Athena, з яких одна читає \`prices\` майже наскрізь, ≈ 99 МБ, а друга — ≈ 2 КБ довідника для \`term { label }\` у ключах. Найбільший разовий платіж у всьому файлі (усі регіони) — 14 056 428 $ за 3 роки Convertible All Upfront: це ціна за прайсом.

Так зручно тримати в одному файлі набір готових запитів застосунку.`,
      query: `query Cheap @athena(statistics: true) {
  terms(where: { decoded: { eq: true }, leaseYears: { eq: 3 } }, order: [{ label: ASC }]) {
    termKey
    label
  }
}

query Heavy @athena(statistics: true) {
  pricesAggregate(
    where: { charge: { eq: "Upfront" } }
    groupBy: [TERM_KEY]
    order: [{ function: MAX, field: PRICE_USD, direction: DESC }]
    take: 3
  ) {
    keys { termKey term { label } }
    count
    max { priceUsd }
  }
}`,
      notes: ['Перша операція — `Cheap`: так буде, поки курсор не в `Heavy`.'],
    },
    {
      id: 'last-page',
      title: 'Кінець списку без перегортання: last без курсора',
      features: ['GQL-08', 'GQL-05'],
      summary: 'Три найдорожчі типи за ціною години одним запитом через last: 3 над сортуванням за зростанням',
      explanation: `\`last: 3\` без \`before\` — це *кінець* впорядкованого списку: три типи з найбільшою ціною години (порядок за зростанням). Бібліотека не читає всі сторінки: вона обертає порядок (у SQL — \`ORDER BY "on_demand" IS NULL DESC, "on_demand" DESC, "sku" DESC\`; перший доданок потрібен, бо рушій ставить \`NULL\` останніми в обох напрямках, а ключ \`sku\` робить порядок однозначним), бере \`LIMIT 4\` (на один більше, щоб знати, чи є ще рядки) і повертає три рядки в запитаному порядку, від меншого до більшого. Ввімкніть «SQL і статистика» й подивіться на текст запиту.

\`hasPreviousPage = true\` каже, що є що перегортати назад: \`startCursor\` передайте як \`before\` у наступний запит. \`totalCount\` — окремий запит \`SELECT count(*)\` за тією самою умовою (1 095 SKU Linux на Shared), тому в статистиці їх два (чотири з EXPLAIN); без \`totalCount\` був би один. Вся робота над таблицею \`offers\` — ≈ 4,4 МБ.

За прайсом, найдорожчий тип години — u7in-24tb.224xlarge (326,6 $/год), за ним u7in-16tb.224xlarge (217,7) і u-18tb1.112xlarge (197,6).`,
      query: `query LastPage @athena(statistics: true, explain: true) {
  offerConnection(
    last: 3
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
    }
    order: [{ onDemand: ASC }]
  ) {
    nodes { instanceType onDemand }
    pageInfo { hasNextPage hasPreviousPage startCursor endCursor }
    totalCount
  }
}`,
    },
    {
      id: 'introspection',
      title: 'Схема описує сама себе: introspection',
      features: [],
      summary: '__type і __schema: які поля має фільтр пропозицій і фільтр продуктів, з яких полів складається Offer і які корені є в Query',
      explanation: `Introspection — вбудований у GraphQL спосіб запитати у сервера його схему. З неї інтерфейс будує вкладку «Схема» й автодоповнення в редакторі (\`Ctrl+Пробіл\`); те саме роблять клієнтські генератори типів.

Фільтр \`OfferFilterInput\` бібліотека виводить із C#-класу \`Offer\`: 29 полів, тобто \`and\`, \`or\` і 27 колонок. Зверніть увагу, що обчислювані колонки (\`pricePerVcpu\`, \`saving3y\`, \`monthlyOnDemand\`) мають такий самий оператор \`FloatOperationFilterInput\`, як звичайні: для клієнта вираз SQL не відрізняється від колонки. Типи операторів різні для різних типів колонок (\`StringOperationFilterInput\`, \`IntOperationFilterInput\`, \`BooleanOperationFilterInput\`…). У фільтрі продукту є ще й \`prices\` — зв'язок «до багатьох» з квантами \`some\`, \`none\`, \`all\`, \`any\` (див. «Продукти за умовою на їхні ціни»). У \`Query\` 29 кореневих полів.`,
      query: `query Meta {
  filter: __type(name: "OfferFilterInput") {
    name
    kind
    inputFields { name type { name kind ofType { name } } }
  }
  related: __type(name: "ProductFilterInput") {
    inputFields { name type { name kind } }
  }
  offer: __type(name: "Offer") {
    name
    fields { name type { kind name ofType { kind name } } }
  }
  roots: __schema { queryType { fields { name } } }
}`,
    },
    {
      id: 'cost-before-run',
      title: 'Вартість запиту до виконання (аналіз Hot Chocolate)',
      features: [],
      headers: { 'GraphQL-Cost': 'validate' },
      expectNoData: true,
      summary: 'Заголовок GraphQL-Cost: validate повертає розрахункову вартість і нічого не виконує',
      explanation: `Hot Chocolate вміє рахувати вартість запиту *статично*, за схемою, ще до виконання. Ваги полів видно на вкладці «Схема» (\`@cost\` і \`@listSize\`); у цьому демо бібліотечні ваги за таблицями (\`AddAthenaCostWeights\`) не ввімкнено, тож поля, що читають Athena, мають типову вагу Hot Chocolate, 10. Заголовок \`GraphQL-Cost: validate\` (його додано у «Заголовки» під редактором) повертає \`extensions.operationCost\` — \`fieldCost\` (вартість виконання) і \`typeCost\` (вага даних) — а дані не читає: до Athena нічого не йде. Заголовок \`report\` виконує запит і додає ті самі числа до відповіді.

На сервері є стеля \`MaxFieldCost\` (у демо 10 000) і стеля \`MaxTypeCost\` (типова, 1 000): запит, що її перевищує, відхиляється помилкою \`HC0047\` без жодного звернення до Athena. Вартість цього запиту — 3 030 одиниць: змінна \`$where\` оцінюється як *найгірший* фільтр типу \`OfferFilterInput\`. Подивіться вкладку «JSON» і порівняйте з таким самим запитом, де фільтр записано прямо в тексті: там 62.`,
      query: `query Priced($where: OfferFilterInput) {
  offers(where: $where, order: [{ onDemand: DESC }], take: 100) {
    instanceType
    onDemand
  }
}`,
      variables: { where: { operatingSystem: { eq: 'Linux' }, tenancy: { eq: 'Shared' } } },
      notes: [
        'Замініть `where: $where` на `where: { operatingSystem: { eq: "Linux" }, tenancy: { eq: "Shared" } }` — і `fieldCost` упаде з 3 030 до 62: статичний аналіз рахує змінну за найгіршим фільтром типу.',
        'Друга пастка стосується `take`: у звіті з `items` (наприклад, `seriesEconomics(take: $top) { items { series } }`) змінна дає `typeCost` 1 002 при стелі 1 000, і запит відхиляється з `HC0047`; з літералом `take: 3` `typeCost` — 5.',
      ],
    },
    {
      id: 'monster',
      title: 'Аудит прайс-листа: усе GraphQL одразу',
      features: ['GQL-03', 'AGG-02', 'AGG-14', 'AGG-25', 'AGG-23', 'AGG-07', 'AGG-08', 'AGG-05', 'SRC-08', 'SRC-03', 'MIX-03', 'SRC-09', 'GQL-05', 'GQL-25', 'COST-05'],
      summary: 'Вісім кореневих полів, три фрагменти, змінні, директиви, ROLLUP, гістограма, звіт із вікнами, зв’язки й курсор — в одному запиті',
      explanation: `Навмисно громіздкий документ: один запит, у якому зібрано майже все, що показують інші пункти. Легенда — «аудит прайс-листа Франкфурта»: чи всі SKU мають ціну, як розподілено знижку 3-річної резервації, які родини вигідніші, які серії дорожчі за свою родину, скільки термінів розшифровано з даних і які GPU-типи вимагають найбільших разових платежів. Усі числа — ціни за прайсом (знімок), не чиїсь витрати.

Вісім кореневих полів. Кожне — окремий SQL, а вкладені зв'язки додають свої:

- \`coverage\` — SKU за статусом місткості з підсумком \`ROLLUP\` (\`rolledUp\` відрізняє рядок підсумку), складний фільтр \`and\` / \`or\` / \`nin\` з обчислюваною колонкою \`monthlyOnDemand\`; \`count(where: …)\` рахує SKU з нульовою ціною й SKU, що мають 3-річну резервацію.
- \`shape\` — гістограма знижки на 3 роки (\`valueBuckets\`: шість кошиків по 10 процентних пунктів від 20% до 80%, кошик 0 — нижче 20%) і медіана знижки в кошику.
- \`groups\` — ключ групування приходить *змінною-переліком* \`$keys\`; \`having\` із двох умов, сортування за агрегатом, \`minBy\`, \`approxDistinct\` і \`arrayAgg\` з умовою на самому полі функції (\`where\`).
- \`economics\` — типізований звіт із вікнами (\`seriesEconomics\`): серії, дорожчі за середнє своєї родини за ціною vCPU; вимикається \`@skip\`.
- \`decoding\` — довідник термінів: скільки кодів розшифровано з даних, а скільки ні; вимикається \`@skip\`.
- \`ledger\` — агрегат по 7,8 мільйона цін з умовою на колонки *продукту* (\`product: { … }\`, у SQL це \`EXISTS\` по \`products\`): середній і найбільший разовий платіж GPU-типів за терміном; вимикається \`@include\`.
- \`suspects\` — продукти за умовою на їхні ціни (\`prices: { some: … }\`); для кожного найбільші разові платежі з назвою терміну (\`JOIN\`) і підсумок \`paid\`.
- \`next\` — курсорна сторінка найдешевших за ціною vCPU типів; вимикається \`@include\`.

Три іменовані фрагменти (\`Totals\` ужито в трьох коренях, \`ProductCard\` користується фрагментом \`PriceLine\`), вбудований фрагмент з \`@include\`, змінні зі значеннями за замовчуванням, аліаси, \`__typename\`, і всі корені ділять одні й ті самі змінні \`$systems\`, \`$minUpfront\`, \`$top\` — навіть усередині фрагментів.

**Скільки це коштує.** Без кешу — 10 запитів Athena і ≈ 297 МБ: п'ять запитів до \`offers\` по ≈ 2,2 МБ, довідник \`terms\` (≈ 2 КБ) і три проходи по \`prices\`, кожен ≈ 74–105 МБ (\`ledger\`, \`EXISTS\` продуктів у \`suspects\` і \`paid\`); \`biggest\` читає лише ≈ 5 МБ. Це в межах бюджету сервера (1 ГБ на запит) і ліміту в 20 запитів. Директива \`@athena(maxQueries: 20, maxAge: 300)\` лише звужує межі сервера (береться менше з двох): 20 збігається з серверним лімітом запитів, а \`maxAge: 300\` бере з кешу результат не старший за 5 хвилин (серверний строк — 10). З «SQL і статистика» EXPLAIN подвоює лічильник до рівно 20, тож документ усе ще вміщується. Поставте \`"deep": false, "quiet": true\` — залишиться 5 запитів і ≈ 85 МБ: \`ledger\`, \`paid\` і \`next\` до Athena не доходять. Основну економію дає \`deep\`; \`quiet\` прибирає \`economics\` і \`decoding\`, які майже нічого не сканують. Підніміть \`minUpfront\` до 5 000 000: жодний продукт не підходить, \`suspects\` порожній, і запити для його зв'язків (\`biggest\`, \`paid\`) не виконуються взагалі.

Статична оцінка Hot Chocolate (її видно за заголовком \`GraphQL-Cost: validate\`, див. пункт «Вартість запиту до виконання») тут 1 259 одиниць (\`fieldCost\`) при стелі 10 000 і від змінних та директив не залежить: вона рахує найгірший випадок. Пастки, які тут трапляються: змінна \`take: $top\` у звіті з \`items\` (\`economics\`) дає \`typeCost\` 1 034 (у цьому документі) при стелі 1 000, і запит відхиляється з \`HC0047\`, тому там літерал \`3\`, а в \`groups\` і \`suspects\` (прості списки) змінна безпечна; змінна, яку не вжито в жодному місці, — це помилка валідації, тож прибирати поля треба разом зі змінними; а \`maxQueries: 3\` у директиві дає полю, яке не вмістилося, помилку \`ATHENA_QUERY_LIMIT_EXCEEDED\`, поки решта полів повертає дані.`,
      query: `query Audit(
  $systems: [String!] = ["Linux", "Windows"]
  $keys: [OfferField!] = [FAMILY]
  $top: Int = 3
  $minUpfront: Float = 300000
  $names: Boolean = true
  $deep: Boolean = true
  $quiet: Boolean = false
) @athena(statistics: true, maxQueries: 20, maxAge: 300) {
  # 1. Покриття: SKU за статусом місткості з підсумком ROLLUP, складний фільтр з обчислюваною колонкою
  coverage: offersAggregate(
    where: {
      and: [
        { operatingSystem: { in: $systems } }
        { tenancy: { nin: ["Host"] } }
        { or: [{ software: { eq: "NA" } }, { monthlyOnDemand: { gt: 500 } }] }
      ]
    }
    groupBy: [CAPACITY_STATUS]
    grouping: ROLLUP
    order: [{ key: CAPACITY_STATUS, direction: ASC }]
  ) {
    keys { capacityStatus }
    rolledUp { capacityStatus }
    ...Totals
    free: count(where: { onDemand: { eq: 0 } })
    reservable: count(where: { std3yNoUpfront: { gt: 0 } })
  }

  # 2. Розподіл знижки на 3 роки: гістограма за «кошиками» (0 — нижче 20%, 1–6 — по 10 п. п.) і медіана
  shape: offersAggregate(
    where: {
      operatingSystem: { in: $systems }
      capacityStatus: { eq: "Used" }
      onDemand: { gt: 0 }
      std3yNoUpfront: { gt: 0 }
    }
    valueBuckets: [{ field: SAVING3Y, low: 0.2, high: 0.8, count: 6 }]
    order: [{ key: SAVING3Y, direction: ASC }]
  ) {
    buckets { saving3y }
    ...Totals
    median: approxPercentile(percentile: 0.5) { saving3y }
  }

  # 3. Групи: ключ приходить змінною, having з двома умовами, порядок за агрегатом, умова на полі функції
  groups: offersAggregate(
    where: { operatingSystem: { in: $systems }, capacityStatus: { eq: "Used" }, onDemand: { gt: 0 } }
    groupBy: $keys
    having: [{ function: COUNT, gt: 10 }, { function: AVG, field: SAVING3Y, gt: 0 }]
    order: [{ function: AVG, field: SAVING3Y, direction: DESC }]
    take: $top
  ) {
    keys { family series operatingSystem }
    ...Totals
    cheapest: minBy { instanceType(by: PRICE_PER_VCPU) }
    types: approxDistinct { instanceType }
    dearest: arrayAgg {
      instanceType(
        orderBy: ON_DEMAND
        direction: DESC
        limit: 3
        where: { operatingSystem: { eq: "Linux" }, tenancy: { eq: "Shared" }, software: { eq: "NA" } }
      )
    }
  }

  # 4. Типізований звіт з вікнами: серії, дорожчі за середнє своєї родини
  economics: seriesEconomics(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ vsFamily: DESC }]
    take: 3
  ) @skip(if: $quiet) {
    items { family series skus avgPerVcpu cheapestType rankInFamily vsFamily }
  }

  # 5. Довідник термінів: скільки кодів розшифровано з даних (мала таблиця)
  decoding: termsAggregate(
    groupBy: [TERM_TYPE, DECODED]
    order: [{ key: TERM_TYPE, direction: ASC }, { key: DECODED, direction: ASC }]
  ) @skip(if: $quiet) {
    keys { termType decoded }
    codes: count
  }

  # 6. Таблиця цін з умовою на колонки продукту (EXISTS) і групуванням за терміном
  ledger: pricesAggregate(
    where: {
      charge: { eq: "Upfront" }
      product: {
        family: { eq: "GPU instance" }
        operatingSystem: { in: $systems }
        tenancy: { eq: "Shared" }
        capacityStatus: { eq: "Used" }
        preInstalledSoftware: { eq: "NA" }
      }
    }
    groupBy: [TERM_KEY]
    order: [{ function: AVG, field: PRICE_USD, direction: DESC }]
    take: 3
  ) @include(if: $deep) {
    keys { termKey }
    payments: count
    average: avg { priceUsd }
    largest: max { priceUsd }
  }

  # 7. Продукти за умовою на їхні ціни, і для кожного його найбільші платежі
  suspects: products(
    where: {
      family: { eq: "GPU instance" }
      operatingSystem: { in: $systems }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      preInstalledSoftware: { eq: "NA" }
      prices: { some: { charge: { eq: "Upfront" }, priceUsd: { gt: $minUpfront } } }
    }
    order: [{ instanceType: ASC }]
    take: $top
  ) {
    instanceType
    operatingSystem
    ...ProductCard
  }

  # 8. Курсорна сторінка найдешевших за ціною vCPU типів
  next: offerConnection(
    first: 2
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ pricePerVcpu: ASC }]
  ) @include(if: $deep) {
    nodes { instanceType vcpu onDemand pricePerVcpu }
    pageInfo { hasNextPage endCursor }
  }
}

fragment Totals on OfferAggregate {
  __typename
  skus: count
  avgHour: avg { onDemand }
  save3y: avg { saving3y }
}

fragment ProductCard on Product {
  vcpu
  memoryGib
  biggest: prices(
    where: { charge: { eq: "Upfront" }, priceUsd: { gt: $minUpfront } }
    order: [{ priceUsd: DESC }]
    take: 2
  ) { ...PriceLine }
  ... @include(if: $deep) {
    paid: stats(where: { charge: { eq: "Upfront" } }) {
      payments: count
      largest: max { priceUsd }
    }
  }
}

fragment PriceLine on Price {
  priceUsd
  term @include(if: $names) { label }
}`,
      variables: {
        systems: ['Linux', 'Windows'],
        keys: ['FAMILY'],
        top: 3,
        minUpfront: 300000,
        names: true,
        deep: true,
        quiet: false,
      },
      notes: [
        'Змініть `keys` на `["FAMILY", "OPERATING_SYSTEM"]`: групування в `groups` береться зі змінної, а в `keys` заповнюються відповідні поля.',
        'Поставте `"deep": false, "quiet": true` і порівняйте кількість запитів у «SQL і статистика» (без EXPLAIN 10 і 5; з EXPLAIN 20 і 10). Поставте `"names": false` — з SQL зникне `JOIN` термінів у `biggest`.',
      ],
    },
  ],
};
