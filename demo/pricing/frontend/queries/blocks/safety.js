export default {
  id: 'safety',
  title: 'Вартість і захист від дорогих запитів',
  icon: '💰',
  intro: `Athena береться за кількість *прочитаних байтів* (близько 5 доларів за терабайт, мінімум 10 МБ на запит), тому один необережний запит GraphQL може коштувати грошей. Бібліотека ставить кілька рубежів: обов'язкові умови за партицією, бюджет сканування на запит, ліміт кількості запитів Athena, кеш і режим «лише показати SQL».

Повний прохід по таблиці цін \`prices\` у цьому демо — близько 99 МБ, а пропозиції Франкфурта (\`offers\`) важать 2,2 МБ: навіть простий запит до цін має відчутну ціну. Сервер демо дозволяє до 1 ГіБ сканування і до 20 запитів Athena на один запит GraphQL. Рубежі можна звужувати з самого запиту директивою \`@athena(...)\`, але розширити їх клієнт не може: сервер має останнє слово.

*Чесна примітка про партиції:* дані — файли parquet, фізичних партицій немає. Умови на \`termType\` і \`vcpu\` нижче — це контракти сутностей \`ContractPrice\` і \`SizedOffer\` (ті самі таблиці, оголошені з \`[AthenaPartition]\`), і бібліотека перевіряє їх до надсилання запиту. На таблиці, справді партиціонованій за такою колонкою, той самий контракт оберігав би від повного читання.`,
  items: [
    {
      id: 'partition-required',
      title: 'Ціни без умови на вид терміну не надсилаються',
      features: ['COST-02', 'OBS-13'],
      summary: 'Поле contractPrices вимагає умову за termType: без неї відмова ще до Athena',
      explanation: `У моделі \`ContractPrice\` колонку \`termType\` оголошено партицією: \`[AthenaPartition(Equality = true)]\`. Клієнт, який не обмежив її в \`where\`, отримує \`ATHENA_PARTITION_FILTER_REQUIRED\` із текстом «The query has to filter by the partition column termtype.» — до Athena нічого не надсилається, а сама відмова записується в журнал аудиту сервера (OBS-13).

Умова на *іншу* колонку не допомагає: тут є \`priceKey\`, але вона не партиція. Не рахується й заперечення (\`neq\`): воно не звужує читання так, як рівність.`,
      query: `query NoPartition {
  contractPrices(where: { priceKey: { eq: "6YS6EN2CT7" } }, take: 3) {
    items { sku termType priceUsd }
  }
}`,
      expectError: 'ATHENA_PARTITION_FILTER_REQUIRED',
      notes: ['Додайте до \`where\` умову \`termType: { eq: "OnDemand" }\` — запит виконається (див. «Рівність за партицією: запит виконується…» нижче).'],
    },
    {
      id: 'partition-equality',
      title: 'Шаблон замість рівності не рахується: потрібні eq або in',
      features: ['COST-06', 'COST-02'],
      summary: 'Для termType діє Equality = true: startsWith або like умовою за партицією не вважаються',
      explanation: `\`[AthenaPartition(Equality = true)]\` вимагає не просто «якусь умову», а *рівність або список*: \`eq\` чи \`in\`. Так оголошують партицію з проекцією типу \`injected\`: Athena не вміє її перебирати, і запит без рівності падає вже в рушії (цю поведінку взято з документації AWS, на живій Athena її не перевірено). Бібліотека відхиляє такий запит раніше й з ясним текстом: «The partition column termtype has to be compared with \`eq\` or \`in\`, a range is not enough.»

Те саме для \`like\`. Інші оператори (\`contains\`, \`neq\`, \`ieq\`) бібліотека не рахує умовою за партицією зовсім, тож для них текст інший: «The query has to filter by the partition column termtype.» Код помилки в обох випадках один.`,
      query: `query PatternInsteadOfEquality {
  contractPrices(where: { termType: { startsWith: "Res" } }, take: 3) {
    items { sku termType priceUsd }
  }
}`,
      expectError: 'ATHENA_PARTITION_FILTER_REQUIRED',
      notes: ['Замініть \`startsWith: "Res"\` на \`eq: "Reserved"\` або \`in: ["OnDemand", "Reserved"]\` — запит проходить перевірку.'],
    },
    {
      id: 'partition-ok',
      title: 'Рівність за партицією: запит виконується, видно SQL і ціну сканування',
      features: ['COST-02', 'COST-06', 'COST-17'],
      summary: 'Із чого складаються 5,5 мільйона цін резервувань: годинні ставки й одноразові платежі, з оцінкою вартості',
      explanation: `Із \`termType: { eq: "Reserved" }\` запит проходить перевірку. Відповідь розкладає резервування за кодом ціни: 3 322 950 годинних ставок (\`6YS6EN2CT7\`, найбільша 710,45 $ за годину) і 2 219 056 одноразових платежів наперед (\`2TG2D8R56U\`, найбільший 14 056 428 $). Їх не можна складати разом: це різні одиниці, годинна ставка проти разового платежу за весь термін.

У згенерованому SQL умова \`WHERE "termtype" = 'Reserved'\` стоїть першою. У статистиці: прочитано близько 45 МБ (44 734 765 байтів), у оцінці вартості їх округлено до мегабайта (\`PricePerTerabyte = 5\`, у відповіді \`billedBytes\` і \`cost\`). Файл не партиціонований, тож це перевірка, а не відсікання файлів. Зверніть увагу: \`explain\` — теж запит, у статистиці він окремим записом із нулем прочитаних байтів, але з мінімумом 10 МБ в оцінці.

\`in: ["OnDemand", "Reserved"]\` перевірку теж проходить.`,
      query: `query PartitionOk @athena(statistics: true, explain: true) {
  contractPricesAggregate(
    where: { termType: { eq: "Reserved" } }
    groupBy: [PRICE_KEY]
    order: [{ function: COUNT, direction: DESC }]
  ) {
    keys { priceKey }
    count
    max { priceUsd }
  }
}`,
    },
    {
      id: 'range-too-wide',
      title: 'Діапазон vCPU ширший за 16 відхиляється, у межах 16 — працює',
      features: ['COST-07', 'COST-02'],
      summary: 'Два поля в одному запиті: діапазон 2–48 відхилено, діапазон 4–20 (рівно 16) виконано',
      explanation: `У моделі \`SizedOffer\` (та сама таблиця \`offers\`) колонку \`vcpu\` оголошено так: \`[AthenaPartition(BoundedRange = true, MaxRange = 16)]\`. Запит має обмежити її *з обох боків* і не ширше ніж на 16: поле \`wide\` (2–48) відхиляється з «A filter does not count: the range of \`vcpu\` must not be wider than 16», а \`gte\` без \`lte\` — з «needs both a lower and an upper bound, or \`eq\` / \`in\`».

Помилка одного кореневого поля не скасовує сусіднє: \`wide\` повертає \`null\`, а \`atLimit\` (4–20, рівно 16) виконується. Питання в ньому справжнє: найдешевші типи Linux на спільних хостах з пам'яттю від 64 ГіБ і 4–20 vCPU. За прайсом (дані від 24 грудня 2026) їх 862 SKU, найдешевший — r6g.2xlarge (8 vCPU, 64 ГіБ, 0,4864 $ за годину), далі r7g.2xlarge (0,5168 $) і x8g.xlarge (4 vCPU, 64 ГіБ, 0,5462 $).

Кожен тип у відповіді двічі: це два SKU з однаковою ціною, звичайна година (\`Used\`) і зарезервована, але не використана потужність (\`UnusedCapacityReservation\`). Моделі \`SizedOffer\` потрібен лише контракт на розмір, тому колонки \`capacityStatus\` у ній немає.`,
      query: `query RangeWidth @athena(statistics: true) {
  wide: sizedOffers(where: { vcpu: { gte: 2, lte: 48 } }, take: 3) {
    items { instanceType vcpu }
  }
  atLimit: sizedOffers(
    where: {
      vcpu: { gte: 4, lte: 20 }
      memoryGib: { gte: 64 }
      operatingSystem: { eq: "Linux" }
      tenancy: { eq: "Shared" }
      onDemand: { gt: 0 }
    }
    order: [{ onDemand: ASC }, { instanceType: ASC }]
    take: 6
  ) {
    totalCount
    items { instanceType vcpu memoryGib onDemand }
  }
}`,
      expectError: 'ATHENA_PARTITION_FILTER_REQUIRED',
      notes: ['Змініть у \`atLimit\` верхню межу з \`lte: 20\` на \`lte: 21\` — діапазон стане 17, і відмова буде вже й тут.'],
    },
    {
      id: 'scan-budget',
      title: 'Бюджет сканування: запит зупиняється на ходу',
      features: ['COST-04', 'COST-11', 'GQL-25'],
      summary: 'maxScannedBytes: 20 МБ — запит, що ще виконується, зупиняється, а якщо вже закінчився, наступний не стартує',
      explanation: `Бюджет діє на *весь* запит GraphQL: сума просканованих байтів усіх його запитів Athena. Сервер демо дає 1 ГіБ (за розрахунком, понад 10 проходів по таблиці цін), а клієнт директивою \`maxScannedBytes\` може лише *звузити* його: тут до 20 МБ. Клієнтський \`maxScannedBytes: 1000000000000\` нічого б не розширив: береться менше з двох.

Питання справжнє: скільки цін і скільки різних SKU в кожного коду терміну. Це прохід по таблиці цін (близько 99 МБ, у статистиці 99 438 974 байти), тож бюджет вичерпується. Тут можливі дві відповіді, обидві з \`ATHENA_SCAN_BUDGET_EXCEEDED\`:

- Запит ще виконується, коли шлюз бачить перевищення (він опитує статистику, перше опитування типово через 250 мс): шлюз зупиняє його (\`StopQueryExecution\`), поле \`pricesAggregate\` повертає помилку «The Athena query was stopped: it has scanned N bytes, its budget is 20000000 bytes», а N більше за бюджет: зупинка не миттєва і не жорстка.
- Запит устиг закінчитися до першого опитування: зупиняти вже нічого, дані повертаються, але бюджет вичерпано, і наступний запит Athena не стартує. Тут це довідник термінів \`terms\` для \`term { label }\` (підписи термінів розшифровано з даних): «The request has scanned N bytes, its budget is 20000000 bytes».

Який із двох варіантів вийде, залежить від швидкості виконання; під час останньої перевірки на нових даних (вісім запусків поспіль) щоразу виходив другий. Саме тому в запиті є \`term { label }\`: помилка буде в будь-якому разі. \`maxAge: 0\` вимикає кеш: відповідь із кешу нічого не читає, і без цього повторний запуск проходив би без помилки.`,
      query: `query Budget @athena(maxScannedBytes: 20000000, maxAge: 0, statistics: true) {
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
      notes: ['Приберіть \`maxScannedBytes\` з директиви — той самий запит виконається під бюджетом сервера (1 ГіБ) і поверне підписи термінів.'],
    },
    {
      id: 'query-limit',
      title: 'Не більше N запитів Athena на один запит GraphQL',
      features: ['COST-05', 'GQL-25'],
      summary: 'maxQueries: 3 — четверте кореневе поле відхиляється, хоча кожне з них дешеве',
      explanation: `Кожне кореневе поле й кожне вкладене поле зв'язку — окремий запит до Athena (мінімум 10 МБ в оцінці за кожен). Ліміт \`MaxQueriesPerRequest\` не дає нескладному на вигляд запиту GraphQL розрости в десятки звернень. Сервер демо дозволяє 20 запитів (гостю — 3), а клієнт директивою \`maxQueries\` може лише звузити: тут до 3.

Чотири аліаси порівнюють кількість SKU Франкфурта за родинами: перші три виконуються, четверте відхиляється з \`ATHENA_QUERY_LIMIT_EXCEEDED\` («The request may not run more than 3 Athena queries.»), і відповідь без даних. Якщо прибрати \`storage\`, три решти дають 24 797 SKU загального призначення, 22 036 з оптимізацією під обчислення й 35 325 з оптимізацією під пам'ять; без директиви \`storage\` дає 7 441.

Ліміт рахує й відповіді з кешу: другий запуск цього запиту іде повністю з кешу, але четверте поле все одно відхиляється. Сервер демо перевірено й без директиви: запит із 21 аліасом виконав 20 запитів, а 21-й відхилено тим самим кодом (яке саме поле відхилено, залежить від порядку запуску).`,
      query: `query TooManyQueries @athena(maxQueries: 3, statistics: true) {
  general: offersAggregate(where: { family: { eq: "General purpose" } }) { count }
  compute: offersAggregate(where: { family: { eq: "Compute optimized" } }) { count }
  memory: offersAggregate(where: { family: { eq: "Memory optimized" } }) { count }
  storage: offersAggregate(where: { family: { eq: "Storage optimized" } }) { count }
}`,
      expectError: 'ATHENA_QUERY_LIMIT_EXCEEDED',
      notes: ['Змініть \`maxQueries: 3\` на \`maxQueries: 4\` — усі чотири поля виконаються.'],
    },
    {
      id: 'dry-run',
      title: 'Показати SQL і не виконувати (dryRun)',
      features: ['GQL-14'],
      summary: 'Складає й перевіряє SQL, повертає його в extensions і нічого не надсилає в Athena',
      explanation: `\`@athena(dryRun: true)\` — режим розробки: SQL збирається, проходить усі перевірки безпеки й вартості, але до Athena не йде. Тому відповідь порожня (\`pricesAggregate: []\`), у \`extensions.athena.explain\` є SQL із \`"executed": false\`, а статистики сканування немає, бо нічого не читалося. Корисно, щоб побачити, у що перетворився складний фільтр, і не платити за відповідь.

Перевірки діють і тут: \`contractPrices\` без \`termType\` або \`sizedOffers\` із надто широким діапазоном відхиляються навіть у \`dryRun\`. Додайте \`explain: true\`, щоб отримати ще й план виконання: це єдине звернення до рушія в такому режимі (EXPLAIN нічого не сканує).

Питання тут таке: у яких кодах термінів резервування середній одноразовий платіж понад 1000 $. У SQL видно \`HAVING avg("priceperunit_usd") > 1000\` і \`LIMIT 5\`.`,
      query: `query DryRun @athena(dryRun: true) {
  pricesAggregate(
    where: { termType: { eq: "Reserved" }, priceKey: { eq: "2TG2D8R56U" } }
    groupBy: [TERM_KEY]
    having: [{ function: AVG, field: PRICE_USD, gt: 1000 }]
    order: [{ function: AVG, field: PRICE_USD, direction: DESC }]
    take: 5
  ) {
    keys { termKey }
    count
    avg { priceUsd }
  }
}`,
      notes: ['Замініть \`dryRun: true\` на \`statistics: true\` — той самий запит виконається (прочитано близько 45 МБ) і поверне п’ять кодів термінів із найбільшим середнім платежем.'],
    },
    {
      id: 'cache',
      title: 'Кеш шлюзу: повторний запит коштує нуль',
      features: ['PERF-02', 'PERF-09', 'COST-17', 'OBS-06'],
      summary: 'Виконайте двічі: у статистиці друге виконання має source: cache і 0 байтів',
      explanation: `Однакові запити (той самий SQL, та сама роль і налаштування) віддаються з кешу шлюзу на 10 хвилин. Питання тут таке: яка середня ціна vCPU за годину в кожній родині типів на чистій базі (Linux, спільні хости, звичайна година, без попередньо встановленого ПЗ, ціна більша за нуль): 1 093 типи, від 0,056 $ за vCPU в родині з оптимізацією під обчислення до 0,196 $ у родині GPU.

Перше виконання: у \`queryDetails\` стоїть \`"source": "athena"\`, прочитано 2 185 208 байтів (\`offers\` лише 2,2 МБ), а в оцінці їх округлено до мінімуму 10 МБ. Друге виконання: \`"source": "cache"\`, нуль байтів, нуль у \`billedBytes\` і \`cost\`, є вік результату \`ageSeconds\`. Лічильник \`queries\` лишається 1: він рахує запити, потрібні відповіді, зокрема й закриті кешем, а чи ходили в Athena, видно з \`source\` і нульового сканування. Те, що відповідь прийшла з кешу, шлюз рахує і в метриках (\`athena.cache.hits\`, OBS-06). Одночасні однакові запити ще й зливаються в один (single-flight, PERF-02).

\`maxAge\` тільки *звужує* свіжість: \`maxAge: 0\` вимагає свіжих даних і обходить кеш, \`maxAge: 600\` дозволяє результат віком до 10 хвилин. Збільшити вік понад серверну межу клієнт не може. Якщо цей запит уже хтось виконував протягом 10 хвилин, ви побачите кеш одразу: додайте \`maxAge: 0\`, щоб побачити перше виконання.`,
      query: `query Cached @athena(statistics: true, maxAge: 600) {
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
    avg { pricePerVcpu }
  }
}`,
    },
  ],
};
