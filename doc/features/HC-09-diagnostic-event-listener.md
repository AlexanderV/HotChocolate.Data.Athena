# HC-09. Власні діагностичні події: `IAthenaDiagnosticEventListener`

| | |
| --- | --- |
| Область | Hot Chocolate |
| Стан | реалізовано; перевірено модульними тестами (25 тестів) і на Trino 435 (1 тест); на живій Athena не запускалось |
| Хто керує | лише сервер: слухач реєструється в `IServiceCollection`; без слухачів події нічого не коштують. Клієнт їх не бачить |

## Призначення

Лічильники й трасування ([OBS-03](OBS-03-response-statistics-and-opentelemetry.md)) кажуть, скільки запитів було й скільки вони тривали, але не кажуть, що саме відбулося з окремим запитом: які спроби він мав, чи його гальмував Athena, чи результат узято з кешу, чи запит приєднався до такого самого, що вже виконувався. Так само, як Hot Chocolate дає `IExecutionDiagnosticEventListener`, бібліотека дає свій інтерфейс: сервер пише слухача й кладе події туди, куди йому треба, — у свою телеметрію, у журнал, у тест.

## Використання

```csharp
public sealed class QueryEvents : AthenaDiagnosticEventListener
{
    public override void QueryCompleted(AthenaQueryCompletedEvent e)
        => Console.WriteLine($"{e.Outcome} after {e.Attempts} attempt(s), {e.Duration.TotalMilliseconds} ms: {e.Sql}");

    public override void CacheHit(AthenaCacheHitEvent e)
        => Console.WriteLine($"from the cache, {e.Age} old");
}

builder.Services.AddAthenaGateway();
builder.Services.AddAthenaDiagnosticListener<QueryEvents>();   // або AddAthenaDiagnosticListener(new QueryEvents())
```

`AthenaDiagnosticEventListener` — база з порожніми методами, достатньо перевизначити потрібні. Інтерфейс `IAthenaDiagnosticEventListener` можна реалізувати й напряму: тоді потрібні всі методи. Слухачів може бути скільки завгодно, кожен отримує кожну подію.

## Події

| Метод | Коли | Що в події |
| --- | --- | --- |
| `QueryStarted` | Athena прийняла запит (після очікування місця в черзі шлюзу); на кожну спробу, тож перезапуск дає ще одну | `QueryExecutionId`, `Attempt` (з нуля), `Sql`, `Principal`, `WorkGroup` |
| `QueryCompleted` | запит закінчився: одна подія на запит, з урахуванням усіх спроб | `Outcome` (`Succeeded`, `Failed`, `TimedOut`, `Cancelled`), `Duration` (разом з очікуванням у черзі), `Attempts`, `QueryExecutionId` останньої спроби, `DataScannedInBytes`, `ReusedPreviousResult`, `ErrorCode`, `Sql`, `Principal` |
| `QueryRetried` | запит упав із помилкою, яку Athena дозволяє повторити, і шлюз запускає його ще раз | `QueryExecutionId` невдалої спроби, `Attempt` (невдала), `Delay` перед наступною, `Reason` |
| `ApiThrottled` | виклик API Athena стримано: Athena відповіла «забагато запитів», або обмежувач шлюзу ([API-25](API-25-api-rate-limit.md)) тримав виклик | `Call` (`start`, `status`, `results`, `other`), `Source` (`Athena` або `Gateway`), `Attempt`, `Delay`, `GaveUp` (повторів більше немає: виклик закінчується помилкою `ATHENA_THROTTLED`) |
| `CacheHit` | запит узято з кешу результатів ([PERF-02](PERF-02-single-flight-and-cache.md)) | `Sql`, `Principal`, `CachedAt`, `Age`, `Distributed` (результат з розподіленого кешу, [PERF-07](PERF-07-distributed-cache.md), або з запиту іншого екземпляра, [PERF-08](PERF-08-execution-index.md), а не з пам'яті екземпляра), `Stale` (результат старший за `CacheDuration` і віддано його у вікні [PERF-12](PERF-12-stale-while-revalidate.md)) |
| `CacheRevalidated` | протермінований результат ([PERF-12](PERF-12-stale-while-revalidate.md)) оновлено у фоні або оновлення не вдалося | `Sql`, `Principal`, `Succeeded` (новий результат у кеші), `ErrorCode` (код помилки, коли вона є й має код, інакше `null`); скасоване оновлення подією не стає |
| `CacheWarmed` | прогрівач кешу ([PERF-13](PERF-13-cache-warmup.md)) виконав операцію | `Operation` (ім'я), `Refresh` (результати замінювались, а не читались з кешу), `Succeeded`, `ErrorCode` (код першої помилки, коли вона є й має код), `Duration`; скасований запуск подією не стає |
| `FlightJoined` | такий самий запит уже виконується, і цей приєднався до нього замість запускати свій | `Sql`, `Principal`, `Waiters` (з урахуванням нового) |
| `CircuitStateChanged` | circuit breaker ([PERF-05](PERF-05-circuit-breaker.md)) змінив стан: закрився, відкрився чи став напіввідкритим | `State`, `PreviousState`, `Failures` (скільки запитів поспіль упало перед відкриттям; 0, коли закрився), `OpenFor` (на скільки відкрився, інакше `null`) |
| `CacheInvalidated` | кеш шлюзу скинуто за таблицею чи повністю ([PERF-11](PERF-11-cache-invalidation.md)) | `Table` (нормалізована назва; `null` для повного скидання), `Entries` (скільки результатів скинуто з пам'яті екземпляра), `Shared` (чи записано мітку для спільних шарів) |

`Sql` у подіях такий, як у журналах і трасуванні: значення замінено на `?`, якщо `IncludeValuesInDiagnostics` не ввімкнено ([SEC-06](SEC-06-values-in-logs-and-traces.md)). Слухач не отримує тексту, якого немає в журналі.

## Особливості й обмеження

- Слухач викликається синхронно з того потоку, що веде запит, і з багатьох потоків одразу: метод має бути швидким і потокобезпечним. Довгу роботу слухач ставить у чергу сам.
- Збій слухача не псує запит: виняток ловиться, пишеться в журнал з рівнем `Warning`, а решта слухачів подію отримує.
- `QueryCompleted` приходить і для запиту, який до Athena не дійшов (занадто довгий, черга переповнена, час вичерпано в черзі): `Attempts` = 0, `QueryExecutionId` = `null`, а `QueryStarted` перед ним немає.
- Події кешу ([PERF-02](PERF-02-single-flight-and-cache.md)) приходять із `CachingAthenaQueryRunner`: запит, який кеш відповів сам або до якого приєднав, не доходить до виконавця запитів, тож `QueryStarted` і `QueryCompleted` для нього немає.
- Події походять від виконавця запитів, а не від поля GraphQL: у них немає поля, користувача запиту й аргументів клієнта, лише те, що знає шлюз (`Principal` з `AthenaStatement`). Поле й користувача дає запис аудиту ([OBS-02](OBS-02-audit.md)).
- Запит, що біжить сам (`BeginAsync`, [API-10](API-10-long-running-queries.md)), і читання сторінок збереженого результату (`ReadAsync`, [API-04](API-04-stored-result-paging.md)) подій `QueryStarted` і `QueryCompleted` не дають: це виклики, які не чекають виконання запиту. `StartAsync` збереженого результату запит виконує, і події дає.
- Лічильники `athena.*` лишаються як були: слухач їх не замінює.

## Пов'язані пункти

- [OBS-01](OBS-01-statistics-and-logging.md) — статистика запиту й журналювання
- [OBS-03](OBS-03-response-statistics-and-opentelemetry.md) — лічильники й трасування
- [OBS-02](OBS-02-audit.md) — запис аудиту
- [SEC-06](SEC-06-values-in-logs-and-traces.md) — значення в журналах і трасуванні
- [PERF-01](PERF-01-throttling-and-retries.md) — тротлінг і повтори
- [PERF-02](PERF-02-single-flight-and-cache.md) — кеш результатів і один виконавець на однакові запити
- [API-25](API-25-api-rate-limit.md) — обмеження викликів API
- [PERF-04](PERF-04-jitter.md) — `QueryRetried` і `ApiThrottled` називають паузу з випадковим відхиленням, яку справді чекали
- [PERF-05](PERF-05-circuit-breaker.md) — Подія `CircuitStateChanged`
- [PERF-11](PERF-11-cache-invalidation.md) — Подія `CacheInvalidated`
- [PERF-12](PERF-12-stale-while-revalidate.md) — Подія `CacheRevalidated` і `CacheHit.Stale`
- [PERF-13](PERF-13-cache-warmup.md) — Подія `CacheWarmed`
- [PERF-15](PERF-15-resilience-policy.md) — З політикою викликів `ApiThrottled` приходить за кожну спробу, яку Athena притримала, і ще раз із `GaveUp = true`, коли конвеєр здався; `Delay` у ній нуль
- [PERF-07](PERF-07-distributed-cache.md) — `CacheHit.Distributed`: результат прийшов зі спільного кешу
- [PERF-08](PERF-08-execution-index.md) — `CacheHit.Distributed` і для результату, прочитаного з запиту іншого екземпляра
- [API-32](API-32-sdk-retries.md) — `ApiThrottled` рахує спроби шлюзу, а не запити SDK
- [API-27](API-27-named-queries.md) — виклики named queries дають `ApiThrottled` з видом `Other`
- [OBS-08](OBS-08-slow-query-log.md) — нова подія `SlowQuery`, метод інтерфейсу з типовим порожнім тілом

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
