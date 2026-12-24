# DX-04. Пакет для тестів застосунку: підставний виконавець без AWS

| | |
| --- | --- |
| Область | Конфігурація, сумісність, DX |
| Стан | реалізовано: пакет `HotChocolate.Data.Athena.Testing` — підставний виконавець із записом SQL, заготовленими результатами й імітацією збоїв; підставного клієнта AWS (`IAmazonAthena`) у пакеті немає |
| Хто керує | сервер — розробник застосунку, у своїх тестах; у GraphQL-запиті ручок немає |

## Призначення

Резолвери й схема застосунку, що користується шлюзом, потрібно перевіряти без AWS: який SQL вони відправляють, що з рядків, які повернула Athena, потрапляє у відповідь, і що бачить клієнт, коли Athena тротлить або відмовляє. Власні тести бібліотеки робили це приватним `FakeRunner`; пакет `HotChocolate.Data.Athena.Testing` віддає застосунку те саме, з правилами, типізованими рядками й готовими збоями. Він залежить лише від ядра (`HotChocolate.Data.Athena`) і не прив'язаний до тестової бібліотеки: перевірки роблять `Assert` вашого фреймворку над списком записаних запитів.

## Використання

```csharp
using HotChocolate.Data.Athena.Testing;

var fake = new FakeAthenaRunner();

// Що відповідати: усім запитам без правила — рядки з сутностей; запитам до таблиці keepers — рядки зі значень.
fake.Returns(new[] { new AnimalLog { Id = "a-1", Species = "lion", Zone = "A", Age = 7 } });
fake.When("FROM \"zoo_db\".\"keepers\"").Returns(AthenaResults.Of(["id", "name"], ["k-1", "Mira"]));

// Коли Athena тротлить: перший запит до animals падає з ATHENA_THROTTLED, наступні отримують рядки.
fake.When("FROM \"zoo_db\".\"animals\"").Throws(AthenaFailures.Throttled(), times: 1);

var executor = await new ServiceCollection()
    .AddAthenaGateway(o => o.MaxLimit = 500)
    .AddFakeAthena(fake)                       // до або після AddAthenaGateway — однаково
    .AddGraphQLServer()
    .AddQueryType<Query>()
    .AddFiltering()
    .AddSorting()
    .BuildRequestExecutorAsync();

var first = await executor.ExecuteAsync("{ animals { id species } }");   // помилка з extensions.code = ATHENA_THROTTLED
var second = await executor.ExecuteAsync("{ animals { id species } }");  // дані

Assert.Equal(
    ["""SELECT "id", "species" FROM "zoo_db"."animals" LIMIT 100""", """SELECT "id", "species" FROM "zoo_db"."animals" LIMIT 100"""],
    fake.Statements.Sql);
Assert.True(fake.Statements[0].Failed);
```

Те саме з побудовника схеми: `.AddGraphQLServer().AddQueryType<Query>().AddFakeAthena(fake)`. Якщо підставу створює реєстрація, її беруть із контейнера: `services.AddFakeAthena(fake => fake.Returns(...))`, далі `provider.GetRequiredService<FakeAthenaRunner>()`. Розширення лежать у просторі імен `HotChocolate.Data.Athena.Testing`. Пакет залежить лише від ядра; `AddGraphQLServer()` і решту Hot Chocolate тестовий проєкт бере з тих самих пакетів, що й застосунок (тести пакета — з `HotChocolate.AspNetCore`).

### Що в пакеті

| Тип | Для чого |
| --- | --- |
| `FakeAthenaRunner` | підставний `IAthenaQueryRunner` (а також `IAthenaStoredResultRunner` і `IAthenaJobRunner`): записує запити, відповідає за правилами |
| `FakeAthenaRule` | правило, яке повертає `When(...)`: сценарій із кроків «повернути результат» і «кинути виняток», кожен — раз, `n` разів або завжди, з очікуванням |
| `RecordedAthenaStatements`, `RecordedAthenaStatement` | запис запитів у порядку надходження — те, над чим тест робить `Assert` |
| `AthenaResults` | будує результат: зі значень (`Of`), із сутностей (`From`), лічильник (`Count`), додає статистику (`WithScannedBytes`) |
| `AthenaFailures` | помилки, які дає справжній runner (`AthenaException` і його підтипи, [DX-02](DX-02-exception-types.md)): тротлінг, збій запиту, тайм-аут, відкрите коло, зайнятий шлюз та інші |
| `AddFakeAthena` | ставить підставу на місце справжнього runner: для `IServiceCollection` і для `IRequestExecutorBuilder` |

### Запис запитів

`fake.Statements` — список у порядку надходження, безпечний для читання, поки запити ще надходять. Кожен запис — `RecordedAthenaStatement`: `Sql` (з `?` на місці параметрів), `Parameters` (літерали SQL), `Principal`, `WorkGroup`, увесь `Statement` з іншими властивостями (`QueryTimeout`, `CacheDuration`, …), `Kind` (`Execute`, `Start`, `Begin`), `Index`, а після відповіді — `IsCompleted`, `Result`, `Exception`, `Failed`. Запит записується, коли надходить, а результат дописується, коли підстава відповіла, тож запит, що чекає на очікування правила, видно як незавершений.

- `fake.Statements.Sql` — тексти всіх запитів по порядку: `Assert.Equal(expected, fake.Statements.Sql)`.
- `Single()` і `Single("фрагмент")` — єдиний запит (з фрагментом у тексті); якщо запитів не один, виняток `InvalidOperationException` перелічує, що записано, тож повідомлення про провал одразу показує SQL.
- `Matching("фрагмент")`, `Contains("фрагмент")`, `Last`, `Count`, індексатор, `Clear()` (забуває запити, правила лишаються). `ToString()` нумерує запити по одному в рядку.
- Фрагмент шукають без огляду на пробіли між словами й регістр: `"from \"zoo_db\".\"animals\""` знаходить `FROM "zoo_db"."animals"`.

### Заготовлені результати

Запит отримує відповідь від найновішого правила, яке підходить і ще має крок; коли таких немає — від `Default` (його задає `fake.Returns(...)`); коли немає й його — порожній результат без колонок і рядків, або, з `Strict = true`, виняток `InvalidOperationException`, що називає запит. Правило підходить за фрагментом тексту (`When("...")`), за регулярним виразом (`When(new Regex(...))`), за будь-якою властивістю запиту (`When(s => s.Principal == "tenant-1")`) або до всіх (`WhenAny()`).

```csharp
fake.When("FROM \"zoo_db\".\"animals\"").Returns(AthenaResults.Of(["id", "age"], ["a-1", 7], ["a-2", null]));
fake.When(s => s.Principal == "tenant-2").Returns(AthenaResults.Empty);
fake.WhenAny().Returns(statement => AthenaResults.Count(42));          // результат із запиту
fake.WhenAny().Returns(async (statement, token) => { await gate.Task; return AthenaResults.Empty; });   // ворота тесту
```

`AthenaResults.Of(колонки, рядки…)` пише значення так, як їх повертає Athena (рядки, числа, `bool`, `decimal`, `AthenaDecimal`, `Guid`, дати, час, моменти, `byte[]`, перелічення, `null`), тож `AthenaRowMapper` бібліотеки читає їх назад, як справжні. `AthenaResults.From(сутності)` робить колонку з кожної властивості-колонки сутності (імена, `[AthenaColumn]`, `[AthenaConverter]`, `[AthenaEnum]`, `[AthenaIgnore]` діють як у бібліотеки), а масиви й вкладені рядки пише JSON-ом так, як бібліотека їх читає. Результат містить усі колонки сутності, а не лише вибрані запитом: бібліотека це приймає.

Без власної статистики результат отримує статистику запиту (`fake-query-1`, `fake-query-2`, … нічого не просканував), бо її має кожен результат справжнього runner; вимикає це `GenerateStatistics = false`. `WithScannedBytes(байти, id)` додає свою (результат, у якого статистика вже є, лишається як є). Статистика результату потрапляє у відповідь GraphQL так само, як зі справжнім runner (`AddAthenaStatistics` і `IncludeStatisticsInExtensions`, див. [OBS-03](OBS-03-response-statistics-and-opentelemetry.md)).

### Збої, тротлінг і очікування

Крок правила може кинути виняток: `rule.Throws(AthenaFailures.Throttled(), times: 2)`. Кроки йдуть по черзі, кожен для стількох запитів, скільки каже `times`; крок без `times` діє завжди, тож додати крок після нього не можна: `InvalidOperationException` повідомляє, що наступний крок ніколи не настане. Правило, чиї кроки вичерпано, передає запити старішим правилам і `Default`. `rule.Calls` — скільки запитів правило відповіло, `rule.Reset()` стирає його кроки й лічильник.

```csharp
fake.WhenAny()
    .Throws(AthenaFailures.Throttled(), times: 2)                 // перші два запити — тротлінг
    .Returns(AthenaResults.From(animals), times: 1)               // третій — рядки
    .Throws(AthenaFailures.QueryFailed("late"));                  // усі наступні — збій запиту
```

| Збій | Код | Що в помилці |
| --- | --- | --- |
| `Throttled()` | `ATHENA_THROTTLED` | загальний текст про тротлінг |
| `QueryFailed(причина, errorCategory, errorType, retryable, queryExecutionId)` | `ATHENA_QUERY_FAILED`, а за `errorCategory: 1` — `ATHENA_SERVICE_ERROR` | `extensions`: `queryExecutionId`, `errorCategory` (`SYSTEM`, `USER`, `OTHER`), `errorType`, `retryable`; текст причини — лише в `AthenaQueryException` на `IError.Exception` для сервера |
| `QueryCancelled(причина, queryExecutionId)` | `ATHENA_QUERY_CANCELLED` | `queryExecutionId` |
| `QueryTimeout(час, queryExecutionId)`, `TotalTimeout(час)` | `ATHENA_QUERY_TIMEOUT` | запит довше за `QueryTimeout`; загальний час (з повторами) довший за `TotalTimeout` |
| `RequestFailed(awsErrorCode, текст)` | `ATHENA_REQUEST_FAILED` | `awsErrorCode`; текст — в `AthenaQueryException` |
| `ScanBudgetExceeded(просканувало, бюджет, id)`, `ResultTooLarge(межа, просканувало, id)` | `ATHENA_SCAN_BUDGET_EXCEEDED`, `ATHENA_RESULT_TOO_LARGE` | `dataScannedInBytes`, для результату ще `maxResultBytes` |
| `QueryTooLarge(довжина, межа)` | `ATHENA_QUERY_TOO_LARGE` | загальний текст |
| `Busy(причина)` | `ATHENA_BUSY` | черга шлюзу заповнена |
| `CircuitOpen(retryAfter)` | `ATHENA_CIRCUIT_OPEN` | `retryAfterSeconds` (цілі секунди) |
| `Of(код, текст)` | будь-який із `AthenaErrorCodes` | для кодів без фабрики (`ATHENA_QUOTA_EXCEEDED`, …) |

Тексти для клієнта — загальні, як у справжнього runner; те, що сказала Athena, лишається для сервера в `AthenaQueryException` на `IError.Exception`. `Throws(new TimeoutException())` чи будь-який інший виняток доходить до застосунку, як є; `Throws(statement => AthenaFailures…)` робить новий виняток для кожного запиту.

Очікування: `Returns(результат, delay: TimeSpan.FromSeconds(30))` і `Throws(збій, delay: …)` змушують підставу чекати перед відповіддю — повільна відповідь або запит, що довго тече й обривається тайм-аутом. Чекання йде за годинником підстави (`new FakeAthenaRunner(timeProvider)`): тест сам рухає годинник і не чекає справжнього часу. Скасування запиту переривають очікування; запит, скасований ще до початку, не записується. Результат можна й обчислити: `Returns(statement => …)` або `Returns(async (statement, token) => …)` — з воротами `TaskCompletionSource` тест тримає запит, поки не вирішить його відпустити.

### Де стоїть підстава

За замовчуванням (`FakeAthenaPlacement.InPlaceOfRunner`) підстава **і є** `IAthenaQueryRunner`: кеш шлюзу, об'єднання однакових запитів, черга, повтори й circuit breaker у ланцюжку не стоять. Причина: тест застосунку питає, який SQL порахував резолвер і що з відповіді вийшло у відповіді GraphQL; запис, у якому частину запитів з'їв кеш, а повтор тротлінгу здійснив шлюз, робить кожну перевірку залежною від налаштувань, які до резолвера не стосуються. Тому підстава бачить кожен запит і кожен збій рівно один раз.

`FakeAthenaPlacement.BelowCache` ставить підставу на місце Athena **під** кешем шлюзу (`CachingAthenaQueryRunner` будується так, як його будує `AddAthenaGateway`): однакові запити, що надійшли разом, доходять до підстави один раз, результат, який кеш тримає, не доходить удруге, працює `IAthenaCacheInvalidator`. Це спосіб перевірити налаштування кешу застосунку (`CacheDuration`, скидання кешу): підстава записує лише те, що пішло б в Athena. Чергу, повтори й circuit breaker справжнього runner підстава не відтворює в жодному з двох режимів: вони живуть у `AthenaQueryRunner`, а підстава стоїть на його місці.

### Запити, що читаються пізніше

Підстава реалізує `IAthenaStoredResultRunner` і `IAthenaJobRunner`, тож працюють `StreamAsync()`, читання збереженого результату по сторінках і запити у фоні (`StartJobAsync()` та `IAthenaJobs`; ручки запитів у фоні підписує `CursorSigningKey`, без нього `IAthenaJobs` кидає `InvalidOperationException`, як і зі справжнім runner). Запит відповідає одразу, результат лишається в підставі під ідентифікатором `fake-query-N`, а читання віддає його сторінками від одного до 999 рядків із маркером наступної сторінки (на останній маркера немає). Стан запитів у фоні — `fake.JobStatus` (за замовчуванням `Succeeded`; `Queued` і `Running` можна скасувати, після чого стан `Cancelled` з кодом `ATHENA_QUERY_CANCELLED`; `Failed` має код `ATHENA_QUERY_FAILED`); читання результату запиту, що ще не закінчився, дає `ATHENA_JOB_NOT_FINISHED`. Запит чи ручку, яких підстава не бачила, вона відхиляє як `ATHENA_REQUEST_FAILED`.

## Особливості й обмеження

- **Нічого не змінюється без пакета:** ядро про пакет не знає; пакет не міняє ядро. Змінено за замовчуванням: нічого.
- **Збої порівняно зі справжнім runner.** Тести пакета ганяють справжній `AthenaQueryRunner` над підставним клієнтом AWS і порівнюють його помилки з `AthenaFailures`: тип винятку, код, текст, `extensions` і `AthenaQueryException` збігаються для `Throttled`, `QueryFailed` (категорії 2, 3 і без категорії), збою сервісу (категорія 1), `QueryCancelled`, `RequestFailed` (з кодом AWS і без), `QueryTimeout`, `TotalTimeout`, `ScanBudgetExceeded`, `ResultTooLarge`, `QueryTooLarge`, `CircuitOpen`. `Busy` перевірено за кодом і початком тексту: причину в справжньому тексті пише черга.
- **Підстава не розбирає SQL і не перевіряє його:** що надійшло, те й записано й віддано правилам. Справжній runner відхиляє запит довший за `MaxQueryLength`, підстава — ні; щоб перевірити, як застосунок поводиться з такою відмовою, є `AthenaFailures.QueryTooLarge`.
- **Правила пишуть від загального до окремого:** найновіше правило, що підходить і має крок, перемагає старіші, тож тест може звузити спільне налаштування. `Default` питають останнім, хоч би коли його задали.
- **Фрагмент тексту не розрізняє регістр і пробіли,** отже `When("zoo_db")` підійде й до `ZOO_DB`. Для точного збігу — `When(s => s.Sql == "...")` або регулярний вираз.
- **Той самий виняток:** `Throws(exception)` кидає щоразу той самий екземпляр; новий виняток на кожен запит дає `Throws(statement => ...)`.
- **Колонки з `AthenaResults.From`:** усі колонки сутності, крім властивостей з `[AthenaIgnore]`. Складні значення пишуться JSON-ом з іменами колонок вкладеного типу (без вкладених властивостей з `[AthenaIgnore]`); значення, яке не має тексту Athena, `Of` відхиляє з `ArgumentException`.
- **Не перевірено на живій Athena:** підстава — не Athena. Форми помилок списано з коду справжнього runner і перевірено над підставним клієнтом AWS; того, що саме Athena повертає в `ErrorCategory` і `ErrorType`, пакет не знає.
- Не зроблено: підставний `IAmazonAthena` (нижчий рівень: повтори тротлінгу, черга й circuit breaker справжнього runner; для цього тести бібліотеки підставляють клієнта через NSubstitute — приклади в `AthenaQueryRunnerResilienceTests`); історія запитів (`IAthenaHistoryRunner`) і метадані таблиць та партицій (`IAthenaPartitionRunner`) — бібліотека відповідає `NotSupportedException`, що називає `FakeAthenaRunner` (перевірено для історії); те, що звертається до `IAmazonAthena` напряму, а не через runner (перевірка здоров'я, каталог таблиць динамічної схеми, перевірки при старті), підставою не підміняється; стан запитів у фоні один на всі запити (`fake.JobStatus`), окремого стану для кожного немає; переведення власних тестів репозиторію з приватного `FakeRunner` на пакет.

## Пов'язані пункти

- [PERF-01](PERF-01-throttling-and-retries.md) — Повтори тротлінгу роблять справжній runner і шлюз; підстава показує застосунку помилку, яка лишається після них
- [PERF-02](PERF-02-single-flight-and-cache.md) — Кеш шлюзу й об'єднання запитів: з `BelowCache` підстава стоїть під ними
- [PERF-05](PERF-05-circuit-breaker.md) — Відкрите коло як помилка `ATHENA_CIRCUIT_OPEN`
- [API-10](API-10-long-running-queries.md) — Запити у фоні, які підстава теж відтворює
- [API-11](API-11-streaming-results.md) — Потік рядків зі збереженого результату
- [OBS-03](OBS-03-response-statistics-and-opentelemetry.md) — Статистика результату підстави потрапляє у відповідь
- [DX-02](DX-02-exception-types.md) — `AthenaFailures` кидають ті самі `AthenaException` і підтипи, що справжній runner

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
