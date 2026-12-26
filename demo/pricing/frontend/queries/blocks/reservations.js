// Block "reservations": what a reservation saves against on-demand, when it does not, and how the prices of the terms are built.
// The names of the twelve main reserved terms are decoded FROM THE DATA (the file does not say what the codes mean); the texts say so.
export default {
  id: 'reservations',
  title: `Резервування: що воно економить`,
  icon: '🏷️',
  intro: `Запити про те, що дає резервування за прайсом: наскільки воно знижує ціну години проти on-demand, чим відрізняються 1 і 3 роки, Standard і Convertible, No, Partial і All Upfront, через скільки місяців окупається платіж наперед, де знижка майже зникає (Windows із ліцензією в ціні, SQL Server) і чи буває резервування дорожчим за on-demand. Коди умов у файлі нічого не означають: назви (клас, строк, спосіб оплати) **розшифровано з даних**, за кількістю SKU й за ціною відносно on-demand того самого SKU, а не з документа.

Усе тут — ціни за прайсом (файл датований груднем 2026), а не рахунки: даних про використання, договірні знижки чи Savings Plans у файлі немає. Порівняння типів між собою зроблено на чистій базі Франкфурта (Linux, Shared, Used, без софту), бо інакше група змішує системи, тенансі й нульові ціни, і середнє нічого не значить.`,
  items: [
    {
      id: 'term-savings',
      title: `Скільки знімає кожна з 12 умов резервування: звіт по всьому прайсу`,
      features: ['SRC-11', 'GQL-02'],
      summary: `Серверний SELECT над усією таблицею цін: середнє, медіана, найкраще й найгірше відношення ефективної ціни години до on-demand для кожної розшифрованої умови`,
      explanation: `\`termSavings\` — не таблиця з файлу, а *SELECT, який написав розробник сервера* (SRC-11): \`context.AthenaSql<TermSaving>("WITH od AS … rs AS … SELECT …")\`. Він бере ціну години on-demand кожного SKU, збирає для кожного SKU й кожної умови резервування пару «ставка години + одноразовий платіж», з’єднує з довідником \`terms\` і для кожної з 12 розшифрованих умов рахує **ефективну ціну години**: \`ставка + платіж / (8760 × роки)\`, поділену на ціну on-demand того самого SKU. 0,6 означає «година за прайсом коштує 60 % від on-demand».

Бібліотека перевіряє цей SELECT окремо (рівно один запит, лише дозволені таблиці), загортає в підзапит і вже зверху накладає вибір полів, \`order\` і сторінку клієнта: у вкладці SQL видно \`SELECT … FROM (WITH od AS … ) ORDER BY "avgratio" ASC LIMIT 51\`. Назви умов (Standard або Convertible, 1 або 3 роки, No, Partial або All Upfront) **розшифровано з даних**; файл цін їх не містить.

Що показує результат (усі регіони й системи прайсу разом):

- Шкала за середнім відношенням: від 0,590 (3 роки, Standard, All Upfront) до 0,837 (1 рік, Convertible, No Upfront), тобто ефективна година коштує від 59 % до 84 % ціни on-demand.
- Кожне посилення зобов’язання знижує ціну: довший строк (3 роки проти 1), клас Standard замість Convertible (3 роки All Upfront: 0,590 проти 0,654), більше наперед (у кожній парі «клас + строк» All Upfront нижчий за Partial, а Partial нижчий за No Upfront).
- \`bestRatio\` і \`worstRatio\` — найкращий і найгірший SKU умови. Найгірший у кожної з 12 умов вищий за 1 (від 1,41 до 1,68): є SKU, де резервування за прайсом дорожче за on-demand. Скільки їх у Франкфурті — наступні запити блоку.

Запит важкий: SELECT проходить усю таблицю \`prices\` (7,8 млн рядків), у статистиці близько 108 МБ (107 541 562 байти). Лічильник запитів із \`explain\` подвоєний, бо EXPLAIN теж запит. Результат кешується шлюзом на 10 хвилин: повторний запуск його не перераховує, а \`@athena(maxAge: 0)\` кеш пропускає.`,
      query: `query TermSavings @athena(statistics: true, explain: true) {
  termSavings(order: [{ avgRatio: ASC }]) {
    items { label skus avgRatio medianRatio bestRatio worstRatio }
  }
}`,
      chart: { type: 'hbar', x: 'label', y: ['avgRatio', 'medianRatio'], source: 'termSavings' },
      notes: [
        `Для ролей engineer і guest звіт закрито: ATHENA_COLUMN_FORBIDDEN (SEC-04), бо їм не показують ціни резервацій; у каталозі всі запити цього блоку написано під роль finops.`,
        `Кількість SKU різна для різних умов (від 272 607 до 280 347): не в кожного SKU є всі 12 умов, тож середні різних рядків усереднюють трохи різні множини SKU.`,
      ],
    },
    {
      id: 'family-savings',
      title: `Знижка резервування за сім’ями типів: чиста база Франкфурта`,
      features: ['AGG-02', 'AGG-03', 'SRC-07', 'GQL-02'],
      summary: `Середня й медіанна знижка на 1 і 3 роки (Standard, No Upfront) за сім’єю, а поряд п’ять типів із найменшою й найбільшою знижкою`,
      explanation: `\`saving1y\` і \`saving3y\` — обчислювані колонки таблиці \`offers\` (SRC-07): \`1 − ставка резервування / ціна on-demand\` для 1 і 3 років Standard No Upfront; 0,36 — це знижка 36 % на годину. Клієнт групує за сім’єю й просить середнє, медіану (\`approxPercentile\`), мінімум і максимум; рахує все рушій, у відповідь приходить кілька рядків.

Вибірка — **чиста база**: \`Linux\`, \`Shared\`, \`Used\`, без софту, \`onDemand > 0\` (в частини SKU Франкфурта ціна on-demand нуль, і знижка від неї не визначена) і є 3-річна резервація: рівно один SKU на тип. Без цих умов групи змішують системи, тенансі й нульові ціни.

У середньому 3 роки No Upfront знижують ціну години на 53–58 %: Memory optimized 58,3 %, General purpose 55,6 %, Compute optimized 55,2 %, Storage optimized 54,9 %, GPU 54,6 %, Machine Learning ASIC 53,4 %; 1 рік — на 34–37 %. Середні сімей різняться менш ніж на 5 процентних пунктів, а розкид усередині сім’ї більший: у Compute optimized від 46,7 % до 57,1 %. Два аліаси \`least\` і \`most\` показують п’ять типів із найменшою й найбільшою 3-річною знижкою: найменша у c4.xlarge і c4.2xlarge (Compute optimized), 46,7 %, найбільша у x2idn і x2iedn (Memory optimized), 67,9 %. Сім’я FPGA у таблицю не потрапляє: у її типів цієї бази немає 3-річної резервації.

Скільки це коштує: кожен корінь читає таблицю \`offers\` (95 тисяч рядків, у статистиці 2 185 208 байтів на корінь), а тарифікується мінімум 10 МБ на запит.`,
      query: `query FamilySavings @athena(statistics: true, explain: true) {
  byFamily: offersAggregate(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
      std3yNoUpfront: { gt: 0 }
    }
    groupBy: [FAMILY]
    order: [{ function: AVG, field: SAVING3Y, direction: DESC }]
  ) {
    keys { family }
    types: count
    avg { saving1y saving3y }
    median3y: approxPercentile(percentile: 0.5) { saving3y }
    worst3y: min { saving3y }
    best3y: max { saving3y }
  }
  least: offers(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
      std3yNoUpfront: { gt: 0 }
    }
    order: [{ saving3y: ASC }, { instanceType: ASC }]
    take: 5
  ) { instanceType family onDemand std3yNoUpfront saving3y }
  most: offers(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
      std3yNoUpfront: { gt: 0 }
    }
    order: [{ saving3y: DESC }, { instanceType: ASC }]
    take: 5
  ) { instanceType family onDemand std3yNoUpfront saving3y }
}`,
      chart: { type: 'hbar', x: 'keys.family', y: ['avg.saving1y', 'avg.saving3y'], source: 'byFamily' },
      notes: [
        `Перцентилі наближені (approx_percentile): медіана може відрізнятися між запусками в далеких знаках.`,
        `Це знижка Standard No Upfront; для інших умов цієї базі потрібна таблиця prices (див. запит про один тип крізь усі умови).`,
      ],
    },
    {
      id: 'break-even',
      title: `Через скільки місяців окупається All Upfront на рік`,
      features: ['AGG-02', 'AGG-03', 'AGG-14', 'SRC-07'],
      summary: `breakEvenMonths1y: перцентилі за сім’ями, гістограма valueBuckets із рівними кошиками й адаптивна numericHistogram`,
      explanation: `\`breakEvenMonths1y\` — обчислювана колонка (SRC-07): одноразовий платіж 1 рік Standard All Upfront, поділений на місячну ціну on-demand (\`on_demand × 730\`). Це кількість місяців безперервної роботи за ціною on-demand, які коштують стільки, скільки платіж: далі резервування «окупилося».

На чистій базі Франкфурта (692 типи мають такий платіж) окупність майже однакова: медіана від 7,06 до 7,30 місяця (General purpose, Memory optimized і ML ASIC близько 7,06, Compute optimized 7,10, GPU і Storage optimized близько 7,3), найшвидше — 5,5 місяця (Storage optimized), найповільніше — 8,2 (General purpose). Платіж за рік — близько 59 % від року on-demand, тож він окупається десь через 7 місяців безперервної роботи. Якщо інстанс працюватиме не весь час, ці місяці ростуть пропорційно (це арифметика формули, а не дані про навантаження: їх у файлі немає).

Три корені — три способи подивитися на розподіл. \`byFamily\`: мінімум, \`p50\`, \`p90\` і максимум за сім’єю. \`histogram\`: \`valueBuckets: [{ field: BREAK_EVEN_MONTHS1Y, low: 5, high: 9, count: 4 }]\` (AGG-14, SQL \`width_bucket\`) ріже вісь на 4 кошики по місяцю, а номер кошика читається з \`buckets { breakEvenMonths1y }\`: 0 — менше 5 місяців, 1 — від 5 до 6, 2 — від 6 до 7, 3 — від 7 до 8, 4 — від 8 до 9, 5 — від 9 і більше (порожні кошики не повертаються). Тут 4, 40, 644 і 4 типи: майже всі в кошику «7–8 місяців». \`clusters\`: \`numericHistogram\` сам добирає центри кошиків і ваги; основна маса лягає в два скупчення біля 7,04 місяця (413 типів) і 7,39 (214 типів), а решта 65 типів — на краях: 8 типів біля 5,8, 46 біля 7,66 і 11 біля 8,04.

Усі три корені читають лише таблицю \`offers\` (2 185 208 байтів на корінь).`,
      query: `query BreakEven @athena(statistics: true) {
  byFamily: offersAggregate(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
      std1yAllUpfront: { gt: 0 }
    }
    groupBy: [FAMILY]
    order: [{ key: FAMILY, direction: ASC }]
  ) {
    keys { family }
    types: count
    fastest: min { breakEvenMonths1y }
    p50: approxPercentile(percentile: 0.5) { breakEvenMonths1y }
    p90: approxPercentile(percentile: 0.9) { breakEvenMonths1y }
    slowest: max { breakEvenMonths1y }
  }
  histogram: offersAggregate(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
      std1yAllUpfront: { gt: 0 }
    }
    valueBuckets: [{ field: BREAK_EVEN_MONTHS1Y, low: 5, high: 9, count: 4 }]
    order: [{ key: BREAK_EVEN_MONTHS1Y, direction: ASC }]
  ) {
    buckets { breakEvenMonths1y }
    types: count
  }
  clusters: offersAggregate(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
      std1yAllUpfront: { gt: 0 }
    }
  ) {
    types: count
    numericHistogram { breakEvenMonths1y(buckets: 5) { center weight } }
  }
}`,
      chart: { type: 'bar', x: 'buckets.breakEvenMonths1y', y: ['types'], source: 'histogram' },
      notes: [
        `Діаграма показує кошики гістограми: на осі номер кошика (3 — це 7–8 місяців), висота — кількість типів.`,
      ],
    },
    {
      id: 'savings-by-system',
      title: `Як знижка залежить від системи: Linux, SUSE, RHEL, Windows`,
      features: ['AGG-02', 'AGG-03', 'GQL-03'],
      summary: `Середня знижка на 1 і 3 роки за операційною системою; Windows із ліцензією в ціні окремо від Windows «Bring your own license»`,
      explanation: `Ціна SKU — це обчислення плюс ліцензія системи. Резервування знижує ціну години, а чи зменшує воно ліцензійну частину, видно з того, як знижка залежить від системи: той самий запит, що й за сім’ями, але групування за \`operatingSystem\`.

**Windows із резерваціями бувають двох видів.** У \`offers\` 18 644 SKU Windows мають ліцензію в ціні (\`licenseModel = "No License required"\`) і 3 891 — «Bring your own license» (ціна близька до Linux); ще 3 428 SKU мають модель «License Included - Infrastructure», але резервацій у них немає, тож вони в запит не потрапляють. Усереднити їх разом означає отримати число, яке не описує жодну з двох цін. Тому \`bySystem\` бере лише \`No License required\` (для Linux, SUSE, RHEL і RHEL with HA це всі їхні SKU; Ubuntu Pro і система NA у вибірці відсутні, бо SKU з резервацією No Upfront у них немає), а Windows BYOL винесено в окремий аліас \`windowsOwnLicense\`.

Результат на базі Shared, Used, без софту, 3 роки No Upfront: Linux 56,2 % (670 типів), SUSE 56,0 % (650), RHEL 47,7 % (666), RHEL with HA 40,5 % (661), Windows із ліцензією 35,8 % (491); Windows BYOL — 56,9 % (171 тип), як Linux. З цього випливає, що там, де в ціні є ліцензія системи (RHEL, RHEL with HA, Windows), знижка помітно менша, а Windows без ліцензії в ціні знижується так само, як Linux. Ймовірне пояснення: резервування дисконтує обчислення, але не ліцензію; дані самі причин не називають, вони лише узгоджуються з цим.

Середню ціну on-demand тут навмисно не виводимо: набори типів у системах різні (у Windows їх менше), тож середні ціни різних рядків не порівнювані. Знижка — відношення в межах одного SKU, тому порівнювана.`,
      query: `query SavingsBySystem @athena(statistics: true, explain: true) {
  bySystem: offersAggregate(
    where: {
      licenseModel: { eq: "No License required" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
      std3yNoUpfront: { gt: 0 }
    }
    groupBy: [OPERATING_SYSTEM]
    order: [{ function: AVG, field: SAVING3Y, direction: DESC }]
  ) {
    keys { operatingSystem }
    types: count
    avg { saving1y saving3y }
    median3y: approxPercentile(percentile: 0.5) { saving3y }
    worst3y: min { saving3y }
  }
  windowsOwnLicense: offersAggregate(
    where: {
      operatingSystem: { eq: "Windows" }
      licenseModel: { eq: "Bring your own license" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      software: { eq: "NA" }
      onDemand: { gt: 0 }
      std3yNoUpfront: { gt: 0 }
    }
  ) {
    types: count
    avg { saving1y saving3y }
    median3y: approxPercentile(percentile: 0.5) { saving3y }
    worst3y: min { saving3y }
  }
}`,
      chart: { type: 'hbar', x: 'keys.operatingSystem', y: ['avg.saving1y', 'avg.saving3y'], source: 'bySystem' },
      notes: [
        `Без фільтра licenseModel рядок Windows змішав би SKU з ліцензією й без неї: це два різні види цін.`,
      ],
    },
    {
      id: 'sql-server-savings',
      title: `Коли знижка майже зникає: SQL Server у ціні`,
      features: ['AGG-23', 'AGG-02'],
      summary: `count(where:) в одній групі: скільки SKU мають знижку на рік менше 5 % і менше 10 % для Windows і Linux із SQL Server`,
      explanation: `SKU з \`software\` = SQL Web, SQL Std або SQL Ent мають у ціні ліцензію бази даних. Запит групує за \`software\` і поряд із середньою знижкою рахує, **скільки SKU мають слабку знижку**. Це умовні агрегати (AGG-23): \`count(where: { saving1y: { lt: 0.05 } })\` — SQL \`count(*) FILTER (WHERE …)\`, тож за один прохід по таблиці в групі є і кількість усіх SKU, і кількість із знижкою на рік менше 5 %, і менше 10 %. Окремих запитів на кожну умову немає.

Для Windows із ліцензією в ціні (Shared, Used): без софту 513 SKU, середня знижка на рік 22,7 %, жоден SKU не нижче за 10 %; SQL Web — 20,3 %; SQL Std — 12,0 % (198 із 468 SKU нижче за 10 %); SQL Ent — **5,9 %**: 179 із 406 SKU мають знижку менше 5 %, 378 — менше 10 %, а найкращий SKU дає 17,8 %. На 3 роки середня знижка Windows із SQL Ent — 9,4 %. Для Linux із SQL Server картина та сама (SQL Ent: 6,7 % на рік, 147 із 428 SKU нижче за 5 %), а Linux без софту — 35,6 %.

Висновок із цін: для SKU з SQL Server Enterprise резервування за прайсом майже нічого не знімає. Ймовірне пояснення — у такій ціні значну частину складає ліцензія SQL Server, яку резервування не знижує; прайс причин не називає, а чи вигідніша тоді інша модель ліцензії, не каже.`,
      query: `query SqlServerSavings @athena(statistics: true, explain: true) {
  windows: offersAggregate(
    where: {
      operatingSystem: { eq: "Windows" }
      licenseModel: { eq: "No License required" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      onDemand: { gt: 0 }
      std1yNoUpfront: { gt: 0 }
    }
    groupBy: [SOFTWARE]
    order: [{ function: AVG, field: SAVING1Y, direction: DESC }]
  ) {
    keys { software }
    skus: count
    under5: count(where: { saving1y: { lt: 0.05 } })
    under10: count(where: { saving1y: { lt: 0.1 } })
    avg { saving1y saving3y }
    worst1y: min { saving1y }
    best1y: max { saving1y }
  }
  linux: offersAggregate(
    where: {
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      capacityStatus: { eq: "Used" }
      onDemand: { gt: 0 }
      std1yNoUpfront: { gt: 0 }
    }
    groupBy: [SOFTWARE]
    order: [{ function: AVG, field: SAVING1Y, direction: DESC }]
  ) {
    keys { software }
    skus: count
    under5: count(where: { saving1y: { lt: 0.05 } })
    under10: count(where: { saving1y: { lt: 0.1 } })
    avg { saving1y saving3y }
    worst1y: min { saving1y }
    best1y: max { saving1y }
  }
}`,
      chart: { type: 'bar', x: 'keys.software', y: ['avg.saving1y', 'avg.saving3y'], source: 'windows' },
      notes: [
        `Діаграма — для Windows із ліцензією в ціні; Linux у таблиці другого кореня.`,
        `Тут SKU, а не типи: на один тип припадає по кілька SKU (різні тенансі й набори софту).`,
      ],
    },
    {
      id: 'reservation-dearer',
      title: `Чи буває резервування дорожчим за on-demand`,
      features: ['SRC-07', 'AGG-23', 'SRC-02', 'SRC-04', 'SRC-09'],
      summary: `Серед SKU Франкфурта з 1-річною резервацією дорожчою за on-demand виявився один; усі його ціни за умовами вкладеним зв’язком`,
      explanation: `Три корені. \`dearer\` — \`offers\` з умовою \`or: [{ saving1y: { lt: 0 } }, { saving3y: { lt: 0 } }]\` за обчислюваними колонками (SRC-07): знижка від’ємна, тобто ставка резервації вища за on-demand. Такий SKU **один**: t3.nano, SUSE, Dedicated; on-demand 0,006 $/год, 1 рік No Upfront 0,0078 (на 30 % дорожче), 3 роки No Upfront 0,0066 (на 10 % дорожче). \`counts\` рахує тим самим запитом (\`count(where:)\`, AGG-23), скільки SKU узагалі мають і on-demand, і 1-річну резервацію: 11 930, з них від’ємну знижку на рік і на 3 роки має по одному.

\`odd\` читає цей продукт за атрибутами й усі його ціни вкладеним полем \`prices\` (SRC-02): \`order\` на полі зв’язку діє на ціни цього SKU (SRC-04), а \`term { label leaseYears }\` приєднує назву умови (SRC-09). Ефективна ціна години — \`ставка + платіж / (8760 × роки)\`. З відповіді виходить, що з 12 умов дешевше за on-demand (0,006) лише 3 роки Standard All Upfront (154 / 26 280 = 0,00586 $/год, на 2,3 % нижче), а решта 11 вищі: від +3 % (3 роки Standard Partial Upfront) до +50 % (1 рік Convertible No Upfront, 0,009).

Типовим це не є: один SKU з 11 930. Але звіт \`termSavings\` (перший запит блоку) показує, що найгірший SKU кожної умови коштує за прайсом у 1,41–1,68 раза дорожче за on-demand. Для Standard No Upfront найгірше відношення у Франкфурті 1,30 (1 рік) і 1,10 (3 роки), тоді як по всьому прайсу воно 1,61 і 1,62. Отже, найгірші випадки — це SKU, яких нема серед продуктів Франкфурта; їхніх атрибутів (тип, система) у даних немає, тож назвати їх цим прайсом не можна.

Запит читає \`offers\` двічі, а ще \`products\` і \`prices\` для вибраного продукту: у статистиці близько 112 МБ (111 604 133 байти).`,
      query: `query ReservationDearer @athena(statistics: true) {
  dearer: offers(
    where: { onDemand: { gt: 0 }, or: [{ saving1y: { lt: 0 } }, { saving3y: { lt: 0 } }] }
    order: [{ saving1y: ASC }]
  ) {
    sku instanceType operatingSystem tenancy onDemand std1yNoUpfront std3yNoUpfront saving1y saving3y
  }
  counts: offersAggregate(where: { onDemand: { gt: 0 }, std1yNoUpfront: { gt: 0 } }) {
    skus: count
    dearer1y: count(where: { saving1y: { lt: 0 } })
    dearer3y: count(where: { saving3y: { lt: 0 } })
  }
  odd: products(
    where: {
      instanceType: { eq: "t3.nano" }
      operatingSystem: { eq: "SUSE" }
      tenancy: { eq: "Dedicated" }
      capacityStatus: { eq: "Used" }
    }
  ) {
    sku
    instanceType
    prices(order: [{ termKey: ASC }, { priceKey: ASC }]) {
      charge
      priceUsd
      term { label leaseYears }
    }
  }
}`,
      notes: [
        `Ціни цього SKU дуже малі (десяті частки цента за годину): відносна різниця є, а грошового значення вона майже не має.`,
      ],
    },
    {
      id: 'type-all-terms',
      title: `Один тип крізь усі умови: m6i.xlarge`,
      features: ['AGG-02', 'AGG-23', 'SRC-08', 'MIX-10', 'GQL-03'],
      summary: `Для вибраного типу Linux із бази: ставка години й одноразовий платіж кожної з 12 умов поряд з on-demand, назви умов з довідника`,
      explanation: `\`prices\` — довга таблиця: один рядок — одна ціна одного SKU за однієї умови, а атрибутів типу в ній немає. Тому тип задає умова через зв’язок: \`product: { instanceType: { eq: $type } … }\` — підзапит \`EXISTS\` у \`WHERE\` (SRC-08). Групування за \`termKey\`, а умовні суми \`sum { priceUsd(where: { charge: { eq: "Hourly" } }) }\` і те саме для \`Upfront\` (AGG-23) складають довгу таблицю в два стовпці: ставка години й одноразовий платіж. Назви умов (\`label\`, \`leaseYears\`) — поле зв’язку в ключі групи (MIX-10): усі 13 груп відповіді читає один запит до \`terms\`. Тип задає змінна \`$type\`: змініть її у вкладці «Змінні» й подивіться на інший тип.

Ефективна ціна години — \`ставка + платіж / (8760 × leaseYears)\`; її читач рахує з двох стовпців. Для m6i.xlarge (on-demand 0,23 $/год): 3 роки Standard All Upfront — 2386 / 26 280 = 0,0908 $/год, 39,5 % від on-demand; 3 роки Standard Partial Upfront — 0,0483 + 1269 / 26 280 = 0,0966, 42,0 %; 1 рік Standard No Upfront — 0,15215, 66,2 %; 1 рік Convertible No Upfront — 0,17537, 76,2 %. Тобто за прайсом цей тип за 12 умов коштує від 39,5 % (3 роки Standard All Upfront) до 76,2 % (1 рік Convertible No Upfront) від on-demand; умови розшифровано з даних.

Скільки це коштує: у статистиці близько 105 МБ (105 182 243 байти), майже весь файл \`prices\` і ще \`products\`: відбір за типом цього не скорочує.`,
      query: `query TypeThroughTerms($type: String! = "m6i.xlarge") @athena(statistics: true, explain: true) {
  pricesAggregate(
    where: {
      product: {
        instanceType: { eq: $type }
        operatingSystem: { eq: "Linux" }
        tenancy: { eq: "Shared" }
        capacityStatus: { eq: "Used" }
        preInstalledSoftware: { eq: "NA" }
      }
    }
    groupBy: [TERM_KEY]
    order: [{ key: TERM_KEY, direction: ASC }]
  ) {
    keys { termKey term { label offeringClass leaseYears paymentOption } }
    hourly: sum { priceUsd(where: { charge: { eq: "Hourly" } }) }
    upfront: sum { priceUsd(where: { charge: { eq: "Upfront" } }) }
  }
}`,
      variables: { type: 'm6i.xlarge' },
      notes: [
        `Рядки впорядковано за кодом умови (це ключ групи); таблицю можна відсортувати клацанням по заголовку стовпця.`,
        `Для «No Upfront» платіж порожній (null), для «All Upfront» ставка дорівнює 0: див. наступний запит про структуру умов.`,
      ],
    },
    {
      id: 'terms-structure',
      title: `Чим відрізняються No, Partial і All Upfront: структура цін 12 умов`,
      features: ['MIX-03', 'AGG-23', 'GQL-02'],
      summary: `terms { stats { … } }: для кожної умови кількість цін, нулі в ставці, середня ставка й середній платіж; один згрупований запит на всі умови`,
      explanation: `\`Term.stats\` — агрегат пов’язаних рядків \`prices\` кожної умови (MIX-03): клієнт вибирає функції так само, як в агрегації сутності, а \`where\` на \`count\` і на полях функцій (AGG-23) ділить ціни на годинні й одноразові. Усі 12 умов відповіді читає **один** згрупований запит \`SELECT termkey, count(*), count(*) FILTER (WHERE …), avg(…) FILTER (WHERE …) … FROM prices WHERE termkey IN (12 кодів) GROUP BY termkey\`, а не 12 окремих. У статистиці два запити: список умов і цей згрупований; щоб побачити SQL, додайте \`explain: true\` (лічильник тоді подвоїться).

У даних видно три способи оплати: No Upfront — для SKU є лише годинна ставка (\`avgUpfront\` порожній, \`rows\` дорівнює \`hourlyRows\`); Partial Upfront — два рядки на SKU, ставка й платіж: для 1 року Standard середня ставка 3,92 $/год проти 7,93 у No Upfront (приблизно вдвічі нижча), а середній платіж 33 840 $ проти 67 671 в All Upfront (приблизно вдвічі менший); All Upfront — ставка в усіх SKU нуль (\`zeroHourly\` дорівнює \`hourlyRows\`, наприклад 280 439 із 280 439), увесь платіж одним рядком. Середній платіж на 3 роки (172 007 $ для Standard All Upfront) в 2,5 раза більший за платіж на 1 рік, а не у 3 рази: довший строк дешевший за годину.

Ці середні — по всіх SKU прайсу, усіх регіонів і систем, тому в них домінують великі SKU (найбільший платіж, 14 056 428 $, у 3 роки Convertible All Upfront; про нього окремий запит нижче), а кількість SKU різна для різних умов. Це картина **структури** цін, а не їхнього рівня: для порівняння рівнів є звіт \`termSavings\` і запити на базі Франкфурта.

Запит читає частину таблиці \`prices\`: у статистиці близько 45 МБ (44 876 558 байтів).`,
      query: `query TermsStructure @athena(statistics: true) {
  terms(
    where: { termType: { eq: "Reserved" }, decoded: { eq: true } }
    order: [{ leaseYears: ASC }, { offeringClass: ASC }, { paymentOption: ASC }]
  ) {
    label
    stats {
      rows: count
      hourlyRows: count(where: { charge: { eq: "Hourly" } })
      zeroHourly: count(where: { charge: { eq: "Hourly" }, priceUsd: { eq: 0 } })
      avgHourly: avg { priceUsd(where: { charge: { eq: "Hourly" } }) }
      avgUpfront: avg { priceUsd(where: { charge: { eq: "Upfront" } }) }
      maxUpfront: max { priceUsd(where: { charge: { eq: "Upfront" } }) }
    }
  }
}`,
      notes: [
        `Фільтр decoded: true залишає 12 розшифрованих умов; ще 12 резервних кодів у довіднику є, але їхні SKU не з Франкфурта й назв вони не мають.`,
      ],
    },
    {
      id: 'rate-per-term',
      title: `Розподіл цін за умовами: ставка години й платіж на базі Франкфурта`,
      features: ['AGG-02', 'AGG-03', 'SRC-08', 'MIX-10'],
      summary: `Перцентилі ставки години (hourly) і одноразового платежу (upfront) за умовою для типів чистої бази; групи впорядковано за медіаною`,
      explanation: `Щоб порівнювати умови, потрібна та сама сукупність SKU, тому \`where\` бере чисту базу Франкфурта (Linux, Shared, Used, без софту) через зв’язок \`product: { … }\` (підзапит \`EXISTS\`, SRC-08), а \`charge\` і \`priceUsd > 0\` відсікають нулі (про них запит «Чому чверть цін дорівнює нулю»). Групи за \`termKey\`, назва умови — із \`term { label }\` у ключі (MIX-10). Порядок груп — за значенням агрегата, а не ключа: \`order: [{ function: APPROX_PERCENTILE, field: PRICE_USD, percentile: 0.5, direction: DESC }]\`, тобто від найдорожчої умови за медіаною до найдешевшої.

Два корені, бо ціни різні: \`hourly\` — ставка за годину, \`upfront\` — одноразовий платіж. All Upfront є лише в \`upfront\` (його ставка нуль), Partial — в обох, No Upfront — лише в \`hourly\`.

Що видно: медіана ставки on-demand близько 1,8 $/год (1 093 типи), а ставка 3 роки Standard Partial Upfront — близько 0,31 $/год, але це лише частина ціни: решту Partial платить наперед, тому **ставки Partial і No Upfront напряму порівнювати не можна**. Платіж 3 роки Convertible All Upfront має медіану близько 18,4 тис. $ і максимум 3 127 948 $; той самий строк у Standard — приблизно на п’яту частину менше (медіана близько 14,9 тис. $). Кількість типів у групі різна (on-demand 1 093, більшість резервацій 692, 3 роки Standard No Upfront 670): не в кожного типу є всі умови.

Запит ходить у \`prices\` двічі: у статистиці близько 241 МБ (240 890 414 байтів).`,
      query: `query RatePerTerm @athena(statistics: true) {
  hourly: pricesAggregate(
    where: {
      charge: { eq: "Hourly" }
      priceUsd: { gt: 0 }
      product: {
        operatingSystem: { eq: "Linux" }
        tenancy: { eq: "Shared" }
        capacityStatus: { eq: "Used" }
        preInstalledSoftware: { eq: "NA" }
      }
    }
    groupBy: [TERM_KEY]
    order: [{ function: APPROX_PERCENTILE, field: PRICE_USD, percentile: 0.5, direction: DESC }]
  ) {
    keys { termKey term { label } }
    types: count
    p10: approxPercentile(percentile: 0.1) { priceUsd }
    p50: approxPercentile(percentile: 0.5) { priceUsd }
    p90: approxPercentile(percentile: 0.9) { priceUsd }
    max { priceUsd }
  }
  upfront: pricesAggregate(
    where: {
      charge: { eq: "Upfront" }
      product: {
        operatingSystem: { eq: "Linux" }
        tenancy: { eq: "Shared" }
        capacityStatus: { eq: "Used" }
        preInstalledSoftware: { eq: "NA" }
      }
    }
    groupBy: [TERM_KEY]
    order: [{ function: APPROX_PERCENTILE, field: PRICE_USD, percentile: 0.5, direction: DESC }]
  ) {
    keys { termKey term { label } }
    types: count
    p10: approxPercentile(percentile: 0.1) { priceUsd }
    p50: approxPercentile(percentile: 0.5) { priceUsd }
    p90: approxPercentile(percentile: 0.9) { priceUsd }
    max { priceUsd }
  }
}`,
      chart: { type: 'hbar', x: 'keys.term.label', y: ['p50.priceUsd', 'p90.priceUsd'], source: 'hourly' },
      notes: [
        `Перцентилі наближені (approx_percentile) і між запусками можуть трохи відрізнятися; max точний.`,
        `Діаграма — для ставок за годину; платежі (другий корінь) на тисячі разів більші й на одній осі з ними не помістяться.`,
      ],
    },
    {
      id: 'zero-prices',
      title: `Чому чверть цін дорівнює нулю`,
      features: ['AGG-23', 'AGG-02', 'MIX-10'],
      summary: `count(where: { priceUsd: { eq: 0 } }) за видом ціни й за кодом умови: звідки майже 2 мільйони нулів і чому їх треба відсікати`,
      explanation: `У таблиці \`prices\` 1 982 765 рядків із 7 802 658 (25,4 %) мають \`priceUsd = 0\`. Умовний \`count(where: …)\` (AGG-23) рахує їх тим самим проходом, що й усі рядки групи.

\`byCharge\` групує за \`termType\` і \`charge\`. Нулі є тільки в ставках за годину й у 61 рядку виду \`Other\`: on-demand ставка — 873 177 нулів з 2 260 528 (близько 39 %), резервна ставка — 1 109 527 із 3 322 950; одноразові платежі (\`Upfront\`) нулів не мають. Стовпець \`max\` додає, що найбільша ставка on-demand — 809,82184 $/год, а найбільший платіж — 14 056 428 $ (до нього повертається останній запит блоку).

\`byTerm\` розкладає нулі резервних ставок за умовами. Це All Upfront: кожна з чотирьох розшифрованих умов All Upfront має нулі в **усіх** годинних ставках (280 694, 280 439, 272 649 і 272 607 рядків, разом 1 106 389), бо вся ціна в платежі. Ще чотири нерозшифровані коди мають усі ставки нулями (1 539, 1 538, 31 і 30 рядків): це схоже на All Upfront, але дані цього не доводять. Решта умов нулів у ставці не має.

\`frankfurt\` пояснює нулі on-demand для SKU Франкфурта: 27 280 SKU зі \`capacityStatus\` = AllocatedCapacityReservation (за описом поля година вже оплачена окремо), 9 422 SKU \`Used\` з нульовою ціною, 54 із статусом NA й 11 зі статусом UnusedCapacityReservation. Решта нулів on-demand (873 177 мінус 36 767, тобто близько 836 тисяч рядків) належить SKU інших регіонів, а їхніх атрибутів у даних немає, тож пояснити ці нулі прайсом не можна.

Практичний наслідок: будь-яке середнє чи перцентиль за \`priceUsd\` без умов на \`charge\` і \`priceUsd > 0\` змішує ціни години, платежі й нулі. Тому запити цього блоку їх ставлять.

Запит читає \`prices\` двічі й \`offers\` один раз (2 185 208 байтів): у статистиці близько 147 МБ.`,
      query: `query ZeroPrices @athena(statistics: true) {
  byCharge: pricesAggregate(
    groupBy: [TERM_TYPE, CHARGE]
    order: [{ key: TERM_TYPE, direction: ASC }, { key: CHARGE, direction: ASC }]
  ) {
    keys { termType charge }
    rows: count
    zeroRows: count(where: { priceUsd: { eq: 0 } })
    skus: approxDistinct { sku }
    max { priceUsd }
  }
  byTerm: pricesAggregate(
    where: { termType: { eq: "Reserved" }, charge: { eq: "Hourly" } }
    groupBy: [TERM_KEY]
    order: [{ function: COUNT, direction: DESC }]
  ) {
    keys { termKey term { label decoded } }
    rows: count
    zeroRows: count(where: { priceUsd: { eq: 0 } })
  }
  frankfurt: offersAggregate(
    where: { onDemand: { eq: 0 } }
    groupBy: [CAPACITY_STATUS]
    order: [{ key: CAPACITY_STATUS, direction: ASC }]
  ) {
    keys { capacityStatus }
    skusWithZeroPrice: count
  }
}`,
      notes: [
        `Рядків \`byTerm\` понад двадцять: таблицю можна відсортувати за zeroRows клацанням по заголовку.`,
      ],
    },
    {
      id: 'top-prices',
      title: `Найдорожчі ціни прайсу: чому максимум — платіж за 3 роки Convertible All Upfront`,
      features: ['GQL-02', 'SRC-09', 'SRC-07'],
      summary: `Десять найбільших цін і всі ненульові ціни SKU-рекордсмена: звідки 14,06 мільйона`,
      explanation: `\`top\` — десять найбільших \`priceUsd\` (\`ORDER BY priceperunit_usd DESC LIMIT 10\`; у SQL \`charge\` — обчислюваний вираз над кодом ціни, SRC-07). Усі десять — одноразові платежі All Upfront на **3 роки**: вісім Convertible (14 056 428 $ у двох SKU, 14 049 484 у двох і 13 370 513 у чотирьох) і два Standard по 13 092 544 (ті самі два SKU, що мають 14 056 428 у Convertible). Поле \`product\` порожнє в усіх десяти (\`LEFT JOIN\`, SRC-09): цих SKU немає серед продуктів Франкфурта, тож тип інстанса прайс не називає.

\`recordSku\` показує всі ненульові ціни одного з цих SKU (2JM6Y5VN6QFB6JXJ). Його ставка on-demand — 809,82184 $/год, і це найбільша ставка on-demand у всьому прайсі (стовпець \`max\` у запиті про нулі). Звідси й максимум, це проста арифметика «ціна × години», а не викид: All Upfront сплачує наперед усі години строку, а 3 роки — це 26 280 годин. 14 056 428 / 26 280 = 534,87 $/год, тобто 0,660 від ціни on-demand; у Standard на 3 роки 13 092 544 / 26 280 = 498,19 $/год (0,615), а на 1 рік Convertible платіж 6 028 956 (688,24 $/год, 0,850). Максимум належить 3 рокам Convertible, бо там збігаються найвища ставка списку, найдовший строк (платіж за всі години) і найменша знижка (Convertible дорожчий за Standard такої ж довжини).

Це ціна за прайсом, а не покупка: хто і чи платить таке, дані не кажуть.

Запит ходить у \`prices\` двічі: у статистиці близько 214 МБ (213 948 743 байти).`,
      query: `query TopPrices @athena(statistics: true, explain: true) {
  top: prices(order: [{ priceUsd: DESC }, { sku: ASC }], take: 10) {
    sku
    priceUsd
    charge
    term { label leaseYears }
    product { instanceType operatingSystem }
  }
  recordSku: prices(
    where: { sku: { eq: "2JM6Y5VN6QFB6JXJ" }, priceUsd: { gt: 0 } }
    order: [{ priceUsd: DESC }]
  ) {
    charge
    priceUsd
    term { label leaseYears }
  }
}`,
      notes: [
        `Другий ключ сортування (sku) потрібен, щоб однакові ціни йшли в тому самому порядку при кожному запуску.`,
        `Якщо додати where: { priceUsd: { gte: 12000000 } } до обох запитів (у recordSku замість priceUsd > 0), їм разом знадобилося близько 21 МБ (20 955 017 байтів), а не 214.`,
      ],
    },
  ],
};
