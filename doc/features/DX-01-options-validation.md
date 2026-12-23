# DX-01. Перевірка налаштувань під час старту

| | |
| --- | --- |
| Область | Конфігурація, сумісність, DX |
| Стан | реалізовано |
| Хто керує | сервер — бібліотека перевіряє налаштування, які він задав; клієнта не стосується |

## Призначення

Частина значень `AthenaOptions` раніше мовчки виправлялася або читалася не так, як їх задали: `MaxConcurrentQueries` і `CacheMaxEntries`, менші за 1, ставали 1; `ResultReuseMaxAge` у 30 секунд перетворювався на 0 хвилин, тобто вимикав повторне використання результатів; `MaxPollInterval`, коротший за `PollInterval`, ніхто не помічав, а `DefaultLimit`, більший за `MaxLimit`, тихо зменшувався. Тепер налаштування перевіряються, щойно їх уперше прочитано, а з хостом — під час його старту (`ValidateOnStart`): застосунок не стартує, і в одному повідомленні перелічено всі знахідки.

## Використання

Окремого виклику не треба: перевірку реєструє `AddAthenaGateway`.

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.MaxConcurrentQueries = 0;
    o.OutputLocation = "athena-results/out";
});
```

```
Microsoft.Extensions.Options.OptionsValidationException:
AthenaOptions.MaxConcurrentQueries (0) has to be positive.; AthenaOptions.OutputLocation ("athena-results/out") is not an S3 location: it starts with "s3://".
```

Що перевіряється:

| Що | Правило |
| --- | --- |
| `DefaultLimit`, `MaxLimit` | додатні, `DefaultLimit` ≤ `MaxLimit` |
| `MaxOffset`, `MaxQueuedQueries`, `MaxRetries`, `ScanEstimate`, `PartitionScanEstimates` | не від'ємні |
| `PriorityClasses`, `Priority` ([PERF-14](PERF-14-priority-classes.md)) | ім'я класу — ім'я схеми (літери, цифри, `_`, не з цифри); `MaxConcurrentQueries` класу не менший за 1; `WorkGroup` не порожній; клас не `null`; `Priority` у параметрах, сутності, полі чи операції називає оголошений клас |
| `MaxConcurrentQueries`, `CacheMaxEntries`, `MaxQueriesPerRequest`, `MaxPrincipalClients`, `StoredResultMaxRows`, `MaxQueryLength` | додатні |
| межі в байтах: `MaxScannedBytesPerRequest`, `MaxScannedBytesPerQuery`, `DailyScanQuota`, `MonthlyScanQuota`, `MaxResultBytes`, `CacheMaxBytes` | додатні (`null` знімає межу) |
| `PollInterval`, `QueryTimeout`, `StoredResultLifetime`, `PrincipalClientLifetime` | додатні; `MaxPollInterval` ≥ `PollInterval` |
| `TotalTimeout` | додатний або `Timeout.InfiniteTimeSpan` |
| `QueueTimeout`, `AuditTimeout` | не від'ємні або `Timeout.InfiniteTimeSpan` (нуль в `AuditTimeout` — чекати, скільки треба) |
| `RetryDelay`, `RelationBatchWindow`, `CacheDuration` | не від'ємні |
| `Jitter` | число від 0 до 1 ([PERF-04](PERF-04-jitter.md)) |
| `MetricDimensions`, `MetricDimensionLimit` | `MetricDimensions` називає лише наявні виміри; `MetricDimensionLimit` не менший за 1 ([OBS-05](OBS-05-metric-dimensions.md)) |
| `CircuitBreaker` | `FailureThreshold` не менше 1, `BreakDuration` додатний ([PERF-05](PERF-05-circuit-breaker.md)) |
| `DistributedCache` | не `null`; `MaxBytes`, `ImmutableLifetime` додатні; `Timeout` додатний або `Timeout.InfiniteTimeSpan`; `KeyPrefix` не порожній ([PERF-07](PERF-07-distributed-cache.md)) |
| `ExecutionIndex` | не `null`; `ImmutableLifetime` додатний; `Timeout` додатний або `Timeout.InfiniteTimeSpan`; `KeyPrefix` не порожній ([PERF-08](PERF-08-execution-index.md)) |
| `Invalidation` | не `null`; `MarkLifetime` додатний; `Timeout` додатний або `Timeout.InfiniteTimeSpan`; `KeyPrefix` не порожній ([PERF-11](PERF-11-cache-invalidation.md)) |
| `StaleWhileRevalidate` (у параметрах і в шарах) | не від'ємний ([PERF-12](PERF-12-stale-while-revalidate.md)) |
| `RevalidationRetryAfter` | додатний ([PERF-12](PERF-12-stale-while-revalidate.md)) |
| `AthenaWarmupOptions` ([PERF-13](PERF-13-cache-warmup.md)) | є хоча б одна операція; в кожної рівно одне з `Query` і `DocumentId`; `StartDelay` не від'ємний; `Interval` (і в операції) додатний; `Jitter` від 0 до 1; `MaxConcurrency` не менший за 1; суб'єкт не порожній |
| `ResultReuseMaxAge` | нуль (вимкнено) або цілі хвилини від 1 хвилини до 7 днів — Athena рахує цілі хвилини |
| `OutputLocation` | починається з `s3://` |
| `AddAthenaTableSet` | ключ — ім'я значення GraphQL, без повторів; у наборі є таблиця; типовий ключ — один із ключів; ім'я набору годиться для імені типу ([TEN-05](TEN-05-table-sets.md)); перевіряється під час оголошення, не запитом |
| `FilterOperators` (і в шарах) | імена не порожні; ім'я, якого немає в схемі, знаходить `AddAthenaSettingsCheck()` ([FLT-23](FLT-23-disable-filter-operators.md)) |
| `PrincipalOutputLocation` | починається з `s3://`, `{principal}` один раз у префіксі, не в назві бакета ([TEN-03](TEN-03-output-location-per-principal.md)) |
| `CursorSigningKey` | не порожній масив |
| `PreviousCursorSigningKeys`, `EncryptCursors` | не порожні ключі; обидва потребують `CursorSigningKey` ([SEC-18](SEC-18-cursor-key-rotation.md), [SEC-13](SEC-13-cursor-encryption.md)) |
| `FilterLimits` | додатні |
| `Arguments` | політика аргументів, яку може виконати клієнт ([SRC-26](SRC-26-client-argument-policy.md)) |
| `Entities[…]`, `Fields[…]` | власні значення шару за тими самими правилами; у повідомленні — шлях до значення: `AthenaOptions.Fields["Query.orders"].MaxLimit (0) has to be positive.` |

Перевірка налаштувань Hot Chocolate ([HC-01](HC-01-settings-consistency-check.md), `AddAthenaSettingsCheck()`) додатково знаходить ключ `Fields`, що не називає жодного поля схеми: `Fields["Query.order"]` замість `Fields["Query.orders"]` раніше мовчки нічого не змінював.

## Особливості й обмеження

- **Це суворіше, ніж було:** застосунок, що працював з `MaxConcurrentQueries = 0`, `ResultReuseMaxAge` у секундах чи `DefaultLimit` понад `MaxLimit`, тепер не стартує. Повідомлення каже, що саме змінити.
- **Без хоста** (власний `ServiceProvider`, тести) перевірка спрацьовує на першому читанні `IOptions<AthenaOptions>.Value`, тобто на першому запиті.
- **Шари перевіряються за власними значеннями:** поле може знизити лише `MaxLimit`, лишивши глобальний `DefaultLimit` 100, — тоді його сторінки мають `MaxLimit` рядків, це не помилка. Помилка — коли сам шар задає `DefaultLimit` більший за свій `MaxLimit`.
- **Атрибути `[AthenaSettings]` під час старту не видно:** їх значення перевіряє запит (як і раніше, політика аргументів з атрибута — помилкою поля). Рядки порядку `DefaultOrder` / `ForcedOrder` потребують сутності й теж перевіряються запитом ([GQL-16](GQL-16-server-sort-order.md)).
- Ключі `Entities` не звіряються зі схемою: сутність, поля якої будує `AddAthenaEntity`, за типом резолвера не видно.
- Перевірка ключів `Fields` працює лише з `AddAthenaSettingsCheck()` і, як інші знахідки HC-01, типово лише попереджає.

## Пов'язані пункти

- [HC-01](HC-01-settings-consistency-check.md) — Перевірка налаштувань Hot Chocolate проти налаштувань шлюзу
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань
- [COST-23](COST-23-default-cost-limits.md) — Типові межі вартості
- [SRC-26](SRC-26-client-argument-policy.md) — Політика аргументів клієнта
- [PERF-04](PERF-04-jitter.md) — `Jitter` має бути числом від 0 до 1
- [OBS-05](OBS-05-metric-dimensions.md) — `MetricDimensionLimit` не менший за 1, виміру, якого немає, відмовляють
- [PERF-05](PERF-05-circuit-breaker.md) — `CircuitBreaker.FailureThreshold` і `BreakDuration` перевіряються під час старту
- [PERF-07](PERF-07-distributed-cache.md) — `DistributedCache` перевіряється під час старту
- [PERF-08](PERF-08-execution-index.md) — `ExecutionIndex` перевіряється під час старту
- [PERF-11](PERF-11-cache-invalidation.md) — `Invalidation` перевіряється під час старту
- [PERF-12](PERF-12-stale-while-revalidate.md) — `StaleWhileRevalidate` і `RevalidationRetryAfter` перевіряються під час старту
- [PERF-13](PERF-13-cache-warmup.md) — Параметри прогрівача перевіряються під час старту
- [PERF-14](PERF-14-priority-classes.md) — Класи пріоритету й призначені класи перевіряються під час старту
- [DX-03](DX-03-roslyn-analyzers.md) — Аналізатори Roslyn: перевірка коду під час збирання
- [DX-06](DX-06-configuration-binding.md) — Перевірка секції конфігурації йде до перевірки значень
- [API-32](API-32-sdk-retries.md) — `SdkRetries.MaxErrorRetry`, `Mode` і `Check` перевіряються разом з рештою
- [OBS-08](OBS-08-slow-query-log.md) — нові правила: поріг у грошах потребує `PricePerTerabyte`, від'ємні пороги й невідомий `Level` відхиляються

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
