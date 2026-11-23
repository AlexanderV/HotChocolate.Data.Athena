# Хто чим керує

Аудит керування всіма можливостями бібліотеки: що вибирає клієнт у GraphQL-запиті, що задає розробник шлюзу на сервері і чого з цього ще бракує. Проведено 2026-10-07 за кодом (опції, атрибути, аргументи полів, точки розширення) і за всіма пунктами [чекліста](checklist.md).

## Два правила

1. **Усе, що можна віддати клієнтові, вибирається в GraphQL-запиті.** Якщо поведінку безпечно довірити авторові запиту — форму даних, порядок, обсяг, свіжість, точність — для неї є аргумент, поле або директива. Писати для цього C#-код не потрібно.
2. **На сервері можна налаштувати будь-що.** Для кожної ручки клієнта сервер задає, чи вона взагалі є, типове значення і межі. Усе, чого клієнт не бачить (доступ, вартість, експлуатація), сервер налаштовує на чотирьох рівнях: глобально, на сутність, на поле і на окремий запит користувача.

Наслідок для кожної ручки клієнта — три питання, на які має бути відповідь «так»: сервер може її **вимкнути**, задати **типове значення** і задати **межі**.

Є поведінка, яку клієнтові не віддають ніколи. За яким правилом це вирішується — у [рішенні 3](#3-що-лишається-лише-за-сервером), перелік — у розділі [«Свідомо лише сервер»](#свідомо-лише-сервер).

## Підсумок аудиту

| | Реалізовані можливості (51) |
| --- | --- |
| Керування відповідає обом правилам | 11 |
| Керувати нічим: працює завжди (чотири виправлені дефекти і тести на Trino) | 5 |
| Бракує ручки в GraphQL (часто й серверної межі для неї) | 15 |
| Бракує лише серверного керування: рівня поля чи запиту, меж, вимикача | 20 |

Числа пораховано за колонкою «Бракує» в таблицях нижче: порожня клітинка — зауважень немає.

Головні висновки:

- **Серверне керування майже все глобальне.** З 22 властивостей `AthenaOptions` на рівні окремого запиту можна змінити лише дві: workgroup (`.WithWorkGroup()`) і перевірку партицій (`.AllowFullScan()`). Ліміти, таймаут, кеш, повтори, бюджет — однакові для всіх полів і всіх користувачів. Рівні сутності й поля вже є — [API-20](features/API-20-settings-layers.md); рівень користувача — TEN-04.
- **Сервер не мав останнього слова.** `IAthenaQueryInterceptor` працював *до* аргументів клієнта, тому не міг ні перевірити, ні змінити те, що клієнт вибрав. Другий етап, після аргументів, тепер є: [HC-17](features/HC-17-final-query-stage.md) зроблено.
- **Ручки клієнта не мали меж і типових значень** — [SRC-26](features/SRC-26-client-argument-policy.md) зроблено. `[UseAthenaArguments]` лише вмикав аргумент; тепер сервер задає дозвіл, типове значення й межі в `AthenaArgumentPolicy`, на користувача — TEN-04.
- **Запитових ручок у клієнта не було.** Клієнт не міг сказати «не чекаю довше 10 секунд», «не витрачай на мене понад 1 ГБ» чи «покажи статистику» — усе це безпечно, бо лише звужує серверні межі. Перші три тепер є в директиві [GQL-25](features/GQL-25-request-directive.md), статистика — OBS-12.
- **Знайдено два дефекти** в чинному коді: BUG-22 і BUG-23 — обидва вже виправлено.

### Що заведено в чекліст

| Пункт | Суть | Правило |
| --- | --- | --- |
| HC-17 (зроблено) | етап перехоплювача після аргументів клієнта: сервер бачить і змінює остаточний запит | 2 |
| API-20 (розширено; зроблено для сутності й поля) | кожне налаштування `AthenaOptions` — на сутність, поле й запит | 2 |
| SRC-26 (розширено, тепер високий; зроблено) | типове значення, межі й дозвіл для кожного аргументу клієнта | 2 |
| AGG-21 (зроблено) | налаштування `[UseAthenaAggregation]`: функції, ключі, режими, межі | 2 |
| GQL-25 (зроблено) | директива операції `@athena(...)` для того, що діє на весь запит: дедлайн, бюджет, кількість запитів — лише в бік звуження | 1 |
| GQL-26 | аргумент `fullScan: true` — явна згода клієнта там, де сервер дозволив | 1 |
| OBS-12 | статистика у відповіді на вимогу клієнта і за рішенням сервера для кожного запиту | 1, 2 |
| SRC-29 | налаштування зв'язку: ліміт пакета, серверний предикат, типове сортування | 2 |
| FLT-23 | вимкнення окремих операторів фільтра глобально, на тип і на поле | 2 |
| COST-22 (зроблено) | політика перевищення `take` і `skip`: зменшити чи відмовляти; суворий режим клієнта `@athena(strict: true)` | 1, 2 |
| DX-09 | вимикачі для поведінки, яка зараз незмінна | 2 |
| [BUG-22](features/BUG-22-time-travel-with-sampling.md) | `asOf`, `asOfVersion` і `sample` разом: діяв лише останній, без помилки | дефект, виправлено |
| [BUG-23](features/BUG-23-paging-arguments-on-relations.md) | `skip` на полі зв'язку пропускав рядки всього пакета, а не кожного батька | дефект, виправлено |

Уточнено текст пунктів GQL-14, GQL-16, PERF-09, PERF-14, FLT-07, FLT-20: у кожному тепер названо обидві сторони керування. Раніше заведені пункти, що закривають прогалини правила 1: HC-02, GQL-09, AGG-03, SRC-03, PERF-09, GQL-15, GQL-16, SRC-28.

## Рішення щодо моделі керування

Три рішення, на які спирається решта документа. Для кожного розглянуто варіанти й обрано один.

### 1. Як сервер налаштовує «будь-що»

Питання: якою має бути модель серверних налаштувань, щоб будь-яке з них можна було задати не лише глобально.

| Варіант | Суть | Сильне | Слабке |
| --- | --- | --- | --- |
| А. Окремий API на кожному рівні | глобальні опції, атрибути сутності, методи резолвера, профілі користувачів — кожне зі своїм набором властивостей | звично, видно в коді | чотири набори властивостей, які розходяться; нове налаштування треба додавати в чотирьох місцях |
| Б. Лише глобальні опції й один перехоплювач | усе неглобальне розробник пише кодом у перехоплювачі | найменше API | нічого не видно декларативно, немає перевірки під час старту, прості речі потребують коду |
| В. Іменовані політики | `AddPolicy("reports", ...)`, поле посилається на ім'я, як в авторизації ASP.NET | добре читається, політики перевикористовуються | ще одне поняття; значення для конкретного користувача все одно потребує функції |
| Г. Один тип налаштувань і шари | `AthenaSettings`, де кожна властивість необов'язкова; значення зливаються в порядку: глобально → сутність → поле → користувач | одне місце для нової властивості; порядок однозначний; шари можна задавати атрибутом, кодом і конфігурацією | треба один раз переробити `AthenaOptions` |
| Ґ. Лише конфігурація | секції `Athena:Entities:Order`, `Athena:Fields:Query.orders` | зміна без перекомпіляції | немає значень, що залежать від користувача; помилки в іменах видно лише під час запуску |

**Обрано Г**, а А і Ґ стають способами заповнити його шари:

- Є один тип `AthenaSettings`: ліміти, зсув, таймаути, бюджет, кількість запитів, строк кешу й повторного використання, повтори, параметри виконання, workgroup, перевірка партицій.
- Шар можна задати п'ятьма способами, і всі вони пишуть в один тип: `AthenaOptions` (глобально), атрибут або `AddAthenaEntity<T>` (сутність), атрибут чи метод у резолвері (поле), секція конфігурації (сутність і поле), функція від користувача (запит).
- Порядок злиття фіксований: глобально → сутність → поле → користувач. Вужчий шар має перевагу і може як звузити, так і розширити значення: поле експорту може мати `MaxLimit` більший за глобальний.
- Шар користувача — функція, що отримує вже злите значення і сама вирішує, підняти його чи взяти менше з двох. Так не потрібне окреме правило «хто головніший — поле чи роль».
- Налаштування — це числа й прапорці. Зміну самого запиту (предикати, колонки, відмова) робить перехоплювач з етапом після аргументів клієнта ([HC-17](features/HC-17-final-query-stage.md), зроблено). Разом ці два механізми й дають «будь-що».

Чому не Б: воно формально дає все, але кожне типове бажання («цьому полю таймаут 10 хвилин») перетворює на код. Чому не В окремо: іменований набір — це просто готовий шар; його можна додати пізніше поверх Г без зміни моделі.

Пункти чекліста: [API-20](features/API-20-settings-layers.md) (модель і рівні сутності та поля — зроблено), TEN-04 (шар користувача), [HC-17](features/HC-17-final-query-stage.md) (зроблено).

### 2. Як клієнт передає запитові налаштування

Питання: яким способом клієнт каже «не чекаю довше 10 секунд», «не витрачай понад 1 ГБ», «дай свіжі дані», «покажи статистику».

| Варіант | Видно в схемі, типізовано | Відповідає обсягу дії | Проходить через шлюз федерації | Керується з GraphQL-запиту |
| --- | --- | --- | --- | --- |
| А. Директива операції `query @athena(...)` | так | так — для всього запиту | не гарантовано | так |
| Б. Аргументи поля | так | так — для одного поля | так | так |
| В. Директива на полі `orders @athena(...)` | так | для поля | не гарантовано | так |
| Г. Аргумент `options: { ... }` на кожному полі | так | для поля | так | так, але захаращує кожне поле |
| Ґ. Заголовки HTTP | ні | для запиту | так, якщо шлюз налаштовано | ні |
| Д. Поле `extensions` у тілі запиту | ні | для запиту | ні | ні |

Перевірено на Hot Chocolate 16.6.7 тимчасовим тестом:

- директиву з розташуванням `QUERY` можна оголосити, її аргументи резолвер читає з `context.Operation.Definition.Directives`;
- значення перевіряється за типом ще до виконання (рядок замість числа — помилка валідації);
- змінні працюють (`@athena(timeout: $t)`), значення береться з `context.Variables`;
- якщо директиву не зареєстровано, запит з нею відхиляється — тобто сервер вимикає її цілком, просто не реєструючи.

Не перевірено: чи передають директиву операції підграфам шлюзи федерації (Fusion, Apollo Router). Зазвичай вони будують власний запит до підграфа, тому розраховувати на це не можна.

**Обрано поділ за обсягом дії, а не один спосіб на все:**

| Налаштування | Обсяг | Спосіб |
| --- | --- | --- |
| бюджет сканування, кількість запитів, загальний дедлайн | весь GraphQL-запит | директива операції (А) |
| статистика, SQL і план у відповіді, клас пріоритету | весь GraphQL-запит | директива операції (А) |
| свіжість `maxAge` | поле; типове для запиту | аргумент поля (Б), а в директиві — значення для всіх полів, де аргумент не задано |
| згода на повне сканування, вибірка, знімок, ліміт | поле | аргумент поля (Б) — як уже зроблено в `[UseAthenaArguments]` |

- Бюджет і дедлайн не можна виразити аргументом поля: вони спільні для всіх полів запиту. Тому для них лишається лише директива операції, заголовок або `extensions`; з цих трьох тільки директива є частиною GraphQL-запиту, видима в схемі й перевіряється за типом.
- Усе, що стосується одного запиту до Athena, лишається аргументом поля: це вже звична для бібліотеки форма, вона працює через будь-який шлюз і в persisted operations.
- Директива на полі (В) і аргумент `options` (Г) відхилено: вони дублюють аргументи, нічого не додаючи.
- Заголовки й `extensions` (Ґ, Д) клієнтові не пропонуються, але сервер може сам заповнити ті самі запитові налаштування з будь-якого джерела — наприклад, із заголовка, якщо перед ним стоїть шлюз федерації. Це частина правила 2, а не ще один клієнтський спосіб.
- Усі запитові значення клієнта лише звужують серверні: береться менше з двох.

Пункти чекліста: GQL-25 (зроблено: директива), SRC-26 (зроблено: аргументи поля і їхні межі), PERF-09, GQL-26, OBS-12, GQL-14, PERF-14.

### 3. Що лишається лише за сервером

Питання: за яким правилом вирішувати, чи можна віддати ручку клієнтові. Раніше це був перелік без правила.

| Варіант | Суть | Оцінка |
| --- | --- | --- |
| А. Закритий перелік «лише сервер» | усе, що стосується вартості й інфраструктури, клієнтові недоступне | просто, але порушує правило 1: клієнт не може навіть зменшити власний таймаут |
| Б. Клієнтові все, сервер обмежує | будь-яке налаштування має аргумент, сервер ставить межі | повнота, але імена workgroup і баз потрапляють у схему, а помилка в межах коштує грошей або даних |
| В. Чотири перевірки для кожної ручки | рішення виводиться з того, на що ручка впливає | перелік стає наслідком правила; нову можливість є чим оцінити |

**Обрано В.** Кожна ручка проходить чотири перевірки по черзі; перша, що спрацювала, визначає відповідь.

| № | Перевірка | Відповідь | Приклади |
| --- | --- | --- | --- |
| 1 | Змінює, **хто що бачить**? | клієнтові ніколи | фільтри рядків, авторизація колонок, маскування |
| 2 | Це **текст SQL** або **ім'я в інфраструктурі**? | лише через логічне ім'я, яке оголосив сервер | вираз колонки → параметр виразу (SRC-14); workgroup → клас пріоритету (PERF-14); база чи таблиця → набір даних з білого списку (TEN-05) |
| 3 | Може **збільшити вартість або навантаження**? | клієнт лише звужує; розширити може тільки явною згодою там, де сервер дозволив | ліміти, бюджет, таймаут, `maxAge`; повне сканування — `fullScan: true` (GQL-26) |
| 4 | Не впливає на відповідь узагалі? | не виноситься в GraphQL | параметри виконання, повтори, опитування, підпис курсорів, значення в журналах |

Усе, що не зачепила жодна перевірка, — звичайна ручка клієнта з серверним вимикачем, типовим значенням і межами.

Що змінилося порівняно з попереднім переліком:

- **Workgroup** — безпосередньо клієнтові так само не віддається (він визначає бюджет, версію рушія і місце результатів, а ім'я прив'язало б клієнтів до інфраструктури). Але те єдине, що клієнтові в ньому потрібне, — «швидко чи дешево» — він обирає класом пріоритету.
- **Каталог і база** — клієнт може обрати логічний набір даних, якщо сервер оголосив перелік; імена таблиць з даних клієнта не складаються ніколи.
- **Верхні межі** — були «лише сервер», тепер «клієнт звужує».
- **Суворий режим** — клієнт може попросити помилку замість обрізаного результату (COST-22): це звуження, воно нічого не коштує.
- **Статистика, SQL і план** — на вимогу клієнта, з дозволу сервера для кожного запиту.

## Рівні серверного керування

Що сервер може сьогодні і на якому рівні. «—» означає, що на цьому рівні керування немає.

| Що | Глобально | Сутність | Поле | Запит користувача |
| --- | --- | --- | --- | --- |
| База, каталог | `Database`, `Catalog` | — | ім'я таблиці з префіксом | — |
| Workgroup | `WorkGroup` | `AthenaSettings` | `AthenaSettings`, `.WithWorkGroup()` | — (TEN-04) |
| `OutputLocation` | так | — | — | — (TEN-03) |
| `DefaultLimit`, `MaxLimit` | так | `AthenaSettings` | `AthenaSettings` | — (TEN-04) |
| `MaxOffset` | так | `AthenaSettings` | `AthenaSettings`, `.WithMaxOffset()` | — (TEN-04) |
| Складність фільтра | `FilterLimits` | `AthenaSettings` | `AthenaSettings`, `[AthenaFilterLimits]` | — (TEN-04) |
| Перевірка партицій | `RequirePartitionFilter`, `RequireAllPartitionFilters`, `RequireBoundedPartitionRanges` | `[AthenaPartition]` з `Required` / `Equality` / `BoundedRange` / `MaxRange`, `AthenaSettings` | `AthenaSettings`, `.AllowFullScan()` | — (TEN-04) |
| Бюджет сканування на GraphQL-запит, ліміт запитів | так | — | — (COST-18) | — (TEN-04) |
| Бюджет сканування на запит Athena (`MaxScannedBytesPerQuery`) | так | `AthenaSettings` | `AthenaSettings` | — (TEN-04) |
| Таймаут (`TotalTimeout`, `QueryTimeout`) | так | `AthenaSettings` | `AthenaSettings`, `.WithTimeout()` | — (TEN-04) |
| Інтервали опитування | так | — | — | — |
| Перезапуски запиту (`MaxRetries`) | так | `AthenaSettings` | `AthenaSettings` | — (TEN-04) |
| Паралелізм, черга, затримка повторів | так | — | — | — (TEN-06) |
| Кеш шлюзу, повторне використання | так | `AthenaSettings` | `AthenaSettings` | — (TEN-04) |
| Параметри виконання, довжина SQL, читання значень | так | `AthenaSettings` | `AthenaSettings` | — (TEN-04) |
| Вікно пакетування зв'язків | так | — | — (SRC-29) | — |
| Порядок рядків: типовий і примусовий ([GQL-16](features/GQL-16-server-sort-order.md)) | `DefaultOrder`, `ForcedOrder` | `AthenaSettings` | `AthenaSettings` (зокрема на властивості зв'язку), `.OrderBy()`, `.OrderByDefault()` | — (TEN-04) |
| Фільтри рядків | — | `AddAthenaRowFilter<T>` | `.Where()`, `.WhereIn()` | значення беруться із сервісів запиту |
| Доступ до колонок | — | `IAthenaColumnAuthorizer` | той самий | той самий |
| Аргументи клієнта: дозвіл, типове значення, межі ([SRC-26](features/SRC-26-client-argument-policy.md)) | `AthenaOptions.Arguments` | `AthenaSettings.Arguments` | `[AthenaSettings]`, `Fields`; прапорці `[UseAthenaArguments]` | — (TEN-04) |
| Оператори фільтра | `AddAthenaFiltering(...)` | тип фільтра Hot Chocolate | `[UseFiltering(typeof(...))]` | — |
| Значення в журналах, статистика у відповіді | так | — | — | — (OBS-12) |

### Точки розширення, які вже є

Через них сервер може змінити те, для чого немає готового налаштування.

| Точка | Що дає | Обмеження |
| --- | --- | --- |
| `IAthenaQueryInterceptor` | змінює запит до сутності: предикати, workgroup, ліміт, колонки; `Apply` — до аргументів клієнта, `ApplyFinal` ([HC-17](features/HC-17-final-query-stage.md)) — після них, з полем і користувачем, і може відхилити | `ApplyFinal` не діє на запити `IAthenaQueryFactory`; запит — текст SQL ([ARCH-01](checklist.md)) |
| `IAthenaColumnAuthorizer` | дозвіл на колонку окремо для читання, фільтра, сортування, групування, агрегата | лише «так / ні»; показати поле без справжнього значення — `IAthenaColumnMasker` (SEC-10) |
| Власний `PrestoFilterVisitor` у контейнері | власна трансляція операторів фільтра в SQL | — |
| Конвенція фільтрації Hot Chocolate | власні оператори ([FLT-06](features/FLT-06-custom-filter-operators.md)) | — |
| Декоратор `IAthenaQueryRunner` | бачить і змінює готову інструкцію перед відправленням | текст уже перевірений guard-ом; після зміни його ніхто не перевіряє |
| `[AthenaExpression]` | довільний SQL-вираз як колонка | без аргументів клієнта (SRC-14) |

Довільний `SELECT` розробника як джерело з фільтром і пагінацією клієнта поверх — ще не реалізовано (SRC-11).

## Реалізовані можливості

Колонка «Бракує» посилається на відкриті пункти чекліста; порожня — керування відповідає обом правилам.

### API Athena і життєвий цикл запиту

| Пункт | З GraphQL | На сервері | Бракує |
| --- | --- | --- | --- |
| [API-01](features/API-01-query-lifecycle.md) життєвий цикл | нічого | `QueryTimeout`, `PollInterval`, `MaxPollInterval` — глобально; загальний дедлайн `TotalTimeout` і `.WithTimeout()` на поле ([BUG-12](features/BUG-12-total-timeout.md)) | таймаут на користувача (TEN-04); `@athena(timeout:)` скорочує час усієї операції ([GQL-25](features/GQL-25-request-directive.md)) |
| [API-02](features/API-02-idempotent-start-and-result-reuse.md) повторне використання результатів | нічого | `ResultReuseMaxAge` — глобально | `maxAge` клієнта і строк на поле (PERF-09) |
| [API-03](features/API-03-execution-parameters.md) параметри виконання | не потрібно: на відповідь не впливає | `UseExecutionParameters` — глобально, на сутність і поле ([API-20](features/API-20-settings-layers.md)) | — |
| [API-04](features/API-04-stored-result-paging.md) сторінки зі збереженого результату | `first`, `after`, вибір `totalCount` | вмикає метод у резолвері; `StoredResultMaxRows` — глобально, на сутність і поле; `StoredResultLifetime`, `CursorSigningKey` — глобально | межі на користувача (TEN-04); прив'язка курсора до користувача (TEN-01) |
| [API-05](features/API-05-stop-queries-on-shutdown.md) зупинка при зупинці хоста | не потрібно | завжди ввімкнено | вимикач (DX-09) |
| [API-06](features/API-06-workgroup-check-at-startup.md) перевірка workgroup під час старту | не потрібно: стосується розгортання, а не запиту | `WorkGroupCheck`: режим `Off` / `Warn` / `Fail` і правила — глобально | окремі правила для кожного workgroup |
| [API-07](features/API-07-table-check-at-startup.md) звірка сутностей із таблицями | не потрібно: стосується розгортання, а не запиту | `AddAthenaTableCheck<T>` реєструє пару; `TableCheck`: режим `Off` / `Warn` / `Fail`, порівняння типів | поля всередині `struct`; `AddAthenaEntity<T>` ([HC-02](features/HC-02-schema-without-code.md)) реєструє пару сам |
| [API-20](features/API-20-settings-layers.md) шари налаштувань | не потрібно: клієнт звужує окремі значення аргументами й директивою ([GQL-25](features/GQL-25-request-directive.md)) | `AthenaSettings`: глобально → сутність → поле → код резолвера; атрибут, код, конфігурація | шар користувача (TEN-04); налаштування всього запиту на операцію (COST-18) |
| [API-08](features/API-08-query-length-limit.md) межа довжини SQL | не потрібно: клієнт дістає `ATHENA_QUERY_TOO_LARGE` і звужує фільтр | `MaxQueryLength` — глобально, на сутність і поле; серверний `WhereIn` розбивається сам | — |
| [API-14](features/API-14-workgroup-per-query.md) workgroup, каталог, база | свідомо ні | глобально, `.WithWorkGroup()` на поле; workgroup — також шарами сутності й поля | на користувача (TEN-04) |

### Вартість і партиції

| Пункт | З GraphQL | На сервері | Бракує |
| --- | --- | --- | --- |
| [COST-01](features/COST-01-row-limit.md) ліміт рядків | `skip`, `take` | `DefaultLimit`, `MaxLimit` глобально, на сутність і поле ([API-20](features/API-20-settings-layers.md)); `.Take()` на поле; аргументи вмикає `[UseAthenaArguments]` | `skip` і `take` вмикаються окремо ([SRC-26](features/SRC-26-client-argument-policy.md)) |
| [COST-03](features/COST-03-offset-limit.md) межа для `skip` | `skip` | `MaxOffset` глобально (типово 10 000, `null` — без межі); `.WithMaxOffset()` на поле й на агрегацію; шари сутності й поля | на користувача (TEN-04) |
| [COST-02](features/COST-02-partition-filter-guard.md) фільтр по партиціях | фільтр у `where` | глобальний вимикач, `[AthenaPartition]`, `.AllowFullScan()` на поле і зв'язок | клієнт не може явно погодитися на повне сканування там, де сервер не проти (GQL-26) |
| [COST-06](features/COST-06-partition-column-policy.md) політика партицій на колонку | фільтр у `where`: клієнт виконує вимогу сам | `[AthenaPartition(Required = true)]`, `[AthenaPartition(Equality = true)]`; `RequireAllPartitionFilters` глобально, на сутність і поле; `.AllowFullScan()` знімає | на користувача (TEN-04) |
| [COST-07](features/COST-07-partition-range-width.md) ширина діапазону партиції | межі діапазону у `where`: клієнт виконує вимогу сам | `[AthenaPartition(BoundedRange = true)]`, `[AthenaPartition(MaxRange = …)]`; `RequireBoundedPartitionRanges` глобально, на сутність і поле | межа кількості партицій; на користувача (TEN-04) |
| [COST-08](features/COST-08-partition-date-formats.md) дата в партиції | фільтр і сортування за полем дати, як за звичайним | `[AthenaPartition(Format = …)]`, `[AthenaPartition(Year = …, Month = …, Day = …)]`, `TextParts` | година й партиції за місяцем |
| [COST-09](features/COST-09-iceberg-hidden-partitioning.md) приховане партиціювання Iceberg | фільтр за вихідною колонкою | `[AthenaPartition(Transform = …)]` на вихідній колонці | звірка перетворення з каталогом |
| [COST-10](features/COST-10-relation-partition-pushdown.md) партиції батьків у запиті зв'язку | не потрібно: клієнт вибирає поле зв'язку як завжди | `ParentPartition` / `ChildPartition` у `[AthenaRelation]` | кілька колонок партиції (SRC-12) |
| [COST-11](features/COST-11-stop-query-over-budget.md) зупинка запиту за бюджетом | нічого | `MaxScannedBytesPerQuery` глобально, на сутність і поле; залишок `MaxScannedBytesPerRequest` | клієнт звужує залишок через `@athena(maxScannedBytes:)` ([GQL-25](features/GQL-25-request-directive.md)); на користувача (TEN-04) |
| [COST-13](features/COST-13-scan-budget-reservation.md) резервування бюджету для паралельних запитів | нічого: оцінка описує дані, клієнт лише звужує бюджет, який оцінки ділять, через `@athena(maxScannedBytes:)` ([GQL-25](features/GQL-25-request-directive.md)) | `ScanEstimate` — глобально, на сутність і поле (атрибут, код, конфігурація); на значення партиції — `[AthenaPartition(ScanEstimatePerValue = …)]` і `PartitionScanEstimates` у шарах; нуль знімає оцінку | на користувача (TEN-04); спільне резервування для паралельних GraphQL-запитів (COST-21, TEN-02) |
| [COST-22](features/COST-22-limit-overflow-policy.md) `take` і `skip` понад межу | `@athena(strict: true)` — відмова замість зменшення для всієї операції; лише звужує ([GQL-25](features/GQL-25-request-directive.md)) | `TakeOverLimit` (типово зменшити), `SkipOverLimit` (типово відмовити) — глобально, на сутність і поле (атрибут, `.WithSettings()`, конфігурація); аргумент `strict` вимикається в `AthenaDirectiveOptions`; `IAthenaRequestLimitsProvider` робить запит суворим сам | на користувача (TEN-04) |
| [COST-23](features/COST-23-default-cost-limits.md) типові межі вартості | нічого | типові значення чотирьох меж в `AthenaOptions`; зняти межу — `null` у коді | вимога явного значення під час старту (DX-01) |
| [COST-04](features/COST-04-scan-budget.md) бюджет сканування | нічого | `MaxScannedBytesPerRequest` — глобально (типово 10 ГБ, `null` — без межі) | клієнт звужує через `@athena(maxScannedBytes:)` ([GQL-25](features/GQL-25-request-directive.md)); на операцію (COST-18), на користувача (TEN-04) |
| [COST-05](features/COST-05-query-count-limit.md) ліміт запитів | нічого | `MaxQueriesPerRequest` — глобально (типово 20, `null` — без межі) | клієнт звужує через `@athena(maxQueries:)` ([GQL-25](features/GQL-25-request-directive.md)); на операцію (COST-18), на користувача (TEN-04) |

### Безпека й авторизація

Клієнт цими можливостями не керує свідомо.

| Пункт | На сервері | Бракує |
| --- | --- | --- |
| [SEC-01](features/SEC-01-sql-injection-protection.md) захист від ін'єкцій | завжди ввімкнено, вимкнути не можна — так і має бути | — |
| [SEC-14](features/SEC-14-client-error-policy.md) політика помилок | нічого: клієнт дістає код, `queryExecutionId` і категорію | `IncludeErrorDetails` — глобально; власний текст — фільтр помилок Hot Chocolate над `AthenaQueryException` | окремі коди за `ErrorType`; на поле й користувача |
| [SEC-11](features/SEC-11-sql-source-check.md) перевірка джерел | нічого: імена таблиць і функцій клієнт не задає | `SqlSources`: `RestrictTables` (типово ввімкнено), `AllowedTables`, `AllowedFunctions`, `DeniedFunctions` — глобально | на сутність і поле; звірка з каталогом (подання) |
| [SEC-02](features/SEC-02-server-predicates.md) серверні предикати | `.Where()`, `.WhereIn()` на поле | серверний предикат на зв'язок (SRC-29) |
| [SEC-03](features/SEC-03-row-filters.md) фільтри рядків | на сутність, значення з сервісів запиту | на користувача як шар налаштувань (TEN-04) |
| [SEC-09](features/SEC-09-server-predicate-expressions.md) предикат-вираз | `.Where(e => …)` з довільними операторами на поле, у фільтрі рядків, агрегації й перехоплювачі; клієнт має власний `where` | арифметика й функції над колонкою — через `[AthenaExpression]` |
| [SEC-04](features/SEC-04-column-authorization.md) авторизація колонок | на колонку, вид використання й користувача; обчислювані колонки успадковують вимоги колонок, які читають ([SEC-15](features/SEC-15-computed-column-access.md)) | вимоги в атрибуті властивості |
| [SEC-10](features/SEC-10-column-masking.md) маскування колонок | нічого: клієнт читає, фільтрує, сортує й групує масковане значення як звичайне поле | `AddAthenaColumnMask<T>(властивість, маска, when)` або `IAthenaColumnMasker`; маски `Null`, `Sha256`, `KeepFirst`, `KeepLast`, `Replace`, `Sql` | маски в атрибуті |
| [SEC-15](features/SEC-15-computed-column-access.md) захист обчислюваних колонок | заборони й маски колонок, які читає вираз, діють і на обчислювану колонку; `[AthenaExpression(..., InheritAccess = false)]` — виняток, який задає сервер | успадкування для шаблонів `AthenaColumnMask.Sql` і власних відвідувачів фільтра |
| [SEC-17](features/SEC-17-column-authorization-in-factory-queries.md) колонки в запитах фабрики | той самий `IAthenaColumnAuthorizer`; `.Include()` читає колонку для самого сервера | один шлях створення запиту (ARCH-03) |
| [SEC-05](features/SEC-05-filter-complexity-limits.md) складність фільтра | `FilterLimits` глобально (умови, глибина, список `in`, довжина шаблону); `[AthenaFilterLimits]` на поле, зв'язок і агрегацію; шари сутності й поля | на користувача (TEN-04); межа кількості ключів сортування |
| [SEC-06](features/SEC-06-values-in-logs-and-traces.md) значення в журналах | `IncludeValuesInDiagnostics` — глобально | |
| [SEC-07](features/SEC-07-authorization.md) авторизація | засоби Hot Chocolate і серверні предикати | |
| [SEC-08](features/SEC-08-signed-cursors.md) підписані курсори | `CursorSigningKey` — глобально | шифрування вмісту (SEC-13) |

### Багато орендарів

Клієнт не обирає, від чийого імені виконується запит, і не задає власної квоти.

| Пункт | На сервері | Бракує |
| --- | --- | --- |
| [TEN-01](features/TEN-01-client-per-principal.md) клієнт на суб'єкта | `AddAthenaPrincipal` — суб'єкт запиту; `AddAthenaClientFactory` — його клієнт; `MaxPrincipalClients`, `PrincipalClientLifetime`, `ResultReuseForPrincipals` — глобально | workgroup і межі на суб'єкта (TEN-04); черга на суб'єкта (TEN-06) |
| [TEN-02](features/TEN-02-scan-quota.md) квота сканування | `DailyScanQuota`, `MonthlyScanQuota` — глобально; `AddAthenaScanQuota` — на суб'єкта; `IAthenaQuotaStore`, `AllowQueriesWithoutQuotaStore`; клієнт бачить стан квоти в `extensions.athena.quota`, коли статистику ввімкнено | квота за кількістю запитів і часом рушія; інший часовий пояс і ковзне вікно; атомарний лічильник для Redis |

### SQL: фільтри, сортування, оператори

| Пункт | З GraphQL | На сервері | Бракує |
| --- | --- | --- | --- |
| [FLT-01](features/FLT-01-scalar-filters.md) скалярні фільтри | `where` | `[UseFiltering]` на поле, тип фільтра обмежує поля | межі складності (SEC-05) |
| [FLT-02](features/FLT-02-array-and-nested-filters.md) масиви і вкладені структури | `where`: `some`, `none`, `all`, `any`, вкладені поля | те саме | SEC-05 |
| [FLT-03](features/FLT-03-string-operators.md) оператори рядків | `matches`, `ieq`, `icontains`… | з'являються всі разом з `AddAthenaFiltering()` | окремий оператор (наприклад, дорогий `matches`) не вимкнути (FLT-23) |
| [FLT-06](features/FLT-06-custom-filter-operators.md) власні оператори | оператор, який додав сервер | конвенція і власний `PrestoFilterVisitor` | |

### SQL: агрегації й аналітика

| Пункт | З GraphQL | На сервері | Бракує |
| --- | --- | --- | --- |
| [AGG-01](features/AGG-01-aggregations.md) агрегат у C# | вибір полів результату, `where`, `order` | ключі й функції фіксує код; варіант, яким керує клієнт, — AGG-02 | |
| [AGG-02](features/AGG-02-client-shaped-aggregations.md) агрегація з GraphQL | `groupBy`, функції, `having`, `order`, `grouping`, `skip`, `take`, `where` | `.Where()`, `.AllowFullScan()`, `.WithWorkGroup()`; доступ до колонок — `IAthenaColumnAuthorizer`; дозволене клієнтові — [AGG-21](features/AGG-21-aggregation-settings.md) | рішення на користувача щодо функцій і режимів — [HC-17](features/HC-17-final-query-stage.md), над текстом SQL |
| [AGG-03](features/AGG-03-percentiles-time-buckets-null-order.md) перцентилі, час, порядок `NULL` | `approxPercentile(percentile:)`, `APPROX_PERCENTILE` у `having` / `order`, `timeBuckets` (`unit`, `timeZone`), `nulls` в `order` | доступ до колонок — `IAthenaColumnAuthorizer` (`Group` для кошика, `Aggregate` для перцентиля); одиниці й часові пояси — `TimeUnits`, `TimeZones`, `DefaultTimeZone` ([AGG-21](features/AGG-21-aggregation-settings.md)) | межі для самого перцентиля |
| [AGG-04](features/AGG-04-having-approximate-rollup.md) `HAVING`, наближені, `ROLLUP` у C# | значення умови — якщо резолвер передасть аргумент | усе фіксує код | |
| [AGG-21](features/AGG-21-aggregation-settings.md) дозволене в агрегації | бачить дозволене у схемі: звужені enum колонок, функцій, режимів, одиниць часу | `[UseAthenaAggregation<T>(Functions, GroupByFields, AggregateFields, Groupings, MaxGroupKeys, DefaultGroupBy, TimeUnits, TimeZones, DefaultTimeZone)]`, `descriptor.UseAthenaAggregation<T>(...)`; ліміти груп — `[AthenaSettings]` на полі | на користувача — [HC-17](features/HC-17-final-query-stage.md), над текстом SQL; типові значення на сутність |

### SQL: джерела, зв'язки, формати таблиць

| Пункт | З GraphQL | На сервері | Бракує |
| --- | --- | --- | --- |
| [SRC-01](features/SRC-01-relations-with-dataloader.md) зв'язки вручну | вкладене поле | увесь запит пише резолвер | |
| [SRC-02](features/SRC-02-declarative-relations.md) декларативні зв'язки | вкладене поле | `[AthenaRelation]`, `AllowFullScan`; ліміт пакета = `MaxLimit` (глобально або `[AthenaSettings]` на властивості) | власний предикат і сортування зв'язку (SRC-29) |
| [SRC-03](features/SRC-03-rows-per-parent.md) рядки на кожного батька | `skip`, `take` на полі зв'язку «до багатьох» — де сервер увімкнув | `[UseAthenaArguments(AthenaArguments.Paging)]` на властивості; межа `[AthenaRelation(MaxPerParent = n)]`, клієнт лише звужує | `Allow…` для `skip` і `take` на властивості зв'язку ([SRC-26](features/SRC-26-client-argument-policy.md)); на користувача (TEN-04); connection на батька (HC-06) |
| [SRC-04](features/SRC-04-relation-projection-filter-sort.md) фільтр і сортування дочірніх | selection set, `where`, `order` поля зв'язку | `[UseFiltering]`, `[UseSorting]` на властивості | |
| [SRC-05](features/SRC-05-resolver-field-columns.md) колонки поля-резолвера | вибірка полів | `[AthenaRequires]` на полі; оголошені колонки проходять перевірку доступу SEC-04 | |
| [SRC-06](features/SRC-06-time-travel-and-sampling.md) time travel і вибірка | `asOf`, `asOfVersion`, `sample` — де сервер увімкнув | `.AsOf()`, `.AsOfVersion()`, `.Sample()` — значення сервера заміняє те саме налаштування клієнта; time travel і вибірка поєднуються ([BUG-22](features/BUG-22-time-travel-with-sampling.md)); `Allow…`, `MinAsOf`, `MaxAsOfAge`, `MinSample`, `MaxSample`, `DefaultSample` ([SRC-26](features/SRC-26-client-argument-policy.md)) | політика на користувача (TEN-04); метод вибірки (SRC-28) |
| [SRC-26](features/SRC-26-client-argument-policy.md) політика аргументів клієнта | `skip`, `take`, `distinct`, `asOf`, `asOfVersion`, `sample` — у межах політики | `AthenaArgumentPolicy`: `Allow…`, `DefaultDistinct`, `DefaultSample`, `MinAsOf`, `MaxAsOfAge`, `MinSample`, `MaxSample` — глобально, для сутності й поля | на користувача (TEN-04); `sampleMethod` (SRC-28), `maxAge` (PERF-09), `fullScan` (GQL-26) |
| [SRC-07](features/SRC-07-computed-and-pseudo-columns.md) обчислювані колонки | вибір, фільтр і сортування за колонкою | вираз задає `[AthenaExpression]` | вираз з аргументами клієнта (SRC-14) |

### Типи даних і мапінг

| Пункт | З GraphQL | На сервері | Бракує |
| --- | --- | --- | --- |
| [TYPE-01](features/TYPE-01-scalar-types.md) скалярні типи | не потрібно | `[AthenaColumn]`, `[AthenaIgnore]` на властивість | конвертери (TYPE-05), політика імен (TYPE-09), `Long` рядком (TYPE-04) |
| [TYPE-02](features/TYPE-02-complex-types.md) складні типи | вибір вкладених полів | типи властивостей | читати лише запитані підполя (TYPE-03) |

### GraphQL

| Пункт | З GraphQL | На сервері | Бракує |
| --- | --- | --- | --- |
| [GQL-01](features/GQL-01-projection.md) проєкція | selection set | `[AthenaIgnore]`, `[GraphQLIgnore]`; колонки поля-резолвера — `[AthenaRequires]` ([SRC-05](features/SRC-05-resolver-field-columns.md)) | |
| [GQL-02](features/GQL-02-sorting.md) сортування | `order` | `[UseSorting]`, тип сортування обмежує поля; типовий і примусовий порядок — [GQL-16](features/GQL-16-server-sort-order.md) | порядок `NULL` (GQL-15) |
| [GQL-03](features/GQL-03-graphql-language-features.md) мова GraphQL | змінні, аліаси, фрагменти, директиви | не потрібно | |
| [GQL-04](features/GQL-04-offset-paging.md) offset-пагінація | `skip`, `take`, вибір `totalCount` | `[UseOffsetPaging]`: `IncludeTotalCount` прибирає поле | стеля для `totalCount` (COST-14); розмір сторінки Hot Chocolate з `MaxLimit` звіряє [HC-01](features/HC-01-settings-consistency-check.md) |
| [GQL-05](features/GQL-05-cursor-paging.md) курсорна пагінація | `first`, `after`, вибір `totalCount` | ключ задає `[AthenaKey]` ([GQL-09](features/GQL-09-entity-key.md)) або лямбда в резолвері | |
| [GQL-06](features/GQL-06-distinct.md) `DISTINCT` | `distinct: true` — де сервер увімкнув | `.Distinct()` примусово | |
| [GQL-07](features/GQL-07-query-options-as-arguments.md) аргументи поля | `skip`, `take`, `distinct`, `asOf`, `asOfVersion`, `sample` | прапорці `[UseAthenaArguments]` на поле; дозвіл, типові значення й межі в `AthenaArgumentPolicy` ([SRC-26](features/SRC-26-client-argument-policy.md)) | політика на користувача (TEN-04); `maxAge` (PERF-09), `sampleMethod` (SRC-28), `fullScan` (GQL-26) |
| [GQL-08](features/GQL-08-backward-cursor-paging.md) пагінація назад | `last`, `before` | `[UsePaging(AllowBackwardPagination = false)]` прибирає аргументи | |
| [GQL-25](features/GQL-25-request-directive.md) директива операції | `query @athena(timeout:, maxScannedBytes:, maxQueries:, maxAge:)` — лише звужує | `AddAthenaDirective(o => …)` додає директиву й вимикає аргументи; `IAthenaRequestLimitsProvider` задає ті самі межі з іншого джерела | `asOf` для всієї операції (SRC-17); `explain` (GQL-14); на користувача (TEN-04) |
| [GQL-16](features/GQL-16-server-sort-order.md) сортування з боку сервера | `order` діє, коли сервер не задав примусового порядку, і впорядковує рівні за ним рядки; колонку примусового порядку клієнт не змінить | `DefaultOrder` / `ForcedOrder` в `AthenaSettings` (глобально, сутність, поле, конфігурація); `.OrderBy` / `.ThenBy`, `.OrderByDefault` / `.ThenByDefault` у резолвері; сторінки за `skip` без порядку — за ключем | на користувача (TEN-04); порядок `NULL` у порядку сервера (GQL-15) |
| [GQL-09](features/GQL-09-entity-key.md) ключ сутності | курсори й рядки зв'язку впорядковані за ключем; клієнт ключа не вибирає | `[AthenaKey]` на властивості, інакше `Id`; лямбда в `ToConnectionAsync` має перевагу | запис за ключем (SRC-18), поле «за ключем» (HC-13) |

### Hot Chocolate

| Пункт | З GraphQL | На сервері | Бракує |
| --- | --- | --- | --- |
| [HC-17](features/HC-17-final-query-stage.md) останнє слово сервера | не потрібно: рішення сервера | `AddAthenaFinalQuery(final => …)` або `ApplyFinal` в `IAthenaQueryInterceptor`: сутність, поле, користувач, запит після аргументів клієнта; змінити або відхилити | не діє на запити `IAthenaQueryFactory`; розмір курсорної сторінки (`first`) етап не бачить; запит — текст SQL |
| [HC-02](features/HC-02-schema-without-code.md) схема без коду | генеровані поля сутності: список, сторінка, курсорна пагінація, агрегат, запис за ключем; їхні аргументи | `AddAthenaEntity<T>(name, table, o => …)`: `Fields`, `Arguments`, `Filtering`, `Sorting`, `TotalCount`, `BackwardPaging`, `Settings`, `Aggregation`; решта — рівні налаштувань, авторизація колонок, фільтри рядків | імена полів фіксовані; зв'язки, мутації й `node(id:)` не генеруються; поле за ключем не задає партиції |
| [HC-01](features/HC-01-settings-consistency-check.md) узгодження налаштувань Hot Chocolate і шлюзу | не потрібно: стосується конфігурації сервера | `AddAthenaSettingsCheck()` на побудовнику схеми; `SettingsCheck.Mode`: `Off` / `Warn` / `Fail` | поля сторінок не з Athena; рівні налаштувань не накладаються |

### Стійкість, кеш і продуктивність

| Пункт | З GraphQL | На сервері | Бракує |
| --- | --- | --- | --- |
| [PERF-01](features/PERF-01-throttling-and-retries.md) тротлінг і повтори | не потрібно | `MaxRetries`, `RetryDelay`, `MaxConcurrentQueries` — глобально | політика ззовні (PERF-15); паралелізм на користувача (TEN-06) |
| [PERF-02](features/PERF-02-single-flight-and-cache.md) single-flight і кеш | нічого | `CacheDuration`, `CacheMaxEntries` — глобально | `maxAge` клієнта і строк кешу на поле (PERF-09); вимикач single-flight (DX-09) |
| [PERF-03](features/PERF-03-bounded-queue.md) черга | нічого | `MaxQueuedQueries` (типово 100), `QueueTimeout` (типово 30 с) — глобально; `null` знімає межу | класи пріоритету, які клієнт обирає в межах сервера (PERF-14) |

### Спостережуваність і аудит

| Пункт | З GraphQL | На сервері | Бракує |
| --- | --- | --- | --- |
| [OBS-01](features/OBS-01-statistics-and-logging.md) статистика й журнал | не потрібно | рівні `ILogger` | |
| [OBS-02](features/OBS-02-audit.md) аудит запитів | нічого: запис про доступ не залежить від того, хто звертається | `AddAthenaAudit`, `AddAthenaAuditLog`; `AuditDetail` глобально, на сутність, на поле й на запит; `AuditFailureMode`, `AuditTimeout` — глобально | рівень користувача (TEN-04) |
| [OBS-03](features/OBS-03-response-statistics-and-opentelemetry.md) статистика у відповіді | нічого | `IncludeStatisticsInExtensions` — усім або нікому | на вимогу клієнта і за роллю (OBS-12) |
| [OBS-04](features/OBS-04-health-check.md) health check | не потрібно | `AddAthena()` у health checks | |
| [OBS-13](features/OBS-13-audit-of-refusals.md) аудит відмов до запиту | нічого: клієнт отримує ту саму помилку, що й без аудиту | приймачі й `AuditDetail` з OBS-02 (глобально, на сутність, на поле; на запит — для відмов виконавця) | рівень користувача (TEN-04) |

### Виправлені дефекти

| Пункт | Керування |
| --- | --- |
| [BUG-24](features/BUG-24-renamed-filter-and-sort-arguments.md), [BUG-25](features/BUG-25-counts-beyond-int.md), [BUG-26](features/BUG-26-single-flight-cancellation-race.md), [BUG-27](features/BUG-27-synchronous-dispose.md), [BUG-29](features/BUG-29-strict-queue-limit.md) | керувати нічим: бібліотека робить це завжди |
| [BUG-28](features/BUG-28-relation-key-types.md) ключі зв'язку | сервер: типи властивостей-ключів; несумісні відхиляє побудова схеми |
| [BUG-01](features/BUG-01-null-in-lists.md), [BUG-03](features/BUG-03-timestamp-literals.md), [BUG-16](features/BUG-16-header-row.md), [BUG-18](features/BUG-18-timestamp-precision.md), [BUG-19](features/BUG-19-time-zones.md), [BUG-20](features/BUG-20-nested-dates-times-binaries.md) | керувати нічим: бібліотека робить це завжди |
| [BUG-02](features/BUG-02-large-decimals.md) довгі `decimal` | сервер: тип властивості `AthenaDecimal`. Клієнтові керувати нічим — формат значення є частиною схеми |
| [BUG-04](features/BUG-04-null-in-non-null-fields.md) `NULL` у non-null, [BUG-05](features/BUG-05-invalid-values.md) значення, що не читаються, [BUG-15](features/BUG-15-dates-beyond-dotnet-range.md) дати поза діапазоном | сервер: `NullHandling`, `InvalidValueHandling` — глобально і на колонку (`[AthenaColumn]`); на сутність, поле й користувача — API-20. Клієнт не керує: це відповідність даних схемі |
| [BUG-06](features/BUG-06-table-names.md) імена таблиць | сервер: `AthenaTable` у резолвері, `Database` / `Catalog` у `[AthenaRelation]`. Клієнт таблицю не обирає; вибір набору даних за логічним іменем — TEN-05 |
| [BUG-31](features/BUG-31-fallback-column-authorization.md) колонка для вибірки без полів | сервер: `IAthenaColumnAuthorizer` вирішує, яку колонку можна прочитати; без жодної дозволеної запит відхиляється. Клієнтові керувати нічим |
| [BUG-32](features/BUG-32-rollup-by-expression.md) `ROLLUP` / `CUBE` за виразом, [BUG-33](features/BUG-33-percentile-of-decimal.md) перцентиль `decimal`, [BUG-34](features/BUG-34-computed-sort-key-behind-select-item.md) сортування за обчислюваною колонкою | керувати нічим: бібліотека пише SQL, який рушій приймає й рахує без втрати цифр |
| [BUG-30](features/BUG-30-cursor-paging-over-nan.md) сторінки за колонкою з `NaN` | сервер: порядок сторінок визначає `NonFiniteNumberHandling` колонки (глобально або `[AthenaColumn]`). Клієнтові керувати нічим: він сортує як завжди |
| [BUG-07](features/BUG-07-nan-and-infinity.md) `NaN` та `Infinity` | клієнт: оператори `isNan`, `isFinite` у `where`. Сервер: `NonFiniteNumberHandling` — глобально і на колонку; оператори вмикає `AddAthenaFiltering()` і може прибрати налаштуванням типу фільтра; на сутність, поле й користувача — API-20 |
| [BUG-08](features/BUG-08-enum-storage.md) зберігання enum | сервер: `[AthenaEnum]` і `[EnumMember]` на типі enum; інше зберігання для окремої колонки — конвертер TYPE-05. Клієнт завжди бачить імена GraphQL |
| [BUG-09](features/BUG-09-cursor-paging-over-distinct.md), [BUG-11](features/BUG-11-distinct-sorting.md) `DISTINCT` з курсорами й сортуванням | клієнт: вибірка полів і `order` визначають унікальність, ключ сторінки й порядок. Сервер: вмикає `distinct` і пагінацію на полі |
| [BUG-10](features/BUG-10-distinct-with-resolver-fields.md) `DISTINCT` і поля-резолвери | сервер: `[AthenaRequires]` на полі-резолвері ([SRC-05](features/SRC-05-resolver-field-columns.md)) |
| [BUG-12](features/BUG-12-total-timeout.md) загальний дедлайн | сервер: `TotalTimeout` — глобально, `.WithTimeout()` — на поле; шари сутності й поля — [API-20](features/API-20-settings-layers.md); на користувача — TEN-04. Клієнт може лише скоротити час усієї операції: `@athena(timeout:)` — [GQL-25](features/GQL-25-request-directive.md) |
| [BUG-13](features/BUG-13-char-padding.md) `char(n)` | сервер: `[AthenaColumn(FixedLength = true)]` на властивості. Клієнт бачить звичайний рядок |
| [BUG-14](features/BUG-14-nested-row-fields.md) поля вкладених `row` | сервер: `[AthenaColumn]` на властивостях вкладеного типу, `[AthenaRow(Positional = true)]` на типі. Клієнт бачить імена GraphQL |
| [BUG-17](features/BUG-17-truncated-results.md) повнота читання | сервер: `.RequireComplete()` на поле. Відмову, коли клієнт просить більше за `MaxLimit`, дає [COST-22](features/COST-22-limit-overflow-policy.md); список, у якому рядків більше за ліміт, без `.RequireComplete()` так і обрізається |
| [BUG-21](features/BUG-21-relation-batch-window.md) вікно пакетування | сервер: `RelationBatchWindow` — глобально; на зв'язок — SRC-29 |

## Відкриті пункти: як має бути

Цільовий розподіл для ще не реалізованих можливостей. Пункт вважається зробленим лише тоді, коли реалізовано обидві сторони (правило записано на початку чекліста).

### Ручка в GraphQL обов'язкова

| Пункти | З GraphQL | На сервері |
| --- | --- | --- |
| GQL-15, FLT-20, MIX-01, MIX-08, SRC-13 | значення й поля в `order`: порядок `NULL`, без урахування регістру, вкладені поля, колонка пов'язаної таблиці | тип сортування обмежує поля; типовий і примусовий порядок — [GQL-16](features/GQL-16-server-sort-order.md) |
| FLT-04, FLT-05, FLT-08, FLT-09, FLT-11, FLT-13 – FLT-19, FLT-22, SRC-08 | нові оператори у `where` | конвенція фільтра; вимкнення — FLT-23; складність — SEC-05 |
| FLT-07 | окремі оператори `neqOrNull` / `ninOrNull` | політика за замовчуванням для `neq` / `nin` |
| FLT-10, SRC-24, SRC-14, SRC-27 | аргументи на полі сутності: фільтр і зріз масиву, ключ `map`, шлях JSON, параметр виразу, глибина ієрархії | сервер оголошує поле й межі аргументів |
| FLT-21 | аргумент `withTies` | прапорець `[UseAthenaArguments]` |
| AGG-06 – AGG-08, AGG-11 – AGG-16, AGG-19, AGG-20, MIX-02, MIX-04 | функції, ключі й аргументи поля агрегації | ті самі функції в C#-описі агрегата; дозволене клієнтові — AGG-21 |
| AGG-05, AGG-09, AGG-10, AGG-17, SRC-10, SRC-23, MIX-03, MIX-09 | клієнт вибирає поле | поле оголошує сервер: вираз, вікно, розгортання масиву |
| HC-06 | `first` / `after` на полі зв'язку, поверх SRC-03 | межі — SRC-26, налаштування зв'язку — SRC-29 |
| SRC-28, SRC-25, GQL-19 | `sampleMethod`, тег чи гілка в `asOf`, `@oneOf` для time travel | прапорці й межі — SRC-26 |
| PERF-09 | `maxAge` | строк кешу й повторного використання на поле; клієнт лише звужує |
| SRC-17 | аргумент `asOf` у директиві операції `@athena` ([GQL-25](features/GQL-25-request-directive.md)) | межі з налаштувань; клієнт лише звужує; сервер може заповнити ті самі значення сам, наприклад із заголовка |
| GQL-26, HC-16 | `fullScan: true`; opt-in для дорогих полів | сервер вмикає на полі |
| PERF-14 | клас пріоритету в директиві операції | сервер задає класи й хто який може обрати |
| GQL-14, OBS-12, COST-17 | клієнт просить SQL, план, статистику, вартість | сервер вирішує для кожного запиту (роль, середовище) |
| API-12, GQL-11 | `@stream`, `@defer` | сервер вмикає на полі |
| API-10, GQL-17, GQL-20 | мутації старту й скасування, поле стану, підписка | сервер вмикає, обмежує кількість і строк |
| API-16, API-27, COST-12, COST-20, SRC-16, GQL-18, API-26 | клієнт читає як звичайні поля: історія запитів, named queries, партиції, приблизна кількість, метадані Iceberg, каталог, експорт | сервер вмикає поле й авторизує |
| COST-14 | вибір `totalCount`; ознака «понад N» у відповіді | стеля N |
| SRC-18, SRC-19 | мутації | сервер вмикає окремо від читання |
| GQL-10, GQL-12, GQL-13, HC-13, HC-15, SRC-22 | клієнт користується звичайними засобами GraphQL: фрагменти за типом, `node(id:)`, сторінка за номером | сервер оголошує дискримінатор, ключ, типовий `where`, таблицю-зв'язку |

### Лише сервер

Клієнтської сторони немає: пункт про доступ, вартість, експлуатацію або внутрішню роботу бібліотеки.

| Область | Пункти |
| --- | --- |
| Рівні серверного керування | SRC-29, FLT-23, DX-09, TEN-04, COST-18 |
| API Athena | API-09, API-11, API-13, API-15, API-17 – API-19, API-21 – API-25, API-28 – API-33 |
| Вартість | COST-15, COST-16, COST-19, COST-21 |
| Безпека, орендарі | SEC-12, SEC-13, SEC-16, TEN-03 – TEN-06 |
| Джерела й типи | SRC-09, SRC-11, SRC-12, SRC-15, SRC-20, SRC-21, FLT-12, AGG-18, TYPE-03 – TYPE-18, MIX-05 – MIX-07 |
| GraphQL і Hot Chocolate | GQL-21 – GQL-24, HC-03 – HC-05, HC-07 – HC-12, HC-14 |
| Стійкість, спостережуваність, DX | PERF-04 – PERF-08, PERF-10 – PERF-13, PERF-15, PERF-16, OBS-05 – OBS-11, DX-01 – DX-08 |
| Інженерна робота | PKG-01 – PKG-05, DOC-01 – DOC-06, TEST-02 – TEST-09 |

## Свідомо лише сервер

Наслідок перевірок 1, 2 і 4 з [рішення 3](#3-що-лишається-лише-за-сервером).

| Можливість | Перевірка | Що клієнт має натомість |
| --- | --- | --- |
| Фільтри рядків, авторизація колонок | 1 | нічого |
| SQL-вирази обчислюваних колонок, довільний SQL | 2 | параметри виразу, які оголосив сервер (SRC-14) |
| Workgroup | 2 | клас пріоритету (PERF-14) |
| Каталог, база, таблиця, `OutputLocation` | 2 | логічний набір даних з переліку сервера (TEN-05) |
| Які аргументи має поле і в яких межах | — | нічого: це схема, її задає сервер |
| Параметри виконання, підпис курсорів, повтори, опитування, паралелізм | 4 | нічого: на відповідь не впливають |
| Значення в журналах і трасах | 4 | нічого |

Верхні межі (`MaxLimit`, бюджет, таймаут, строк кешу) і перевірка партицій сюди більше не належать: за перевіркою 3 клієнт їх звужує або явно погоджується на дорожчий запит.
