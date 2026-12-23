# AGG-12. `GROUPING SETS` з довільними наборами ключів

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | клієнт — аргументом `groupingSets` ([AGG-02](AGG-02-client-shaped-aggregations.md)); сервер — `GroupingSets` у C#-описі агрегата, прапорцем `Sets` у `Groupings` і межею `MaxGroupingSets` ([AGG-21](AGG-21-aggregation-settings.md)) |

## Призначення

`ROLLUP` дає підсумки для кожного префікса ключів, `CUBE` — для всіх їхніх комбінацій. Наборів, які справді потрібні, зазвичай менше: «за зоною й видом, за зоною, загальний підсумок». `GROUPING SETS` описує саме їх, а Athena проходить таблицю один раз.

## Використання

**З GraphQL:**

```graphql
{
  logsAggregate(groupingSets: [[ZONE, SPECIES], [ZONE], []]) {
    keys { zone species }
    count
  }
}
```

```sql
SELECT "zone" AS "k_zone", "species" AS "k_species", count(*) AS "count"
FROM "logs" GROUP BY GROUPING SETS (("zone", "species"), ("zone"), ()) LIMIT 100
```

Набір — список колонок з того самого enum, що й `groupBy`; порожній набір `[]` — загальний підсумок. Ключі, яких у наборі нема, у його групах `NULL`. Колонку набору можна не називати в `groupBy`: ключі беруться з наборів. Якщо колонка має кошик у `timeBuckets`, набір називає її й мається на увазі кошик.

**У C#-описі агрегата:**

```csharp
context.AthenaAggregate<Log, ZoneStats>("logs", g => g
    .Key(s => s.Zone, l => l.Zone)
    .Key(s => s.Species, l => l.Species)
    .Count(s => s.Count)
    .GroupingSets([[s => s.Zone, s => s.Species], [s => s.Zone], []]));
```

## Особливості й обмеження

- **Нічого, крім наборів.** `groupingSets` і `grouping` (`ROLLUP`, `CUBE`) — два способи задати підсумки: разом вони дають помилку до запиту, у C# — `InvalidOperationException`. З `groupByElement` ([AGG-11](AGG-11-group-by-array-elements.md)) набори теж не поєднуються.
- **Кожен ключ має бути в якомусь наборі.** Колонка з `groupBy` чи `timeBuckets`, яку не названо в жодному наборі, дає помилку («is a key of the groups but is in none of the `groupingSets`»); у C# — `InvalidOperationException` для `Key`, якого немає в наборах, і для набору, що називає не `Key`.
- **Однакові набори рахуються один раз, колонка в наборі — теж.** Рушій повторив би групи для кожного дубліката набору (перевірено на Trino: набори `(k), (k)` дали рядки двічі), тому бібліотека їх прибирає. Набори `[A, B]` і `[B, A]` — один набір.
- **Ключі-вирази** (обчислювана колонка, кошик часу) рушій у `GROUPING SETS` не приймає («GROUP BY expression must be a column reference», перевірено на Trino); їх обчислює похідна таблиця, як для `ROLLUP` ([BUG-32](BUG-32-rollup-by-expression.md)).
- **`NULL` у ключі двозначний, позначка його розрізняє.** Рядок із `NULL` у ключі може бути як підсумком набору без цього ключа, так і групою справжніх порожніх значень; поле `rolledUp` каже, який із двох — [AGG-25](AGG-25-rolled-up-marks.md).
- **Межа.** `MaxGroupingSets` (типово 32, `0` — без межі) — найбільше наборів у запиті; більше дає помилку до запиту. Кожен набір — окрема група для Athena. Прапорець `Sets` у `Groupings` вмикає аргумент; `Groupings = Rollup | Cube` його прибирає. Загальна межа ключів `MaxGroupKeys` і межа складності `having` ([SEC-05](SEC-05-filter-complexity-limits.md)) діють як завжди.
- **Нове в схемі.** Кожне поле агрегації з ключами отримує аргумент `groupingSets: [[…Field!]!]`; прибрати його можна прапорцем `Groupings`.
- `having`, `order`, `skip` / `take`, `totalCount` працюють по групах усіх наборів.
- Перевірено модульними тестами (SQL, схема, межі, помилки) і на Trino 435 (набори з порожнім, ключ-вираз, кошик часу в наборі, `having`).

## Пов'язані пункти

- [AGG-04](AGG-04-having-approximate-rollup.md) — `HAVING`, наближені агрегати, `ROLLUP` у C#
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-03](AGG-03-percentiles-time-buckets-null-order.md) — Групування за часом
- [AGG-21](AGG-21-aggregation-settings.md) — Що сервер дозволяє в агрегації з GraphQL
- [BUG-32](BUG-32-rollup-by-expression.md) — `ROLLUP` / `CUBE` за виразом
- [AGG-25](AGG-25-rolled-up-marks.md) — Позначка підсумкового рядка
- [AGG-14](AGG-14-histograms.md) — кошик `valueBuckets` може бути членом набору групування

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
