# COST-06. Політика партицій на колонку

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано |
| Хто керує | сервер — атрибутом і налаштуваннями; клієнт виконує вимогу фільтром у `where` |

## Призначення

Перевірка партицій ([COST-02](COST-02-partition-filter-guard.md)) приймала запит, щойно обмежено **хоча б одну** колонку партиції. Для таблиці, партиціонованої за `region` і `day`, фільтр лише за `day` проходив перевірку й сканував усі регіони. А партицію з проекцією типу `injected` Athena взагалі не вміє перебирати: запит без рівності за такою колонкою падає вже в рушії.

Тепер вимогу можна задати на колонку:

| Запис | Вимога |
| --- | --- |
| `[AthenaPartition]` | як і раніше: досить обмежити будь-яку з колонок партицій |
| `[AthenaPartition(Required = true)]` | цю колонку має обмежити кожен запит |
| `[AthenaPartition(Equality = true)]` | цю колонку кожен запит має обмежити рівністю або списком: `eq`, `in` |
| `RequireAllPartitionFilters` | кожен запит має обмежити всі колонки партицій сутності |

## Використання

```csharp
public class Sale
{
    public string Id { get; set; } = "";

    [AthenaPartition]
    public string Day { get; set; } = "";

    [AthenaPartition(Required = true)]
    public string Region { get; set; } = "";
}

public class DeviceEvent
{
    [AthenaPartition]
    public string Day { get; set; } = "";

    // 'projection.device_id.type' = 'injected'
    [AthenaPartition(Equality = true)]
    [AthenaColumn("device_id")]
    public string DeviceId { get; set; } = "";
}
```

```graphql
{ sales(where: { region: { eq: "eu" } }) { id } }                         # приймається
{ sales(where: { day: { eq: "2024-01-15" } }) { id } }                    # відхиляється
{ deviceEvents(where: { deviceId: { in: ["d-1", "d-2"] } }) { id } }      # приймається
{ deviceEvents(where: { deviceId: { startsWith: "d-" } }) { id } }        # відхиляється
```

```json
{ "errors": [{ "message": "The query has to filter by the partition column region.", "extensions": { "code": "ATHENA_PARTITION_FILTER_REQUIRED" } }] }
{ "errors": [{ "message": "The partition column device_id has to be compared with `eq` or `in`, a range is not enough.", "extensions": { "code": "ATHENA_PARTITION_FILTER_REQUIRED" } }] }
```

Усі колонки партицій одразу — глобально, для сутності чи поля ([API-20](API-20-settings-layers.md)):

```csharp
builder.Services.AddAthenaGateway(o => o.RequireAllPartitionFilters = true);

[AthenaSettings(RequireAllPartitionFilters = true)]
public class AccessLog { … }
```

## Особливості й обмеження

- Зараховується те саме, що й у COST-02: умова, обов'язкова для всього запиту (верхній рівень `where` або `and`), оператором, що звужує сканування. Умова всередині `or` зараховується, коли її має кожна гілка ([COST-19](COST-19-partition-filter-in-or-branches.md)); заперечення не зараховуються.
- Рівністю вважаються `eq` з не-null значенням і `in` без `null` у списку — у клієнта, і `.Where(...)` / `.WhereIn(...)` — на сервері. Список із `null` просить ще й рядки без значення партиції, тому рівністю не є.
- `Equality = true` означає також `Required = true`.
- Серверний предикат ([SEC-02](SEC-02-server-predicates.md)) і фільтр рядків ([SEC-03](SEC-03-row-filters.md)) на колонку вимогу виконують: клієнтові тоді фільтрувати її не треба.
- `.AllowFullScan()` на полі й `RequirePartitionFilter = false` знімають усі ці вимоги разом із самою перевіркою. Для таблиці з партицією `injected` повне сканування однаково неможливе — запит упаде в Athena.
- Вимоги діють і на агрегації, зв'язки та запити фабрики — скрізь, де працює перевірка партицій.
- Ширину діапазону (обидві межі, не більше N днів) перевіряє [COST-07](COST-07-partition-range-width.md).
- Поведінку Athena для партицій `injected` взято з документації AWS; на живій Athena не перевірено.

## Пов'язані пункти

- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [COST-07](COST-07-partition-range-width.md) — Ширина діапазону партиції
- [SEC-02](SEC-02-server-predicates.md) — Серверні предикати
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань
- [API-07](API-07-table-check-at-startup.md) — Звірка сутностей із таблицями під час старту
- [COST-12](COST-12-partition-metadata.md) — Метадані партицій як дані
- [GQL-12](GQL-12-partition-contract-in-the-schema.md) — Вимоги партицій у схемі
- [COST-19](COST-19-partition-filter-in-or-branches.md) — Політики колонки читають і `or` з обмеженням у кожній гілці

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
