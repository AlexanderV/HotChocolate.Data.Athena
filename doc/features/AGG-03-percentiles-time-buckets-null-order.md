# AGG-03. Перцентилі, групування за часом, порядок `NULL` в агрегаціях

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано |
| Хто керує | клієнт — у GraphQL-запиті; сервер — доступом до колонок і налаштуваннями поля ([AGG-21](AGG-21-aggregation-settings.md)) |

## Призначення

Три доповнення до агрегації, якою керує запит ([AGG-02](AGG-02-client-shaped-aggregations.md)): наближений перцентиль `approxPercentile`, групування за проміжками часу `timeBuckets` і місце груп без значення в `order`.

## Використання

Резолвер той самий, що в AGG-02:

```csharp
[UseAthenaAggregation<Order>]
public Task<IReadOnlyList<AthenaAggregateRow>> GetOrdersAggregate(IResolverContext context, CancellationToken ct)
    => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
```

```graphql
{
  ordersAggregate(
    timeBuckets: [{ field: CREATED, unit: DAY, timeZone: "Europe/Kyiv" }]
    having: [{ function: APPROX_PERCENTILE, field: QTY, percentile: 0.99, gt: 5 }]
    order: [{ key: CREATED, direction: DESC, nulls: LAST }]
  ) {
    keys { created }
    count
    median: approxPercentile { qty }
    p90: approxPercentile(percentile: 0.9) { qty amount }
  }
}
```

```sql
SELECT date_trunc('day', "created" AT TIME ZONE 'Europe/Kyiv') AS "k_created", count(*) AS "count",
       approx_percentile("qty", 0.5) AS "approxpercentile_0_5_qty",
       approx_percentile("qty", 0.9) AS "approxpercentile_0_9_qty",
       approx_percentile(CAST("amount" AS double), 0.9) AS "approxpercentile_0_9_amount"
FROM "orders"
GROUP BY date_trunc('day', "created" AT TIME ZONE 'Europe/Kyiv')
HAVING approx_percentile("qty", 0.99) > 5
ORDER BY date_trunc('day', "created" AT TIME ZONE 'Europe/Kyiv') DESC NULLS LAST LIMIT 100
```

Що додається до схеми сутності `Order`:

| Елемент | Зміст |
| --- | --- |
| `approxPercentile(percentile: Float! = 0.5)` | поле групи; усередині — числові колонки. Ціла колонка дає `Long`, решта — `Float` |
| `timeBuckets: [OrderTimeBucketInput!]` | `{ field, unit, timeZone }`; аргумент є лише в сутності, що має колонку дати чи часу |
| `OrderTimeField` | enum колонок типу `DateOnly`, `DateTime`, `DateTimeOffset` |
| `AthenaTimeUnit` | `MINUTE`, `HOUR`, `DAY`, `WEEK`, `MONTH`, `QUARTER`, `YEAR` |
| `having`, `order` | функція `APPROX_PERCENTILE` і поле `percentile` (типово 0.5) |
| `order` | поле `nulls`: `FIRST` або `LAST` (`AthenaNullOrder`) |

## Особливості й обмеження

- **Кілька перцентилів — один запит до Athena.** Аргумент `percentile` стоїть на полі `approxPercentile`, тож аліаси (`median`, `p90`) дають різні перцентилі в одній інструкції. Значення може бути змінною запиту.
- `percentile` має бути в межах від 0 до 1, інакше запит відхиляється до звернення до Athena. `percentile` у `having` чи `order` разом з іншою функцією — помилка.
- **`decimal` рахується як `double`.** `approx_percentile` приймає лише `bigint`, `real` і `double`; `decimal` рушій мовчки привів би до `real` і лишив сім значущих цифр. Тому колонка `decimal` обгортається в `CAST(... AS double)`, а результат має тип `Float`. Те саме тепер робить серверний `.ApproxPercentile(...)` з [AGG-04](AGG-04-having-approximate-rollup.md) ([BUG-33](BUG-33-percentile-of-decimal.md)).
- Результат наближений: на малих групах він збігається з точним, на великих має похибку алгоритму рушія.
- **Значення ключа кошика — його початок.** У `keys` поле кошика має той самий тип, що й колонка. Тиждень починається з понеділка.
- **Часовий пояс.** Без `timeZone` межі кошиків рахуються так, як зберігається значення; `timestamp` без поясу бібліотека читає як UTC. З `timeZone` межі зсуваються в цей пояс, а ключ повертається зі зміщенням поясу (`2024-01-15T00:00:00+02:00`). `timestamp` без поясу рушій при цьому тлумачить у поясі сесії; в Athena це UTC — на живій Athena не перевірено.
- `timeZone` приймає `UTC`, зміщення (`+02:00`, не більше 14 годин) або назву з бази IANA (`Europe/Kyiv`), яку знає система, де працює шлюз. Усе інше відхиляється до звернення до Athena. На хості без даних про часові пояси назви не розпізнаються — лишаються `UTC` і зміщення.
- Колонку дати (`DateOnly`) не можна групувати за `MINUTE` і `HOUR`, і `timeZone` для неї не має сенсу — обидва випадки дають помилку.
- Одна колонка не може бути і в `groupBy`, і в `timeBuckets`, ані двічі в `timeBuckets`. У `order` кошик називається через `key`, як і звичайний ключ.
- Кошики стоять у `GROUP BY` перед ключами `groupBy`: з `grouping: ROLLUP` проміжні підсумки виходять за кошиком.
- **`ROLLUP` і `CUBE` за виразом.** Рушій приймає в `ROLLUP` / `CUBE` лише посилання на колонки, тому ключ-вираз (кошик, обчислювана чи маскована колонка) рахується в похідній таблиці: `FROM (SELECT *, date_trunc('month', "created") AS "athena_g1" FROM "orders" WHERE ...) GROUP BY ROLLUP ("athena_g1", "customer")` ([BUG-32](BUG-32-rollup-by-expression.md)).
- **`nulls`.** Без нього групи без значення йдуть останніми в обох напрямках — так сортує рушій. Підсумкові рядки `ROLLUP` / `CUBE` мають `NULL` у ключі й підкоряються тому самому правилу.
- **Керування сервером.** Групування за кошиком вимагає того самого дозволу `Group` на колонку, що й `groupBy`, а перцентиль — дозволу `Aggregate` ([SEC-04](SEC-04-column-authorization.md)); маскована колонка ([SEC-10](SEC-10-column-masking.md)) групується за замаскованим значенням, і якщо маска змінює тип на нечасовий, запит із кошиком за нею впаде в Athena. Чи доступний перцентиль, які одиниці кошиків і часові пояси дозволені, який пояс типовий — властивості `Functions`, `TimeUnits`, `TimeZones`, `DefaultTimeZone` атрибута ([AGG-21](AGG-21-aggregation-settings.md)).
- Перевірено на Trino 435. На живій Athena не перевірено.

## Пов'язані пункти

- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-04](AGG-04-having-approximate-rollup.md) — `HAVING`, наближені агрегати, `ROLLUP` у C#
- [AGG-21](AGG-21-aggregation-settings.md) — Що сервер дозволяє в агрегації з GraphQL
- [BUG-32](BUG-32-rollup-by-expression.md) — `ROLLUP` / `CUBE` за виразом
- [BUG-33](BUG-33-percentile-of-decimal.md) — Перцентиль колонки `decimal`
- [SEC-04](SEC-04-column-authorization.md) — Авторизація колонок
- [SEC-10](SEC-10-column-masking.md) — Маскування колонок
- [AGG-12](AGG-12-grouping-sets.md) — `GROUPING SETS` з довільними наборами ключів
- [AGG-14](AGG-14-histograms.md) — числовий відповідник `timeBuckets`: `valueBuckets`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
