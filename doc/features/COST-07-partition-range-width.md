# COST-07. Ширина діапазону партиції

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано |
| Хто керує | сервер — атрибутом і налаштуваннями; клієнт виконує вимогу фільтром у `where` |

## Призначення

Перевірка партицій ([COST-02](COST-02-partition-filter-guard.md)) зараховувала будь-яку умову діапазону: `day: { gte: "2015-01-01" }` проходив її й читав десять років даних. Тепер сервер може вимагати, щоб діапазон мав **обидві межі**, і обмежити його **ширину**. Діапазон, який цього не виконує, фільтром по партиції не вважається — так, ніби його немає.

| Запис | Вимога до діапазону за колонкою |
| --- | --- |
| `[AthenaPartition(BoundedRange = true)]` | нижня межа (`gt` / `gte`) і верхня (`lt` / `lte`) |
| `[AthenaPartition(MaxRange = 31)]` | обидві межі, і різниця між ними не більша за 31 |
| `RequireBoundedPartitionRanges` | обидві межі — для всіх колонок партицій |

## Використання

```csharp
public class AccessLog
{
    public string Id { get; set; } = "";

    [AthenaPartition(MaxRange = 31)]   // не більше 31 дня за один запит
    public DateOnly Day { get; set; }
}
```

```graphql
{ accessLogs(where: { day: { gte: "2024-01-01", lt: "2024-02-01" } }) { id } }   # приймається: 31 день
{ accessLogs(where: { day: { eq: "2024-01-15" } }) { id } }                      # приймається
{ accessLogs(where: { day: { gte: "2024-01-01" } }) { id } }                     # відхиляється
{ accessLogs(where: { day: { gte: "2024-01-01", lt: "2024-03-01" } }) { id } }   # відхиляється
```

```json
{ "errors": [{ "message": "The query has to filter by a partition column: day. A filter does not count: `day` needs both a lower and an upper bound, or `eq` / `in`.", "extensions": { "code": "ATHENA_PARTITION_FILTER_REQUIRED" } }] }
{ "errors": [{ "message": "The query has to filter by a partition column: day. A filter does not count: the range of `day` must not be wider than 31.", "extensions": { "code": "ATHENA_PARTITION_FILTER_REQUIRED" } }] }
```

Обидві межі для всіх колонок партицій — глобально, для сутності чи поля ([API-20](API-20-settings-layers.md)):

```csharp
builder.Services.AddAthenaGateway(o => o.RequireBoundedPartitionRanges = true);
```

## Особливості й обмеження

- `MaxRange` — це дні для `DateOnly`, `DateTime`, `DateTimeOffset` і різниця значень для чисел. Межі порівнюються як є: `gte: 01.01` і `lt: 01.02` — це 31, включність меж не враховується.
- Беруться найтісніші межі з умов, обов'язкових для всього запиту (верхній рівень `where` та `and`). Межа всередині `or` зараховується, коли її має кожна гілка: беруться найнижча нижня й найвища верхня межі, об'єднаний проміжок ([COST-19](COST-19-partition-filter-in-or-branches.md)); `MaxRange` міряється на цьому проміжку, тож дві вузькі межі далеко одна від одної можуть його перевищити.
- `eq` та `in` не є діапазоном і приймаються без меж; вимогу саме рівності задає [COST-06](COST-06-partition-column-policy.md).
- Діапазон, що не зараховується, не робить запит помилковим сам собою: якщо обмежено іншу колонку партиції і цього досить, запит виконується. Якщо не досить, повідомлення пояснює, чому фільтр не зараховано.
- Для текстової колонки стандартний фільтр Hot Chocolate не має операторів діапазону, тож із `BoundedRange = true` її обмежують лише `eq` та `in`; `startsWith` не зараховується, бо префікс може покривати що завгодно.
- Перевіряються і фільтр клієнта, і серверні предикати: діапазон із `.Where(e => e.Day >= from && e.Day < to)` ([SEC-09](SEC-09-server-predicate-expressions.md)) зараховується так само, а межі з обох джерел звужують одна одну.
- `.AllowFullScan()` і `RequirePartitionFilter = false` знімають і цю вимогу.
- Кількість партицій, які прочитає запит, цим не обмежується — лише проміжок значень. Для партиції за годинами 31 день — це 744 партиції.

## Пов'язані пункти

- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [COST-06](COST-06-partition-column-policy.md) — Політика партицій на колонку
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань
- [FLT-08](FLT-08-relative-time-bounds.md) — Відносні межі часу
- [COST-19](COST-19-partition-filter-in-or-branches.md) — Межі гілок `or` як об'єднаний проміжок

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
