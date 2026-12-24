# DX-02. Власні типи винятків для коду поза резолверами

| | |
| --- | --- |
| Область | Конфігурація, сумісність, DX |
| Стан | реалізовано: `AthenaException` і чотири підтипи за групами довідника кодів; кожен виняток, який бібліотека кидає як помилку GraphQL, тепер один із них; відповідь клієнта не змінилася |
| Хто керує | розробник застосунку, у своєму коді, який викликає `IAthenaQueryRunner`, `IAthenaQueryFactory`, `IAthenaJobs` та інші служби шлюзу поза резолвером; у GraphQL-запиті ручок немає |

## Призначення

Фоновий сервіс, задача за розкладом чи тест, що викликає `IAthenaQueryRunner.ExecuteAsync` без запиту GraphQL, раніше діставав `GraphQLException` — тип Hot Chocolate без імені, за яким можна відрізнити тротлінг від перевищеного бюджету чи відмови політики. Щоб прочитати причину, треба було знати, що код лежить в `Errors[0].Code`, що `queryExecutionId` лежить у `Errors[0].Extensions`, а текст Athena — у `Errors[0].Exception`. Тепер кожна така помилка — `AthenaException` з іменованими властивостями, а за групою коду — один з чотирьох підтипів, на які можна написати окремий `catch`.

`AthenaException` успадковує `GraphQLException`. Тому нічого, що вже працює з `GraphQLException`, не змінюється: Hot Chocolate, коли виняток вилетів з резолвера, бере ті самі `Errors` і дає клієнтові ту саму відповідь (код, текст, `path`, `locations`, `extensions`); `catch (GraphQLException)`, фільтри помилок і діагностичні слухачі застосунку працюють як працювали.

## Використання

```csharp
try
{
    var result = await runner.ExecuteAsync(new AthenaStatement("SELECT count(*) FROM zoo_db.animals", []), ct);
}
catch (AthenaFailureException ex) when (ex.IsTransient)
{
    // Athena тротлить, недоступна чи відкрито коло: пізніше можна спробувати знову.
    await Task.Delay(ex.RetryAfter ?? TimeSpan.FromSeconds(30), ct);
}
catch (AthenaLimitException ex) when (ex.Code == AthenaErrorCodes.QuotaExceeded)
{
    logger.LogWarning("Квота вичерпана, оновиться {ResetsAt}", ex.ResetsAt);
}
catch (AthenaException ex)
{
    // будь-яка інша помилка шлюзу: код, група, id запиту в Athena й те, чого клієнт не бачить
    logger.LogError("{Code} ({Group}) {QueryExecutionId}: {Details}", ex.Code, ex.Group, ex.QueryExecutionId, ex.Details?.Message);
}
```

Тест застосунку, який перевіряє помилку, що вилетіла з `IAthenaQueryRunner`, тепер може писати `Assert.IsType<AthenaFailureException>(exception)` і `exception.Code`, а не розбирати `Errors`.

## Типи

| Тип | Група довідника | Коди |
| --- | --- | --- |
| `AthenaFailureException` | збій Athena | `ATHENA_CIRCUIT_OPEN`, `ATHENA_QUERY_CANCELLED`, `ATHENA_QUERY_FAILED`, `ATHENA_REQUEST_FAILED`, `ATHENA_SERVICE_ERROR`, `ATHENA_THROTTLED` |
| `AthenaLimitException` | межа вартості, ресурс шлюзу | `ATHENA_BUSY`, `ATHENA_QUERY_LIMIT_EXCEEDED`, `ATHENA_QUERY_TIMEOUT`, `ATHENA_QUERY_TOO_LARGE`, `ATHENA_QUOTA_EXCEEDED`, `ATHENA_RESULT_TOO_LARGE`, `ATHENA_RESULT_TRUNCATED`, `ATHENA_SCAN_BUDGET_EXCEEDED` |
| `AthenaPolicyException` | відмова політики | `ATHENA_ARGUMENT_NOT_ALLOWED`, `ATHENA_ARGUMENT_OUT_OF_RANGE`, `ATHENA_COLUMN_FORBIDDEN`, `ATHENA_DATASET_NOT_AVAILABLE`, `ATHENA_FILTER_OPERATOR_DISABLED`, `ATHENA_FILTER_TOO_COMPLEX`, `ATHENA_FORBIDDEN`, `ATHENA_LIMIT_TOO_LARGE`, `ATHENA_OFFSET_TOO_LARGE`, `ATHENA_PARTITION_FILTER_REQUIRED`, `ATHENA_QUERY_REFUSED`, `ATHENA_SORT_IGNORE_CASE_DISABLED` |
| `AthenaRequestException` | запит клієнта | `ATHENA_INVALID_CURSOR`, `ATHENA_INVALID_DISTINCT`, `ATHENA_INVALID_JOB`, `ATHENA_INVALID_SORT`, `ATHENA_JOB_NOT_FINISHED`, `ATHENA_PARTITIONS_UNSUPPORTED`, `ATHENA_RUNTIME_STATISTICS_UNAVAILABLE` |
| `AthenaException` | помилка сервера, дані, аудит, помилка без коду | `ATHENA_AUDIT_FAILED`, `ATHENA_INVALID_SQL`, `ATHENA_INVALID_VALUE`, `ATHENA_NAMED_QUERY_CHANGED`, `ATHENA_NAMED_QUERY_NOT_FOUND`, `ATHENA_NULL_VALUE`, `ATHENA_VALUE_OUT_OF_RANGE` і помилки, які ще не мають коду ([ARCH-10](../checklist.md)) |

Усі чотири підтипи запечатані й успадковують `AthenaException`. Тип обирає група коду першої помилки: `AthenaErrorCodes.GroupOf(code)` повертає `AthenaErrorGroup` (`Policy`, `Request`, `Server`, `Limit`, `AthenaFailure`, `Data`, `Gateway`, `Audit`, а для відсутнього чи невідомого коду `None`). Група — та сама, що в колонці «Група» зведеної таблиці [довідника кодів](../errors.md), і тест `ErrorReferenceTests` не дає їм розійтися.

## Властивості `AthenaException`

| Властивість | Що це |
| --- | --- |
| `Code` | код `ATHENA_*` першої помилки; `null`, коли помилка без коду |
| `Group` | `AthenaErrorGroup` коду; `None`, коли коду немає чи він невідомий |
| `Error` | перша помилка (`IError`): повідомлення, `extensions`, `path`; решта — в `Errors` |
| `IsTransient` | чи може той самий запит пізніше вдатися, за колонкою «Повторити» довідника: `true` для `ATHENA_THROTTLED`, `ATHENA_SERVICE_ERROR`, `ATHENA_CIRCUIT_OPEN`, `ATHENA_BUSY`, `ATHENA_QUERY_TIMEOUT`, `ATHENA_QUOTA_EXCEEDED`, `ATHENA_JOB_NOT_FINISHED`, `ATHENA_AUDIT_FAILED` і для `ATHENA_QUERY_FAILED`, коли Athena позначила збій як `retryable`; для решти `false` |
| `QueryExecutionId` | id запиту в Athena, коли запит починався: з `AthenaQueryException` чи з `extensions.queryExecutionId`; інакше `null` |
| `RetryAfter` | через який час коло пробує знову (`extensions.retryAfterSeconds` коду `ATHENA_CIRCUIT_OPEN`, ціле число секунд); інакше `null` |
| `ResetsAt` | коли квота оновиться (`extensions.resetsAt` коду `ATHENA_QUOTA_EXCEEDED`); інакше `null` |
| `Details` | `AthenaQueryException` — те, чого клієнт не бачить (повний текст Athena, `ErrorCategory`, `ErrorType`, код відповіді AWS, [SEC-14](SEC-14-client-error-policy.md)); `null`, коли помилка його не має |

`Message` винятку — повідомлення першої помилки, те саме, що давав `GraphQLException`. `IsTransient`, `RetryAfter` і `ResetsAt` лише читають те, що помилка вже несе, нічого не чекають і нічого не повторюють: повтори робить шлюз ([PERF-01](PERF-01-throttling-and-retries.md)), а рішення «чекати й повторити ще» лишається за кодом застосунку.

Конструктори `AthenaException` відкриті: `new AthenaException(IError)`, `new AthenaException(IEnumerable<IError>)`, `new AthenaException(string)` і той самий набір у підтипів; `AthenaException.Create(...)` з такими самими аргументами обирає підтип за кодом. Пакет `HotChocolate.Data.Athena.Testing` будує помилки через `Create`, тож підстава кидає ті самі типи, що справжній runner.

## Варіанти й вибір

| Варіант | Що дає | Чому не обрано |
| --- | --- | --- |
| Лише методи розширення над `GraphQLException` (`ex.AthenaCode()`) | нічого не змінює в типах | немає типізованого `catch`, виняток і далі «чужий» тип без імені |
| Один клас `AthenaException` із групою | один тип, мало публічного API | `catch` за групою — через `when`, а не через тип; обрано разом з підтипами |
| Винятки без зв'язку з Hot Chocolate, а помилку GraphQL з них робить `IErrorFilter` | чистий шар виконання без залежності від Hot Chocolate | ~150 місць і всі `catch (GraphQLException)`, що читають `Errors[0].Code`, довелося б переписати; відповідь залежала б від того, що фільтр зареєстровано (застосунок, який викликає runner зі свого резолвера без `AddAthenaGateway`, дістав б «Unexpected Execution Error»); це робота [ARCH-09](../checklist.md) |
| **`AthenaException : GraphQLException` з підтипами за групами** | відповідь не змінюється, `catch (GraphQLException)` працює, є типізований `catch` і властивості | залежність від Hot Chocolate лишається в контракті винятку; **обрано** |

Підтипи названо за тим, що робить код, який їх ловить: збій Athena — повторити чи відкласти (`AthenaFailureException`); межа вартості чи шлюзу — звузити запит або чекати (`AthenaLimitException`); відмова політики й помилка запиту — виправити запит чи права, повторення не допоможе (`AthenaPolicyException`, `AthenaRequestException`). Помилки сервера (текст SQL, оголошення named query), дані й аудит лишено в `AthenaException`, бо кожна з цих груп означає окрему дію, а типу на кожну поки немає потреби.

## Особливості й обмеження

- **Що змінилося за замовчуванням.** Тип винятку: бібліотека кидає `AthenaException` чи його підтип, а не `GraphQLException`. Відповідь GraphQL, коди, тексти, `extensions`, журнал, аудит, метрики й події не змінилися. Код, який ловить `GraphQLException` чи перевіряє `is GraphQLException`, працює; код, що порівнює точний тип (`GetType() == typeof(GraphQLException)`, `Assert.Throws<GraphQLException>` в xUnit, `Assert.IsType<GraphQLException>`), перестає збігатися: замість нього — `Assert.ThrowsAny<GraphQLException>` чи `Assert.IsAssignableFrom<GraphQLException>`. 175 перевірок у власних тестах репозиторію переписано так.
- **Скрізь, а не лише в `IAthenaQueryRunner`.** `IAthenaQueryFactory`, іменовані запити, фоновий запит, кеш, черга, circuit breaker, квота, перевірки аргументів і метадані кидають той самий `AthenaException`: інакше застосунок ловив би два сімейства винятків залежно від того, де вони виникли. Два тести сторожують це: `No_source_file_names_a_new_GraphQLException` читає вихідні тексти й падає на кожному `new GraphQLException(`, а `No_assembly_of_the_library_constructs_a_plain_GraphQLException` розбирає IL збірок бібліотеки й знаходить конструктор `GraphQLException` навіть там, де його не видно в тексті (`=> new(...)` з виведеним типом).
- **Не кожна помилка має код.** Понад шістдесят місць складають помилку лише з тексту ([ARCH-10](../checklist.md)); вона стає `AthenaException` з `Code = null`, `Group = None`, `IsTransient = false`.
- **Не ловиться як `AthenaException`:** `OperationCanceledException` (скасування запиту), `TimeoutException` та інші винятки, що не є `AmazonAthenaException` (мережа, `HttpRequestException`): runner не перекладає їх ([довідник](../errors.md)); помилки конфігурації старту (`OptionsValidationException`, `InvalidOperationException` з `AddAthenaGateway`) — це помилки програміста, а не відповіді шлюзу.
- **Пакет `HotChocolate.Data.Athena.Testing`:** методи `AthenaFailures` повертають `AthenaException`, а не `GraphQLException` (джерельно сумісно: його можна присвоїти `Exception` і `GraphQLException`); порівняльні тести пакета тепер перевіряють і тип.
- **`AthenaQueryException` лишається як був:** запечатаний виняток-носій того, що не йде до клієнта; він як і раніше `IError.Exception` помилки, а `AthenaException.Details` лише дає до нього короткий шлях.
- **Не перевірено на живій Athena:** типи винятків залежать лише від того, що робить код шлюзу, але форми збоїв Athena (`ErrorCategory`, `Retryable`) перевірено лише над підставним клієнтом AWS.
- Не зроблено: окремі типи для груп «помилка сервера», «дані» й «аудит»; властивості підтипів (вони лише дають тип для `catch`); `AthenaException`, не пов'язаний з Hot Chocolate ([ARCH-09](../checklist.md)); переклад винятків SDK (`AmazonAthenaException`, `HttpRequestException`) у `AthenaFailureException`.

## Пов'язані пункти

- [SEC-14](SEC-14-client-error-policy.md) — `AthenaQueryException`, текст Athena, який не йде до клієнта: `AthenaException.Details`
- [PERF-01](PERF-01-throttling-and-retries.md) — Повтори тротлінгу робить шлюз; `IsTransient` каже, що помилка, яка лишилася, може минути пізніше
- [PERF-05](PERF-05-circuit-breaker.md) — `ATHENA_CIRCUIT_OPEN` і `RetryAfter`
- [DX-04](DX-04-testing-package.md) — `AthenaFailures` дають ті самі типи, що справжній runner
- [DOC-04](../errors.md) — довідник кодів: колонки «Група» й «Повторити» звірено з `GroupOf` і `IsTransient`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
