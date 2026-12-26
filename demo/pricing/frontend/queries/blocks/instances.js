export default {
  id: 'instances',
  title: 'Інстанси: ціна за ресурси',
  icon: '🖥️',
  intro: `Таблиця \`offers\` — прайс-лист Франкфурта в одному рядку на SKU (95 тисяч рядків, усі числа вже приведено з тексту файлу). За нею видно, яка родина, серія й архітектура дешевша за vCPU і за гігабайт, як ціна росте з розміром типу і що додають система, оренда цілого сервера та SQL Server. Якщо не сказано іншого, порівняння ведеться на чистій базі (Linux, спільна оренда Shared, звичайна година Used, без вбудованого ПЗ, ціна більша за нуль): це рівно один SKU на тип, 1 093 типи, інакше групи змішують системи, оренди й нульові ціни резервів, а середні нічого не означають. Усі ціни — прайсові (знімок файлу, грудень 2026), а не чиїсь витрати.`,
  items: [
    {
      id: 'family-economics',
      title: 'Яка родина інстансів дешевша за vCPU і за гігабайт',
      features: ['AGG-02', 'SRC-07', 'FLT-01'],
      summary: 'offersAggregate за родиною: кількість типів, середня ціна vCPU і GiB, мінімум і максимум на чистій базі',
      explanation: `Клієнт сам називає ключ (\`groupBy: [FAMILY]\`), функції й порядок: група сортується за \`AVG\` ціни vCPU. У прайс-листі немає ціни «за ядро» чи «за гігабайт»: \`pricePerVcpu\` і \`pricePerGib\` — обчислювані колонки сервера (\`on_demand / NULLIF(vcpu, 0)\`, SRC-07), тому по них можна рахувати середнє, мінімум і максимум, як по звичайних. \`where\` задає чисту базу: без нього група змішувала б Windows, Dedicated і SKU з нульовою ціною резервів.

Результат залежить від того, що вважати одиницею. За vCPU найдешевша родина Compute optimized (середнє 0,0558 за 268 типів), далі General purpose (0,0616), невелика ML ASIC (0,1057 за 9 типів), Memory optimized (0,1089), Storage optimized (0,1390), FPGA (0,1486 за 5 типів) і GPU (0,1957). За GiB порядок інший: найдешевша Memory optimized (0,0114), поруч FPGA (0,0115), далі General purpose (0,0163), Storage optimized (0,0205) і Compute optimized (0,0278). Родина — це значною мірою співвідношення пам’яті до ядер (у серіях c 2 GiB на vCPU, у m — 4, у r — 8), тому «найдешевша» без одиниці вимірювання нічого не каже.

Запит читає всю таблицю \`offers\`: у статистиці 2 185 208 байтів (близько 2,2 МБ), і це число не залежить від того, які колонки вибрано. Для обліку бібліотека бере мінімум 10 МБ на запит (\`billedBytes\`, як в Athena).`,
      query: `query FamilyEconomics @athena(statistics: true, explain: true) {
  offersAggregate(
    groupBy: [FAMILY]
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ function: AVG, field: PRICE_PER_VCPU, direction: ASC }]
  ) {
    keys { family }
    count
    avg { pricePerVcpu pricePerGib onDemand }
    min { pricePerVcpu }
    max { pricePerVcpu }
  }
}`,
      chart: { type: 'bar', x: 'keys.family', y: ['avg.pricePerVcpu', 'avg.pricePerGib'], source: 'offersAggregate' },
      notes: [
        `Середнє тут — по типах: кожен тип враховано один раз. Прайс-лист нічого не знає про те, які типи справді вживають, тож це не «середня ціна, яку платять».`,
        `У General purpose мінімум ціни vCPU 0,0024 — це розширювані (burstable) серії t2, t3, t3a, t4g (і нові t8i, t9g), у яких малі розміри мають ті самі 2 vCPU за копійки; їх розбирає наступний запит.`,
      ],
    },
    {
      id: 'series-ranking',
      title: 'Серії родини General purpose: хто дешевший за середнє по родині',
      features: ['AGG-05', 'AGG-09', 'AGG-07'],
      summary: 'Звіт seriesEconomics: ранг серії в родині, середнє родини, відхилення vsFamily і найдешевший тип серії',
      explanation: `Звіт \`seriesEconomics\` описав сервер у C#: групування за родиною й серією, середня ціна vCPU, віконний \`rank()\` усередині родини (\`PARTITION BY family ORDER BY avg(...)\`), віконне середнє по родині та обчислюване поле \`vsFamily = avgPerVcpu / familyAvgPerVcpu - 1\` (AGG-05, AGG-09). Поле \`cheapestType\` — це \`min_by\` (AGG-07): тип серії з найменшою ціною vCPU. Клієнт лише обирає \`where\` (тут родина General purpose, поточне покоління, чиста база), порядок і поля.

Вікно бачить тільки серії, що потрапили у вибірку: середнє по родині рахується по цих 35 серіях і дорівнює 0,0599 за vCPU (це середнє середніх по серіях, кожна серія з однаковою вагою). Шість перших місць — розширювані (t-)серії t9g, t8i, t4g, t3a, t3 і t2 (від −81% до −44%); серед решти найдешевша m6g на Graviton2 (0,046, −23%), а найдорожчі m8azn (+106%) і m5zn (+65%). Серія m6i (0,0575) лише на 4% дешевша за середнє.`,
      query: `query SeriesRanking @athena(statistics: true, explain: true) {
  seriesEconomics(
    where: {
      family: { eq: "General purpose" }
      currentGeneration: { eq: true }
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ rankInFamily: ASC }]
    take: 40
  ) {
    items {
      series
      skus
      avgPerVcpu
      cheapestType
      rankInFamily
      familyAvgPerVcpu
      vsFamily
    }
  }
}`,
      chart: { type: 'hbar', x: 'series', y: ['vsFamily'], source: 'seriesEconomics' },
      notes: [
        `Серії t2, t3, t3a і t4g — розширювані (burstable): ціна vCPU в них низька, бо тип розрахований на змінне навантаження. З прайс-листа це не випливає, це відомий факт про AWS; нові t8i і t9g мають ті самі розміри (nano-medium по 2 vCPU) і так само низьку ціну vCPU, тож, імовірно, теж розширювані, але прайс-лист цього не каже; порівнювати їх з m6g чи m7i по ціні vCPU без цього застереження не можна.`,
        `\`cheapestType\` має сенс там, де ціна vCPU залежить від розміру (t-серії: nano). Для серій із однаковою ціною vCPU на всіх розмірах (наприклад m6i: усі типи по 0,0575) це довільний тип серед рівних, тут m6i.12xlarge.`,
      ],
    },
    {
      id: 'cheapest-series',
      title: 'Три найдешевші серії кожної родини (відбір за вікном і сторінка)',
      features: ['AGG-22', 'AGG-05', 'GQL-04', 'GQL-02'],
      summary: 'Умова на результат вікна rank() ≤ 3, порядок клієнта за ціною vCPU, сторінка skip / take і totalCount',
      explanation: `Звіт \`cheapestSeries\` рахує ранг серії в родині віконною функцією й лишає ті, у кого ранг не більший за три (\`WhereResult\`, AGG-22). \`HAVING\` вікно ще не бачить, тому бібліотека робить групування внутрішнім запитом, а умову ставить поверх: \`SELECT * FROM (SELECT ... rank() OVER (PARTITION BY family ORDER BY avg(...)) AS rankinfamily ... GROUP BY family, series) WHERE rankinfamily <= 3\`. Порядок і сторінка клієнта (\`order\`, \`skip\`, \`take\`) лягають на цей зовнішній запит і доповнюються ключами групи (\`ORDER BY avgpervcpu ASC, family ASC, series ASC\`), щоб сторінки не перекривалися.

Усього є 20 серій (шість родин по три і FPGA з двома серіями, f2 і f1). Перша сторінка з 12 рядків відкривається t9g, t8i і t4g (General purpose), далі йдуть c6g, c7g і c5a (Compute optimized); найдешевша за ціною vCPU серія родини Compute optimized, c6g, коштує 0,0388. Змініть \`skip\` на 12: друга сторінка має 8 рядків і \`hasNextPage = false\`. \`totalCount\` — окремий \`SELECT count(*)\` над тим самим підзапитом, тому в статистиці два запити (з \`explain\` лічильник подвоюється).`,
      query: `query CheapestSeries @athena(statistics: true, explain: true) {
  cheapestSeries(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ avgPerVcpu: ASC }]
    skip: 0
    take: 12
  ) {
    items { family series avgPerVcpu rankInFamily }
    pageInfo { hasNextPage hasPreviousPage }
    totalCount
  }
}`,
      notes: [
        `При однакових цінах \`rank()\` дає рівні ранги, тож у родині могло б лишитися більше трьох серій. У цих даних рівних цін у трійках немає, тому разом виходить рівно 20 серій.`,
        `\`skip\` і \`take\` тут написано числами, а не змінними: якщо передати їх змінними \`$skip\` і \`$take\`, аналіз вартості Hot Chocolate не підставляє значення, а бере найбільшу сторінку (у демо вона 1000) і відхиляє запит помилкою \`HC0047\` (вартість 1003 при межі 1000).`,
        `BUG-37 (виправлено, див. \`doc/checklist.md\`): умова на результат вікна разом зі сторінкою падала, коли ключ групи вибрано під іншим іменем, ніж колонка (\`filid AS branchid\`). Ключі \`family\` і \`series\` тут мають ті самі імена, тож цей запит помилки не відтворював би, але зовнішній \`ORDER BY\` пишеться іменами, під якими ключі вибрано.`,
      ],
    },
    {
      id: 'size-steps',
      title: 'Ціна й розмір: чи вдвічі дорожчий тип удвічі більшого розміру',
      features: ['AGG-05', 'AGG-09'],
      summary: 'lag за кількістю vCPU у серії: відношення ціни до попереднього розміру й ціна vCPU для m6i (лінійна) та g5 (ні)',
      explanation: `Звіт \`sizeSteps\` групує типи за серією, назвою й кількістю vCPU, бере \`lag\` ціни попереднього розміру серії (\`lag(avg(on_demand), 1) OVER (PARTITION BY series ORDER BY vcpu)\`) і обчислює \`ratio = price / previous\` та \`perVcpu = price / vcpu\`; віконне середнє \`seriesAvgPerVcpu\` показує, чи розмір дешевший за серію в середньому за vCPU. Клієнт ставить \`where\` (дві серії на чистій базі) і порядок.

\`m6i\` — еталон лінійної ціни: усі дев’ять розмірів коштують по 0,0575 за vCPU на годину, тож відношення ціни дорівнює відношенню vCPU: 2 для кроків large → xlarge → 2xlarge → 4xlarge → 8xlarge, далі 1,5 (32 → 48 vCPU), 1,33 (48 → 64), 1,5 і 1,33. Окремий запит \`offersAggregate\` за серіями (мінімум і максимум \`pricePerVcpu\`) показує, що так поводяться 130 зі 155 серій: розкид ціни vCPU між розмірами не перевищує 0,1%. Решта 25 серій — розширювані t2, t3, t3a, t4g, t8i, t9g (розкид у 8-16 разів), GPU й прискорювачі (g5, g6, g6e близько 3,8-3,9 раза) та 16 окремих серій із меншим розкидом (до 3,1 раза).

\`g5\` ціна не пропорційна vCPU: найменший розмір коштує 0,3145 за vCPU, а \`g5.16xlarge\` (64 vCPU) дешевший за \`g5.12xlarge\` (48 vCPU), відношення 0,72. Кількості GPU в таблиці немає, тож причину по ній не підтвердити, але схоже, що ціну тут задає не vCPU.`,
      query: `query SizeSteps @athena(statistics: true, explain: true) {
  sizeSteps(
    where: {
      series: { in: ["m6i", "g5"] }
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ series: ASC }, { vcpu: ASC }]
    take: 30
  ) {
    items { series instanceType vcpu price previous ratio perVcpu seriesAvgPerVcpu }
  }
}`,
      chart: { type: 'bar', x: 'instanceType', y: ['perVcpu'], source: 'sizeSteps' },
      notes: [
        `Серії t2, t3, t3a і t4g тут навмисно не взято: п’ять їхніх розмірів мають по 2 vCPU, і \`lag\` за vCPU не має для них однозначного «попереднього» розміру.`,
      ],
    },
    {
      id: 'price-tiers',
      title: 'Чвертини за ціною vCPU: де проходить межа дешевої чверті',
      features: ['AGG-05', 'GQL-02'],
      summary: 'ntile(4), percent_rank і cume_dist над усіма 1 093 типами, сторінка на межі першої й другої чвертей',
      explanation: `Звіт \`priceTiers\` ранжує всі типи вибірки за ціною vCPU без розбиття на партиції: \`ntile(4)\` дає чверть (1 — найдешевша), \`percent_rank\` — частку типів, дешевших за цей, \`cume_dist\` — частку типів, не дорожчих за нього. Вікно бачить лише рядки, що пройшли \`where\`, тож чверті відносні до вибірки: з іншим фільтром межі будуть іншими.

Запит бере 14 рядків навколо межі (\`skip: 266\`) і показує підводний камінь \`ntile\`: він ріже ряд за кількістю рядків, а не за значенням. Типи з однаковою ціною vCPU (у відповіді \`m5.*\` і \`m6i.*\` по 0,0575) мають однакові \`percentRank\` і \`cumeDist\`, але потрапляють у різні чверті, бо порядок рівних цін усередині вікна не визначений: які саме з них опинилися в першій чверті, від запиту до запиту змінюється. Для порога «дешева чверть» надійніше брати \`percentRank\` або перцентиль (перший квартиль ціни vCPU близько 0,0577, див. запит про розподіл).`,
      query: `query PriceTiers @athena(statistics: true, explain: true) {
  priceTiers(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ perVcpu: ASC }, { instanceType: ASC }]
    skip: 266
    take: 14
  ) {
    items { instanceType family perVcpu quartile percentRank cumeDist }
  }
}`,
      notes: [
        `Вікно рахується над усіма 1 093 типами ще до \`OFFSET\`, тож сторінка з \`skip: 266\` не змінює чверті: типи 267-280 лишаються в тих чвертях, у яких були б на першій сторінці.`,
      ],
    },
    {
      id: 'graviton-vs-x86',
      title: 'Graviton проти Intel і AMD: те саме покоління, ті самі розміри',
      features: ['AGG-02', 'SRC-07', 'FLT-01'],
      summary: 'Ціна vCPU за серіями m, c, r поколінь 6-8 (Graviton, Intel, AMD) з текстом процесора',
      explanation: `Колонка \`processor\` — довільний текст (понад тридцять різних значень: «AWS Graviton3 Processor», «AMD EPYC 7R13 Processor», «Intel Xeon 8375C (Ice Lake)»…), поля «виробник» немає. Групувати за нею все підряд означало б змішати покоління, родини й розміри, тому порівняння чесне лише для пар однієї літери (m — 4 GiB на vCPU, c — 2, r — 8) і одного покоління: m6g, m6i, m6a. У межах літери пам’ять на vCPU однакова, тож ціни за vCPU і за GiB дають однакове співвідношення; ціна vCPU всередині цих серій плоска (розкид між розмірами не більший за 0,2%, див. запит про ціну й розмір), тож різний набір розмірів не заважає.

- Покоління 6: Graviton2 дешевший за Intel на 20% і за AMD на 11% (c6g 0,0388, c6a 0,04365, c6i 0,0485; m6g 0,046, m6a 0,05175, m6i 0,0575; r6g 0,0608, r6a 0,0684, r6i 0,076).
- Покоління 7: Graviton3 дешевший за Intel на 19% і за AMD на 30%, бо AMD на 34% дорожчий за своє покоління 6 (m7a 0,0694 проти m6a 0,0518), а Intel лише на 5%.
- Покоління 8: Graviton4 (m8g, c8g, r8g) на 10% дорожчий за Graviton3 (m8g 0,0538 проти m7g 0,0489), але все ще на 11% дешевший за Intel сьомого покоління (m7i 0,0604). Нове покоління не обов’язково дешевше.

Усе це ціни vCPU, а не ціна роботи: прайс-лист не каже, чи однакова продуктивність vCPU різних процесорів.`,
      query: `query GravitonVsX86 @athena(statistics: true, explain: true) {
  offersAggregate(
    groupBy: [SERIES, PROCESSOR]
    where: {
      series: {
        in: [
          "c6g", "c6i", "c6a", "c7g", "c7i", "c7a", "c8g"
          "m6g", "m6i", "m6a", "m7g", "m7i", "m7a", "m8g"
          "r6g", "r6i", "r6a", "r7g", "r7i", "r7a", "r8g"
        ]
      }
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ key: SERIES, direction: ASC }]
    take: 30
  ) {
    keys { series processor }
    count
    avg { pricePerVcpu pricePerGib }
  }
}`,
      chart: { type: 'bar', x: 'keys.series', y: ['avg.pricePerVcpu'], source: 'offersAggregate' },
      notes: [
        `Graviton — ARM-процесор: програмі може знадобитися окрема збірка. Прайс-лист цього не показує: поле \`architecture\` у нього, як і в x86, каже просто «64-bit».`,
        `Для процесорів Graviton у таблиці немає жодного SKU з Windows (є лише Linux, RHEL, RHEL з HA, SUSE і Ubuntu Pro), тож для Windows-навантажень таке порівняння не існує.`,
      ],
    },
    {
      id: 'generation-gap',
      title: 'Чи дешевші старі покоління: current_generation проти решти',
      features: ['AGG-23', 'AGG-02'],
      summary: 'Умовні агрегати count(where:) і avg(where:): у кожній родині ціна vCPU і GiB для поточного й старого покоління в одному рядку',
      explanation: `Одна група — одна родина, а поточне й старе покоління стоять поряд як окремі колонки: умова клієнта на полі функції (\`avg { pricePerGib(where: { currentGeneration: { eq: false } }) }\`, AGG-23) перетворюється на \`avg(...) FILTER (WHERE current_generation = false)\`. Один прохід по таблиці замість двох запитів і зшивання на клієнті.

У базі всього 32 типи старого покоління з 1 093 (серії c3, g2, a1, m3, r3, d2, i2 і три u-…tb1). За GiB старі типи дорожчі в усіх п’яти родинах, де вони є: Compute 0,0344 проти 0,0277, GPU 0,0515 проти 0,0332, General purpose 0,0174 проти 0,0162, Memory optimized 0,0122 проти 0,0113, Storage optimized 0,0296 проти 0,0196. За vCPU картина строкатіша: старі дорожчі в Compute (+16%), Memory optimized і Storage optimized, але дешевші в GPU (там лише два типи серії g2) і в General purpose, де їх тягне вниз серія a1 на «AWS Graviton Processor» (0,0291). Для Memory optimized середнє старих тягнуть угору три u-…tb1 на 448 vCPU. У FPGA і ML ASIC старих типів немає.`,
      query: `query GenerationGap @athena(statistics: true, explain: true) {
  offersAggregate(
    groupBy: [FAMILY]
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ key: FAMILY, direction: ASC }]
  ) {
    keys { family }
    typesCurrent: count(where: { currentGeneration: { eq: true } })
    typesOld: count(where: { currentGeneration: { eq: false } })
    perVcpuCurrent: avg { pricePerVcpu(where: { currentGeneration: { eq: true } }) }
    perVcpuOld: avg { pricePerVcpu(where: { currentGeneration: { eq: false } }) }
    perGibCurrent: avg { pricePerGib(where: { currentGeneration: { eq: true } }) }
    perGibOld: avg { pricePerGib(where: { currentGeneration: { eq: false } }) }
  }
}`,
      chart: { type: 'bar', x: 'keys.family', y: ['perGibCurrent.pricePerGib', 'perGibOld.pricePerGib'], source: 'offersAggregate' },
      notes: [
        `\`current_generation\` — позначка самого прайс-листа AWS; серед усіх 95 079 продуктів Франкфурта «No» мають 2 910.`,
        `Роль \`engineer\` бачить лише поточне покоління (серверний фільтр рядків), тож для неї \`typesOld\` скрізь 0. Це не відсутність старих типів, а відсутність права їх бачити.`,
      ],
    },
    {
      id: 'distribution',
      title: 'Як розподілена ціна vCPU: перцентилі та гістограма',
      features: ['AGG-03', 'AGG-13', 'AGG-14'],
      summary: 'approxPercentile, стандартне відхилення й асиметрія, а також valueBuckets: 15 кошиків по 0,02 за ціною vCPU',
      explanation: `Два поля в одному запиті над однією вибіркою (1 093 типи). Перше — перцентилі (\`approx_percentile\`, AGG-03), стандартне відхилення й асиметрія (AGG-13): медіана 0,0739, перший квартиль 0,0577, дев’ятий дециль 0,1481, 99-й перцентиль 0,3558, максимум 0,7149, а середнє 0,0916 вище за медіану, асиметрія 3,6: довгий правий хвіст дорогих типів (найвищі середні мають родини GPU, FPGA і Storage optimized).

Друге поле — гістограма \`valueBuckets\` (AGG-14): \`width_bucket\` ділить ціну vCPU від 0 до 0,3 на 15 кошиків по 0,02. Номер кошика читається з \`buckets { pricePerVcpu }\`; кошик 16 — це «від 0,3 і вище» (17 типів, найдорожчий 0,7149). Кошики 3 і 4 (від 0,04 до 0,08) вміщують 597 типів із 1 093, тобто 55%: ціна найтиповішого типу лежить між 0,04 і 0,08 за vCPU на годину. Перцентилі наближені, тому останні знаки можуть трохи відрізнятися від точних.`,
      query: `query Distribution @athena(statistics: true, explain: true) {
  percentiles: offersAggregate(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
  ) {
    count
    min { pricePerVcpu }
    p10: approxPercentile(percentile: 0.1) { pricePerVcpu }
    p25: approxPercentile(percentile: 0.25) { pricePerVcpu }
    p50: approxPercentile(percentile: 0.5) { pricePerVcpu }
    p75: approxPercentile(percentile: 0.75) { pricePerVcpu }
    p90: approxPercentile(percentile: 0.9) { pricePerVcpu }
    p99: approxPercentile(percentile: 0.99) { pricePerVcpu }
    max { pricePerVcpu }
    avg { pricePerVcpu }
    stddevSamp { pricePerVcpu }
    skewness { pricePerVcpu }
  }
  histogram: offersAggregate(
    valueBuckets: [{ field: PRICE_PER_VCPU, low: 0, high: 0.3, count: 15 }]
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ key: PRICE_PER_VCPU, direction: ASC }]
  ) {
    buckets { pricePerVcpu }
    count
    min { pricePerVcpu }
    max { pricePerVcpu }
  }
}`,
      chart: { type: 'bar', x: 'buckets.pricePerVcpu', y: ['count'], source: 'histogram' },
      notes: [
        `Колонка \`PRICE_PER_VCPU\` — обчислювана, і бібліотека вміє будувати кошики й по ній: у SQL \`width_bucket\` стоїть над виразом, а не над колонкою файлу.`,
      ],
    },
    {
      id: 'correlation',
      title: 'Що визначає ціну: vCPU чи пам’ять (кореляція й нахил регресії)',
      features: ['AGG-13'],
      summary: 'corr і regrSlope ціни за годину проти vCPU та проти GiB у кожній родині',
      explanation: `\`corr { onDemand(x: VCPU) }\` — коефіцієнт кореляції Пірсона між ціною й колонкою \`x\`; \`regrSlope\` — нахил прямої \`onDemand = slope · x + intercept\`, тобто скільки доларів на годину додає один vCPU або один GiB. Усе рахує рушій (\`corr\`, \`regr_slope\`, \`regr_intercept\`), до клієнта доходить сім рядків.

Compute optimized: кореляція 0,979 і з vCPU, і з пам’яттю, нахил 0,0608 USD за vCPU на годину при зсуві −0,16 (близько нуля проти середньої ціни години 2,5 USD), тож ціна майже чисто пропорційна розміру. У Memory optimized кореляція з пам’яттю 0,990, а з vCPU лише 0,896: нахил за GiB 0,0121 USD на годину близький до середньої ціни GiB у родині (0,0114), а нахил за vCPU (0,2157) при зсуві −4,6 — це вже не «ціна vCPU»: пряма не проходить через нуль, бо в родині дуже різна пам’ять на vCPU (r — 8 GiB, x2iedn — 32, u-…tb1 — понад 20), а ціна йде за пам’яттю. У GPU нічого не пояснює ціну повністю: кореляція з пам’яттю 0,95, з vCPU 0,83 (таблиця не має кількості GPU).`,
      query: `query Correlation @athena(statistics: true, explain: true) {
  offersAggregate(
    groupBy: [FAMILY]
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ key: FAMILY, direction: ASC }]
  ) {
    keys { family }
    count
    corrVcpu: corr { onDemand(x: VCPU) }
    corrGib: corr { onDemand(x: MEMORY_GIB) }
    perVcpu: regrSlope { onDemand(x: VCPU) }
    perGib: regrSlope { onDemand(x: MEMORY_GIB) }
    base: regrIntercept { onDemand(x: VCPU) }
  }
}`,
      chart: { type: 'bar', x: 'keys.family', y: ['corrVcpu.onDemand', 'corrGib.onDemand'], source: 'offersAggregate' },
      notes: [
        `Усередині родини vCPU і пам’ять майже колінеарні (у Compute завжди 2 GiB на vCPU), тому нахили «за vCPU» і «за GiB» — дві проєкції однієї залежності, а не доданки: додавати їх не можна. Це проста регресія по одній змінній, не множинна.`,
        `У FPGA лише п’ять типів (п’ять точок), тож кореляція 0,996 і 0,998 мало що доводить.`,
      ],
    },
    {
      id: 'os-premium',
      title: 'Скільки додає система: Windows, RHEL і SUSE проти Linux',
      features: ['SRC-11', 'FLT-01', 'GQL-02'],
      summary: 'Власний SELECT сервера osPremiums: ціна типу в чотирьох системах поруч і надбавка над Linux, порядок за надбавкою Windows',
      explanation: `\`osPremiums\` — SELECT, який написав сервер (SRC-11): по одному рядку на тип, а ціни систем стоять колонками (\`max(on_demand) FILTER (WHERE operating_system = 'Windows')\` тощо) для звичайних годин на спільних хостах без вбудованого ПЗ. Бібліотека перевіряє його як один \`SELECT\` і кладе зверху \`where\`, \`order\` і сторінку клієнта. Тут вибрано дванадцять типів різних родин і порядок за \`windowsPremium\` за спаданням.

У більшості показаних типів (c5a, m6i, r6i, i4i, x2iedn, g5, p3, u-18tb1) Windows додає одну й ту саму суму: 0,046 USD за vCPU на годину (0,184 для 4 vCPU). Тому відсоток падає з ростом ціни Linux: +106% на дешевому c5a.xlarge, +80% на m6i, +16% на x2iedn і +10% на найдорожчому u-18tb1. Не всі типи підпорядковуються цьому правилу (t3.large: 0,0138 за vCPU, d2.4xlarge: 0,0189). Надбавка RHEL — від +2% (u-18tb1) до +33% (c5a) і +30% на t3.large. На Graviton Windows немає зовсім: \`windows = null\` для m7g.xlarge.`,
      query: `query OsPremium @athena(statistics: true, explain: true) {
  osPremiums(
    where: {
      instanceType: {
        in: [
          "c5a.xlarge", "m6i.xlarge", "r6i.xlarge", "i4i.xlarge", "t3.large", "g5.xlarge"
          "p3.2xlarge", "d2.4xlarge", "x2iedn.xlarge", "x2iedn.32xlarge", "u-18tb1.112xlarge", "m7g.xlarge"
        ]
      }
    }
    order: [{ windowsPremium: DESC }]
  ) {
    items { instanceType vcpu memoryGib linux windows rhel suse windowsPremium rhelPremium }
  }
}`,
      chart: { type: 'hbar', x: 'instanceType', y: ['windowsPremium', 'rhelPremium'], source: 'osPremiums' },
      notes: [
        `Windows продається у трьох моделях ліцензії. «No License required» — ліцензія вже в ціні (772 типи на чистій базі), «Bring your own license» — своя ліцензія (639 типів) і «License Included - Infrastructure» (753 типи): в обох останніх ціна дорівнює Linux у всіх типів (що означає друга назва, файл не каже). Звіт бере \`max\` по системі, тобто ціну з ліцензією, і саме вона показана; без фільтра за \`licenseModel\` середня по Windows змішала б усі три ціни.`,
        `Порожня колонка (\`null\`) — такого SKU в базі немає, а не нульова ціна.`,
      ],
    },
    {
      id: 'tenancy-and-software',
      title: 'Що додають до ціни Dedicated, Host і SQL Server',
      features: ['AGG-23', 'AGG-02', 'FLT-01'],
      summary: 'Зведена таблиця одним проходом: ціна типу за оренди Shared / Dedicated / Host і Windows з SQL Web / Std / Ent поруч',
      explanation: `Обидва поля — «зведення» (pivot) без окремого запиту на кожну колонку: групування за типом, а кожна колонка — \`max { onDemand(where: { ... }) }\`, тобто \`max(on_demand) FILTER (WHERE tenancy = ...)\` (AGG-23).

**Dedicated.** Для \`m6i.xlarge\` Dedicated коштує 0,253 проти 0,23 у Shared (+10%), для \`m5.xlarge\` +7%, для \`r6g.2xlarge\` +6%, а для найбільших \`m8g.48xlarge\` і \`r6i.32xlarge\` надбавки немає. Щоб побачити всі типи, приберіть \`in\` і поставте \`take: 1000\` (відповідь не більша за 1000 рядків, а типів 1 093, тож решту дасть друга сторінка зі \`skip: 1000\`): з 1 093 типів чистої бази 1 009 мають обидві ціни, надбавка Dedicated між 0% і 10,3% (близько 630 типів +10%, решта в основному +6-7%, 98 без надбавки), а 84 типи Dedicated не мають взагалі (серії t2, t3a, t4g, t8i, t9g, is4gen, c5ad, c7i-flex…; у відповіді вони з \`null\`). Колонка \`host\` скрізь 0: ціна години Linux на власному хості в цьому файлі дорівнює нулю в усіх 941 SKU (Used), тож ціни самого хоста таблиця не містить.

**SQL Server.** Windows з SQL додає до Windows без SQL однакову суму, яка не залежить від ціни типу: SQL Web +0,0676 і SQL Std +0,48 USD на годину для \`m6i.large\`, \`m6i.xlarge\`, \`c6i.xlarge\` і \`r6i.xlarge\` (для \`t3.large\` Web теж +0,0676), SQL Ent +1,50 для тих із них, де він є (\`m6i.large\` і \`t3.large\` його не мають), а на \`m6i.4xlarge\` (16 vCPU) рівно вчетверо більше (0,2704, 1,92, 6,00). Тож на малих типах ліцензія SQL Ent у кілька разів дорожча за сам сервер: \`m6i.xlarge\` з нею 1,914 проти 0,414 без SQL і 0,23 на Linux. SQL Server є не для кожного типу: на спільній оренді з Windows SQL Web мають 720 типів, SQL Std 701, SQL Ent 648 з 772.`,
      query: `query TenancyAndSoftware @athena(statistics: true, explain: true) {
  tenancyPivot: offersAggregate(
    groupBy: [INSTANCE_TYPE]
    where: {
      instanceType: { in: ["m6i.xlarge", "m5.xlarge", "r6g.2xlarge", "t3.large", "m8g.48xlarge", "r6i.32xlarge", "t3a.small", "c7i-flex.large"] }
      operatingSystem: { eq: "Linux" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
    }
    order: [{ key: INSTANCE_TYPE, direction: ASC }]
  ) {
    keys { instanceType }
    shared: max { onDemand(where: { tenancy: { eq: "Shared" } }) }
    dedicated: max { onDemand(where: { tenancy: { eq: "Dedicated" } }) }
    host: max { onDemand(where: { tenancy: { eq: "Host" } }) }
  }
  sqlPivot: offersAggregate(
    groupBy: [INSTANCE_TYPE]
    where: {
      instanceType: { in: ["m6i.large", "m6i.xlarge", "m6i.4xlarge", "c6i.xlarge", "r6i.xlarge", "t3.large"] }
      operatingSystem: { in: ["Linux", "Windows"] }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
    }
    order: [{ key: INSTANCE_TYPE, direction: ASC }]
  ) {
    keys { instanceType }
    linux: max { onDemand(where: { operatingSystem: { eq: "Linux" }, software: { eq: "NA" } }) }
    windows: max { onDemand(where: { operatingSystem: { eq: "Windows" }, software: { eq: "NA" }, licenseModel: { eq: "No License required" } }) }
    sqlWeb: max { onDemand(where: { operatingSystem: { eq: "Windows" }, software: { eq: "SQL Web" } }) }
    sqlStd: max { onDemand(where: { operatingSystem: { eq: "Windows" }, software: { eq: "SQL Std" } }) }
    sqlEnt: max { onDemand(where: { operatingSystem: { eq: "Windows" }, software: { eq: "SQL Ent" } }) }
  }
}`,
      chart: { type: 'bar', x: 'keys.instanceType', y: ['windows.onDemand', 'sqlWeb.onDemand', 'sqlStd.onDemand', 'sqlEnt.onDemand'], source: 'sqlPivot' },
      notes: [
        `У \`windows\` явно названо модель «No License required» (ліцензія в ціні): надбавку SQL Server має лише вона. Windows із власною ліцензією (BYOL) коштує як Linux і SKU із SQL не має; у моделі «License Included - Infrastructure» SKU із SQL є, але коштують стільки ж, як Linux (2801 з 2803 SKU цієї моделі), тож \`max\` без фільтра за \`licenseModel\` бере ціну моделі «No License required». SQL Server є й для Linux та RHEL: ці ціни тут не показано.`,
        `Нуль у колонці \`host\` не означає «безкоштовно»: SKU години Linux на хості коштує нуль, а чим оплачується сам хост, у цих даних не видно. Для Windows на Host (години Used, без SQL) у файлі ціну має лише частина SKU (636 з 1 837), цей запит її не розбирає.`,
      ],
    },
    {
      id: 'rollup',
      title: 'Родина → серія з підсумками (ROLLUP)',
      features: ['AGG-02', 'AGG-25'],
      summary: 'grouping: ROLLUP: рядок на серію, проміжний підсумок родини й загальний підсумок, rolledUp розрізняє рівні',
      explanation: `\`grouping: ROLLUP\` до звичайних груп (родина × серія) додає проміжні підсумки по кожній родині (серія «згорнута») і один загальний (згорнуто обидва ключі): SQL \`GROUP BY ROLLUP (family, series)\`. У підсумкових рядках ключ \`null\`, і щоб відрізнити їх від групи зі справжнім порожнім значенням, є поле \`rolledUp { family series }\` (AGG-25): \`true\` там, де ключ згорнуто. Порядок за ключами ставить підсумок родини після її серій (\`null\` в кінці), а загальний — останнім.

Тут три невеликі родини: FPGA (2 серії), ML ASIC (3 серії) і Storage optimized (13 серій), усього 22 рядки. Підсумок Storage optimized — 87 типів із середньою ціною vCPU 0,1390; це середнє по всіх 87 типах, а не середнє середніх по серіях (воно було б 0,1467): серія з більшою кількістю типів важить більше. Загальний підсумок — 101 тип і 0,1365.`,
      query: `query FamilySeriesRollup @athena(statistics: true, explain: true) {
  offersAggregate(
    groupBy: [FAMILY, SERIES]
    grouping: ROLLUP
    where: {
      family: { in: ["Storage optimized", "Machine Learning ASIC Instances", "FPGA Instances"] }
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ key: FAMILY, direction: ASC }, { key: SERIES, direction: ASC }]
    take: 100
  ) {
    keys { family series }
    rolledUp { family series }
    count
    avg { pricePerVcpu onDemand }
    min { pricePerVcpu }
    max { pricePerVcpu }
  }
}`,
      notes: [
        `Для всіх родин ROLLUP дає 155 серій, 7 підсумків родин і загальний підсумок (163 рядки, загальний підсумок — усі 1 093 типи): це більше за типові 100 рядків (\`DefaultLimit\`), тож для повного звіту потрібен \`take\`: приберіть умову за родиною й поставте \`take: 200\`.`,
      ],
    },
    {
      id: 'cheapest-fit',
      title: 'Найдешевші типи, що мають мінімум 8 vCPU і 32 GiB',
      features: ['FLT-01', 'GQL-02', 'SRC-07'],
      summary: 'Практичне питання вибору: фільтр за розміром, порядок за ціною години, обчислювані колонки місяця, vCPU, GiB і знижки',
      explanation: `Фільтр \`vcpu >= 8\` і \`memoryGib >= 32\` на чистій базі, порядок за ціною години (при рівних цінах за назвою, щоб порядок був стабільний), перші 15. Обчислювані колонки сервера рахує рушій: \`monthlyOnDemand\` (година × 730), \`pricePerVcpu\`, \`pricePerGib\` і \`saving3y\` (знижка резервації на 3 роки Standard No Upfront порівняно з on-demand, по ціні SKU; сам код цього терміну в файлі розшифровано з даних, а не взято з документа).

Найдешевший — \`t4g.2xlarge\` (0,3072 за годину, 224,26 за місяць у 730 годин), далі \`t3a.2xlarge\` (0,3456), \`m6g.2xlarge\` (0,368), \`t3.2xlarge\` (0,384) і \`m7g.2xlarge\` (0,391). Серед не-burstable типів перший m6g.2xlarge на Graviton2, а \`m5.2xlarge\` і \`m6i.2xlarge\` на Intel коштують по 0,46, на 25% дорожче за нього. Вимога 32 GiB відсікає розміри з 8 vCPU у серіях c: у них 2 GiB на vCPU, тож 8 vCPU дає лише 16 GiB, а типи c із 32 GiB мають 16 vCPU і коштують дорожче (у п’ятнадцятці їх немає). У п’ятнадцятці є й старий a1.4xlarge (16 vCPU, 32 GiB, 0,4656): колонка \`currentGeneration\` дозволяє відсікти його, додавши умову у \`where\`.`,
      query: `query CheapestFit @athena(statistics: true, explain: true) {
  offers(
    where: {
      vcpu: { gte: 8 }
      memoryGib: { gte: 32 }
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ onDemand: ASC }, { instanceType: ASC }]
    take: 15
  ) {
    instanceType
    family
    processor
    vcpu
    memoryGib
    storage
    currentGeneration
    onDemand
    monthlyOnDemand
    pricePerVcpu
    pricePerGib
    saving3y
  }
}`,
      chart: { type: 'hbar', x: 'instanceType', y: ['monthlyOnDemand'], source: 'offers' },
      notes: [
        `t2, t3, t3a і t4g — розширювані (burstable) типи: вони дешеві, бо розраховані не на постійне навантаження. Прайс-лист цього не містить, це відомий факт про AWS.`,
        `\`saving3y\` — обчислювана колонка над ціною резервації: роль \`engineer\` не має права читати такі колонки (\`ATHENA_COLUMN_FORBIDDEN\`), але \`onDemand\` і \`monthlyOnDemand\` їй доступні.`,
      ],
    },
  ],
};
