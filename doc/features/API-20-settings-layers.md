# API-20. Шари серверних налаштувань

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано |
| Хто керує | сервер — атрибутом, кодом або конфігурацією |

## Призначення

Більшість налаштувань шлюзу була лише глобальною: одна межа рядків, один таймаут, один строк кешу для всіх таблиць і всіх полів. Поле експорту потребує більшої межі й довшого таймауту, таблиця журналів — іншого workgroup, довідник — довшого кешу. Тепер є один тип `AthenaSettings`, у якому кожне значення необов'язкове, і шари, що накладаються один на один:

```text
глобально (AthenaOptions) → сутність → поле → операція → користувач → код резолвера
```

Вужчий шар має перевагу й може значення як зменшити, так і збільшити. Чого шар не задав, те береться з попереднього.

| Налаштування | Що означає |
| --- | --- |
| `DefaultLimit`, `MaxLimit` | типова й найбільша кількість рядків |
| `MaxOffset` | найбільший `skip`; `AthenaSettings.Unlimited` знімає межу |
| `Arguments` | що клієнт може робити з аргументами `[UseAthenaArguments]`: дозвіл, типове значення, межі ([SRC-26](SRC-26-client-argument-policy.md)) |
| `StoredResultMaxRows` | розмір збереженого результату ([API-04](API-04-stored-result-paging.md)) |
| `RequirePartitionFilter`, `RequireAllPartitionFilters`, `RequireBoundedPartitionRanges` | вимога фільтра по партиції: хоча б за однією колонкою або за всіма ([COST-06](COST-06-partition-column-policy.md)); обидві межі діапазону ([COST-07](COST-07-partition-range-width.md)) |
| `WorkGroup` | workgroup запиту |
| `Priority` | клас запитів у черзі шлюзу, з його workgroup ([PERF-14](PERF-14-priority-classes.md)) |
| `OutputLocation`, `PrincipalOutputLocation` | місце результатів у S3 і шаблон із `{principal}` для запитів суб'єкта ([TEN-03](TEN-03-output-location-per-principal.md)) |
| `TotalTimeout` | загальний дедлайн; `Timeout.InfiniteTimeSpan` знімає його |
| `QueryTimeout` | час одного виконання в Athena |
| `MaxRetries` | перезапуски запиту після помилки, яку можна повторити |
| `CacheDuration` | кеш шлюзу; нуль вимикає |
| `StaleWhileRevalidate` | скільки після `CacheDuration` ще віддається протермінований результат ([PERF-12](PERF-12-stale-while-revalidate.md)); нуль вимикає |
| `ResultReuseMaxAge` | повторне використання результатів Athena; нуль вимикає |
| `UseExecutionParameters` | параметризоване виконання |
| `MaxQueryLength` | межа довжини SQL |
| `MaxScannedBytesPerQuery` | байти, які може просканувати один запит Athena ([COST-11](COST-11-stop-query-over-budget.md)); `long.MaxValue` знімає межу |
| `MaxFilterPredicates`, `MaxFilterDepth`, `MaxFilterListSize`, `MaxFilterPatternLength`, `MaxFilterRelations` | складність фільтра ([SEC-05](SEC-05-filter-complexity-limits.md)); `Unlimited` знімає межу |
| `NullHandling`, `InvalidValueHandling`, `NonFiniteNumberHandling` | читання значень ([BUG-04](BUG-04-null-in-non-null-fields.md), [BUG-05](BUG-05-invalid-values.md), [BUG-07](BUG-07-nan-and-infinity.md)) |
| `RelationBatchWindow` | вікно пакетування зв'язку; на властивості зв'язку `RelationBatchWindowMilliseconds` ([SRC-29](SRC-29-relation-settings.md)) |
| `JoinRelations` | читати зв'язки з `Join = true` з'єднанням з батьком; `false` — кожен окремим запитом ([SRC-09](SRC-09-join-for-to-one-relations.md)) |
| `BatchByKey` | читати поля «запис за ключем» одним `IN (...)` на пакет; `false` — кожне поле своїм запитом ([HC-08](HC-08-by-key-batching.md)) |
| `AuditDetail` | скільки запиту потрапляє в запис аудиту; `Off` вимикає запис ([OBS-02](OBS-02-audit.md)) |

## Використання

**Сутність** — атрибутом на класі, кодом під час старту або конфігурацією:

```csharp
[AthenaSettings(WorkGroup = "logs", DefaultLimit = 50, MaxLimit = 500, CacheSeconds = 0)]
public class AccessLog { … }

builder.Services
    .AddAthenaGateway()
    .ConfigureAthenaEntity<Country>(s => s.CacheDuration = TimeSpan.FromHours(1));
```

**Поле** — атрибутом на резолвері (або на властивості зі зв'язком `[AthenaRelation]`), кодом під час старту, конфігурацією або в самому резолвері:

```csharp
[AthenaSettings(MaxLimit = 100_000, TotalTimeoutSeconds = 600, MaxOffset = AthenaSettingsAttribute.Unlimited)]
public IExecutable<Order> GetOrdersForExport(IResolverContext context)
    => context.AthenaQuery<Order>("orders");

public IExecutable<Order> GetOrders(IResolverContext context)
    => context.AthenaQuery<Order>("orders").WithSettings(s => s.ResultReuseMaxAge = TimeSpan.FromMinutes(30));

builder.Services.ConfigureAthenaField("Query.orders", s => s.DefaultLimit = 25);
```

**Конфігурація** — ті самі шари без перекомпіляції; ключ сутності — ім'я класу (або повне ім'я з простором імен), ключ поля — `ТипGraphQL.поле`:

```json
{
  "Athena": {
    "DefaultLimit": 100,
    "Entities": { "AccessLog": { "MaxLimit": 500, "RequirePartitionFilter": true } },
    "Fields": { "Query.ordersForExport": { "MaxLimit": 100000, "TotalTimeout": "00:10:00" } }
  }
}
```

```csharp
builder.Services.Configure<AthenaOptions>(builder.Configuration.GetSection("Athena"));
```

Порядок накладання повністю:

1. `AthenaOptions` — глобально;
2. `[AthenaSettings]` на класі сутності;
3. `AthenaOptions.Entities` (конфігурація, `ConfigureAthenaEntity<T>`);
4. `[AthenaSettings]` на резолвері поля;
5. `AthenaOptions.Fields` (конфігурація, `ConfigureAthenaField`);
6. `AthenaOptions.Operations[хеш]` — відома операція ([COST-18](COST-18-operation-settings.md));
7. шар користувача — `AddAthenaUserSettings` ([TEN-04](TEN-04-user-settings.md));
8. `.WithSettings(...)` у резолвері.

## Особливості й обмеження

- На одному рівні конфігурація йде після атрибута: значення з файлу можна змінити без збірки. Але атрибут поля сильніший за конфігурацію сутності — поле вужче.
- Запит поза резолвером (`IAthenaQueryFactory`, DataLoader) має лише шари сутності й `.WithSettings(...)`.
- Для агрегації сутністю є та, чиї рядки агрегуються; для зв'язку — дочірня сутність, а полем — властивість зі зв'язком. Пакет ключів зв'язку обмежує `MaxLimit` цих шарів.
- `.WithTimeout(...)` ([BUG-12](BUG-12-total-timeout.md)) лишається «не довше ніж»: діє коротший із нього й `TotalTimeout` шарів. Подовжити дедлайн понад глобальний можна шаром `TotalTimeout`.
- `.WithWorkGroup(...)`, `.WithMaxOffset(...)`, `.AllowFullScan()` і `[AthenaFilterLimits]` діють, як і раніше, і мають перевагу над шарами.
- Кеш шлюзу ([PERF-02](PERF-02-single-flight-and-cache.md)) віддає результат не старший, ніж дозволяє поле, яке читає, — хоч би хто його зберіг. Запити з різними таймаутами, повторами чи строком повторного використання між собою не об'єднуються.
- **Не входять у шари** й лишаються глобальними:
  - бюджет сканування на GraphQL-запит (`MaxScannedBytesPerRequest`) і кількість запитів — вони стосуються всього запиту, а не поля ([COST-18](COST-18-operation-settings.md) і [TEN-04](TEN-04-user-settings.md) задають їх окремо);
  - паралелізм, черга, затримка повторів, інтервали опитування — це стан одного `AthenaQueryRunner` (TEN-06);
  - ключ підпису курсорів, база й каталог.
- Власний `IAthenaQueryRunner` дістає значення шарів у `AthenaStatement` (`WorkGroup`, `Timeout`, `QueryTimeout`, `MaxRetries`, `ResultReuseMaxAge`, `CacheDuration`, `StaleWhileRevalidate`); `null` означає глобальне значення.
- Помилка в ключі `Fields` (`Query.order` замість `Query.orders`) нічого не змінює; її знаходить перевірка налаштувань `AddAthenaSettingsCheck()`, а значення шарів перевіряються під час старту — [DX-01](DX-01-options-validation.md). Ключі `Entities` зі схемою не звіряються.
- Шар користувача (значення залежно від ролі чи орендаря) — [TEN-04](TEN-04-user-settings.md).

## Пов'язані пункти

- [COST-01](COST-01-row-limit.md) — Ліміт рядків
- [COST-03](COST-03-offset-limit.md) — Межа для `skip`
- [SEC-05](SEC-05-filter-complexity-limits.md) — Обмеження складності фільтра
- [BUG-12](BUG-12-total-timeout.md) — Загальний дедлайн запиту
- [API-14](API-14-workgroup-per-query.md) — Workgroup, каталог і база на запит
- [PERF-14](PERF-14-priority-classes.md) — `Priority` призначає клас запитам шаром
- [PERF-02](PERF-02-single-flight-and-cache.md) — Об'єднання однакових запитів і кеш шлюзу
- [HC-01](HC-01-settings-consistency-check.md) — Звірка таймаутів, `MaxLimit` і `DefaultLimit` рівнів із налаштуваннями Hot Chocolate
- [COST-18](COST-18-operation-settings.md) — Налаштування й бюджет відомої операції
- [TEN-03](TEN-03-output-location-per-principal.md) — Місце результатів на орендаря чи користувача
- [TEN-04](TEN-04-user-settings.md) — Шар користувача в налаштуваннях
- [FLT-23](FLT-23-disable-filter-operators.md) — Вимкнення окремих операторів фільтра
- [DX-06](DX-06-configuration-binding.md) — Шари в конфігурації зливаються, а не замінюються
- [FLT-20](FLT-20-ignore-case-sorting.md) — `SortIgnoreCase` діє в усіх шарах
- [OBS-08](OBS-08-slow-query-log.md) — `AthenaSettings.SlowQueries` зливається по полях; атрибут `SlowQuerySeconds`, `ExpensiveQueryBytes`, `ExpensiveQueryPrice`, `SlowQueryLogLevel`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
