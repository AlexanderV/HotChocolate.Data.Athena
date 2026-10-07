# COST-09. Приховане партиціювання Iceberg

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано; відсікання партицій на живій Athena не перевірено |
| Хто керує | сервер — атрибутом; клієнт фільтрує за вихідною колонкою |

## Призначення

Таблиця Iceberg не має окремих колонок партицій: партиція обчислюється з колонки даних —
`PARTITIONED BY (day(ts), bucket(16, user_id))`. Запит фільтрує за самою колонкою (`ts`, `user_id`), а
рушій сам відсікає файли. Для перевірки партицій ([COST-02](COST-02-partition-filter-guard.md)) це
означає дві речі:

- `[AthenaPartition]` ставиться на **вихідну** колонку, а не на вигадану колонку партиції;
- не кожен фільтр за нею щось відсікає: `bucket` розкладає значення за хешем, тож діапазон
  `user_id >= 42` проходить усі кошики.

`Transform` каже, як партицію отримано з колонки, і від цього залежить, які фільтри зараховуються.

| `Transform` | Партиція таблиці | Фільтри, що зараховуються |
| --- | --- | --- |
| `Identity` (типово) | сама колонка | `eq`, `in`, діапазони, `startsWith` |
| `Year`, `Month`, `Day`, `Hour` | `year(c)` … `hour(c)` | `eq`, `in`, діапазони |
| `Truncate` | `truncate(n, c)` | `eq`, `in`, діапазони, `startsWith` |
| `Bucket` | `bucket(n, c)` | лише `eq` та `in` |

## Використання

```csharp
// CREATE TABLE clicks (...) PARTITIONED BY (day(ts), bucket(16, user_id)) TBLPROPERTIES ('table_type' = 'ICEBERG')
public class Click
{
    public string Id { get; set; } = "";

    [AthenaPartition(Transform = AthenaPartitionTransform.Day, MaxRange = 31)]
    public DateTime Ts { get; set; }

    [AthenaPartition(Transform = AthenaPartitionTransform.Bucket)]
    [AthenaColumn("user_id")]
    public long UserId { get; set; }
}
```

```graphql
{ clicks(where: { ts: { gte: "2024-01-01T00:00:00Z", lt: "2024-01-02T00:00:00Z" } }) { id } }   # приймається
{ clicks(where: { userId: { eq: 42 } }) { id } }                                               # приймається
{ clicks(where: { userId: { gte: 42 } }) { id } }                                              # відхиляється
```

```sql
SELECT "id" FROM "clicks" WHERE "ts" >= TIMESTAMP '2024-01-01 00:00:00.000000' AND "ts" < TIMESTAMP '2024-01-02 00:00:00.000000' LIMIT 100
```

```json
{ "errors": [{ "message": "The query has to filter by a partition column: ts, user_id. A filter does not count: `user_id` is spread over buckets, only `eq` and `in` narrow it.", "extensions": { "code": "ATHENA_PARTITION_FILTER_REQUIRED" } }] }
```

## Особливості й обмеження

- SQL від `Transform` не залежить: умова завжди пишеться за вихідною колонкою. Атрибут впливає лише на те,
  що вважається фільтром по партиції.
- Для часових перетворень і `Truncate` перевірка така сама, як для звичайної колонки партиції. Обмежити
  ширину діапазону можна через `MaxRange` ([COST-07](COST-07-partition-range-width.md)): для `Day` і
  `Hour` це теж дні.
- Вимоги `Required`, `Equality` і `RequireAllPartitionFilters`
  ([COST-06](COST-06-partition-column-policy.md)) діють на такі колонки, як і на інші.
- Діапазон за колонкою з `Bucket` не робить запит помилковим, якщо обмежено іншу колонку партиції.
- Звірка під час старту ([API-07](API-07-table-check-at-startup.md)) повідомляє, якщо `Transform` задано, а
  таблиця не Iceberg. Саме перетворення з каталогом не звіряється: `GetTableMetadata` специфікації
  партицій Iceberg не повертає.
- Кількість кошиків, довжину `truncate` й еволюцію партиціювання (різні специфікації для старих і нових
  файлів) бібліотека не знає.
- **Перевірено на Trino 435** з каталогом Iceberg і таблицею `PARTITIONED BY (day(ts), bucket(user_id, 4))`:
  фільтри за вихідними колонками повертають правильні рядки. **Не перевірено**, що рушій при цьому
  відсікає файли, — ні на Trino, ні на живій Athena; правила, які фільтри відсікають партиції для кожного
  перетворення, узято зі специфікації Iceberg.

## Пов'язані пункти

- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [COST-06](COST-06-partition-column-policy.md) — Політика партицій на колонку
- [COST-07](COST-07-partition-range-width.md) — Ширина діапазону партиції
- [SRC-06](SRC-06-time-travel-and-sampling.md) — Iceberg time travel, `TABLESAMPLE`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
