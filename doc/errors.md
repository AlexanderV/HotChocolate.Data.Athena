# Довідник кодів помилок `ATHENA_*` і усунення несправностей

| | |
| --- | --- |
| Область | Документація й експлуатація |
| Стан | довідник звірено з кодом тестом `ErrorReferenceTests`; на живій Athena не перевірено |
| Хто керує | довідкова сторінка: клієнт читає код у відповіді, оператор шлюзу — у журналі, аудиті й подіях |

## Призначення

Помилка, яку шлюз складає для клієнта, має код `ATHENA_*` у `errors[].extensions.code`: за кодом клієнт вирішує, що робити, а оператор — де шукати причину. Ця сторінка описує кожен код з `AthenaErrorCodes`: що він значить, коли шлюз його повертає, що бачить клієнт, чи повторює шлюз запит сам, чи рахує код circuit breaker, що робити клієнтові й що перевірити оператору. Далі йде розділ «Усунення несправностей», організований за симптомом, з посиланнями на сторінки, де власник поведінки описаний докладно.

Сторінка не може розійтися з кодом непомітно: тест `ErrorReferenceTests` падає, коли константи `AthenaErrorCodes` немає в довіднику, коли довідник називає код, якого немає в `AthenaErrorCodes`, коли `SetExtension` у коді задає розширення, якого довідник не називає, коли стовпець «Circuit breaker» зведеної таблиці суперечить `AthenaCircuitBreaker` і коли посилання сторінки ведуть у нікуди. Умови, за яких саме виникає кожен код, тест не перевіряє: їх перевіряють тести самих можливостей, а ця сторінка їх лише переказує.

## Як шлюз повідомляє про помилку

- **Форма.** Помилка — звичайна помилка GraphQL: `message`, `path`, `locations` і `extensions`, де `code` — одне зі значень нижче:

```json
{
  "errors": [{
    "message": "The Athena query did not finish within 00:02:00.",
    "path": ["events"],
    "extensions": { "code": "ATHENA_QUERY_TIMEOUT", "queryExecutionId": "4f1c…" }
  }]
}
```

- **Розширення** (`extensions`, крім `code`) названо в зведеній таблиці й у кожному коді. Усі інші дані помилки (повний текст Athena, `ErrorType`, код відповіді AWS) клієнт не бачить: вони лежать у винятку помилки (`AthenaQueryException`) і в журналі сервера.
- **Маскування** ([SEC-14](features/SEC-14-client-error-policy.md)). Текст, яким Athena пояснює збій, називає шляхи S3, бази, таблиці й ARN, тому клієнт типово дістає загальне повідомлення, код і `queryExecutionId`. Це стосується `ATHENA_QUERY_FAILED`, `ATHENA_SERVICE_ERROR`, `ATHENA_QUERY_CANCELLED`, `ATHENA_REQUEST_FAILED` і причини `ATHENA_INVALID_SQL` у запиті шлюзу; `AthenaOptions.IncludeErrorDetails = true` (для розробки) додає причину в повідомлення. Решту повідомлень складає сама бібліотека про запит клієнта: вони називають поле, аргумент, межу чи номер рядка й колонку, але не значення й не імена з Athena, тож не маскуються.
- **`IncludeExceptionDetails` Hot Chocolate** друкує виняток кожної помилки в її `extensions`, зокрема `AthenaQueryException` з повним текстом Athena. Типово він увімкнений лише під зневаджувачем; у робочому середовищі тримайте його вимкненим.
- **Що шлюз повторює сам** ([PERF-01](features/PERF-01-throttling-and-retries.md)). Виклик API, який Athena притримала (`TooManyRequestsException`, `ThrottlingException`), — до `MaxRetries` (3) разів з паузою від `RetryDelay` (500 мс), що подвоюється, з випадковим відхиленням `Jitter` ([PERF-04](features/PERF-04-jitter.md)); потім `ATHENA_THROTTLED`. Запит, який Athena завершила станом `FAILED` з `AthenaError.Retryable`, — перезапуск до `MaxRetries` разів; потім помилка за категорією (`ATHENA_SERVICE_ERROR` чи `ATHENA_QUERY_FAILED`) з `retryable: true`. З політикою викликів ззовні ([PERF-15](features/PERF-15-resilience-policy.md)) повтори викликів API веде її конвеєр, а `MaxRetries`, `RetryDelay` і `Jitter` на них не діють; перезапуск запиту лишається за `MaxRetries`. Нічого іншого шлюз не повторює: відмови політик, таймаути й `ATHENA_REQUEST_FAILED` — ні.
- **Circuit breaker** ([PERF-05](features/PERF-05-circuit-breaker.md)) є лише з `AthenaOptions.CircuitBreaker` (типово `null`). Він бачить запити, які шлюз виконує (`ExecuteAsync` і `StartAsync` в `AthenaQueryRunner`), і не бачить запуску фонових запитів (`StartJobAsync`), опитування й зупинки, читання збережених сторінок, історії та метаданих партицій. Стовпець «Circuit breaker» зведеної таблиці каже, що код значить для кола: `збій` — Athena (або шлях до неї) не відповіла, запит рахується збоєм, `FailureThreshold` (5) збоїв поспіль відкривають коло на `BreakDuration` (30 с); `відповідь` — Athena відповіла, хай і помилкою запиту, і лічильник збоїв починається спочатку; `нейтрально` — запит нічого не каже про Athena (ні збій, ні відповідь); `залежить` — див. розділ коду; `не доходить` — помилка виникає до запуску запиту чи після нього, коло її не бачить; `саме коло` — це помилка кола.
- **Помилки без коду.** Не кожна помилка бібліотеки має код ([ARCH-10](checklist.md) відкритий): понад шістдесят місць коду складають `GraphQLException` лише з текстом. Це перевірка значень, які клієнт передав: аргументи агрегацій (`groupingSets`, `timeBuckets`, `limit`, `percentile`, `by`, `key`), значення операторів фільтра (`does not accept null`, `expects a list`, діапазони частин дати), відносний час, від'ємні `skip` / `take` / `first`, `asOf` разом з `asOfVersion`, `sample` поза (0, 100], сортування за вкладеним об'єктом. Клієнт бачить лише повідомлення; розрізняти такі помилки за кодом не можна. Помилки побудови схеми (хибний `[AthenaRelation]`, `[AthenaArgument]`, `AddAthenaDefaults`) — `SchemaException` Hot Chocolate, вони з'являються під час старту, а не у відповіді клієнтові.
- **Виняток, який бібліотека не переклала.** Помилку, що не є `AmazonAthenaException` (мережа, `HttpRequestException`, клієнтські винятки SDK), виконавець повторно кидає як є, без коду `ATHENA_*`; її текст до клієнта не потрапляє, а Hot Chocolate показує її як `Unexpected Execution Error`. Для circuit breaker це збій, коли виняток (чи його внутрішній виняток) — `HttpRequestException`, `SocketException`, `IOException`, `TimeoutException` або відповідь 5xx.
- **Виняток у коді застосунку** ([DX-02](features/DX-02-exception-types.md)). Поза резолвером (фоновий сервіс, тест) помилку шлюзу кидає `AthenaException`, який успадковує `GraphQLException`: код, група з колонки «Група» таблиці нижче (`AthenaErrorCodes.GroupOf`), `IsTransient` за колонкою «Повторити», `QueryExecutionId`, `RetryAfter`, `ResetsAt` і `Details` (`AthenaQueryException`) читаються з властивостей. За групою обрано підтип: `AthenaFailureException` (збій Athena), `AthenaLimitException` (межа вартості й ресурс шлюзу), `AthenaPolicyException` (відмова політики), `AthenaRequestException` (запит клієнта); решта груп і помилки без коду — сам `AthenaException`. Відповідь клієнтові від цього не змінюється.
- **Де ще видно код.** Запис аудиту ([OBS-02](features/OBS-02-audit.md), [OBS-13](features/OBS-13-audit-of-refusals.md)) має `ErrorCode` і `Message`, причому відмову до запиту аудит теж записує. Подія `QueryCompleted` ([HC-09](features/HC-09-diagnostic-event-listener.md)) несе `ErrorCode` і кількість спроб. Стан довгого запиту `AthenaJobState` ([API-10](features/API-10-long-running-queries.md)) має `ErrorCode` і `Message`. Метрика `athena.query.failures` ([API-24](features/API-24-failure-metrics.md)) ділить збої Athena за `error.category` й `error.type`, а не за кодом шлюзу.

## Зведена таблиця

| Код | Група | Повторити | Circuit breaker | Розширення |
| --- | --- | --- | --- | --- |
| `ATHENA_ARGUMENT_NOT_ALLOWED` | відмова політики | ні, змінити запит | не доходить | — |
| `ATHENA_ARGUMENT_OUT_OF_RANGE` | відмова політики | ні, змінити значення | не доходить | — |
| `ATHENA_AUDIT_FAILED` | аудит | пізніше | не доходить | — |
| `ATHENA_BUSY` | ресурс шлюзу | пізніше, з паузою | нейтрально | — |
| `ATHENA_CIRCUIT_OPEN` | збій Athena | після `retryAfterSeconds` | саме коло | `retryAfterSeconds` |
| `ATHENA_COLUMN_FORBIDDEN` | відмова політики | ні, змінити запит | не доходить | — |
| `ATHENA_DATASET_NOT_AVAILABLE` | відмова політики | ні, обрати інший набір | не доходить | — |
| `ATHENA_FILTER_OPERATOR_DISABLED` | відмова політики | ні, змінити фільтр | не доходить | — |
| `ATHENA_FILTER_TOO_COMPLEX` | відмова політики | ні, спростити фільтр | не доходить | — |
| `ATHENA_FORBIDDEN` | відмова політики | ні | не доходить | — |
| `ATHENA_INVALID_CURSOR` | запит клієнта | ні, почати сторінки спочатку | не доходить | — |
| `ATHENA_INVALID_DISTINCT` | запит клієнта | ні, змінити запит | не доходить | — |
| `ATHENA_INVALID_JOB` | запит клієнта | ні | не доходить | — |
| `ATHENA_INVALID_SORT` | запит клієнта | ні, змінити сортування | не доходить | — |
| `ATHENA_INVALID_SQL` | помилка сервера | ні | не доходить | — |
| `ATHENA_INVALID_VALUE` | дані | ні | не доходить | — |
| `ATHENA_JOB_NOT_FINISHED` | запит клієнта | пізніше, коли запит завершиться | не доходить | `status` |
| `ATHENA_LIMIT_TOO_LARGE` | відмова політики | ні, зменшити `take` | не доходить | — |
| `ATHENA_NAMED_QUERY_CHANGED` | помилка сервера | ні | не доходить | `namedQuery` |
| `ATHENA_NAMED_QUERY_NOT_FOUND` | помилка сервера | ні | не доходить | `namedQuery` |
| `ATHENA_NULL_VALUE` | дані | ні | не доходить | — |
| `ATHENA_OFFSET_TOO_LARGE` | відмова політики | ні, зменшити `skip` | не доходить | — |
| `ATHENA_PARTITION_FILTER_REQUIRED` | відмова політики | ні, додати фільтр | не доходить | — |
| `ATHENA_PARTITIONS_UNSUPPORTED` | запит клієнта | ні | не доходить | — |
| `ATHENA_QUERY_CANCELLED` | збій Athena | ні, запит зупинив хтось інший | залежить | `queryExecutionId`, `errorCategory`, `errorType`, `retryable` |
| `ATHENA_QUERY_FAILED` | збій Athena | за `retryable` | залежить | `queryExecutionId`, `errorCategory`, `errorType`, `retryable` |
| `ATHENA_QUERY_LIMIT_EXCEEDED` | межа вартості | ні, менше запитів | не доходить | — |
| `ATHENA_QUERY_REFUSED` | відмова політики | ні | не доходить | — |
| `ATHENA_QUERY_TIMEOUT` | межа вартості | пізніше або вужчий запит | нейтрально | `queryExecutionId` |
| `ATHENA_QUERY_TOO_LARGE` | межа вартості | ні, вужчий фільтр | не доходить | — |
| `ATHENA_QUOTA_EXCEEDED` | межа вартості | після `resetsAt` | не доходить | `period`, `limitBytes`, `usedBytes`, `resetsAt` |
| `ATHENA_REQUEST_FAILED` | збій Athena | ні | залежить | `awsErrorCode` |
| `ATHENA_RESULT_TOO_LARGE` | межа вартості | ні, менше полів чи рядків | відповідь | `queryExecutionId`, `dataScannedInBytes`, `maxResultBytes` |
| `ATHENA_RESULT_TRUNCATED` | межа вартості | ні, вужчий запит | не доходить | — |
| `ATHENA_RUNTIME_STATISTICS_UNAVAILABLE` | запит клієнта | ні | не доходить | `queryExecutionId` |
| `ATHENA_SCAN_BUDGET_EXCEEDED` | межа вартості | ні, вужчий запит | відповідь | `queryExecutionId`, `dataScannedInBytes`, `estimatedBytes`, `remainingBytes` |
| `ATHENA_SERVICE_ERROR` | збій Athena | так, шлюз уже повторив | збій | `queryExecutionId`, `errorCategory`, `errorType`, `retryable` |
| `ATHENA_SORT_IGNORE_CASE_DISABLED` | відмова політики | ні, змінити сортування | не доходить | — |
| `ATHENA_THROTTLED` | збій Athena | так, з паузою | збій | — |
| `ATHENA_VALUE_OUT_OF_RANGE` | дані | ні | не доходить | — |

Групи: `відмова політики` — шлюз не пустив запит до Athena за правилом сервера; `запит клієнта` — запит чи дескриптор не годиться; `помилка сервера` — причина в коді чи налаштуваннях сервера; `межа вартості` — вичерпано межу вартості, часу чи пам'яті; `збій Athena` — не вдалося виконати запит в Athena чи з нею зв'язатися; `дані` — значення з таблиці не читається в тип властивості; `ресурс шлюзу` — шлюз не має місця; `аудит` — не вдалося записати запис про доступ.

## Довідник кодів

### ATHENA_ARGUMENT_NOT_ALLOWED

- **Що означає.** Аргумент поля, директива `@athena` або поєднання полів, яких сервер у цьому місці не дозволяє.
- **Коли виникає.** Аргумент є в схемі, а політика аргументів поля, сутності чи сервера його вимкнула: `skip`, `take`, `distinct`, `asOf`, `asOfVersion`, `sample`, `maxAge`, `fullScan` («The argument `x` is not allowed here.»); `asOfVersion`, поки час `asOf` обмежено, бо знімок не має часу ([SRC-26](features/SRC-26-client-argument-policy.md), [PERF-09](features/PERF-09-max-age-argument.md), [GQL-26](features/GQL-26-full-scan-consent.md), [MIX-12](features/MIX-12-full-scan-defaults.md)). `@athena(explain: true)` чи `dryRun: true`, коли `AddAthenaExplain` не дав запиту доступу (так за замовчуванням), і `dryRun` для потоків, фонових запитів і сторінок збереженого результату ([GQL-14](features/GQL-14-explain-and-dry-run.md)). `@athena(priority:)` клас, який клієнт не вибирає, або терміновіший за призначений сервером ([PERF-14](features/PERF-14-priority-classes.md)). Те саме поле двічі з різними аргументами в одному запиті (обчислювана колонка з аргументами, зріз масиву) і зріз замаскованої колонки ([SRC-14](features/SRC-14-expression-arguments.md), [FLT-10](features/FLT-10-array-arguments.md)). Курсорні сторінки з сортуванням за колонкою пов'язаного рядка й сортування за зв'язком, який не читається разом із рядками ([SRC-13](features/SRC-13-sort-by-related-column.md)).
- **Що бачить клієнт.** Повідомлення, що називає аргумент чи поле; розширень немає; не маскується. До Athena нічого не йде.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Прибрати аргумент або змінити поєднання.
- **Що перевірити оператору.** `AthenaOptions.Arguments` і шари сутності й поля (`AllowAsOf`, `AllowSample`, `AllowMaxAge`, `AllowFullScan` та інші), `AddAthenaExplain`, `ClientSelectable` класів `PriorityClasses`.

### ATHENA_ARGUMENT_OUT_OF_RANGE

- **Що означає.** Значення аргументу чи директиви виходить за межі, які задав сервер або схема.
- **Коли виникає.** `asOf` (аргумент поля чи `@athena(asOf:)`) раніше за `MinAsOf` або старший за `MaxAsOfAge`; `sample` менший за `MinSample` чи більший за `MaxSample`; `maxAge` від'ємний чи менший за `MinMaxAge`; аргумент обчислюваної колонки поза `Min`, `Max` чи `MaxLength` ([SRC-14](features/SRC-14-expression-arguments.md)); значення `@athena(timeout:)`, `maxScannedBytes:`, `maxQueries:` менше 1 і `maxAge:` менше 0 ([GQL-25](features/GQL-25-request-directive.md)); `@athena(priority:)` називає клас, якого немає ([PERF-14](features/PERF-14-priority-classes.md)). Межі: [SRC-26](features/SRC-26-client-argument-policy.md), [PERF-09](features/PERF-09-max-age-argument.md), [SRC-17](features/SRC-17-consistent-read.md). `sample` поза (0, 100] коду не має, див. «Помилки без коду».
- **Що бачить клієнт.** Повідомлення з межею; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Взяти значення з дозволеного діапазону.
- **Що перевірити оператору.** `AthenaArgumentPolicy` (`MinAsOf`, `MaxAsOfAge`, `MinSample`, `MaxSample`, `MinMaxAge`) на тому шарі, де клієнт отримав помилку.

### ATHENA_AUDIT_FAILED

- **Що означає.** Запит виконано, але запису про нього в аудиті немає, а сервер не дозволяє віддавати дані без запису.
- **Коли виникає.** Зареєстровано приймач аудиту (`AddAthenaAudit`), `AthenaOptions.AuditFailureMode = Fail` (типово `Ignore`), і приймач кинув виняток або не відповів за `AuditTimeout` (5 с). Запит уже виконано й оплачено. На відмову, яка сама вже є помилкою запиту, збій аудиту нічого не міняє: клієнт бачить свою помилку ([OBS-02](features/OBS-02-audit.md), [OBS-13](features/OBS-13-audit-of-refusals.md)).
- **Що бачить клієнт.** «The query could not be recorded in the audit log, so its result is withheld.»; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить. Повторювати варто тоді, коли приймач аудиту знову працює.
- **Що робити клієнтові.** Повторити пізніше.
- **Що перевірити оператору.** Приймач аудиту, його журнал помилок і шлюзовий журнал (`Warning`: «The audit sink … did not record the entry of Athena query …»), `AuditTimeout`, `AuditFailureMode`.

### ATHENA_BUSY

- **Що означає.** Шлюз не взяв запит: усі місця для запитів до Athena зайняті, а черга повна або місця не дочекалися.
- **Коли виникає.** Усі `MaxConcurrentQueries` (10) місць зайняті, ліміт суб'єкта (`MaxConcurrentQueriesPerPrincipal`, `PrincipalConcurrency`) чи ліміт класу пріоритету не дає місця, і в черзі вже `MaxQueuedQueries` (100) запитів («N queries are already waiting.»); або місце не звільнилося за `QueueTimeout` (30 с) («No query slot became free within …»). Якщо раніше вийшов загальний строк запиту (`TotalTimeout`, `@athena(timeout:)`), помилка інша: `ATHENA_QUERY_TIMEOUT` ([BUG-12](features/BUG-12-total-timeout.md)).
- **Що бачить клієнт.** «The gateway is busy, try again later.» і причина; розширень немає; не маскується. Запит до Athena не пішов, нічого не сплачено.
- **Повтор і circuit breaker.** Шлюз не повторює. Для кола нейтрально: запит нічого не каже про Athena, а місце проби, якщо воно було, звільняється.
- **Що робити клієнтові.** Повторити пізніше з паузою й випадковим відхиленням.
- **Що перевірити оператору.** Метрики `athena.queries.waiting` і `athena.queue.duration` (тег `entered=false`); відмова `ATHENA_BUSY` у `athena.queries` не рахується. `MaxConcurrentQueries`, `MaxQueuedQueries`, `QueueTimeout`; чи один суб'єкт не займає всі місця ([TEN-06](features/TEN-06-fair-concurrency.md)); чи звіти не витісняють інтерактивні запити ([PERF-14](features/PERF-14-priority-classes.md)); чи не уповільнила запити сама Athena.
- **Докладніше.** [PERF-03](features/PERF-03-bounded-queue.md), [COST-23](features/COST-23-default-cost-limits.md).

### ATHENA_CIRCUIT_OPEN

- **Що означає.** Circuit breaker шлюзу не пускає нові запити до Athena, бо вона кілька разів поспіль не відповіла.
- **Коли виникає.** Лише з `AthenaOptions.CircuitBreaker` (типово `null`). Після `FailureThreshold` (5) запитів поспіль, що впали з вини Athena (див. `збій` вище: `ATHENA_THROTTLED`, `ATHENA_SERVICE_ERROR`, `retryable` після вичерпаних перезапусків, `InternalServerException` і відповіді 5xx, розірване з'єднання), коло відкривається на `BreakDuration` (30 с). Запит відхиляється одразу: не стає в чергу шлюзу й не доходить до Athena. Коли строк минув, один запит іде як проба, решту до її завершення відхиляє те саме коло.
- **Що бачить клієнт.** «Athena is not answering, the gateway does not send queries to it for a while. Try again later.»; `retryAfterSeconds` — скільки секунд лишилося до проби, ціле, округлене вгору. Поки йде проба, розширення немає. Не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює. Відповіді з кешу шлюзу віддаються й при відкритому колі.
- **Що робити клієнтові.** Повторити не раніше, ніж за `retryAfterSeconds`.
- **Що перевірити оператору.** Чому Athena не відповідає: метрики `athena.api.throttled`, `athena.query.failures`, помилки `ATHENA_THROTTLED` і `ATHENA_SERVICE_ERROR`. Подія `CircuitStateChanged`, журнал (`Warning`: «The Athena circuit opened after N failed queries in a row …»), метрика `athena.queries` з `outcome=rejected`. Стану кола в `AthenaHealthCheck` немає ([PERF-05](features/PERF-05-circuit-breaker.md)).

### ATHENA_COLUMN_FORBIDDEN

- **Що означає.** Запит використовує колонку так, як цьому користувачеві не можна, або не може обійтися без колонки, яка йому закрита.
- **Коли виникає.** `IAthenaColumnAuthorizer` забороняє колонці `Select`, `Filter`, `Sort`, `Group` чи `Aggregate` («The field `x` must not be used here.»); жодна колонка сутності не дозволена («None of the fields of `T` may be read.»); колонка, за якою шлюз знаходить рядки (ключ зв'язку, ключ сторінок, ключ групи, ключ пакетного читання, дискримінатор підтипів), замаскована, і шлюз не може шукати за нею, не віддавши справжнє значення («… which it is loaded by, is masked») ([SEC-04](features/SEC-04-column-authorization.md), [SEC-10](features/SEC-10-column-masking.md), [SEC-15](features/SEC-15-computed-column-access.md), [BUG-31](features/BUG-31-fallback-column-authorization.md)). Запит, який створює `IAthenaQueryFactory`, закриту колонку не відхиляє, а лишає поза `SELECT`; помилку дає лише сутність, жодну колонку якої читати не можна ([SEC-17](features/SEC-17-column-authorization-in-factory-queries.md)).
- **Що бачить клієнт.** Повідомлення з ім'ям поля, без значення; розширень немає; не маскується. До Athena нічого не йде, аудит записує відмову ([OBS-13](features/OBS-13-audit-of-refusals.md)).
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Прибрати поле з вибірки, фільтра, сортування чи групування або звернутися з правами, які його дозволяють.
- **Що перевірити оператору.** `IAthenaColumnAuthorizer`, маски `AthenaColumnMask`, чи ключі зв'язків і сторінок не замасковані.

### ATHENA_DATASET_NOT_AVAILABLE

- **Що означає.** Таблиця з набору таблиць ([TEN-05](features/TEN-05-table-sets.md)) цьому запиту недоступна.
- **Коли виникає.** `IAthenaTables.Select` чи `context.AthenaDataset("набір")`: у наборі немає такого ключа, таблиця закрита для суб'єкта правилом `access`, або для запиту немає таблиці (суб'єкт без власної таблиці, а в наборі немає `Default`). Відповідь однакова в усіх трьох випадках навмисно: клієнт не має дізнатися, які ключі й таблиці існують.
- **Що бачить клієнт.** «The data set is not available.»; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Обрати інший `dataset` або не вказувати його.
- **Що перевірити оператору.** `AddAthenaTableSet` (ключі, `Default`, `ForPrincipal`, правила доступу) і чи суб'єкт запиту визначено (`AddAthenaPrincipal`).

### ATHENA_FILTER_OPERATOR_DISABLED

- **Що означає.** Фільтр використовує оператор, який сервер вимкнув для цього місця.
- **Коли виникає.** Оператор вимкнено політикою `FilterOperators[ім'я] = false` на глобальному шарі, сутності, полі, операції чи користувачеві («The operator `x` is not available here.») ([FLT-23](features/FLT-23-disable-filter-operators.md)). Також фільтр за пов'язаними рядками там, де підзапитові немає місця: усередині умови іншого зв'язку чи в умові агрегатної функції («The filter by the relation `x` is not available here.») ([SRC-08](features/SRC-08-filter-by-related-rows.md)).
- **Що бачить клієнт.** Повідомлення з іменем оператора; розширень немає; не маскується. Що саме сервер заборонив для інших полів, клієнт не бачить.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Прибрати оператор з фільтра.
- **Що перевірити оператору.** `AthenaOptions.FilterOperators`, `[AthenaSettings(DisabledFilterOperators = …)]`, шар користувача; оператор, прибраний зі схеми (`AddAthenaFiltering(disabledOperators: …)`), дає помилку перевірки Hot Chocolate, а не цей код.

### ATHENA_FILTER_TOO_COMPLEX

- **Що означає.** `where` (чи `having` агрегації) більший за межі `AthenaOptions.FilterLimits`.
- **Коли виникає.** Умов більше `MaxPredicates` (100); `and` / `or` / `some` / `all` / `none` вкладені глибше за `MaxDepth` (8); список `in` / `nin` довший за `MaxListSize` (1000); текст `contains`, `startsWith`, `endsWith`, `matches` довший за `MaxPatternLength` (256); умов за пов'язаними таблицями більше `MaxRelationFilters` (4), а при нулі такий фільтр узагалі вимкнено («A filter by a related table is not available here.») ([SEC-05](features/SEC-05-filter-complexity-limits.md), [SRC-08](features/SRC-08-filter-by-related-rows.md)).
- **Що бачить клієнт.** Повідомлення з межею й числом; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Спростити фільтр; довгий список значень замінити умовою.
- **Що перевірити оператору.** `FilterLimits` глобально, `[AthenaFilterLimits]` на полі, шари налаштувань сутності й користувача.

### ATHENA_FORBIDDEN

- **Що означає.** Мутацію керування кешем шлюзу відхилено правилом сервера.
- **Коли виникає.** Мутація `invalidateAthenaTable` чи `clearAthenaCache`, які додає `AddAthenaCacheAdmin(allow)`, а `allow` для цього запиту повернув `false` («The cache of the gateway may not be invalidated by this request.») ([PERF-11](features/PERF-11-cache-invalidation.md)). Код не стосується запитів до Athena: він про керування кешем шлюзу.
- **Що бачить клієнт.** Повідомлення; розширень немає; не маскується. До кешу виклик не доходить.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Звернутися з роллю, якій сервер дозволив керувати кешем.
- **Що перевірити оператору.** Правило в `AddAthenaCacheAdmin` і те, хто його проходить.

### ATHENA_INVALID_CURSOR

- **Що означає.** Курсор, дескриптор сторінок чи поєднання `first` / `after` / `last` / `before` не годиться для цього запиту.
- **Коли виникає.** Курсор не читається: підпис хибний (інший ключ, змінений курсор) або він виданий для іншого сортування, фільтра, суб'єкта чи призначення («The cursor is not valid for this query.») ([SEC-08](features/SEC-08-signed-cursors.md), [SEC-13](features/SEC-13-cursor-encryption.md), [SEC-18](features/SEC-18-cursor-key-rotation.md)). `first` / `after` разом з `last` / `before`. `last` / `before` у полі, що читається лише вперед (сторінки збереженого результату, [API-04](features/API-04-stored-result-paging.md)). Курсор збереженого результату старший за `StoredResultLifetime` (15 хв) («The cursor has expired.») або Athena вже не має результату: його видалено з S3, запит невідомий, токен не прийнято («The result this cursor points to is no longer available.»). Сторінки впорядковано за колонкою з NaN чи нескінченністю, які в неї замінюються значенням за замовчуванням ([BUG-30](features/BUG-30-cursor-paging-over-nan.md)). Курсор зі знімком там, де `SnapshotCursors` вимкнено, і навпаки ([MIX-06](features/MIX-06-snapshot-cursors.md)); курсор, виданий з типовою умовою, а запит з `fullScan: true` ([MIX-12](features/MIX-12-full-scan-defaults.md)). Те саме для дескрипторів довгих запитів — `ATHENA_INVALID_JOB`.
- **Що бачить клієнт.** Повідомлення з причиною; розширень немає; не маскується; причину відмови читання збереженого результату шлюз пише лише в журнал.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Почати сторінки з першої, без `after`; не міняти `where`, `order` і набір полів між сторінками.
- **Що перевірити оператору.** Чи `CursorSigningKey` однаковий на всіх екземплярах і переживає перезапуск, чи ключ міняли через `PreviousCursorSigningKeys`, `StoredResultLifetime`, строк життя результатів у S3. Див. «Помилки курсорів після перезапуску».
- **Докладніше.** [GQL-05](features/GQL-05-cursor-paging.md), [GQL-08](features/GQL-08-backward-cursor-paging.md).

### ATHENA_INVALID_DISTINCT

- **Що означає.** `distinct` не можна виконати з тим, що клієнт вибрав чи як відсортував.
- **Коли виникає.** З `distinct` вибрано поле, яке обчислюється на сервері, а колонки, які воно читає, не оголошено; сортування за невибраним полем чи за полем рядка; сервер сортує за полем, якого немає у вибірці; сторінки різних рядків за тим, що не може бути частиною курсора (масив, об'єкт, двійкове значення, поле лише підтипу); `distinct` у з'єднанні пов'язаних рядків ([BUG-09](features/BUG-09-cursor-paging-over-distinct.md), [BUG-10](features/BUG-10-distinct-with-resolver-fields.md), [BUG-11](features/BUG-11-distinct-sorting.md), [GQL-16](features/GQL-16-server-sort-order.md), [GQL-10](features/GQL-10-interfaces-and-unions.md)).
- **Що бачить клієнт.** Повідомлення, що називає поле; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Вибрати поле, за яким сортують, або прибрати його з `order`, або відмовитися від `distinct`.
- **Що перевірити оператору.** `ForcedOrder` і `DefaultOrder` сервера: з `distinct` їхні поля мають бути у вибірці.

### ATHENA_INVALID_JOB

- **Що означає.** Дескриптор довгого запиту хибний або виданий не цьому суб'єктові.
- **Коли виникає.** Методи `IAthenaJobs` (`GetStateAsync`, `CancelAsync`, `ReadAsync`), яких викликає ваш резолвер: підпис дескриптора не збігається, дескриптор видано іншому суб'єктові, відрізаний чи складений клієнтом ([API-10](features/API-10-long-running-queries.md)).
- **Що бачить клієнт.** «The handle is not valid.»; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Запустити запит заново й користуватися отриманим дескриптором.
- **Що перевірити оператору.** `CursorSigningKey` (дескриптор підписано тим самим ключем, що й курсори, тож заміна ключа без `PreviousCursorSigningKeys` обриває й дескриптори) і чи суб'єкт запиту той самий, що в запуску.

### ATHENA_INVALID_SORT

- **Що означає.** Клієнт обрав значення сортування, яке не можна застосувати до цього поля.
- **Коли виникає.** Значення з `IGNORE_CASE` (`ASC_IGNORE_CASE`, `DESC_IGNORE_CASE` і чотири з `NULLS_FIRST` чи `NULLS_LAST`) над полем, що не є текстом: число, дата, не текстове поле `row` ([FLT-20](features/FLT-20-ignore-case-sorting.md)). Запиту до Athena немає.
- **Що бачить клієнт.** «`age` is not text: only text can be sorted ignoring case.»; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Обрати `ASC` чи `DESC` (з `NULLS_*`, якщо треба), без `IGNORE_CASE`, або інше, текстове, поле.
- **Що перевірити оператору.** Нічого: це помилка запиту. Порядок сервера (`DefaultOrder`, `ForcedOrder`) з `IGNORE CASE` над не текстом помилкою клієнта не є: це помилка налаштування сервера, `InvalidOperationException`.

### ATHENA_INVALID_SQL

- **Що означає.** SQL, який склав шлюз (чи сервер у своїх виразах), не пройшов перевірку перед відправленням. Причина зазвичай у коді чи налаштуваннях сервера, а не в запиті клієнта.
- **Коли виникає.** SQL не розбирається («The generated Presto SQL is not valid (рядок:символ): …»), це не один запит `SELECT` («Only queries are allowed.», «… only a single statement is allowed.») ([SEC-01](features/SEC-01-sql-injection-protection.md)), або він читає чужу таблицю, табличну функцію чи викликає заборонену функцію — `AthenaOptions.SqlSources` ([SEC-11](features/SEC-11-sql-source-check.md)). Джерелами хибного SQL стають вирази сервера: `[AthenaExpression]`, SQL маски, `FromSql` і вибірка як джерело ([SRC-11](features/SRC-11-select-as-source.md)), власний візитор. Вираз, який шлюз не зміг розібрати, щоб знайти колонки, які він читає ([SEC-15](features/SEC-15-computed-column-access.md)), теж дає цей код («Unexpected `x` at 1:5.»). Текст named query, який не є одним запитом `SELECT`, містить `?` чи читає таблицю, якої оголошення не назвало ([API-27](features/API-27-named-queries.md)), теж дає цей код; тоді в помилки є розширення `namedQuery`, а причину бачить лише журнал і `IncludeErrorDetails`.
- **Що бачить клієнт.** Типово «The generated SQL was refused before it reached Athena.»; з `IncludeErrorDetails` — причина (імена таблиць, функцій, позиція). Причина лежить у винятку помилки (`AthenaQueryException`); окремо бібліотека її в журнал не пише: підключіть фільтр помилок Hot Chocolate чи слухача діагностики. Помилку розбору виразу, яка виникла поза перевіркою перед відправленням, не маскує нічого.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить. До Athena нічого не йде.
- **Що робити клієнтові.** Нічого: звернутися до власника шлюзу, назвавши операцію й час.
- **Що перевірити оператору.** Вирази й маски, які ви написали (`[AthenaExpression]`, власні маски `AthenaColumnMask`), `SqlSources.AllowedTables`, `AllowedFunctions`, `DeniedFunctions`; у розробці — `IncludeErrorDetails = true`.

### ATHENA_INVALID_VALUE

- **Що означає.** Значення з Athena не читається в тип властивості, або сервер передав шлюзові хибне значення.
- **Коли виникає.** Значення колонки не вдається перетворити на тип властивості («The value of `x` in row N cannot be read as T.»); `NaN` чи нескінченність у типі `Float`, який їх не несе (`NonFiniteNumberHandling = Error`); значення переліку, якого немає ([BUG-05](features/BUG-05-invalid-values.md), [BUG-07](features/BUG-07-nan-and-infinity.md), [BUG-08](features/BUG-08-enum-storage.md), [BUG-15](features/BUG-15-dates-beyond-dotnet-range.md), [TYPE-01](features/TYPE-01-scalar-types.md)). Поза рядками результату: виклик `IAthenaPartitions` для таблиці без бази й мутація `invalidateAthenaTable` з порожньою назвою таблиці ([COST-12](features/COST-12-partition-metadata.md), [PERF-11](features/PERF-11-cache-invalidation.md)).
- **Що бачить клієнт.** Повідомлення, що називає колонку, тип і номер рядка, без самого значення (воно може бути персональним); розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить (запит Athena вже закінчився вдало й оплачений).
- **Що робити клієнтові.** Не вибирати це поле чи відфільтрувати такі рядки; виправити не може.
- **Що перевірити оператору.** Тип властивості проти типу колонки (`AddAthenaTableCheck` покаже розбіжність під час старту, [API-07](features/API-07-table-check-at-startup.md)); `InvalidValueHandling = UseNull` і `NonFiniteNumberHandling` для м'якшої поведінки (кожна заміна рахується метрикою `athena.values.replaced`).

### ATHENA_JOB_NOT_FINISHED

- **Що означає.** Рядки довгого запиту просять до того, як він успішно завершився.
- **Коли виникає.** `IAthenaJobs.ReadAsync` для першої сторінки, поки запит в Athena `Queued`, `Running`, `Failed` чи `Cancelled` («The query has not succeeded, it is X.») ([API-10](features/API-10-long-running-queries.md)).
- **Що бачить клієнт.** Повідомлення і `status` — стан запиту (`Queued`, `Running`, `Failed`, `Cancelled`); не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Питати стан дескриптора, поки не буде `Succeeded`; при `Failed` чи `Cancelled` запустити запит заново.
- **Що перевірити оператору.** Для `Failed` — причину в `AthenaJobState.ErrorCode` і `Message` і в журналі.

### ATHENA_LIMIT_TOO_LARGE

- **Що означає.** Клієнт попросив більше рядків, ніж дозволяє `MaxLimit`, а сервер вирішив відмовляти, а не зрізати.
- **Коли виникає.** `take`, `first` чи `last` більший за `MaxLimit` (1000), коли `TakeOverLimit = Refuse` (типово `Clamp`: тоді число мовчки зменшується) або клієнт просить відмову сам директивою `@athena(strict: true)` ([COST-22](features/COST-22-limit-overflow-policy.md), [COST-01](features/COST-01-row-limit.md)).
- **Що бачить клієнт.** «`take` must not exceed N: the server returns at most N rows per query. Read the rest page by page.»; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Попросити не більше `MaxLimit` і читати решту сторінками.
- **Що перевірити оператору.** `MaxLimit`, `TakeOverLimit` (глобально, на сутності, полі, користувачеві); чи `MaxPageSize` Hot Chocolate не більший за `MaxLimit` ([HC-01](features/HC-01-settings-consistency-check.md)).

### ATHENA_NAMED_QUERY_CHANGED

- **Що означає.** Named query Athena має текст, якого сервер не затвердив.
- **Коли виникає.** Оголошення named query (`AddAthenaNamedQuery`) назвало `Sha256`, а SHA-256 тексту, який зберігає Athena, серед них немає: текст змінили в Athena, відколи сервер його затвердив ([API-27](features/API-27-named-queries.md)). Запит не виконується й нічого не читає.
- **Що бачить клієнт.** «The named query "x" has a text the server did not approve.»; розширення `namedQuery` з іменем оголошення; хеш і причину — лише з `IncludeErrorDetails` і в журналі (`Warning`); не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Нічого: звернутися до власника шлюзу, назвавши поле й час.
- **Що перевірити оператору.** Хто змінив named query в Athena і чи зміна правильна; якщо так, додати новий хеш до `Sha256` оголошення (запис журналу має його), якщо ні, повернути текст. Відмову, як і текст, шлюз тримає `NamedQueryCacheTime` (типово 5 хвилин, `CacheTime` оголошення): після виправлення зачекати чи поставити нуль.

### ATHENA_NAMED_QUERY_NOT_FOUND

- **Що означає.** Named query, який оголосив сервер, не знайдено або не можна однозначно вибрати.
- **Коли виникає.** За `Id` чи `Name` оголошення (`AddAthenaNamedQuery`) у workgroup нічого немає; кілька named query мають одне ім'я (оголосіть потрібний за `Id`); named query збережено в іншому workgroup, ніж названо в оголошенні ([API-27](features/API-27-named-queries.md)). Запит не виконується.
- **Що бачить клієнт.** «The named query "x" was not found.»; розширення `namedQuery` з іменем оголошення; причину (який workgroup, скільки збігів) — лише з `IncludeErrorDetails` і в журналі (`Warning`); не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Нічого: звернутися до власника шлюзу, назвавши поле й час.
- **Що перевірити оператору.** `Id`, `Name` і `WorkGroup` оголошення проти того, що є в консолі Athena (named query, видалений і створений знову, має інший `Id`); права ролі шлюзу на `GetNamedQuery`, `ListNamedQueries` і `BatchGetNamedQuery`.

### ATHENA_NULL_VALUE

- **Що означає.** Колонка повернула `NULL`, а властивість не приймає `null`.
- **Коли виникає.** `NullHandling = Error` (типово) і значення `NULL` у колонці, яку відображено на властивість без `?` чи на параметр конструктора, що не приймає `null` («The column `x` is NULL in row N, but the property … does not accept null.») ([BUG-04](features/BUG-04-null-in-non-null-fields.md), [BUG-05](features/BUG-05-invalid-values.md), [TYPE-08](features/TYPE-08-records-and-constructors.md)).
- **Що бачить клієнт.** Повідомлення з колонкою, властивістю й номером рядка; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Не вибирати це поле чи відфільтрувати рядки з `NULL`.
- **Що перевірити оператору.** Зробити властивість допускаючою `null` або задати `NullHandling = UseDefault` (глобально, на сутності чи колонці).

### ATHENA_OFFSET_TOO_LARGE

- **Що означає.** `skip` більший за `MaxOffset`: пропущені рядки Athena однаково читає й оплачує.
- **Коли виникає.** `skip` більший за `MaxOffset` (10 000), коли `SkipOverLimit = Refuse` (типово) або діє `@athena(strict: true)` ([COST-03](features/COST-03-offset-limit.md), [COST-22](features/COST-22-limit-overflow-policy.md)).
- **Що бачить клієнт.** «`skip` must not exceed N: the rows that are skipped are still read and paid for. Use cursor paging or a narrower filter to reach rows this deep.»; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Перейти на курсорні сторінки (`first` / `after`) або звузити фільтр.
- **Що перевірити оператору.** `MaxOffset` (`null` знімає межу), `SkipOverLimit`.

### ATHENA_PARTITION_FILTER_REQUIRED

- **Що означає.** Запит не обмежує партиційну колонку таблиці і прочитав би її всю; Athena бере гроші за кожен просканований байт.
- **Коли виникає.** У сутності є `[AthenaPartition]`, `RequirePartitionFilter` увімкнено (типово), а `where` не обмежує жодну партиційну колонку умовою, що звужує сканування (`eq`, `in`, `gt`, `gte`, `lt`, `lte`, `startsWith` на верхньому рівні чи в `and`; умова в `or` чи заперечення не рахується). Суворіші правила: обов'язкові колонки, лише рівність, усі колонки (`RequireAllPartitionFilters`, [COST-06](features/COST-06-partition-column-policy.md)); діапазон з обох боків і не ширший за межу ([COST-07](features/COST-07-partition-range-width.md)); колонка розкладена на відра. Те саме для запитів до пов'язаних таблиць, пакетів, агрегацій і умов за зв'язками ([COST-10](features/COST-10-relation-partition-pushdown.md), [SRC-08](features/SRC-08-filter-by-related-rows.md)) ([COST-02](features/COST-02-partition-filter-guard.md), [COST-09](features/COST-09-iceberg-hidden-partitioning.md)).
- **Що бачить клієнт.** Повідомлення називає колонки, які треба обмежити, і чому наявна умова не рахується; коли в поля є `fullScan`, радить `fullScan: true`; розширень немає; не маскується. До Athena нічого не йде, аудит записує відмову.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Додати до `where` умову на партиційну колонку; якщо повне сканування потрібне навмисно й сервер це дозволив, передати `fullScan: true` ([GQL-26](features/GQL-26-full-scan-consent.md)).
- **Що перевірити оператору.** Атрибут `[AthenaPartition]` на колонках, `RequirePartitionFilter`, `RequireAllPartitionFilters`, `RequireBoundedPartitionRanges`, типові умови `WhereByDefault` ([GQL-13](features/GQL-13-default-filter.md)) і те, чи `AllowFullScan` на цьому полі свідомий; схема показує контракт партицій ([GQL-12](features/GQL-12-partition-contract-in-the-schema.md)).

### ATHENA_PARTITIONS_UNSUPPORTED

- **Що означає.** Перелік партицій таблиці Iceberg неможливий: їх приховано, а колонок партицій у таблиці немає.
- **Коли виникає.** `IAthenaPartitions.ListAsync` для таблиці Iceberg ([COST-12](features/COST-12-partition-metadata.md)).
- **Що бачить клієнт.** Повідомлення; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Нічого: для Iceberg переліку партицій немає.
- **Що перевірити оператору.** Що резолвер, який викликає `ListAsync`, не підключено до таблиці Iceberg.

### ATHENA_QUERY_CANCELLED

- **Що означає.** Athena повідомила, що запит у стані `CANCELLED`: його зупинено не шлюзом.
- **Коли виникає.** `GetQueryExecution` повертає `CANCELLED`. Зупинки самого шлюзу (бюджет, таймаут, клієнт пішов) дають свої коди чи скасування, а не цей. Шлюз перезапускає такий запит, лише коли Athena позначила помилку як `Retryable` ([API-01](features/API-01-query-lifecycle.md), [SEC-14](features/SEC-14-client-error-policy.md)).
- **Що бачить клієнт.** «The Athena query was cancelled.» (з `IncludeErrorDetails` — і причина); розширення `queryExecutionId`, а коли Athena їх дала, `errorCategory`, `errorType`, `retryable`.
- **Повтор і circuit breaker.** Шлюз перезапускає такий запит, лише коли Athena позначила помилку `retryable: true`. Для кола залежить: зазвичай це відповідь (Athena працює), а `retryable: true` після вичерпаних перезапусків — збій.
- **Що робити клієнтові.** Повторити запит; якщо повторюється, звернутися до оператора з `queryExecutionId`.
- **Що перевірити оператору.** Хто зупинив запит (консоль Athena, CLI, інший процес): `StateChangeReason` у журналі (`Warning`: «Athena query … was cancelled: …»).

### ATHENA_QUERY_FAILED

- **Що означає.** Athena завершила запит станом `FAILED`, і це не помилка самого сервісу.
- **Коли виникає.** Стан `FAILED` з категорією помилки 2 (запит чи дані: синтаксис, відсутня таблиця, права на S3 чи каталог, помилка функції), 3 або невідомою. Для помилки з `retryable: true` шлюз спершу перезапускає запит до `MaxRetries` разів, і цей код означає, що перезапуски вичерпано ([SEC-14](features/SEC-14-client-error-policy.md), [API-01](features/API-01-query-lifecycle.md), [PERF-01](features/PERF-01-throttling-and-retries.md)).
- **Що бачить клієнт.** «The Athena query failed.» без причини (причина лише з `IncludeErrorDetails`); розширення `queryExecutionId`, `errorCategory` (`SYSTEM`, `USER`, `OTHER`), `errorType` (число з довідника помилок Athena), `retryable`: ті, які Athena дала. Причина лежить у журналі (`Warning`: «Athena query … failed: … (category …, type …)») і в `AthenaQueryException`.
- **Повтор і circuit breaker.** Шлюз повторює лише `retryable`. Для кола залежить: після вичерпаних перезапусків `retryable: true` — збій, будь-яка інша — відповідь.
- **Що робити клієнтові.** Якщо `retryable: true`, повторити пізніше; інакше змінити запит чи звернутися до оператора з `queryExecutionId`.
- **Що перевірити оператору.** Запит у консолі Athena за `queryExecutionId` і причину в журналі; права IAM, S3 і каталогу; метрика `athena.query.failures` за `error.category` й `error.type`; `errorType` на живій Athena не зіставлено з причинами, розрізняйте його у фільтрі помилок.

### ATHENA_QUERY_LIMIT_EXCEEDED

- **Що означає.** GraphQL-запит породжує більше запитів до Athena, ніж дозволено.
- **Коли виникає.** Кожен запит Athena GraphQL-запиту проходить перевірку до старту: понад `MaxQueriesPerRequest` (20) або `@athena(maxQueries:)` клієнта (менше з двох) наступний запит не стартує («The request may not run more than N Athena queries.») ([COST-05](features/COST-05-query-count-limit.md), [GQL-25](features/GQL-25-request-directive.md), [BUG-35](features/BUG-35-factory-limits-per-field.md)).
- **Що бачить клієнт.** Повідомлення з числом; розширень немає; не маскується. Уже виконані запити цього GraphQL-запиту оплачено.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Розбити запит на кілька або вибрати менше полів і зв'язків.
- **Що перевірити оператору.** `MaxQueriesPerRequest` (`null` знімає межу), скільки запитів Athena дає один GraphQL-запит (аліаси, зв'язки, `totalCount`); пакетні читання за ключем й агрегації зв'язків їх зменшують ([HC-08](features/HC-08-by-key-batching.md), [MIX-03](features/MIX-03-relation-aggregates.md)).

### ATHENA_QUERY_REFUSED

- **Що означає.** Останній етап сервера відмовив запиту.
- **Коли виникає.** Код сервера кинув `final.Refuse("…")` у делегаті `AddAthenaFinalQuery` чи в `IAthenaQueryInterceptor.ApplyFinal` ([HC-17](features/HC-17-final-query-stage.md)).
- **Що бачить клієнт.** Повідомлення, яке написав сервер: воно не повинно називати нічого, чого клієнт не має знати; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Те, що каже повідомлення сервера.
- **Що перевірити оператору.** Правило етапу: яка умова кинула відмову.

### ATHENA_QUERY_TIMEOUT

- **Що означає.** Запит не вклався в час, який дано йому, його запиту до Athena чи всьому GraphQL-запиту.
- **Коли виникає.** Три різні випадки: (1) один запуск у Athena не завершився за `QueryTimeout` (2 хв): «The Athena query did not finish within …», запит зупинено. (2) Загальний строк запиту, що включає чергу, повтори, перезапуски й читання результату (`TotalTimeout`, типово не заданий; `.WithTimeout(…)`; залишок `@athena(timeout:)`): «The Athena query did not complete within …, waiting and retries included.», запит зупинено, а якщо строк минув у черзі, то до Athena він не пішов ([BUG-12](features/BUG-12-total-timeout.md)). (3) Строк усього GraphQL-запиту вичерпано, ще не стартувавши запит чи під час очікування бюджету сканування: «The Athena queries of the request have used the N s it was given.» ([GQL-25](features/GQL-25-request-directive.md), [COST-13](features/COST-13-scan-budget-reservation.md)).
- **Що бачить клієнт.** Повідомлення з тривалістю; у випадку (1) ще `queryExecutionId`; не маскується. Просканований до зупинки обсяг сплачено.
- **Повтор і circuit breaker.** Шлюз не повторює. Для кола нейтрально: запит не каже, чи Athena жива.
- **Що робити клієнтові.** Звузити запит (фільтр, партиція, менше полів) або повторити пізніше.
- **Що перевірити оператору.** `QueryTimeout`, `TotalTimeout`, `ExecutionTimeout` Hot Chocolate (типово 30 с: якщо він менший за таймаути шлюзу, клієнт бачить таймаут Hot Chocolate, а не цей код, [HC-01](features/HC-01-settings-consistency-check.md)), час у черзі (`athena.queue.duration`), чи сканування запиту не завелике.
- **Докладніше.** [API-01](features/API-01-query-lifecycle.md).

### ATHENA_QUERY_TOO_LARGE

- **Що означає.** Текст SQL довший за те, що приймає Athena (`MaxQueryLength`).
- **Коли виникає.** SQL разом з коментарем атрибуції понад `MaxQueryLength` (262 144 байти UTF-8) і запит неможливо розбити: розбиваються лише запити з серверним `WhereIn(…)`, а список у фільтрі клієнта чи зайвий вираз — ні («The query is N bytes long, Athena accepts M. Narrow the filter or pass fewer values.») ([API-08](features/API-08-query-length-limit.md), [API-23](features/API-23-sql-attribution.md)).
- **Що бачить клієнт.** Повідомлення з довжиною й межею; розширень немає; не маскується. Перевірка йде до черги, у Athena нічого не відправлено.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Скоротити список значень чи звузити фільтр.
- **Що перевірити оператору.** `MaxQueryLength`, довжину коментаря атрибуції, чи довгі списки не збирає ваш код (DataLoader, `WhereIn`) без розбиття.

### ATHENA_QUOTA_EXCEEDED

- **Що означає.** Суб'єкт вичерпав квоту сканування за добу чи місяць.
- **Коли виникає.** Перед стартом запиту сума просканованого суб'єктом за календарну добу (`DailyScanQuota`) чи місяць (`MonthlyScanQuota`) за UTC досягла межі; або запит зупинено під час виконання, бо він сканував більше за залишок квоти («The daily scan quota of N bytes is used up. It resets at …») ([TEN-02](features/TEN-02-scan-quota.md)).
- **Що бачить клієнт.** Повідомлення; розширення `period` (`DAY` чи `MONTH`), `limitBytes`, `usedBytes`, `resetsAt` (UTC, ISO 8601); не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; повторювати до `resetsAt` марно. Перевірка перед стартом до кола не доходить; запит, який зупинено на залишку квоти, коло бачило як `ATHENA_SCAN_BUDGET_EXCEEDED`, тобто як відповідь.
- **Що робити клієнтові.** Чекати `resetsAt` або просити більшу квоту.
- **Що перевірити оператору.** `DailyScanQuota`, `MonthlyScanQuota`, власні квоти `AddAthenaScanQuota`, сховище лічильників (для кількох екземплярів — `AddAthenaDistributedQuotaStore`); якщо сховище недоступне, це `ATHENA_REQUEST_FAILED`. Хто спожив квоту: аудит за суб'єктом.

### ATHENA_REQUEST_FAILED

- **Що означає.** Виклик API Athena відхилено, або шлюз не зміг підготувати виклик.
- **Коли виникає.** Athena відхилила виклик (`AccessDeniedException`, `InvalidRequestException`, невідомий workgroup, стейтмент, якого рушій не приймає), а також `InternalServerException` і відповіді 5xx. Не вдалося створити клієнта Athena для суб'єкта запиту (`AssumeRole`, [TEN-01](features/TEN-01-client-per-principal.md)): «Athena cannot be reached for this request.» Не вдалося прочитати лічильники квоти сканування («The scan quota cannot be checked, try again later.»), коли `AllowQueriesWithoutQuotaStore` вимкнено ([TEN-02](features/TEN-02-scan-quota.md)). Через політику викликів ([PERF-15](features/PERF-15-resilience-policy.md)) тротлінг і таймаут Polly сюди не потрапляють: тротлінг дає `ATHENA_THROTTLED`, винятки Polly виходять як є.
- **Що бачить клієнт.** «Athena rejected the request.» без тексту AWS (текст лише з `IncludeErrorDetails`); розширення `awsErrorCode` (наприклад, `AccessDeniedException`), коли AWS його дав. Причина — в журналі (`Error`: «Athena rejected a request (…)») і в `AthenaQueryException.AwsErrorCode`.
- **Повтор і circuit breaker.** Шлюз не повторює. Для кола залежить: `InternalServerException` і відповіді 5xx — збій, решта відхилень — відповідь (Athena працює, але не прийняла виклик).
- **Що робити клієнтові.** Не повторювати; звернутися до оператора, назвавши час і операцію.
- **Що перевірити оператору.** Права IAM ролі шлюзу чи суб'єкта (`athena:StartQueryExecution`, `athena:GetQueryExecution`, `athena:GetQueryResults`, права на S3 і каталог), назву workgroup (`AthenaOptions.WorkGroup`, `WorkGroupCheck`, [API-06](features/API-06-workgroup-check-at-startup.md)), ліміти API (`ApiRateLimits`, [API-25](features/API-25-api-rate-limit.md)), для суб'єктів — роль і фабрику клієнтів.
- **Докладніше.** [SEC-14](features/SEC-14-client-error-policy.md), [API-09](features/API-09-batch-status-polling.md).

### ATHENA_RESULT_TOO_LARGE

- **Що означає.** Результат запиту більший за пам'ять, яку шлюз дозволяє на один результат.
- **Коли виникає.** Значення, прочитані зі сторінок результату (чи з файлу в S3), перевищили `MaxResultBytes` (100 МіБ; два байти на символ імен і значень): читання зупиняється на сторінці, де межу перевищено. Те саме для сторінки збереженого результату, прочитаної з Athena за глобальною межею ([COST-16](features/COST-16-result-size-limit.md), [API-13](features/API-13-result-from-s3.md)).
- **Що бачить клієнт.** «The result is larger than the N bytes the gateway reads into memory. Select fewer fields or fewer rows.»; розширення `queryExecutionId`, `dataScannedInBytes`, `maxResultBytes`; не маскується. Запит уже виконано й оплачено: просканований обсяг зараховано в бюджет запиту й квоту, а в аудиті запис має статус `Failed`.
- **Повтор і circuit breaker.** Шлюз не повторює; для кола відповідь.
- **Що робити клієнтові.** Вибрати менше полів чи рядків.
- **Що перевірити оператору.** `MaxResultBytes` (`null` знімає), `[AthenaSettings(MaxResultBytes = …)]` для полів з великими документами; які колонки найбільші.

### ATHENA_RESULT_TRUNCATED

- **Що означає.** Результат довший за ліміт, і замість мовчазного обрізання шлюз відмовляє.
- **Коли виникає.** Запит, якому потрібен повний результат (`RequireComplete()`), бере на один рядок більше за ліміт і бачить, що рядок є: пакетні читання зв'язків (`[AthenaRelation]`, DataLoader, `AthenaByKey`), потоки, сторінки пов'язаних рядків усіх батьків разом понад `MaxLimit` («The query returns more than N rows, the result would be incomplete.») ([BUG-17](features/BUG-17-truncated-results.md), [SRC-02](features/SRC-02-declarative-relations.md), [SRC-03](features/SRC-03-rows-per-parent.md), [HC-06](features/HC-06-nested-connections.md), [HC-08](features/HC-08-by-key-batching.md), [API-11](features/API-11-streaming-results.md)).
- **Що бачить клієнт.** Повідомлення з лімітом; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить (запит Athena закінчився вдало).
- **Що робити клієнтові.** Звузити запит, обрати менше батьківських рядків чи читати зв'язок сторінками.
- **Що перевірити оператору.** `MaxLimit`, `MaxPerParent`, `BatchByKey`, розмір пакета зв'язків ([BUG-21](features/BUG-21-relation-batch-window.md)).

### ATHENA_RUNTIME_STATISTICS_UNAVAILABLE

- **Що означає.** Athena не має статистики виконання цього запиту.
- **Коли виникає.** `IAthenaHistory.GetRuntimeStatisticsAsync`: запит ще не завершився, не мав етапів або надто старий, і Athena відповіла `InvalidRequestException` ([API-16](features/API-16-query-history.md)).
- **Що бачить клієнт.** «Athena has no runtime statistics for this query: it has not finished, has no stages or is too old.»; розширення `queryExecutionId`; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Спитати про завершений запит, не старший за строк зберігання історії в Athena.
- **Що перевірити оператору.** Чи резолвер питає про потрібний `queryExecutionId` і чи запит завершений.

### ATHENA_SCAN_BUDGET_EXCEEDED

- **Що означає.** Запит чи GraphQL-запит просканував би більше, ніж дозволяє бюджет сканування.
- **Коли виникає.** Три випадки. (1) Запит Athena стартує, а GraphQL-запит уже просканував `MaxScannedBytesPerRequest` (10 ГБ) чи `@athena(maxScannedBytes:)`: «The request has scanned N bytes, its budget is M bytes.» ([COST-04](features/COST-04-scan-budget.md)). (2) Оцінка запиту (`ScanEstimate`, `PartitionScanEstimates`) не вміщається в залишок бюджету, а інших запитів, які тримають його, немає: «The query is expected to scan N bytes, the request has M bytes of its budget … left.» ([COST-13](features/COST-13-scan-budget-reservation.md), [COST-17](features/COST-17-cost-estimate.md)). (3) Запит ще йде, а вже просканував більше за `MaxScannedBytesPerQuery` чи залишок бюджету: шлюз зупиняє його (`StopQueryExecution`) і вичерпаний обсяг зараховує ([COST-11](features/COST-11-stop-query-over-budget.md)). Сталі межі: [COST-23](features/COST-23-default-cost-limits.md), [GQL-25](features/GQL-25-request-directive.md), [BUG-35](features/BUG-35-factory-limits-per-field.md).
- **Що бачить клієнт.** Повідомлення з числами. У випадку (3) розширення `queryExecutionId` і `dataScannedInBytes`; у випадку (2) `estimatedBytes` і `remainingBytes`; у випадку (1) розширень немає. Не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює. Для кола відповідь (запит, зупинений бюджетом); випадки (1) і (2) до кола не доходять.
- **Що робити клієнтові.** Звузити запит: партиція, фільтр, менше полів, `sample`; меншу кількість запитів в одному GraphQL-запиті.
- **Що перевірити оператору.** `MaxScannedBytesPerRequest`, `MaxScannedBytesPerQuery`, оцінки сканування, межу сканування workgroup (`BytesScannedCutoffPerQuery`: бюджет шлюзу рахує байти після відповіді Athena, жорстку межу дає лише workgroup, [API-06](features/API-06-workgroup-check-at-startup.md)); `athena.data_scanned`.

### ATHENA_SERVICE_ERROR

- **Що означає.** Athena завершила запит помилкою свого сервісу (категорія 1), а не помилкою запиту.
- **Коли виникає.** Стан `FAILED` з `AthenaError.ErrorCategory = 1`. Якщо помилка `Retryable`, шлюз перезапускає запит до `MaxRetries` разів, і цей код означає, що перезапуски вичерпано ([SEC-14](features/SEC-14-client-error-policy.md), [PERF-01](features/PERF-01-throttling-and-retries.md), [API-01](features/API-01-query-lifecycle.md)).
- **Що бачить клієнт.** «Athena could not run the query, try again later.» без причини (причина лише з `IncludeErrorDetails`); розширення `queryExecutionId`, `errorCategory: "SYSTEM"`, `errorType`, `retryable`.
- **Повтор і circuit breaker.** Шлюз уже повторив `retryable`. Для кола збій.
- **Що робити клієнтові.** Повторити пізніше.
- **Що перевірити оператору.** Стан сервісу Athena в регіоні (AWS Health), `QueryExecutionId` у консолі, журнал із причиною, circuit breaker ([PERF-05](features/PERF-05-circuit-breaker.md)).

### ATHENA_SORT_IGNORE_CASE_DISABLED

- **Що означає.** Сервер не дозволяє сортувати без урахування регістру в цьому місці.
- **Коли виникає.** Клієнт обрав значення з `IGNORE_CASE`, а `SortIgnoreCase` вимкнено для сутності, поля, операції чи користувача ([FLT-20](features/FLT-20-ignore-case-sorting.md)). Запиту до Athena немає.
- **Що бачить клієнт.** «Sorting `name` ignoring case is not available here.»; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Обрати значення сортування без `IGNORE_CASE`.
- **Що перевірити оператору.** `SortIgnoreCase` глобально, на сутності, полі, операції й користувачеві (`[AthenaSettings(SortIgnoreCase = false)]`): вужчий шар може знову ввімкнути те, що вимкнув ширший, а `AddAthenaSorting(ignoreCase: false)` прибирає ці значення зі схеми зовсім.

### ATHENA_THROTTLED

- **Що означає.** Athena притримує виклики API, і повтори шлюзу не допомогли.
- **Коли виникає.** Виклик API Athena (старт, стан, результати, зупинка) відповів `TooManyRequestsException`, `ThrottlingException` чи схожим кодом, і після `MaxRetries` (3) повторів з зростаючою паузою відповідь та сама, або політика викликів ([PERF-15](features/PERF-15-resilience-policy.md)) здалася («Athena is throttling requests, try again later.») ([PERF-01](features/PERF-01-throttling-and-retries.md)).
- **Що бачить клієнт.** Повідомлення; розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз уже повторив. Для кола збій: кілька таких запитів поспіль відкривають коло ([PERF-05](features/PERF-05-circuit-breaker.md)).
- **Що робити клієнтові.** Повторити пізніше з паузою й випадковим відхиленням.
- **Що перевірити оператору.** Метрика `athena.api.throttled` за видом виклику, події `ApiThrottled` з `GaveUp`, `MaxConcurrentQueries` проти квот Athena в акаунті, `ApiRateLimits` ([API-25](features/API-25-api-rate-limit.md)), пакетне опитування стану ([API-09](features/API-09-batch-status-polling.md)), які менше навантажують API. Див. «Тротлінг і недоступна Athena».

### ATHENA_VALUE_OUT_OF_RANGE

- **Що означає.** Значення не вміщається в тип, у який його читають.
- **Коли виникає.** Значення колонки переповнює тип властивості (наприклад, `bigint` у `int`, `decimal` з понад 28 цифр у `decimal`); кількість рядків для `totalCount` більша за `Int32`, який оголошує Hot Chocolate («The query has more rows than `totalCount` can hold (2147483647).») ([BUG-02](features/BUG-02-large-decimals.md), [BUG-05](features/BUG-05-invalid-values.md), [BUG-25](features/BUG-25-counts-beyond-int.md), [COST-14](features/COST-14-capped-total-count.md), [COST-15](features/COST-15-count-with-page.md)).
- **Що бачить клієнт.** Повідомлення з колонкою, типом і номером рядка (без значення); розширень немає; не маскується.
- **Повтор і circuit breaker.** Шлюз не повторює; коло помилку не бачить.
- **Що робити клієнтові.** Не вибирати поле, звузити фільтр, для підрахунку брати агрегацію, яка повертає `Long`.
- **Що перевірити оператору.** Тип властивості (`long`, `AthenaDecimal`), `MaxTotalCount` для обмеження підрахунку, `InvalidValueHandling`.

## Усунення несправностей

Спершу зберіть, за чим шукати: `code` і `queryExecutionId` з відповіді (якщо розширення є), `message`, час, назву операції, ідентифікатор трасування й запис аудиту. Запит за `queryExecutionId` видно в консолі Athena; причину збою Athena шлюз пише в журнал сервера рівнем `Warning`, відхилений виклик API — рівнем `Error`.

### Запити відхиляються як надто дорогі

- **`ATHENA_PARTITION_FILTER_REQUIRED`** — запит не обмежує партиційну колонку. Клієнт додає умову на партицію; оператор перевіряє `[AthenaPartition]`, `RequirePartitionFilter` і типові умови. Повне сканування навмисно: `fullScan: true`, якщо сервер це дозволив. [COST-02](features/COST-02-partition-filter-guard.md), [GQL-26](features/GQL-26-full-scan-consent.md).
- **`ATHENA_SCAN_BUDGET_EXCEEDED`** — GraphQL-запит просканував, чи просканував би, понад бюджет (10 ГБ типово). Звузити запит; оператор дивиться `MaxScannedBytesPerRequest`, оцінки сканування й `athena.data_scanned`. [COST-04](features/COST-04-scan-budget.md), [COST-11](features/COST-11-stop-query-over-budget.md).
- **`ATHENA_QUERY_LIMIT_EXCEEDED`** — GraphQL-запит породжує понад `MaxQueriesPerRequest` (20) запитів Athena: аліаси, зв'язки, `totalCount`. [COST-05](features/COST-05-query-count-limit.md).
- **`ATHENA_LIMIT_TOO_LARGE`, `ATHENA_OFFSET_TOO_LARGE`** — `take` понад `MaxLimit` (лише з `Refuse` чи `strict`), `skip` понад `MaxOffset`. Курсорні сторінки замість `skip`. [COST-22](features/COST-22-limit-overflow-policy.md), [COST-03](features/COST-03-offset-limit.md).
- **`ATHENA_FILTER_TOO_COMPLEX`** — фільтр більший за межі `FilterLimits`. [SEC-05](features/SEC-05-filter-complexity-limits.md).
- **`ATHENA_RESULT_TOO_LARGE`, `ATHENA_RESULT_TRUNCATED`** — результат не вміщається в пам'ять шлюзу чи в ліміт рядків. [COST-16](features/COST-16-result-size-limit.md), [BUG-17](features/BUG-17-truncated-results.md).
- **`ATHENA_QUERY_TOO_LARGE`** — текст SQL понад 262 144 байти. [API-08](features/API-08-query-length-limit.md).
- **`ATHENA_QUOTA_EXCEEDED`** — квота сканування суб'єкта; див. «Квота сканування».
- Перш ніж піднімати межу, подивіться, що шлюз збирається виконати: `@athena(explain: true)` і `dryRun: true` дають SQL запиту без сканування, якщо сервер це дозволив ([GQL-14](features/GQL-14-explain-and-dry-run.md)); скільки запит просканував і коштував, показують `AddAthenaStatistics` і `extensions.athena` ([COST-17](features/COST-17-cost-estimate.md)); очікуване сканування, яким шлюз резервує бюджет до запуску, задають `ScanEstimate` і `PartitionScanEstimates` ([COST-13](features/COST-13-scan-budget-reservation.md)).

### Черга шлюзу: `ATHENA_BUSY`

- **Чому.** Усі `MaxConcurrentQueries` місць зайняті, а черга містить `MaxQueuedQueries` запитів або місце не звільнилося за `QueueTimeout`. Типові межі: 10 місць, 100 у черзі, 30 с очікування.
- **Що дивитися.** Метрика `athena.queries.waiting` (скільки чекає), `athena.queue.duration` (скільки чекають; `entered=false` — пішли без місця), `athena.query.duration` (чи запити довгі). Якщо один суб'єкт займає всі місця, задайте `MaxConcurrentQueriesPerPrincipal` ([TEN-06](features/TEN-06-fair-concurrency.md)); якщо звіти витісняють інтерактивні запити — класи пріоритету ([PERF-14](features/PERF-14-priority-classes.md)). Підвищуючи `MaxConcurrentQueries`, звіряйте його з квотами Athena в акаунті: більше одночасних запитів — більше `ATHENA_THROTTLED`.
- **Клієнт** повторює з паузою. Запит до Athena не пішов, нічого не сплачено. [PERF-03](features/PERF-03-bounded-queue.md).

### Тротлінг і недоступна Athena

- **`ATHENA_THROTTLED`** — Athena притримала виклики API, а повтори шлюзу (`MaxRetries`, `RetryDelay`, `Jitter`) не допомогли. Подивіться метрику `athena.api.throttled` (за видом виклику), зменште паралелізм (`MaxConcurrentQueries`), увімкніть пакетне опитування стану (`BatchStatusPolling`, [API-09](features/API-09-batch-status-polling.md)) і власну межу частоти викликів ([API-25](features/API-25-api-rate-limit.md)). Інші правила повторів: політика викликів [PERF-15](features/PERF-15-resilience-policy.md). [PERF-01](features/PERF-01-throttling-and-retries.md).
- **`ATHENA_SERVICE_ERROR`, `ATHENA_REQUEST_FAILED` з `InternalServerException` чи 5xx** — проблема сервісу чи мережі. Подивіться стан AWS у регіоні. Виняток, який шлюз не переклав, виходить без коду, із загальним повідомленням Hot Chocolate.
- **`ATHENA_CIRCUIT_OPEN`** — circuit breaker вважає Athena недоступною. Клієнт чекає `retryAfterSeconds`. Коло не лікує причину: знайдіть, чому запити падали (`ATHENA_THROTTLED`, `ATHENA_SERVICE_ERROR`, 5xx), у журналі за подією «The Athena circuit opened after N failed queries in a row» і в `CircuitStateChanged`. Коло відкривається лише від збоїв запитів, не від помилок користувача чи таймаутів. Поріг і строк — `CircuitBreaker.FailureThreshold` і `BreakDuration`; без `CircuitBreaker` кола немає. [PERF-05](features/PERF-05-circuit-breaker.md).

### Таймаути

- **`ATHENA_QUERY_TIMEOUT`** — три різні строки: `QueryTimeout` (один запуск), загальний `TotalTimeout` / `.WithTimeout` (черга, повтори, читання) і строк GraphQL-запиту (`@athena(timeout:)`). За текстом повідомлення видно, який саме. Запит, який уже ішов в Athena, шлюз зупиняє; що він устиг просканувати, зараховується в бюджет і квоту (чи рахує це Athena в рахунку, на живій Athena не перевірено). Звужуйте запит, а не піднімайте строк. [BUG-12](features/BUG-12-total-timeout.md), [API-01](features/API-01-query-lifecycle.md).
- **Таймаут без `ATHENA_` у коді** — запит скасував Hot Chocolate: `ExecutionTimeout` (типово 30 с) менший за `QueryTimeout` шлюзу (типово 2 хв). Це розбіжність налаштувань, а не збій; її знаходить `AddAthenaSettingsCheck()`. [HC-01](features/HC-01-settings-consistency-check.md).
- **Довгий запит, який не вкладається в жоден строк** — запускати окремо й читати пізніше: `StartJobAsync` і `IAthenaJobs` ([API-10](features/API-10-long-running-queries.md)).

### Порожні, неповні або застарілі результати

- **Старі дані.** Якщо `CacheDuration` задано, повторний запит протягом строку не йде до Athena; з `StaleWhileRevalidate` після строку ще певний час віддається старий результат і оновлюється у фоні; `ResultReuseMaxAge` дозволяє Athena повторно використати результат до цього віку (рахує цілі хвилини, менше хвилини вимикає). Типово кеш і повторне використання вимкнено. Клієнт просить свіжіші дані аргументом `maxAge` (`maxAge: 0` — повз кеш і повторне використання, якщо сервер це дозволив) чи `@athena(maxAge:)`. Оператор скидає кеш `IAthenaCacheInvalidator` чи мутаціями `AddAthenaCacheAdmin` ([PERF-11](features/PERF-11-cache-invalidation.md)); розподілений кеш і індекс виконань ([PERF-07](features/PERF-07-distributed-cache.md), [PERF-08](features/PERF-08-execution-index.md)) скидаються мітками. Влучання видно в метриці `athena.cache.hits` (тег `stale` — протермінований результат). [PERF-02](features/PERF-02-single-flight-and-cache.md), [PERF-09](features/PERF-09-max-age-argument.md), [PERF-12](features/PERF-12-stale-while-revalidate.md), [API-02](features/API-02-idempotent-start-and-result-reuse.md).
- **Дані іншого користувача чи орендаря з кешу.** Ключ кешу шлюзу — SQL, параметри, workgroup і таймаути, а суб'єкт запиту (`AddAthenaPrincipal`) входить у ключ: запити різних суб'єктів результату не ділять. Без суб'єкта запити з однаковим SQL ділять результат, тож різницю в доступі мають виражати серверні предикати й фільтри рядків у самому SQL ([TEN-01](features/TEN-01-client-per-principal.md), [SEC-02](features/SEC-02-server-predicates.md), [PERF-02](features/PERF-02-single-flight-and-cache.md)).
- **Менше рядків, ніж очікували, чи порожньо.** Перегляньте, які умови додає сервер: типові умови ([GQL-13](features/GQL-13-default-filter.md), [MIX-12](features/MIX-12-full-scan-defaults.md)), серверні предикати й фільтри рядків ([SEC-02](features/SEC-02-server-predicates.md), [SEC-03](features/SEC-03-row-filters.md)), вибірку `sample` і час `asOf` ([SRC-06](features/SRC-06-time-travel-and-sampling.md)). `@athena(explain: true)` показує SQL, який пішов в Athena ([GQL-14](features/GQL-14-explain-and-dry-run.md)). Сервер, який не віддав весь результат, не мовчить: див. `ATHENA_RESULT_TRUNCATED` і `ATHENA_LIMIT_TOO_LARGE`.
- **`NULL` замість значення.** Це маска колонки ([SEC-10](features/SEC-10-column-masking.md)) або `InvalidValueHandling = UseNull`, коли значення не читається ([BUG-05](features/BUG-05-invalid-values.md)). Нуль чи `false` замість `NULL` — `NullHandling = UseDefault` ([BUG-04](features/BUG-04-null-in-non-null-fields.md)).

### Помилки курсорів після перезапуску

`ATHENA_INVALID_CURSOR` після перезапуску чи розгортання має кілька причин:

- **Ключ підпису змінився.** `CursorSigningKey` має бути однаковим на всіх екземплярах і переживати перезапуск (брати зі сховища секретів, а не генерувати під час старту). Без ключа курсори непідписані й від перезапуску не залежать. Ключ замінюють без втрати виданих курсорів через `PreviousCursorSigningKeys` у три розгортання (новий ключ додають, потім міняють ключі місцями, потім старий прибирають); та сама заміна рятує дескриптори довгих запитів. [SEC-08](features/SEC-08-signed-cursors.md), [SEC-18](features/SEC-18-cursor-key-rotation.md), [SEC-13](features/SEC-13-cursor-encryption.md).
- **Змінився запит.** Курсор прив'язаний до сортування, фільтра, серверних предикатів і суб'єкта: інший `where`, `order` чи вибірка між сторінками, зміна типових умов чи правил рядків під час обходу, `fullScan: true` після сторінок без нього, зміна `SnapshotCursors` дають цю помилку. Клієнт починає з першої сторінки. [MIX-06](features/MIX-06-snapshot-cursors.md), [MIX-12](features/MIX-12-full-scan-defaults.md).
- **Сторінки збереженого результату застаріли.** Курсор старший за `StoredResultLifetime` (15 хв) чи Athena вже видалила результат (наприклад, правило життя об'єктів у S3). Задайте `StoredResultLifetime` не довшим за строк зберігання результатів. [API-04](features/API-04-stored-result-paging.md).

### Помилки прав

- **`ATHENA_COLUMN_FORBIDDEN`** — `IAthenaColumnAuthorizer` чи маска не дозволяють колонку; помилка називає поле. [SEC-04](features/SEC-04-column-authorization.md), [SEC-10](features/SEC-10-column-masking.md).
- **`ATHENA_DATASET_NOT_AVAILABLE`** — таблиця набору закрита для суб'єкта чи ключа немає; відповідь однакова навмисно. [TEN-05](features/TEN-05-table-sets.md).
- **`ATHENA_FORBIDDEN`** — мутація керування кешем не пройшла правила `AddAthenaCacheAdmin`. [PERF-11](features/PERF-11-cache-invalidation.md).
- **`ATHENA_REQUEST_FAILED` з `awsErrorCode: AccessDeniedException`** — IAM відмовив виклику API (роль шлюзу чи суб'єкта). Текст AWS клієнтові не дається: подивіться журнал (`Error`) або тимчасово `IncludeErrorDetails` у розробці. Для суб'єктів ([TEN-01](features/TEN-01-client-per-principal.md)) перевірте `AssumeRole` і доступ ролі суб'єкта до workgroup.
- **`ATHENA_QUERY_FAILED`, `errorCategory: USER`, у журналі Access Denied** — доступ до S3, каталогу Glue чи Lake Formation. Роль, під якою біжить запит, має читати дані й писати в місце результатів (`OutputLocation`, [TEN-03](features/TEN-03-output-location-per-principal.md)).
- **`ATHENA_QUERY_REFUSED`, `ATHENA_ARGUMENT_NOT_ALLOWED`** — правила сервера, не IAM. Повідомлення каже, яка політика відмовила.

### Квота сканування

`ATHENA_QUOTA_EXCEEDED` каже, яку межу вичерпано (`period`), скільки з неї (`usedBytes` з `limitBytes`) і коли вона оновиться (`resetsAt`, UTC): клієнтові чекати до цього моменту, а оператор може дати суб'єктові іншу квоту (`AddAthenaScanQuota`). Квоти й лічильники — за календарною добою й місяцем UTC; для кількох екземплярів лічильники мають бути спільні (`AddAthenaDistributedQuotaStore`). Якщо лічильники недоступні, запит завершується `ATHENA_REQUEST_FAILED` («The scan quota cannot be checked, try again later.»), доки `AllowQueriesWithoutQuotaStore` не дозволяє працювати без квоти. [TEN-02](features/TEN-02-scan-quota.md).

### Застосунок не стартує або попереджає під час старту

- **`OptionsValidationException`** з переліком знахідок — хибні значення `AthenaOptions` (`MaxConcurrentQueries = 0`, `DefaultLimit` понад `MaxLimit`, `OutputLocation` без `s3://`, `CircuitBreaker.FailureThreshold` менший за 1). Перелік містить усі знахідки одразу. [DX-01](features/DX-01-options-validation.md).
- **`The Athena workgroup check failed:`** — перевірка workgroup у режимі `Fail` (`WorkGroupCheck.Mode`; типово `Off`) знайшла розбіжність: workgroup не `ENABLED`, версія рушія не та, що в `RequiredEngineVersion` (типово 3), не задано `BytesScannedCutoffPerQuery` або він більший за `MaxBytesScannedCutoff`, вимкнено `EnforceWorkGroupConfiguration`, коли його вимагають, не з'ясовано місце результатів, або workgroup не вдалося прочитати (немає права `athena:GetWorkGroup`). У режимі `Warn` це лише попередження в журналі. [API-06](features/API-06-workgroup-check-at-startup.md).
- **`The Athena table check failed:`** — звірка сутностей з каталогом у режимі `Fail` (`TableCheck.Mode`): немає колонки, тип не відповідає, партиція без `[AthenaPartition]`, таблицю не прочитано. [API-07](features/API-07-table-check-at-startup.md).
- **`The Athena settings check failed:`** — розбіжність Hot Chocolate з шлюзом у режимі `Fail` (`SettingsCheck.Mode`, типово `Warn`; перевірка є лише з `AddAthenaSettingsCheck()`): `ExecutionTimeout` менший за таймаути шлюзу, `MaxPageSize` більший за `MaxLimit`, ключ `AthenaOptions.Fields` без поля в схемі. [HC-01](features/HC-01-settings-consistency-check.md).
- **`SchemaException` під час побудови схеми** — хибна розмітка сутності чи зв'язку (`[AthenaRelation]`, `[AthenaArgument]`, `AddAthenaDefaults`); повідомлення називає властивість. Окремо: схема без властивостей, які не транслюються в SQL, будується автоматично ([HC-07](features/HC-07-untranslatable-schema.md)), а типові значення Athena — [HC-03](features/HC-03-athena-defaults.md).
- **Перше звернення падає, хоч старт пройшов** — за замовчуванням перевірки workgroup і таблиць вимкнені: перевіряйте їх самі під час розгортання (`AthenaWorkGroupChecker.CheckAsync()`, `AthenaTableChecker.CheckAsync()`). [OBS-04](features/OBS-04-health-check.md) покаже стан workgroup у health check.

### Значення з таблиці не читаються

`ATHENA_NULL_VALUE`, `ATHENA_INVALID_VALUE`, `ATHENA_VALUE_OUT_OF_RANGE` — запит в Athena вдався, але рядок не вкладається в тип властивості. Повідомлення називає колонку, тип і номер рядка, без значення. Виправляйте тип властивості (nullable, `long`, `AthenaDecimal`) або вмикайте м'якші режими `NullHandling`, `InvalidValueHandling`, `NonFiniteNumberHandling` (кожна заміна рахується в `athena.values.replaced`). [BUG-04](features/BUG-04-null-in-non-null-fields.md), [BUG-05](features/BUG-05-invalid-values.md), [TYPE-01](features/TYPE-01-scalar-types.md), [API-07](features/API-07-table-check-at-startup.md).

### Запит скасовано, хоч ніхто не скасовував

`ATHENA_QUERY_CANCELLED` — Athena каже, що запит у стані `CANCELLED`, а шлюз його не зупиняв (свої зупинки шлюз показує іншими кодами: бюджет, таймаут). Подивіться `StateChangeReason` у журналі й чи не зупинив запит хтось у консолі чи інший процес у тому ж workgroup. [API-01](features/API-01-query-lifecycle.md).

### Помилка без коду або `Unexpected Execution Error`

Помилка без `extensions.code` — або перевірка значень, яких бібліотека ще не позначила кодом (розділ «Помилки без коду»), або виняток, який бібліотека не переклала (мережа, клієнтські винятки SDK). У другому випадку клієнт бачить загальне повідомлення Hot Chocolate, а причину сервер бачить у винятку помилки: підключіть фільтр помилок чи слухач діагностики Hot Chocolate; показ винятку клієнтові — `IncludeExceptionDetails` лише в розробці.

## Особливості й обмеження

- **Код, а не текст.** Клієнт розгалужується за `extensions.code`; текст повідомлення англійський, його уточнюють, і покладатися на нього не слід.
- **Не кожна помилка має код.** Понад шістдесят місць бібліотеки повертають текст без коду ([ARCH-10](checklist.md)); поки його не зроблено, розрізняти їх можна лише за повідомленням.
- **Що не перевірено.** Поведінку шлюзу перевірено на підставному клієнті Athena; на живій Athena не перевірено. Які саме `ErrorCategory` і `ErrorType` Athena повертає для конкретних збоїв, на живій Athena не зіставлено, тому бібліотека розрізняє збої лише за категорією (1 — `ATHENA_SERVICE_ERROR`) і за `Retryable`.
- **Тест довідника.** `ErrorReferenceTests` звіряє цю сторінку з `AthenaErrorCodes`, з назвами розширень у коді, з правилами `AthenaCircuitBreaker` і з посиланнями. Новий код без запису тут — тест, що падає.

## Пов'язані пункти

- [SEC-14](features/SEC-14-client-error-policy.md) — Політика помилок для клієнта: що ховає шлюз
- [PERF-01](features/PERF-01-throttling-and-retries.md) — Тротлінг і повтори
- [PERF-05](features/PERF-05-circuit-breaker.md) — Circuit breaker на збої Athena
- [PERF-15](features/PERF-15-resilience-policy.md) — Політика повторів ззовні
- [OBS-13](features/OBS-13-audit-of-refusals.md) — Аудит відмов до запиту
- [HC-09](features/HC-09-diagnostic-event-listener.md) — Події шлюзу для слухача
- [OBS-06](features/OBS-06-more-metrics.md) — Метрики шлюзу
- [ARCH-10](checklist.md) — Єдиний контракт помилок (відкритий пункт чекліста)
- [DX-02](features/DX-02-exception-types.md) — Типи винятків для коду поза резолверами

---

[Усі можливості](features/README.md) · [Чекліст](checklist.md)
