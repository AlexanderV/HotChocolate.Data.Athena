# OBS-11. Глибока перевірка готовності

| | |
| --- | --- |
| Область | Спостережуваність і аудит |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — реєстрація перевірок і `AthenaOptions.Health`; клієнтської ручки немає |

## Призначення

`AddAthena()` ([OBS-04](OBS-04-health-check.md)) — одна перевірка на все: на кожну пробу вона викликає `GetWorkGroup`, нічого не кешує й не знає про circuit breaker. Оркестратор питає часто (Kubernetes — кожні кілька секунд, і кожен екземпляр окремо), тож проби витрачають квоту викликів AWS; а якщо ту саму перевірку підключити як `liveness`, то збій Athena виглядає як збій самого шлюзу, і оркестратор перезапускає сервіс, якому перезапуск не допоможе.

Тепер перевірок дві, з різними запитаннями:

| Перевірка | Тег | Питання | Викликає AWS |
| --- | --- | --- | --- |
| `AddAthenaLiveness()` | `live` | чи працює сам шлюз | ні, ніколи |
| `AddAthenaReadiness()` | `ready` | чи може шлюз обслуговувати запити: Athena відповідає в кожному workgroup, яким він користується | так, але не частіше за вікно кешу |

Готовність глибока: для кожного workgroup шлюзу — `GetWorkGroup` (стан) і `SELECT 1` (Athena приймає запит, пише результат туди, де каже шлюз, і шлюз може його прочитати). `SELECT 1` нічого не сканує. Результат кешується на короткий час і ділиться між пробами; стан circuit breaker'а ([PERF-05](PERF-05-circuit-breaker.md)) читається щоразу.

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.WorkGroup = "interactive";
    o.PriorityClasses["REPORT"] = new AthenaPriorityClass { WorkGroup = "reports" };
    o.WorkGroupCheck.AdditionalWorkGroups.Add("adhoc");     // workgroup, який шлюз бере лише під час виконання

    o.Health.Depth = AthenaReadinessDepth.Query;            // Query (типово): GetWorkGroup і SELECT 1; WorkGroups: лише GetWorkGroup
    o.Health.CacheDuration = TimeSpan.FromSeconds(30);      // скільки живе відповідь «готовий»; 0 — без кешу
    o.Health.FailureCacheDuration = TimeSpan.FromSeconds(5);// скільки живе будь-яка інша відповідь
    o.Health.ProbeTimeout = TimeSpan.FromSeconds(10);       // скільки може тривати одна перевірка з усіма workgroup
});

builder.Services.AddHealthChecks()
    .AddAthenaLiveness()      // ім'я athena-live, тег live
    .AddAthenaReadiness();    // ім'я athena-ready, тег ready

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = r => r.Tags.Contains(AthenaHealthTags.Live) });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = r => r.Tags.Contains(AthenaHealthTags.Ready) });
```

У Kubernetes `livenessProbe` дивиться на `/health/live`, `readinessProbe` — на `/health/ready`. За замовчуванням ASP.NET Core віддає для `Healthy` і `Degraded` код 200, для `Unhealthy` — 503; `HealthCheckOptions.ResultStatusCodes` це змінює.

Ім'я, статус збою й теги задаються в реєстрації: `AddAthenaReadiness("name", failureStatus: HealthStatus.Degraded, tags: ["ready", "athena"])`. Теги з параметра замінюють типовий, а не додаються до нього. `failureStatus` — статус будь-якого збою Athena чи відкритого кола (типово `Unhealthy`): «Athena лежить» можна показати як `Degraded` (200), якщо шлюз має чим бути корисним і без неї — скажімо, віддавати кеш.

Приклад відповіді готовності з `Data` (без `IncludeErrorDetails`):

```json
{ "depth": "query", "workGroups": 2, "circuit": "closed", "cached": true, "checkedAt": "2026-12-23T12:00:00.0000000+00:00" }
```

`AddAthena()` лишається як було: ім'я `athena`, без тегів, `GetWorkGroup` налаштованого workgroup на кожну пробу без кешу.

Потрібні дозволи IAM: `athena:GetWorkGroup`, `athena:StartQueryExecution`, `athena:GetQueryExecution`, `athena:GetQueryResults` (і `athena:StopQueryExecution`, коли проба не вклалася в час), а ще запис результатів у S3 workgroup'а — ті самі, що потрібні шлюзу для звичайних запитів.

## Що робить проба

Для кожного workgroup, паралельно:

1. `GetWorkGroup`. Не вдалося викликати (облікові дані, регіон, дозвіл, мережа, немає такого workgroup) — збій: `Unhealthy` (або `failureStatus`), опис `Athena is not reachable.`, виняток лишається в результаті. Workgroup не `ENABLED` — `Degraded`, опис `The workgroup is DISABLED.`; запит туди не надсилається, бо його однак відхилили б.
2. Лише з `Depth = Query`: `SELECT 1` у цьому workgroup з коментарем `/* athena-gateway probe=readiness */` перед запитом — щоб проби було видно в історії запитів Athena й у CloudTrail. Відповідь має бути одним рядком зі значенням `1`; інша відповідь, помилка запиту чи відхилений виклик — збій (`The probe query failed.`, `The probe query returned an unexpected result.`).

Проба не сканує даних (`SELECT 1` не читає таблиць), проходить той самий захист шлюзу, що й усі запити (`PrestoSqlAntlrProcessor`: один запит, лише `SELECT`) — перевірено тестом. Athena може рахувати мінімальний обсяг на запит (за прайсом AWS) — не перевірено на живій Athena.

Проба — не запит користувача й відрізняється від нього так:

| | Запит користувача | Проба |
| --- | --- | --- |
| кеш шлюзу й злиття однакових запитів ([PERF-02](PERF-02-single-flight-and-cache.md)) | перед ним | ні: викликається `AthenaQueryRunner`, а не `IAthenaQueryRunner` |
| повторне використання результату Athena ([API-02](API-02-idempotent-start-and-result-reuse.md)) | за `ResultReuseMaxAge` | вимкнено: давній результат нічого не доводить |
| перезапуск після помилки, що її можна повторити | `MaxRetries` | ніколи |
| черга шлюзу ([PERF-03](PERF-03-bounded-queue.md)) | займає місце | не займає: зайнятий шлюз — не неготовий |
| circuit breaker | питає й рахується | ні: не відкриває, не закриває, не займає місця запиту, що пробує після перерви |
| метрика `athena.queries`, `athena.query.duration`, прочитані рядки й байти | рахує | не рахує |
| події `QueryStarted` і `QueryCompleted` ([HC-09](HC-09-diagnostic-event-listener.md)) | отримують | не отримують |
| аудит ([OBS-02](OBS-02-audit.md)) | запис про кожен запит GraphQL пише область запиту | проба йде повз область запиту й виконуваний запит (`AthenaPrestoExecutable`), де пишеться аудит, тож запису не лишає (за будовою коду; окремим тестом не закріплено) |
| метрики викликів API (`athena.polls`, `athena.api.throttled`, `athena.query.failures`) | рахує | рахує: це справжні виклики й справжній збій |
| `ApiRateLimits`, політика викликів ([PERF-15](PERF-15-resilience-policy.md)) | проходять | проходять: лише виклики запиту; `GetWorkGroup` іде напряму, як у startup-перевірці |
| клієнт | клієнт суб'єкта, якщо є фабрика | клієнт шлюзу (зареєстрований `IAmazonAthena`) |

## Які workgroup перевіряються

Шлюз не знає наперед лише того, що вирішується під час виконання. Решту бере з налаштувань сервера:

- `AthenaOptions.WorkGroup` (`primary`, якщо не задано);
- `WorkGroup` усіх `PriorityClasses` ([PERF-14](PERF-14-priority-classes.md));
- `WorkGroup` шарів `Entities`, `Fields` і `Operations[*].Query` ([API-20](API-20-settings-layers.md); `AddAthenaEntity<T>` пише в `Entities`);
- `WorkGroupCheck.AdditionalWorkGroups` — для того, що налаштування сервера не показують: `.WithWorkGroup(...)` у резолвері, `[AthenaSettings(WorkGroup = ...)]`, відповідь `AddAthenaUserSettings`.

Ті самі workgroup читає й перевірка під час старту ([API-06](API-06-workgroup-check-at-startup.md)): набір один. Повторення зникають: workgroup перевіряється раз.

## Кеш

Відповідь зберігається в екземплярі шлюзу: `CacheDuration` (30 с), якщо готовий, інакше `FailureCacheDuration` (5 с) — щоб одужання було видно скоро, а Athena, яка лежить, не відповідала на кожну пробу. Проби всередині вікна не роблять жодного виклику AWS: `Data["cached"] = true`, `Data["checkedAt"]` — коли перевірка була насправді. Вікно кінчається рівно через `CacheDuration`. `CacheDuration = 0` вимикає кеш.

Проби, що надійшли, поки перевірка триває (пачка проб оркестратора, кілька реєстрацій, `/health/ready` на кількох портах), чекають на неї, а не запускають свою. Той, хто припинив чекати (його токен скасовано), не зупиняє перевірку для решти. Усі реєстрації `AddAthenaReadiness` ділять одне вікно, хоч би яке в них було ім'я. Годинник — `TimeProvider` із контейнера.

Перевірка, що не вклалася в `ProbeTimeout`, — збій `Athena did not answer within 10 s.`; запит `SELECT 1`, що ще біг, зупиняється (`StopQueryExecution`).

## Circuit breaker

Стан кола ([PERF-05](PERF-05-circuit-breaker.md)) не кешується: він читається в кожній пробі, нічого не коштує й вирішує до того, як питають Athena (відкрите коло повідомляється навіть тоді, коли в кеші лежить «готовий»).

| Коло | Відповідь | Виклики AWS |
| --- | --- | --- |
| закрите | як вирішила перевірка; `Data["circuit"] = "closed"` | за кешем |
| відкрите | збій (`Unhealthy` або `failureStatus`): `Athena is not answering: the circuit of the gateway is open for another 20 s.`, `Data["circuit"] = "open"`, `Data["retryAfterSeconds"]` (з округленням угору) | жодного |
| напіввідкрите (перерва минула, запит ще не пробував) | проба йде; якщо вона вдала — `Degraded`: `The circuit of the gateway is half-open: the next query tries Athena again.`; якщо ні — збій | за кешем |

Проба коло не чіпає: ні відкрите коло вона не закриває вдалою пробою, ні напіввідкрите не відкриває невдалою, ні не бере місця запиту, що пробує. Коло закривається запитом користувача. Це не дає зайти в глухий кут: поки коло відкрите, оркестратор знімає екземпляр із ротації, і запитів немає; але щойно перерва мине, перевірка знову питає Athena, і вдала проба повертає екземпляр (`Degraded` — це 200), після чого перший запит і закриває коло. Невдалі проби не наближають відкриття кола: вони не рахуються в `FailureThreshold`.

## Особливості й обмеження

- Для `Depth = Query` потрібен `AddAthenaGateway`: проба йде через його виконавця. Без нього перевірка відповідає збоєм із поясненням, а не виняток. `Depth = WorkGroups` потребує лише `IAmazonAthena` й `IOptions<AthenaOptions>`.
- Опис і `Data` за замовчуванням не містять ні назв workgroup, ні тексту AWS (сторінка health check часто публічна, [SEC-14](SEC-14-client-error-policy.md)). З `IncludeErrorDetails` опис називає workgroup і причину, а `Data` має `workGroup:<назва>` для кожного. Для кількох workgroup опис — `1 of 3 workgroups are not ready.`; найгірший статус визначає загальний.
- Затримка: збій, якого ще не було в кеші, видно не раніше ніж через `CacheDuration` у найгіршому разі. Коло — одразу.
- `ProbeTimeout` має бути меншим за час, який дає перевірці сам ASP.NET Core (`HealthCheckRegistration.Timeout`, типово 30 с): інакше раніше спрацює той, а не цей.
- Кеш у кожного екземпляра свій: N екземплярів роблять N перевірок за вікно.
- Workgroup, що не `ENABLED`, дає `Degraded`, тобто код 200 за замовчуванням. Якщо його відключення має знімати екземпляр із ротації, задайте `ResultStatusCodes[Degraded] = 503`.
- Проба не знає workgroup, які шлюз бере лише під час виконання (див. вище) — їх додають до `AdditionalWorkGroups`.
- Не зроблено: перевірка клієнтів суб'єктів ([TEN-01](TEN-01-client-per-principal.md)); закриття кола вдалою пробою; окремий `startup`-тег; стан кола в `AddAthena()`. Не перевірено на живій Athena: перевірено лише на підставному клієнті й підставному годиннику.

## Пов'язані пункти

- [OBS-04](OBS-04-health-check.md) — Health check: `AddAthena()` лишається
- [PERF-05](PERF-05-circuit-breaker.md) — Circuit breaker: його стан читає готовність
- [PERF-14](PERF-14-priority-classes.md) — Класи пріоритету: їхні workgroup перевіряються
- [API-06](API-06-workgroup-check-at-startup.md) — Перевірка workgroup під час старту: той самий набір workgroup
- [SEC-14](SEC-14-client-error-policy.md) — Що показує опис перевірки
- [PERF-02](PERF-02-single-flight-and-cache.md) — Кеш шлюзу, повз який іде проба

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
