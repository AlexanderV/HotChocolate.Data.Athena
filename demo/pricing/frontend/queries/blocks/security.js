export default {
  id: 'security',
  title: 'Ролі й доступ до даних',
  icon: '🔐',
  intro: `Той самий запит дає різні відповіді залежно від ролі. Вибір ролі в панелі зверху надсилає заголовок \`X-Demo-Role\`, а сервер за ним будує принципала й застосовує його права: маску колонки в SQL, фільтр рядків, заборону колонок, власні ліміти й бюджети. Клієнт не може підняти собі права: вся логіка — на сервері (\`demo/pricing/backend/Security/DemoRoles.cs\`).

Ролі цього демо. **Аналітик**: SKU цін підмінений псевдонімом. **Інженер**: лише ціни on-demand, лише поточні покоління, без цін резервувань (чотири колонки пропозицій і обчислені з них економії) і без звіту \`termSavings\`. **Гість**: усе, що й інженер, плюс власні ліміти: 10 рядків типово, 20 максимум, зсув до 100, бюджет сканування 20 МБ, 3 запити Athena на запит GraphQL, а в \`explain\` лише SQL без плану. Кожен запит нижче сам вмикає роль, якої потребує; щоб порівняти, перемкніть роль на «FinOps-аналітик» (вона бачить усе) і виконайте той самий запит ще раз.

У демо роль визначає довільний заголовок, бо немає справжньої автентифікації. У реальному застосунку принципал береться з токена; бібліотека й там працює з тим самим \`ClaimsPrincipal\`.`,
  items: [
    {
      id: 'mask-analyst',
      title: 'Маска: SKU підмінений псевдонімом',
      features: ['SEC-10'],
      role: 'analyst',
      summary: 'Аналітик бачить 12-символьний псевдонім замість SKU, а ціни ті самі',
      explanation: `Для ролі «Аналітик» колонка \`sku\` таблиці цін віддається не як є, а як \`to_hex(substr(md5(to_utf8("sku")), 1, 6))\`: вираз стоїть у самому SQL (\`AthenaColumnMask.Sql\`), його видно в \`extensions\`. Справжнє значення навіть не залишає рушій. Псевдонім стабільний: один SKU завжди дає той самий псевдонім з 12 шістнадцяткових символів. Порівняйте з роллю «FinOps-аналітик»: там SKU по 16 символів, а ціни ті самі.

Маска діє на все, що просить клієнт. Другий ключ порядку \`sku\` сортує за псевдонімом. Умова за справжнім SKU \`where: { sku: { eq: "CDA6QD7A4Z7R84MV" } }\` для аналітика нічого не знаходить, бо порівнюється псевдонім; з псевдонімом \`74FFFCAFA1F8\` знаходиться той самий SKU (m6i.xlarge з Linux, годинна ціна on-demand 0,23 $). Тож відновити SKU з псевдоніма не можна, а знайти рядок за відомим псевдонімом можна.

Зв'язок \`product\` для цієї ролі закритий: SKU є ключем зв'язку, а він замаскований, тому вибрати \`product { ... }\` або фільтрувати за ним не вдасться (\`ATHENA_COLUMN_FORBIDDEN\`, «The field \`product\` cannot be read: \`Sku\`, which it is loaded by, is masked.»).`,
      query: `query MaskedSku @athena(statistics: true, explain: true) {
  prices(
    where: { termType: { eq: "OnDemand" }, priceKey: { eq: "6YS6EN2CT7" } }
    order: [{ priceUsd: DESC }, { sku: ASC }]
    take: 5
  ) {
    sku
    priceUsd
  }
}`,
      notes: ['Додайте до \`where\` умову \`sku: { eq: "74FFFCAFA1F8" }\`: псевдонім знайде один рядок; з \`eq: "CDA6QD7A4Z7R84MV"\` (справжній SKU) відповідь порожня.'],
    },
    {
      id: 'mask-group',
      title: 'Групування за замаскованим SKU: скільки цін у кожного',
      features: ['SEC-10', 'AGG-02'],
      role: 'analyst',
      summary: 'GROUP BY за виразом маски: порахувати можна, дізнатися, який це SKU, — ні',
      explanation: `Група — це псевдонім: у SQL \`GROUP BY (to_hex(substr(md5(to_utf8("sku")), 1, 6)))\`, а \`HAVING\`, \`ORDER BY\` і ключ відповіді беруть той самий вираз. Тому підрахунок правильний: найбільше цін на один SKU — 21, під 13 різними кодами термінів. У FinOps ті самі групи мають справжні SKU й ті самі числа (21 і 13). Це відрізняє маску від повної заборони колонки (див. «Заборонена колонка» нижче): заборонену колонку не можна ні читати, ні групувати.

Запит — один прохід по таблиці цін, близько 99 МБ (99 438 974 байти у статистиці).`,
      query: `query MaskedGroup @athena(statistics: true, explain: true) {
  pricesAggregate(
    groupBy: [SKU]
    having: [{ function: COUNT, gte: 20 }]
    order: [{ function: COUNT, direction: DESC }, { key: SKU, direction: ASC }]
    take: 5
  ) {
    keys { sku }
    count
    countDistinct { termKey }
  }
}`,
    },
    {
      id: 'rowfilter-engineer',
      title: 'Інженер бачить лише ціни on-demand: фільтр рядків на сервері',
      features: ['SEC-03'],
      role: 'engineer',
      summary: 'Запит резервувань дає 0, а підрахунок за видом терміну — лише OnDemand: умову додав сервер',
      explanation: `Для ролей «Інженер» і «Гість» сервер реєструє фільтри рядків (\`AddAthenaRowFilter\`): для цін — \`termType = 'OnDemand'\`, для пропозицій і продуктів — лише поточне покоління. Бібліотека додає умову до *кожного* читання цих таблиць: звичайні запити, агрегати, підрахунок, сторінки, вкладені поля. Клієнт її не бачить і не може зняти: вона додається вже після розбору запиту клієнта. На відміну від забороненої колонки (нижче), це не помилка: відповідь просто вужча.

Поле \`reserved\` просить резервування й отримує 0: у SQL умова сервера стоїть поряд з умовою клієнта, \`WHERE "termtype" = 'OnDemand' AND "termtype" = 'Reserved'\`, тож рушій нічого не читає (у статистиці 0 байтів для цього поля). Поле \`byTerm\` дає єдину групу OnDemand — 2 260 652 ціни. Пропозицій \`offers\` 92 169 замість 95 079: в SQL \`WHERE "current_generation"\`.

Перемкніть роль на «FinOps-аналітик»: ті самі поля повернуть 5 542 006 цін резервувань, дві групи (OnDemand 2 260 652 і Reserved 5 542 006) і 95 079 пропозицій.`,
      query: `query RowFilter @athena(statistics: true, explain: true) {
  reserved: pricesAggregate(where: { termType: { eq: "Reserved" } }) { count }
  byTerm: pricesAggregate(groupBy: [TERM_TYPE], order: [{ key: TERM_TYPE, direction: ASC }]) {
    keys { termType }
    count
  }
  offers: offersAggregate { count }
}`,
    },
    {
      id: 'forbidden-column',
      title: 'Заборонена колонка: ціна резервування для інженера',
      features: ['SEC-04', 'OBS-13'],
      role: 'engineer',
      summary: 'Інженеру закриті чотири колонки цін резервувань у пропозиціях: запит із ними не надсилається',
      explanation: `Авторизатор колонок (\`IAthenaColumnAuthorizer\`) перевіряє колонку скрізь, де вона може «витекти»: у селекції, у \`where\`, у \`order\`, у групуванні й агрегатах. Для ролі «Інженер» закриті \`std1yNoUpfront\`, \`std3yNoUpfront\`, \`std1yAllUpfront\` і \`std3yAllUpfront\`. Спроба прочитати \`std1yNoUpfront\` дає \`ATHENA_COLUMN_FORBIDDEN\` («The field \`Std1yNoUpfront\` must not be used here.»): запит до Athena не виходить, а відмова записується в журнал аудиту сервера (OBS-13). Той самий запит без цієї колонки в інженера працює: \`onDemand\` він бачить.

Для FinOps цей запит повертає 0,23 $ за годину on-demand і 0,15215 $ за годину резервування на рік (Standard, No Upfront) для m6i.xlarge з Linux. Заборона діє й у \`where\` та \`order\` (наприклад, \`order: [{ std3yNoUpfront: ASC }]\` дає ту саму помилку).`,
      query: `query ForbiddenColumn {
  offers(
    where: {
      instanceType: { eq: "m6i.xlarge" }
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
    }
  ) {
    instanceType
    onDemand
    std1yNoUpfront
  }
}`,
      expectError: 'ATHENA_COLUMN_FORBIDDEN',
      notes: ['Приберіть \`std1yNoUpfront\` з вибірки: запит виконається, а інженер побачить лише ціну on-demand.'],
    },
    {
      id: 'forbidden-computed',
      title: 'Економія резервування — вираз над закритою колонкою, тож теж закрита',
      features: ['SEC-15', 'SEC-04'],
      role: 'engineer',
      summary: 'Середня економія річного резервування за родинами: для інженера відмова, хоч сама колонка в запиті не названа',
      explanation: `Клієнт не просить ціни резервування явно, лише середню економію \`saving1y\`. Але це обчислювана колонка: вираз \`1 - "std_1y_no_upfront" / NULLIF("on_demand", 0)\` читає закриту колонку, тож авторизатор забороняє й саму \`saving1y\` (SEC-15). Заборона йде за *фактично прочитаними колонками*, а не за іменем поля: так само закриті \`saving3y\` і \`breakEvenMonths1y\` (вона читає платіж наперед). Перевірено в селекції, у \`where\` і в агрегаті.

Для FinOps цей запит повертає середню економію на чистій базі (Linux, спільні хости, звичайна година, без ПЗ, ціна більша за нуль): від 35,0 % до 37,0 % у кожній родині, а для FPGA — \`null\`, бо резервування в нього немає. Це середнє за типами *за прайсом*, а не знижка конкретної компанії: знижок EDP чи Savings Plans у файлі немає.`,
      query: `query ForbiddenComputed {
  offersAggregate(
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
    avg { saving1y }
  }
}`,
      expectError: 'ATHENA_COLUMN_FORBIDDEN',
    },
    {
      id: 'forbidden-report',
      title: 'Звіт про економію резервувань закритий для інженера цілком',
      features: ['SRC-11', 'SEC-04'],
      role: 'engineer',
      summary: 'termSavings читає всю таблицю цін власним SELECT сервера: для обмеженої ролі його закрито як ціле',
      explanation: `\`termSavings\` — звіт, який сервер описав готовим \`SELECT\` (SRC-11): він читає *всю* таблицю цін, з'єднує її з довідником термінів і зводить годинні ставки та платежі наперед до вартості години. Права діють на колонки сутності-результату \`TermSaving\` (\`label\`, \`avgRatio\`…), а не на таблиці, які SELECT читає всередині. Тому авторизатор демо вирішує просто: для ролей «Інженер» і «Гість» усі колонки \`TermSaving\` закриті, і звіт закритий як ціле. Інакше інженер добув би через нього ціни резервувань, закриті в пропозиціях.

Що видно: \`ATHENA_COLUMN_FORBIDDEN\` («The field \`Label\` must not be used here.» — це перше поле з тих, що запитано), а у відповіді немає \`extensions.athena\`, хоча статистику запитано: жодного запиту до Athena не було, дорогий прохід по таблиці не відбувся. Перемкніть роль на «FinOps-аналітик»: звіт виконається й поверне зведення за розшифрованими з даних термінами (це важкий запит: він двічі читає таблицю цін, у статистиці близько 108 МБ, 107 541 562 байти).`,
      query: `query ForbiddenReport @athena(statistics: true) {
  termSavings(order: [{ avgRatio: ASC }], take: 3) {
    items { label skus avgRatio medianRatio }
  }
}`,
      expectError: 'ATHENA_COLUMN_FORBIDDEN',
    },
    {
      id: 'guest-limits',
      title: 'Гість: власні ліміти замість стандартних',
      features: ['TEN-04', 'COST-01', 'COST-22', 'COST-03'],
      role: 'guest',
      summary: 'take: 100 стає 20, без take — 10 рядків: ліміти прив’язані до ролі',
      explanation: `\`AddAthenaUserSettings\` дає ролі власні межі (TEN-04). Гість отримує типово 10 рядків, максимум 20 (\`MaxLimit\`), зсув не далі 100 (\`MaxOffset\`), бюджет сканування 20 МБ і лише 3 запити Athena на запит GraphQL. Для решти ролей діють межі шлюзу: 100 рядків типово, 1000 максимум.

Поле \`asked100\` просить 100 рядків, а отримує 20; \`noTake\` без \`take\` отримує 10: в SQL \`LIMIT 20\` і \`LIMIT 10\`. Перемкніть роль на «FinOps-аналітик» — буде по 100. В SQL видно ще й фільтр рядків гостя \`WHERE "current_generation"\`, а саме \`explain\` у гостя без плану: лише SQL, і значення в умовах закриті знаком \`?\` (так сервер вирішив: \`AddAthenaExplain\`).

Обрізання \`take\` мовчазне (COST-22): так вирішив сервер. Клієнт може попросити суворість директивою: \`@athena(strict: true)\` дає для \`take: 100\` помилку \`ATHENA_LIMIT_TOO_LARGE\`. Зсув понад межу відхиляється завжди: \`skip: 500\` — \`ATHENA_OFFSET_TOO_LARGE\` (COST-03), бо пропущені рядки все одно читаються й оплачуються.`,
      query: `query GuestLimits @athena(statistics: true, explain: true) {
  asked100: offers(
    where: { capacityStatus: { eq: "Used" }, onDemand: { gt: 0.5 } }
    order: [{ onDemand: ASC }, { instanceType: ASC }]
    take: 100
  ) { instanceType onDemand }
  noTake: offers(
    where: { capacityStatus: { eq: "Used" }, onDemand: { gt: 0.5 } }
    order: [{ onDemand: ASC }, { instanceType: ASC }]
  ) { instanceType onDemand }
}`,
      notes: ['Замініть у \`asked100\` \`take: 100\` на \`skip: 500, take: 5\` — відповідь буде \`ATHENA_OFFSET_TOO_LARGE\`; із \`skip: 100\` запит виконується.'],
    },
    {
      id: 'guest-budget',
      title: 'Гість: бюджет 20 МБ вичерпується одним проходом по цінах',
      features: ['TEN-04', 'COST-04', 'COST-11'],
      role: 'guest',
      summary: 'Те саме питання, що й у блоці про вартість, але стелю в 20 МБ ставить сервер для ролі, а не директива',
      explanation: `Це той самий запит, що й «Бюджет сканування» в блоці «Вартість і захист від дорогих запитів», але директиви \`maxScannedBytes\` тут немає: бюджет 20 МБ (у повідомленні 20 971 520 байтів) задає сервер для ролі «Гість». Прохід по цінах навіть з фільтром гостя (лише OnDemand) читає близько 56 МБ (55 652 933 байти у статистиці), тож бюджет вичерпано.

Як і там, відповідь з \`ATHENA_SCAN_BUDGET_EXCEEDED\` буває двох видів: запит зупиняється на ходу, або, коли встиг закінчитися до першого опитування, не стартує наступний запит — довідник термінів для \`term { label }\` (підписи термінів розшифровано з даних). Під час перевірки вийшов другий вид: у відповіді є й дані (два коди on-demand, решта гостю невидима), але помилки на \`term\`. Гостю дозволено три запити Athena на запит GraphQL, а до відмови виконався один.

Клієнт цей бюджет не розширить: \`maxScannedBytes: 1000000000000\` у директиві нічого не змінює (перевірено). Для FinOps, з бюджетом сервера 1 ГіБ, той самий запит виконується й повертає підписи термінів.`,
      query: `query GuestBudget @athena(maxAge: 0, statistics: true) {
  pricesAggregate(
    groupBy: [TERM_KEY]
    order: [{ function: COUNT, direction: DESC }]
    take: 3
  ) {
    keys { termKey term { label } }
    count
    countDistinct { sku }
  }
}`,
      expectError: 'ATHENA_SCAN_BUDGET_EXCEEDED',
    },
  ],
};
