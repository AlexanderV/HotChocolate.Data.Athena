# BUG-32. `ROLLUP` / `CUBE` за виразом

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | бібліотека — застосунок нічого не налаштовує |

## Призначення

Рушій приймає в `GROUP BY ROLLUP (...)` і `GROUP BY CUBE (...)` лише посилання на колонки. Коли ключем групування був вираз — обчислювана колонка (`[AthenaExpression]`), маскована колонка ([SEC-10](SEC-10-column-masking.md)), колонка `char(n)`, яку бібліотека читає через `rtrim`, — запит із проміжними підсумками падав у рушії: `GROUP BY expression must be a column reference`. Так було і в агрегації з GraphQL (`grouping: ROLLUP`, [AGG-02](AGG-02-client-shaped-aggregations.md)), і в серверній (`.Rollup()`, `.Cube()`, [AGG-04](AGG-04-having-approximate-rollup.md)).

Тепер такий ключ рахується в похідній таблиці й групується вже як колонка.

## Використання

Від застосунку нічого не потрібно.

```graphql
{ ordersAggregate(groupBy: [CUSTOMER_UPPER], grouping: CUBE, order: [{ key: CUSTOMER_UPPER }]) { keys { customerUpper } count } }
```

```sql
SELECT "athena_g1" AS "k_customerupper", count(*) AS "count"
FROM (SELECT *, (upper("customer")) AS "athena_g1" FROM "orders")
GROUP BY CUBE ("athena_g1") ORDER BY "athena_g1" ASC LIMIT 100
```

## Особливості й обмеження

- Похідна таблиця з'являється лише тоді, коли є і `ROLLUP` / `CUBE`, і ключ-вираз. Звичайне групування за виразом і підсумки за простими колонками пишуться, як раніше.
- Умови `WHERE`, вибірка й time travel лишаються всередині похідної таблиці — поруч із таблицею.
- `SELECT *` у похідній таблиці не мав би збільшувати обсяг сканування: непотрібні колонки відкидає оптимізатор рушія. Виміряти це на живій Athena не було чим — не перевірено.
- Знайдено запуском на Trino 435 під час роботи над [AGG-03](AGG-03-percentiles-time-buckets-null-order.md); модульні тести, що звіряють лише текст SQL, цього не бачили.

## Пов'язані пункти

- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-03](AGG-03-percentiles-time-buckets-null-order.md) — Перцентилі, групування за часом, порядок `NULL`
- [AGG-04](AGG-04-having-approximate-rollup.md) — `HAVING`, наближені агрегати, `ROLLUP`
- [AGG-05](AGG-05-window-functions.md) — Віконні функції над групами агрегації
- [AGG-09](AGG-09-computed-aggregate-fields.md) — Вирази над агрегатами
- [AGG-12](AGG-12-grouping-sets.md) — `GROUPING SETS` з довільними наборами ключів

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
