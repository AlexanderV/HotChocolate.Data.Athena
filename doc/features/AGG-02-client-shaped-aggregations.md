# AGG-02. Агрегації, якими керує GraphQL-запит

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано |
| Хто керує | клієнт — у GraphQL-запиті; сервер — що з цього дозволено ([AGG-21](AGG-21-aggregation-settings.md)) |

## Призначення

`[UseAthenaAggregation<T>]` генерує з типу сутності схему агрегації. Що групувати, які функції рахувати, як фільтрувати групи й сортувати — вирішує клієнт у запиті; резолвер лише називає таблицю.

## Використання

```csharp
[UseAthenaAggregation<Order>]
public Task<IReadOnlyList<AthenaAggregateRow>> GetOrdersAggregate(IResolverContext context, CancellationToken ct)
    => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
```

```graphql
{
  ordersAggregate(
    where: { day: { eq: "2024-01-15" } }                           # рядки до групування
    groupBy: [CUSTOMER]
    having: [{ function: COUNT, gte: 2 }]                          # групи після агрегації
    order: [{ function: SUM, field: AMOUNT, direction: DESC }]
    grouping: ROLLUP
    take: 10
  ) {
    keys { customer }
    count
    sum { amount qty }
    avg { qty }
    max { created }
    countDistinct { day }
    approxDistinct { day }
  }
}
```

```sql
SELECT "customer" AS "k_customer", count(*) AS "count", sum("amount") AS "sum_amount", sum("qty") AS "sum_qty",
       avg("qty") AS "avg_qty", max("created") AS "max_created",
       count(DISTINCT "day") AS "countdistinct_day", approx_distinct("day") AS "approxdistinct_day"
FROM "orders" WHERE "day" = '2024-01-15'
GROUP BY ROLLUP ("customer") HAVING count(*) >= 2 ORDER BY sum("amount") DESC LIMIT 10
```

Згенерована схема для сутності `Order`:

| Елемент | Зміст |
| --- | --- |
| `OrderField` | enum скалярних колонок: `CUSTOMER`, `AMOUNT`, … |
| `OrderAggregate` | `keys`, `count`, `countDistinct`, `approxDistinct`, `sum`, `avg`, `min`, `max` |
| `OrderAggregateKeys` | значення ключів групування; колонка поза `groupBy` дорівнює `null` |
| `sum`, `avg` | лише числові колонки; `sum` цілих — `Long`, `avg` — `Float` |
| `min`, `max` | усі скалярні колонки, тип як у колонки |
| `having` | `{ function, field, eq, neq, gt, gte, lt, lte }`; `field` не потрібне лише для `COUNT` |
| `order` | `{ key }` для ключа групування або `{ function, field }` для агрегата, плюс `direction` |
| `OrderAggregateConnection`, `OrderAggregateEdge` | сторінки груп із курсорами (`first`, `after`), коли поле оголошене з `Connection = true`: без `skip`, `take`, `grouping`, `groupingSets` ([MIX-04](MIX-04-aggregate-cursor-paging.md)) |
| `grouping` | `DEFAULT`, `ROLLUP`, `CUBE` |

## Особливості й обмеження

- Обчислюється лише те, що клієнт вибрав; `having` і `order` можуть посилатися на агрегати, яких немає у відповіді.
- Без `groupBy` повертається один рядок із підсумками.
- Сервер зберігає контроль: `context.AthenaAggregation<Order>("orders").Where(o => o.Tenant, tenant)` додає предикат, який клієнт не може зняти ([SEC-02](SEC-02-server-predicates.md)). Перевірка партицій ([COST-02](COST-02-partition-filter-guard.md)), ліміт рядків, бюджет сканування ([COST-04](COST-04-scan-budget.md)) і ANTLR-guard діють так само, як для звичайних запитів.
- Складні колонки (`array`, `map`, `row` цілком) в агрегації не беруть участі; скалярні поля рядка — беруть, під назвою `addressCity` ([MIX-02](MIX-02-nested-row-aggregates.md)).
- Перцентилі (`approxPercentile`), групування за часом (`timeBuckets`) і місце `NULL` в `order` — [AGG-03](AGG-03-percentiles-time-buckets-null-order.md).
- Які функції, колонки, режими `grouping` і скільки ключів доступні клієнтові на цьому полі, задають властивості атрибута — [AGG-21](AGG-21-aggregation-settings.md). Без них доступно все.
- `grouping: ROLLUP` / `CUBE` за обчислюваною чи маскованою колонкою пишеться через похідну таблицю ([BUG-32](BUG-32-rollup-by-expression.md)).
- `AthenaAggregate<TSource, TResult>` з [AGG-01](AGG-01-aggregations.md) лишається для випадків, коли агрегат має бути зафіксований на сервері й клієнт не повинен його змінювати.

## Пов'язані пункти

- [AGG-01](AGG-01-aggregations.md) — Агрегації
- [AGG-03](AGG-03-percentiles-time-buckets-null-order.md) — Перцентилі, групування за часом, порядок `NULL`
- [AGG-21](AGG-21-aggregation-settings.md) — Що сервер дозволяє в агрегації з GraphQL
- [MIX-02](MIX-02-nested-row-aggregates.md) — Групування й агрегати за вкладеними полями `row`
- [MIX-03](MIX-03-relation-aggregates.md) — Та сама агрегація як поле зв'язку: один об'єкт на батька
- [MIX-04](MIX-04-aggregate-cursor-paging.md) — Групи сторінками з курсорами: поле-з'єднання
- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [COST-04](COST-04-scan-budget.md) — Бюджет сканування на GraphQL-запит
- [SEC-02](SEC-02-server-predicates.md) — Серверні предикати
- [AGG-06](AGG-06-conditional-aggregates.md) — Умовні агрегати
- [AGG-07](AGG-07-min-by-max-by.md) — `min_by` / `max_by`
- [AGG-08](AGG-08-collecting-aggregates.md) — Збиральні агрегати
- [AGG-10](AGG-10-latest-row-per-key.md) — Останній рядок на ключ
- [AGG-11](AGG-11-group-by-array-elements.md) — Групування за елементами масиву
- [AGG-12](AGG-12-grouping-sets.md) — `GROUPING SETS` з довільними наборами ключів
- [AGG-23](AGG-23-conditions-on-aggregate-fields.md) — Умова клієнта на полі функції агрегації
- [AGG-25](AGG-25-rolled-up-marks.md) — Позначка підсумкового рядка в `ROLLUP`, `CUBE` і `GROUPING SETS`
- [MIX-09](MIX-09-aggregate-relations.md) — Зв'язок у типі результату агрегації: так само для агрегату, який пише сервер
- [MIX-10](MIX-10-aggregation-key-relations.md) — Зв'язок у `keys` клієнтської агрегації: рядок довідника за ключем групи
- [AGG-13](AGG-13-statistical-aggregates.md) — Статистичні функції в полях агрегації
- [AGG-14](AGG-14-histograms.md) — гістограми: `valueBuckets`, `buckets`, `numericHistogram`, `histogram`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
