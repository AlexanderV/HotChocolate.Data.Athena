# AGG-25. Позначка підсумкового рядка в `ROLLUP`, `CUBE` і `GROUPING SETS`

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | клієнт — полем `rolledUp` у групі ([AGG-02](AGG-02-client-shaped-aggregations.md)); сервер — режимами в `Groupings` ([AGG-21](AGG-21-aggregation-settings.md)); у C# — `RolledUp` у описі агрегата |

## Призначення

У рядку підсумку ключ, за яким рахунок не ведеться, дорівнює `NULL`. Така сама `NULL` буває і в групі справжніх рядків без значення в цій колонці. Без позначки підсумок не відрізнити від такої групи: «загальна кількість» і «рядки без зони» мають однаковий ключ. Позначка `rolledUp` каже про кожен ключ, чи згорнутий він у цьому рядку: це `grouping(ключ) = 1` в SQL.

## Використання

```graphql
{
  logsAggregate(groupBy: [ZONE, SPECIES], grouping: ROLLUP) {
    keys { zone species }
    rolledUp { zone species }
    count
  }
}
```

```sql
SELECT "zone" AS "k_zone", "species" AS "k_species",
  grouping("zone") = 1 AS "g_zone", grouping("species") = 1 AS "g_species", count(*) AS "count"
FROM "logs" GROUP BY ROLLUP ("zone", "species") LIMIT 100
```

Відповідь для групи без зони й для загального підсумку:

```json
{ "keys": { "zone": null, "species": null }, "rolledUp": { "zone": false, "species": false }, "count": 3 }
{ "keys": { "zone": null, "species": null }, "rolledUp": { "zone": true,  "species": true  }, "count": 6 }
```

**У C#-описі агрегата:**

```csharp
context.AthenaAggregate<Log, ZoneStats>("logs", g => g
    .Key(s => s.Zone, l => l.Zone)
    .Count(s => s.Count)
    .RolledUp(s => s.IsTotal, s => s.Zone)   // bool у результаті
    .Rollup());
```

## Особливості й обмеження

- **Три значення.** `true` — рядок є підсумком, у якому ключ згорнуто; `false` — рядок є групою цього ключа, хоч би яке значення було в ключі, зокрема `NULL`; `null` — запит не групує за цією колонкою, і про рівень нема чого казати.
- **Без підсумків усе `false`.** Для звичайного `groupBy` без `grouping` і `groupingSets` бібліотека не питає рушія: кожен ключ там незгорнутий.
- **З кошиком і виразом.** Позначка колонки з кошиком у `timeBuckets` — позначка кошика; ключі-вирази рушій у `ROLLUP` не приймає, і `grouping(...)` читає їх за іменем похідної таблиці, як і самі ключі ([BUG-32](BUG-32-rollup-by-expression.md)).
- **Тільки за ключами.** Поле називає колонки, за якими можна групувати; повторення в `groupBy` не вимагається, якщо колонку названо в `groupingSets`. Поєднати кілька ключів в одну позначку (бітову маску) не можна: клієнт читає окрему позначку на ключ.
- **Вибір позначки не дорожчає.** Додається одне обчислення на вибраний ключ, сканування не змінюється. Не вибране в `rolledUp` не рахується.
- **У `order`, `having` і `where` позначки немає.** Сортувати підсумки в кінець за нею не можна: клієнт сортує за ключем (`nulls: LAST`, [AGG-03](AGG-03-percentiles-time-buckets-null-order.md)), а підсумок і група без значення тоді стоять поруч, і розрізняє їх позначка вже в готовому результаті.
- **У C#** `RolledUp(цільова, ключ)` потребує ключа, оголошеного `Key` до виклику, і викликів `Rollup`, `Cube` або `GroupingSets` у тому самому описі; без них `InvalidOperationException` при побудові запиту.
- **Нове в схемі.** Група отримує поле `rolledUp` (тип `{Сутність}AggregateRolledUp` з булевим полем на кожну колонку-ключ), коли сервер дозволяє `Rollup`, `Cube` або `Sets` у `Groupings`; з `Groupings = None` поля немає.
- Перевірено модульними тестами (SQL для `ROLLUP`, наборів, кошика, звичайної групи; схема; опис у C#; помилки) і на Trino 435 (`ROLLUP` за колонкою з `NULL`, набори `[[ACCOUNT, KIND], [ACCOUNT], []]`, опис у C#).

## Пов'язані пункти

- [AGG-12](AGG-12-grouping-sets.md) — `GROUPING SETS`
- [AGG-04](AGG-04-having-approximate-rollup.md) — `HAVING`, наближені агрегати, `ROLLUP`
- [AGG-03](AGG-03-percentiles-time-buckets-null-order.md) — Групування за часом і порядок `NULL`
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-21](AGG-21-aggregation-settings.md) — Що сервер дозволяє в агрегації з GraphQL
- [BUG-32](BUG-32-rollup-by-expression.md) — `ROLLUP` / `CUBE` за виразом
- [AGG-14](AGG-14-histograms.md) — кошик `valueBuckets` має позначку `rolledUp`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
