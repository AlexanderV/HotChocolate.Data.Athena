export default {
  id: 'paging',
  title: 'Сторінки: зсув, курсор і сторінки груп',
  icon: '📄',
  intro: `Таблиця цін — це 7,8 мільйона рядків в одному файлі, і «перейти на сторінку 5000» там дорого: рушій змушений прочитати й викинути все, що пропускає, і за це платять. Бібліотека дає обидва способи сторінок і не дозволяє різати власну кишеню: зсув (\`skip\`) обмежено, для глибоких сторінок є курсорна (keyset) пагінація, а кількість рядків відповіді обмежено завжди.

Чесна примітка про вартість. Файл цін розбито на 781 дуже дрібну групу рядків, тому рушій читає майже весь файл (близько 99 МБ) при будь-якому фільтрі чи наборі колонок, а сортування за \`prices\` теж читає його весь. Курсор тут не зменшує скан першої сторінки; його перевага в тому, що сторінка не дорожчає із глибиною і ніщо не пропускається через \`OFFSET\`. Малі таблиці (\`offers\`, \`products\`, \`terms\`) читаються за мегабайти, і на них зсув дешевий.`,
  items: [
    {
      id: 'offset-page',
      title: 'Сторінки за зсувом із загальною кількістю',
      features: ['GQL-04', 'COST-01'],
      summary: 'skip / take, totalCount і pageInfo: п’ять найдешевших за vCPU Linux-типів і загальна кількість — 1 093',
      explanation: `\`offerPages\` повертає сторінку (\`items\`), загальну кількість (\`totalCount\`) і \`pageInfo\`. Сторінка читається запитом із \`LIMIT 6\` (і з \`OFFSET\`, коли \`skip\` більший за нуль, наприклад \`OFFSET 5 LIMIT 6\`): бібліотека бере на один рядок більше, ніж просили (\`take: 5\`), щоб знати, чи є наступна сторінка (\`hasNextPage\`). Загальна кількість у цьому демо рахується окремим \`SELECT count(*)\` з тим самим фільтром, тому в статистиці два запити (у лічильнику чотири, бо \`explain: true\` додає по EXPLAIN на кожен). Сервер може замінити його вікном \`count(*) OVER ()\` (COST-15) або кількістю з верхньою межею (COST-14); у цьому демо це не ввімкнено. Якби \`totalCount\` не просили, \`count(*)\` не виконувався б.

У базисі (Linux, Shared, Used, без ПЗ, on-demand більше нуля) 1 093 типи, тож при \`take: 5\` сторінок 219. Для порядку взято обчислювану колонку \`pricePerVcpu\` із другим ключем \`instanceType\`: сторінки сталі, навіть коли ціни збігаються.

\`take\` ніколи не виходить за \`MaxLimit\`, а \`LIMIT\` у SQL є завжди: сторінка без \`take\` отримує типові 50 рядків (див. останній приклад цього блоку).`,
      query: `query OffsetPage @athena(statistics: true, explain: true) {
  offerPages(
    skip: 0
    take: 5
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
    }
    order: [{ pricePerVcpu: ASC }, { instanceType: ASC }]
  ) {
    items { instanceType vcpu onDemand pricePerVcpu }
    totalCount
    pageInfo { hasNextPage hasPreviousPage }
  }
}`,
      notes: ['Змініть `skip` на 5, 10, 15: кожна сторінка — окремий запит, і `hasPreviousPage` стає `true`.'],
    },
    {
      id: 'offset-too-deep',
      title: 'Глибокий зсув відхиляється',
      features: ['COST-03'],
      summary: 'skip понад MaxOffset (10 000) для цін — помилка з підказкою, а не тихий платний скан',
      explanation: `\`OFFSET 50000\` змушує рушій прочитати й викинути 50 000 рядків: у таблиці цін це читання майже всього файлу, і Athena порахувала б його у вартість. Тому бібліотека обмежує \`skip\` (за замовчуванням \`MaxOffset\` = 10 000, у \`Program.cs\` демо це не змінено) і на глибшу сторінку відповідає помилкою \`ATHENA_OFFSET_TOO_LARGE\` з порадою перейти на курсор або звузити фільтр. Перевірка йде до запуску: запит до Athena навіть не виходить.

Межу сервер може задати окремо для користувача: роль «Гість» має \`MaxOffset = 100\` (разом із 10/20 рядками й бюджетом 20 МБ, \`AddAthenaUserSettings\` у \`DemoRoles.cs\`), тож гість отримає ту саму помилку вже на \`skip: 500\`. Перемкніть роль угорі й змініть \`skip\` на 500, щоб побачити.`,
      query: `query TooDeep {
  pricePages(skip: 50000, take: 5) {
    items { sku priceUsd }
  }
}`,
      expectError: 'ATHENA_OFFSET_TOO_LARGE',
    },
    {
      id: 'cursor-page',
      title: 'Курсорна пагінація (keyset) за складеним ключем',
      features: ['MIX-05', 'GQL-05', 'SEC-08'],
      summary: 'priceConnection: п’ять найбільших платежів і цін одного SKU, наступна сторінка — за курсором',
      explanation: `У таблиці цін немає єдиного унікального стовпця: рядок ідентифікують чотири колонки разом (\`sku\`, \`termType\`, \`termKey\`, \`priceKey\`, \`[AthenaKey(Order = 1..4)]\`). Бібліотека дописує їх у порядок після ключа сортування (\`priceUsd\`) і будує умову «рядки після такого-то» (\`WHERE priceperunit_usd < … OR (priceperunit_usd = … AND sku > …) OR …\`), тому сторінки не перекриваються навіть при однакових цінах і не залежать від глибини. У вкладці «SQL і статистика»: \`ORDER BY "priceperunit_usd" DESC, "sku" ASC, "termtype" ASC, "termkey" ASC, "pricekey" ASC LIMIT 6\`.

Курсор — це значення ключа сортування й складеного ключа останнього рядка сторінки (їх видно, якщо розкодувати першу частину base64: \`[1269,"CDA6QD7A4Z7R84MV","Reserved","38NPMPTW36","2TG2D8R56U"]\`) плюс підпис HMAC, прив’язаний до порядку й фільтра. Підпис не дозволяє клієнту скласти чи змінити курсор (SEC-08, наступний приклад). Щоб отримати наступну сторінку, скопіюйте \`endCursor\` у змінну \`after\` (панель змінних).

SKU \`CDA6QD7A4Z7R84MV\` — m6i.xlarge з Linux у Франкфурті, у нього 21 ціна (\`totalCount\`), тож сторінок по п’ять буде п’ять. На першій: платежі 3 роки Convertible All Upfront (2 853 $), 3 роки Standard All Upfront (2 386 $) і далі за спаданням. \`term { label }\` — той самий \`LEFT JOIN\`, що й у блоці про зв’язки. Скан: кожен із двох запитів (сторінка й \`totalCount\`) читає майже весь файл цін, бо фільтр за \`sku\` не пропускає частин файлу.`,
      query: `query CursorPage($after: String) @athena(statistics: true, explain: true) {
  priceConnection(
    first: 5
    after: $after
    where: { sku: { eq: "CDA6QD7A4Z7R84MV" } }
    order: [{ priceUsd: DESC }]
  ) {
    nodes { termType termKey priceKey priceUsd term { label } }
    pageInfo { hasNextPage endCursor }
    totalCount
  }
}`,
      variables: { after: null },
      notes: ['Скопіюйте `endCursor` у змінну `after` і виконайте ще раз: друга сторінка починається з ціни 1 244 $ (1 рік, Standard, All Upfront).'],
    },
    {
      id: 'cursor-tampered',
      title: 'Підроблений курсор відхиляється',
      features: ['SEC-08'],
      summary: 'Той самий запит, але в курсорі змінено один символ (1269 → 1279): підпис не збігається — ATHENA_INVALID_CURSOR',
      explanation: `Значення курсора потрапляють в умову \`WHERE\`, тому сервер не приймає курсор, який клієнт склав чи змінив сам, або взяв від іншого запиту (з іншим порядком чи фільтром): підпис HMAC не збігається, і відповідь — \`ATHENA_INVALID_CURSOR\`. Запит до Athena не виконується.

Тут у змінній \`after\` лежить курсор попереднього прикладу, у якому початок \`[1269,…\` замінено на \`[1279,…\` (в base64 це \`WzEyNjks\` → \`WzEyNzks\`), а підпис лишився старий. Без підпису клієнт міг би сам обирати, з якої ціни почати вибірку, і підставляти довільні значення в умову. З підписом такої можливості в нього немає: ключ підпису (\`CursorSigningKey\`) є лише на сервері.`,
      query: `query TamperedCursor($after: String) {
  priceConnection(
    first: 5
    after: $after
    where: { sku: { eq: "CDA6QD7A4Z7R84MV" } }
    order: [{ priceUsd: DESC }]
  ) {
    nodes { termKey priceKey priceUsd }
    pageInfo { endCursor }
  }
}`,
      variables: { after: 'WzEyNzksIkNEQTZRRDdBNFo3Ujg0TVYiLCJSZXNlcnZlZCIsIjM4TlBNUFRXMzYiLCIyVEcyRDhSNTZVIl0=.SbYVEV/71zoG9tpPbSbqM4jNHT91nvrcpcacLcjp6gU=' },
      expectError: 'ATHENA_INVALID_CURSOR',
    },
    {
      id: 'aggregate-cursor',
      title: 'Сторінки груп агрегації за курсором',
      features: ['MIX-04', 'MIX-10'],
      summary: 'Умови з разовим платежем за спаданням середнього платежу по три групи на сторінку: курсор запам’ятовує середнє й код умови',
      explanation: `Курсорні сторінки працюють і для *груп*. \`groupBy: [TERM_KEY]\` ріже разові платежі (\`charge: Upfront\`) за кодом умови, \`order\` впорядковує групи за *середнім платежем* (\`function: AVG, field: PRICE_USD\`), а \`term: { decoded: { eq: true } }\` лишає лише умови, розшифровані з даних: це вісім груп (Partial й All Upfront для чотирьох поєднань класу й строку), тож по три на сторінку дає три сторінки (3 + 3 + 2).

Курсор несе значення, за яким відсортовано (середній платіж), і ключ групи для розв’язання нічиїх: \`[92808.08863675548,"R5XV2EPZQZ"]\` плюс підпис. Наступна сторінка — умова «після цієї групи» над результатом групування: \`WHERE (athena_o0 < 92808.08… OR athena_o0 IS NULL) OR (athena_o0 = 92808.08… AND athena_o1 > 'R5XV2EPZQZ')\`. Рушій знову рахує агрегат по всьому файлу цін (близько 99 МБ на кожну сторінку), але віддає лише наступні групи, а клієнту не треба тримати відкритим результат.

\`keys { term { label } }\` — зв’язок у ключі групи (MIX-10): назви умов читає один запит \`WHERE term_key IN (…)\` до малого довідника після групування. Перша сторінка: 3 роки Convertible All Upfront (середній платіж 186 035 $), 3 роки Standard All Upfront (172 007 $) і 3 роки Convertible Partial Upfront (92 808 $). Скопіюйте \`endCursor\` у \`after\` і виконайте ще раз: друга сторінка починається з 3 років Standard Partial Upfront (86 644 $).`,
      query: `query AggregatePages($after: String) @athena(statistics: true, explain: true) {
  pricesAggregateConnection(
    first: 3
    after: $after
    where: { charge: { eq: "Upfront" }, term: { decoded: { eq: true } } }
    groupBy: [TERM_KEY]
    order: [{ function: AVG, field: PRICE_USD, direction: DESC }]
  ) {
    edges { cursor node { keys { termKey term { label } } count avg { priceUsd } } }
    pageInfo { hasNextPage endCursor }
  }
}`,
      variables: { after: null },
    },
    {
      id: 'limit-clamp',
      title: 'Скільки рядків віддасть шлюз',
      features: ['COST-01', 'COST-22'],
      summary: 'Без take — 100 рядків; take: 5000 мовчки зменшується до MaxLimit (1000); зі strict: true це помилка',
      explanation: `\`LIMIT\` у SQL є завжди. Без \`take\` поле-список віддає \`DefaultLimit\` (100 рядків; на полях зі сторінками типово 50), а \`take\` більший за \`MaxLimit\` (тут 1000) *зменшується* до нього: клієнт одержує сторінку, а не помилку (COST-01). Перший аліас нижче поверне 100 рядків, другий — 1000, хоч просили 5000: порахуйте їх у вкладці JSON.

Це зручно, але може приховати помилку клієнта, тому директива \`@athena(strict: true)\` перетворює таку ситуацію на помилку \`ATHENA_LIMIT_TOO_LARGE\` (COST-22): додайте \`strict: true\` до директиви \`@athena\` угорі й виконайте ще раз. Те саме сервер може вимагати для всіх запитів, обравши політику \`Refuse\` замість \`Clamp\`.

Для полів зі сторінками (\`offerPages\`, \`priceConnection\`) діє ще й аналіз вартості Hot Chocolate: розмір сторінки входить у «вартість типів» запиту (\`take\` + 2), а межа цього демо — 1000. Тому \`offerPages(take: 5000)\` і \`priceConnection(first: 5000)\` відхиляються відразу кодом \`HC0047\` ще до шлюзу, і \`take: 998\` проходить, а \`take: 999\` — ні. Поле-список без сторінок (\`offers\`, \`prices\`) такої оцінки не має, тому там спрацьовує межа шлюзу (\`MaxLimit\` = 1000).`,
      query: `query LimitClamp @athena(statistics: true, explain: true) {
  byDefault: offers(order: [{ sku: ASC }]) { sku }
  clamped: offers(take: 5000, order: [{ sku: ASC }]) { sku }
}`,
      notes: ['Додайте `strict: true` у директиву `@athena(...)` угорі: відповідь стане помилкою `ATHENA_LIMIT_TOO_LARGE` з текстом про межу 1000.'],
    },
  ],
};
