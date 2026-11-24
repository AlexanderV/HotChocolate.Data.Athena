# AGG-04. `HAVING`, наближені агрегати, `ROLLUP`

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

`HAVING`, `approx_distinct`, `approx_percentile`, `ROLLUP`, `CUBE` у C#-описі агрегата.

## Використання

```csharp
context.AthenaAggregate<AnimalLog, SpeciesStats>("logs", g => g
    .Key(s => s.Zone, l => l.Zone)
    .Key(s => s.Species, l => l.Species)
    .Count(s => s.Count)
    .ApproxDistinct(s => s.Visitors, l => l.VisitorId)       // approx_distinct("visitorid")
    .ApproxPercentile(s => s.MedianAge, l => l.Age, 0.5)     // approx_percentile("age", 0.5)
    .Having(s => s.Count, AthenaComparison.GreaterThan, minCount)
    .Rollup());
```

```sql
SELECT "zone" AS "zone", "species" AS "species", count(*) AS "count", ...
FROM "logs" GROUP BY ROLLUP ("zone", "species") HAVING count(*) > 5
```

## Особливості й обмеження

- `Having` порівнює агрегат із значенням; кілька умов об'єднуються через `AND`. Умову задає резолвер — значення можна взяти з аргументу поля. Агрегат з `Having` обчислюється завжди.
- `approx_distinct` і `approx_percentile` у рази дешевші за точні на великих таблицях; похибка `approx_distinct` типово 2,3 %.
- `Rollup()` додає підсумкові рядки: у них ключі, за якими підсумовано, дорівнюють `NULL`. `Cube()` дає підсумки за всіма комбінаціями ключів. Ключ-вираз (обчислювана колонка) під `Rollup()` / `Cube()` рахується в похідній таблиці ([BUG-32](BUG-32-rollup-by-expression.md)).
- `ApproxPercentile` над колонкою `decimal` рахується як `double` ([BUG-33](BUG-33-percentile-of-decimal.md)).
- Ті самі функції з боку клієнта: `approxDistinct` — [AGG-02](AGG-02-client-shaped-aggregations.md), `approxPercentile` — [AGG-03](AGG-03-percentiles-time-buckets-null-order.md).
- [AGG-05](AGG-05-window-functions.md) — Віконні функції над групами агрегації
- [AGG-06](AGG-06-conditional-aggregates.md) — Умовні агрегати
- [AGG-12](AGG-12-grouping-sets.md) — `GROUPING SETS` з довільними наборами ключів
- [AGG-22](AGG-22-filter-by-window.md) — Відбір груп за результатом вікна
- [AGG-25](AGG-25-rolled-up-marks.md) — Позначка підсумкового рядка в `ROLLUP`, `CUBE` і `GROUPING SETS`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
