export default {
  id: 'filters',
  title: 'Фільтри, сортування й обчислювані колонки',
  icon: '🔎',
  intro: `Усі фільтри з GraphQL перетворюються на параметризований SQL: значення клієнта ніколи не підставляються в текст запиту як код, імена колонок беруться тільки зі схеми, а підсумковий SQL перевіряє граматика Trino (рівно один \`SELECT\`).

У прайс-листі це особливо корисно, бо атрибути продуктів у файлі — текст: \`vcpu\` лежить рядком \`"8"\`, пам’ять — рядком \`"16 GiB"\`. Порівнювати й сортувати їх як рядки не можна: \`"16"\` менше за \`"8"\`. Тому сервер оголосив *обчислювані колонки* (\`memoryGib\`, \`series\`, \`pricePerVcpu\`, \`saving1y\`, \`breakEvenMonths1y\`): вираз описано в C#, а клієнт фільтрує, сортує й групує за ними, як за звичайними полями. Усі запити блоку читають малі довідкові таблиці \`offers\` і \`products\`: їхнє сканування вимірюється мегабайтами, а не десятками мегабайтів, як у таблиці цін.`,
  items: [
    {
      id: 'filter-operators',
      title: 'Складний фільтр: and / or / in / like / без урахування регістру',
      features: ['FLT-01', 'FLT-03', 'FLT-13', 'SRC-07'],
      summary: 'Типи 4xlarge на Graviton або AMD з двох сімейств: in, like, or і icontains в одному where, 29 типів з ціною години',
      explanation: `Фільтри комбінуються через \`and\` / \`or\` у будь-якій вкладеності (глибину й кількість предикатів обмежує сервер, SEC-05). Тут: сімейство зі списку (\`in\`), поточне покоління (булева колонка), чистий базис порівняння (Linux, Shared, Used, без вбудованого ПЗ), шаблон \`like: "%.4xlarge"\` для розміру й група \`or\`: процесор *містить* \`graviton\` (\`icontains\`) *або починається з* \`amd\` (\`istartsWith\`).

У SQL це \`"family" IN (…)\`, \`"instance_type" LIKE '%.4xlarge' ESCAPE '\\'\` і \`lower("processor") LIKE lower('%graviton%') OR lower("processor") LIKE lower('amd%')\`. Оператори \`contains\` / \`startsWith\` / \`endsWith\` працюють так само, але з урахуванням регістру, а їхні версії з \`i\` (FLT-03) його ігнорують. \`like\` бере шаблон клієнта з \`%\` і \`_\` (FLT-13), тоді як у \`contains\` ці символи — звичайні літери (див. приклад про лапки нижче).

У відповіді 29 типів: 19 на Graviton (2, 3, 4 і 5 покоління) і 10 на AMD EPYC, у всіх по 16 vCPU. Найдешевший із них — \`c6g.4xlarge\` (Graviton2): 0,6208 $ за годину, 0,0388 $ за vCPU-годину; \`pricePerVcpu\` — обчислювана колонка (SRC-07), яку клієнт просто називає в списку полів. Це ціни прайс-листа Франкфурта, а не чиїсь витрати.`,
      query: `query ComplexFilter @athena(statistics: true, explain: true) {
  offers(
    where: {
      family: { in: ["General purpose", "Compute optimized"] }
      currentGeneration: { eq: true }
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      instanceType: { like: "%.4xlarge" }
      onDemand: { gt: 0 }
      or: [
        { processor: { icontains: "graviton" } }
        { processor: { istartsWith: "amd" } }
      ]
    }
    order: [{ onDemand: ASC }, { instanceType: ASC }]
    take: 30
  ) {
    instanceType
    series
    processor
    vcpu
    memoryGib
    onDemand
    pricePerVcpu
  }
}`,
    },
    {
      id: 'null-safe',
      title: 'Порожнє значення в умові: neq, neqOrNull і eq: null',
      features: ['FLT-07', 'GQL-03', 'SRC-07'],
      summary: '1 093 Linux-типи Франкфурта: neq: 0 лишає 692, neqOrNull: 0 — усі 1 093, бо в 401 типу немає резервування на 1 рік (null)',
      explanation: `У SQL порівняння з \`NULL\` не дає ні «так», ні «ні», тому \`"std_1y_no_upfront" <> 0\` відкидає й рядки, де цієї ціни немає. Це різні питання: «ціна не нуль» і «ціна не нуль або її немає». Клієнт каже, яке йому потрібне, окремим оператором: \`neq\` лишає SQL-поведінку, \`neqOrNull\` дописує \`OR … IS NULL\` (FLT-07), а \`eq: null\` — це \`IS NULL\`. У SQL, який видно у вкладці «SQL і статистика», \`neqOrNull\` — це \`("std_1y_no_upfront" IS NULL OR "std_1y_no_upfront" <> 0)\`.

Чотири умови читають той самий базис (Linux, Shared, Used, без ПЗ, on-demand більше нуля), тому його винесено в змінну \`$baseline\` (тип \`OfferFilterInput\`) і підставлено в \`and: [$baseline, …]\` (GQL-03): весь фільтр можна передати клієнтом як JSON.

Що показує відповідь:
- 1 093 типи в базисі; \`neq: 0\` лишає 692; \`neqOrNull: 0\` — усі 1 093. Різниця в 401 — це типи, для яких у прайсі немає резервування на 1 рік (Standard, No Upfront): \`std1yNoUpfront\` дорівнює \`null\`.
- Це не помилка даних, а відсутня позиція прайсу: у відповіді п’ять найдорожчих із цих 401 типу (\`u-18tb1.112xlarge\` по 197,6 $ за годину, \`u-12tb1.112xlarge\`, \`u7i-8tb.112xlarge\`, \`u-9tb1.112xlarge\`, \`u7i-6tb.112xlarge\`).
- Обчислювана колонка \`saving1y\` (1 мінус ціна резервування, поділена на on-demand) у них теж \`null\`: вираз над відсутнім значенням дає відсутнє, а не нуль.`,
      query: `query NullSafe($baseline: OfferFilterInput!) @athena(statistics: true, explain: true) {
  baseline: offersAggregate(where: $baseline) { count }
  neq: offersAggregate(where: { and: [$baseline, { std1yNoUpfront: { neq: 0 } }] }) { count }
  neqOrNull: offersAggregate(where: { and: [$baseline, { std1yNoUpfront: { neqOrNull: 0 } }] }) { count }
  withoutReservation: offers(
    where: { and: [$baseline, { std1yNoUpfront: { eq: null } }] }
    order: [{ onDemand: DESC }]
    take: 5
  ) {
    instanceType
    family
    onDemand
    std1yNoUpfront
    saving1y
  }
}`,
      variables: {
        baseline: {
          operatingSystem: { eq: 'Linux' },
          tenancy: { eq: 'Shared' },
          capacityStatus: { eq: 'Used' },
          software: { eq: 'NA' },
          onDemand: { gt: 0 },
        },
      },
    },
    {
      id: 'text-vs-number',
      title: 'Пам’ять і vCPU як числа, а не текст: обчислювані колонки продукту',
      features: ['SRC-07', 'SRC-15', 'AGG-02'],
      summary: 'Сортування за текстом «memory» ставить 976 GiB вище за 18 432 GiB; обчислювана колонка memoryGib сортує, фільтрує й групує як число',
      explanation: `Файл продуктів зберігає все текстом: \`vcpu\` — \`"8"\`, \`memory\` — \`"16 GiB"\`. Сутність \`Product\` описує дві колонки по-різному:
- \`vcpu\` читається як число через \`TRY_CAST\` (\`[AthenaColumn("vcpu", TryCast = true)]\`, SRC-15): рушій порівнює й сортує її як \`integer\`, а рядок, який не число, дав би \`null\`, а не збій усього запиту.
- \`memoryGib\` — обчислювана колонка (SRC-07): \`TRY_CAST(regexp_extract("memory", '([0-9.]+)', 1) AS double)\`, тобто число з тексту \`"976 GiB"\`. Текстова колонка \`memory\` теж лишається в схемі, щоб різницю було видно.

Перший аліас сортує за текстом: \`ORDER BY "memory" DESC\`. Угорі опиняються \`976 GiB\` (x1.16xlarge, x1e.8xlarge) і \`96.0 GiB\` (c9g.12xlarge, c9gd.12xlarge), бо рядок \`"9…"\` більший за \`"2…"\` і \`"1…"\`, а \`"24576 GiB"\` і \`"18432 GiB"\` у перші чотири рядки не потрапляють, бо їхні рядки починаються з «2» і «1». Другий аліас сортує за \`memoryGib\`: на чолі \`u7in-24tb.224xlarge\` (24 576 GiB, 896 vCPU), далі \`u-18tb1.112xlarge\` (18 432 GiB, 448 vCPU), 16 384 і 12 288 GiB.

Третій аліас фільтрує за двома числовими колонками (\`memoryGib ≥ 1024\` і \`vcpu ≥ 96\`) і *групує за обчислюваною колонкою* \`series\` (SERIES: \`m6i\` для \`m6i.xlarge\`; AGG-02). Таких продуктів 71 у 47 серіях; групи впорядковано за кількістю, а потім за назвою серії. Групування за виразом сервер дозволяє тією ж мірою, що й за колонкою, а довільний вираз від клієнта в запит потрапити не може: вираз описує лише сервер.`,
      query: `query TextVsNumber @athena(statistics: true, explain: true) {
  asText: products(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      preInstalledSoftware: { eq: "NA" }
    }
    order: [{ memory: DESC }, { instanceType: ASC }]
    take: 4
  ) {
    instanceType
    memory
    memoryGib
    vcpu
  }
  asNumber: products(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      preInstalledSoftware: { eq: "NA" }
    }
    order: [{ memoryGib: DESC }, { instanceType: ASC }]
    take: 4
  ) {
    instanceType
    memory
    memoryGib
    vcpu
  }
  huge: productsAggregate(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      preInstalledSoftware: { eq: "NA" }
      memoryGib: { gte: 1024 }
      vcpu: { gte: 96 }
    }
    groupBy: [SERIES]
    order: [{ function: COUNT, direction: DESC }, { key: SERIES, direction: ASC }]
  ) {
    keys { series }
    count
    max { memoryGib }
  }
}`,
    },
    {
      id: 'offer-computed',
      title: 'Ціна vCPU, знижка й окупність резервування: обчислювані колонки пропозиції',
      features: ['SRC-07', 'AGG-02'],
      summary: 'Фільтр і сортування за pricePerVcpu і saving1y, середні за сімействами; 1-річне резервування окуплюється приблизно за 7 місяців',
      explanation: `У таблиці \`offers\` (по рядку на SKU Франкфурта, ціни п’яти умов поруч) сервер оголосив шість обчислюваних колонок: \`monthlyOnDemand\` (ціна години × 730), \`pricePerVcpu\` і \`pricePerGib\` (ціна години, поділена на vCPU або на ГіБ), \`saving1y\` / \`saving3y\` (1 мінус ціна резервування Standard No Upfront, поділена на on-demand) і \`breakEvenMonths1y\` (платіж All Upfront на рік, поділений на місячну ціну on-demand: скільки місяців on-demand коштують стільки ж). Вирази зі знаменником діляться на \`NULLIF(…, 0)\`, тому нуль у знаменнику дає \`null\`, а не помилку ділення.

Перший аліас фільтрує за \`saving1y ≥ 0.36\` і сортує за \`pricePerVcpu\`: серед Linux-типів поточного покоління від 8 vCPU найдешевша vCPU-година в \`t4g.2xlarge\` (0,0384 $, знижка 37,0%), далі \`c6g\` по 0,0388 $. Для довідки: найбільша 1-річна знижка серед цих типів — 38,5% (\`x8g.2xlarge\`), тож умова «понад 40%» не дала б жодного рядка.

Другий аліас групує базис (1 093 типи) за сімейством і рахує середні *за типами* (не зважені на використання, якого в даних немає). Середня ціна vCPU-години — від 0,056 $ у Compute optimized і 0,062 $ у General purpose до 0,109 $ у Memory optimized та 0,196 $ у GPU; середня знижка 1-річного резервування в усіх сімействах, де воно є, 35–37%, а окупність — 7,1–7,3 місяця. У FPGA (5 типів) резервувань немає, тому середні знижки й окупності там \`null\`.

Це порівняння прайс-листа Франкфурта, а не розрахунок чиїхось витрат: знижки за Savings Plans і домовлені знижки в цьому файлі відсутні.`,
      query: `query OfferComputed @athena(statistics: true, explain: true) {
  cheapest: offers(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      currentGeneration: { eq: true }
      vcpu: { gte: 8 }
      saving1y: { gte: 0.36 }
    }
    order: [{ pricePerVcpu: ASC }, { instanceType: ASC }]
    take: 8
  ) {
    instanceType
    vcpu
    onDemand
    pricePerVcpu
    saving1y
    breakEvenMonths1y
  }
  byFamily: offersAggregate(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    groupBy: [FAMILY]
    order: [{ key: FAMILY, direction: ASC }]
  ) {
    keys { family }
    count
    avg { pricePerVcpu saving1y breakEvenMonths1y }
  }
}`,
      chart: { type: 'bar', x: 'keys.family', y: ['avg.pricePerVcpu'], source: 'byFamily' },
    },
    {
      id: 'injection',
      title: 'Значення з лапками й спробою ін’єкції',
      features: ['SEC-01', 'SEC-11', 'FLT-01'],
      summary: `Рядок x' OR '1'='1, DROP TABLE у списку й символи шаблону в contains: усе це просто значення, у SQL воно екранується`,
      explanation: `Значення завжди екрануються як літерали (подвоєння лапки), а підсумковий SQL ще раз перевіряється розбором за граматикою Trino: рівно один \`SELECT\`, лише дозволені таблиці й функції (SEC-11). Дивіться вкладку «SQL і статистика», у ній три випадки:
- \`quote\`: рядок \`x' OR '1'='1\` опинився цілком усередині літерала \`'x'' OR ''1''=''1'\`. Такого типу інстанса немає, рядків нуль.
- \`drop\`: у списку \`in\` перше значення — \`General purpose'; DROP TABLE offers; --\`, друге — справжнє сімейство. У SQL перше стало літералом \`'General purpose''; DROP TABLE offers; --'\`, і з ним не збігається жоден рядок; рядок у відповіді є лише тому, що збігається друге значення списку. Таблиця на місці.
- \`wildcard\`: у \`contains\` символи \`%\`, \`_\` і \`\\\` — звичайні літери, тому значення \`100%_\\\` у SQL записується як \`LIKE '%100\\%\\_\\\\%' ESCAPE '\\'\`, а не як шаблон. Шаблон клієнта з \`%\` і \`_\` — це свідомий вибір оператора \`like\` (FLT-13), як у першому прикладі блоку.

Імена колонок і функцій клієнт не передає взагалі: вони беруться зі схеми, а довільний вираз від клієнта прийняти нема куди (SEC-01).`,
      query: `query Injection @athena(explain: true) {
  quote: offers(where: { instanceType: { eq: "x' OR '1'='1" } }, take: 3) {
    instanceType
  }
  drop: offers(
    where: { family: { in: ["General purpose'; DROP TABLE offers; --", "Compute optimized"] } }
    order: [{ instanceType: ASC }]
    take: 1
  ) {
    instanceType
    family
  }
  wildcard: offers(where: { instanceType: { contains: "100%_\\\\" } }, take: 3) {
    instanceType
  }
}`,
    },
    {
      id: 'capacity-combinations',
      title: 'Які бувають поєднання tenancy й статусу місткості: distinct і два ключі сортування',
      features: ['GQL-06', 'GQL-07', 'FLT-01'],
      summary: 'distinct: true дає 8 поєднань; m6i.xlarge у Linux — шість рядків за tenancy й capacityStatus, відсортованих за двома ключами',
      explanation: `\`distinct: true\` — аргумент поля (GQL-07), а не окрема сутність: \`SELECT DISTINCT "tenancy", "capacity_status" FROM offers\` (GQL-06). Які аргументи є в полі, вирішує сервер (\`[UseAthenaArguments]\`): тут \`skip\`, \`take\` і \`distinct\`; аргумент \`sample\` (вибірка рядків) не ввімкнено, тому його немає в схемі.

Поєднань вісім: Shared і Dedicated, кожне з трьома статусами (\`Used\`, \`AllocatedCapacityReservation\`, \`UnusedCapacityReservation\`), Host лише з \`Used\` і один рядок \`NA / NA\` (66 продуктів без атрибутів).

Другий аліас бере один тип, \`m6i.xlarge\` у Linux без вбудованого ПЗ, і показує, як статус місткості змінює ціну: фільтр \`tenancy: { in: [...] }\` і сортування за двома ключами (\`order: [{ tenancy: ASC }, { capacityStatus: ASC }]\`, \`ORDER BY "tenancy", "capacity_status"\`).
- \`Used\` — звичайна година: 0,23 $ у Shared (167,90 $ на місяць за 730 годин) і 0,253 $ у Dedicated.
- \`UnusedCapacityReservation\` — зарезервована місткість, що простоює, її ціна така сама, як у години \`Used\`.
- \`AllocatedCapacityReservation\` — години вже оплачено резервуванням місткості, тому ціна години 0.
- Ціна резервування на 1 рік (\`std1yNoUpfront\`) у цього типу є лише в \`Used\`; в інших статусах вона \`null\`.

Через це нулі й години простою не можна змішувати зі звичайними: порівнюючи типи, фільтруйте \`capacityStatus = Used\` (так зроблено в прикладах цього блоку).`,
      query: `query Combinations @athena(statistics: true, explain: true) {
  combinations: offers(distinct: true, order: [{ tenancy: ASC }, { capacityStatus: ASC }]) {
    tenancy
    capacityStatus
  }
  m6i: offers(
    where: {
      instanceType: { eq: "m6i.xlarge" }
      operatingSystem: { eq: "Linux" }
      software: { eq: "NA" }
      tenancy: { in: ["Shared", "Dedicated"] }
    }
    order: [{ tenancy: ASC }, { capacityStatus: ASC }]
  ) {
    tenancy
    capacityStatus
    onDemand
    monthlyOnDemand
    std1yNoUpfront
  }
}`,
    },
  ],
};
