# MIX-02. Групування й агрегати за вкладеними полями `row`

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено модульними тестами (28 у `NestedAggregateTests` і 1 у `NestedSortTests` нових) і на Trino 435 (9); на живій Athena не запускалося |
| Хто керує | клієнт: поля рядка серед ключів і значень агрегації. Сервер: які з них є в схемі (`GroupByFields`, `AggregateFields`), права й маски колонки, що містить рядок |

## Призначення

Колонка типу `row` (вкладений клас сутності) фільтрується ([FLT-02](FLT-02-array-and-nested-filters.md)) і сортується ([MIX-01](MIX-01-nested-row-sorting.md)) по своїх полях, а в агрегації не брала участі: [AGG-02](AGG-02-client-shaped-aggregations.md) пропонувала лише скалярні колонки самої сутності. Тепер скалярні поля рядка, на всю глибину, — такі самі ключі групування й значення функцій, як колонки.

## Використання

Поле рядка в схемі називається назвами рядка й поля разом: `Address.City` — це `addressCity` у `keys`, `sum`, `avg`… і `ADDRESS_CITY` в `groupBy`, `order`, `having`.

```graphql
{
  ordersAggregate(groupBy: [ADDRESS_CITY], order: [{ function: SUM, field: ADDRESS_ZIP, direction: DESC }]) {
    keys { addressCity }
    count
    sum { addressZip }
  }
}
```

```sql
SELECT ("address"."city") AS "k_address.city", count(*) AS "count", sum(("address"."zip")) AS "sum_address.zip"
FROM "orders" GROUP BY ("address"."city") ORDER BY sum(("address"."zip")) DESC LIMIT 100
```

Рядок у рядку розгортається на всю глибину (`ORIGIN_GEO_LAT`), рядок без назв полів читається за номером (`("spot"[2])`), а поле називається так, як його називає рядок: `[AthenaColumn("zip_code")]` на властивості вкладеного класу діє.

Поле рядка можна скрізь, де можна колонку: `groupBy`, `groupingSets`, `grouping: ROLLUP` і `CUBE` (разом із `rolledUp`), `timeBuckets` для поля дати, `having`, `order`, функції `sum`, `avg`, `min`, `max`, `countDistinct`, `maxBy`, `arrayAgg`, `mapAgg`, `approxPercentile`. Умова `where` називає той самий рядок: `where: { address: { zip: { gt: 1500 } } }`.

Агрегат, який пише сервер, називає поле рядка виразом:

```csharp
context.AthenaAggregate<Order, CityTotals>("orders", g => g
    .Key(s => s.City, o => o.Address!.City)
    .Sum(s => s.Zips, o => o.Address!.Zip)
    .Count(s => s.Count));
```

Налаштування `[UseAthenaAggregation<T>]` називають поле назвами властивостей через крапку:

```csharp
[UseAthenaAggregation<Shipment>(GroupByFields = ["Origin.City", "Target.City"], AggregateFields = ["Origin.Zip"], DefaultGroupBy = ["Origin.City"])]
```

## Особливості й обмеження

- **Що є в схемі.** Поля рядка беруть участь у схемі за замовчуванням: скаляри на будь-якій глибині. Немає: самого рядка, `JsonElement`, масивів і мап усередині рядка (за ними не групують і не агрегують, `groupByElement` теж бере лише масиви колонок сутності), полів із конвертером (він не працює на полі рядка, як у фільтрі й сортуванні), полів-виразів (`[AthenaExpression]` у класі рядка: вираз обчислюється з колонок таблиці, а не з рядка), властивостей, які не колонки (`[AthenaIgnore]`). Клас рядка, який бібліотека не вміє зіставити (`[AthenaArgument]` без `[AthenaExpression]`), просто не має полів для агрегації, а не зупиняє побудову схеми. Рядок, що містить сам себе, береться один раз (`chain.name`, а `chain.next.name` немає); один тип рядка у двох властивостях (`route.from.lat` і `route.to.lat`) дає обидва.
- **Рядок, що `NULL`, — це `NULL` у кожному його полі.** Замовлення без адреси потрапляє в групу з ключем `null`, а не відкидається; у `ROLLUP` це окремий рядок, який відрізняє від підсумку `rolledUp` ([AGG-25](AGG-25-rolled-up-marks.md)).
- **Права й маски — колонки, що містить рядок.** `IAthenaColumnAuthorizer` перевіряє право `Group` або `Aggregate` на колонку `origin`, а не на `origin.city`, у тому числі для `having`; без права запит відхиляється з `ATHENA_COLUMN_FORBIDDEN` до виконання. Замаскований рядок групується й агрегується за маскою: для `AthenaColumnMask.Null` ключ — `((IF(false, "origin"))."city")`, тобто одна група без міста, а `sum` поля — `NULL` (перевірено на Trino).
- **`char(n)` у полі рядка** групується без доповнення пробілами (`rtrim(("origin"."country"))`), як колонка `char(n)` ([BUG-13](BUG-13-char-padding.md)).
- **`ROLLUP`, `CUBE` і `GROUPING SETS`.** Поле рядка — вираз, а не колонка, тому набір ключів обчислюється в похідній таблиці (`SELECT *, ("origin"."city") AS "athena_g1" FROM …`) і групується за іменем, так само як для обчислюваної колонки ([BUG-32](BUG-32-rollup-by-expression.md)).
- **Назва поля не повинна збігатися з іншою.** Властивість `OriginCity` і поле `Origin.City` дають одне ім'я `originCity`: схема не будується й називає обидві (`rename one of the properties`). Те саме для імені значення enum.
- **Налаштування.** `GroupByFields`, `AggregateFields` і `DefaultGroupBy` називають поле назвами властивостей через крапку: `Origin.City`; `"Origin"` (рядок цілком) і `"Origin.Missing"` зупиняють побудову схеми з поясненням.
- **Вираз `AthenaAggregate<TSource, TResult>`.** `Key`, `Sum` та інші приймають ланцюжок властивостей, що веде через рядки до скалярного поля. Вираз, який не веде до поля рядка (`o.Address.City.Length`, виклик методу, член самого коду, що зветься як колонка), поле з конвертером, поле-вираз і властивість, яка не колонка, відхиляються `ArgumentException` із назвою причини.
- **Що змінилося за замовчуванням.** Схема агрегації кожної сутності, у якої є колонка `row`, побільшала: нові значення enum колонок (`ADDRESS_CITY`), нові поля в `keys`, `rolledUp` і в типах функцій, які підходять до їхнього типу (`addressZip` у `sum`, `addressCity` лише в `min`, `max`…). Тип пари `mapAgg` для поля рядка називається за назвою поля без крапок (`OrderAddressCityMapEntry`). Налаштування й схема колонок самої сутності не змінилися. Щоб не показувати поле, сервер звужує `GroupByFields` і `AggregateFields`.
- **Групи сортуються за ключем або функцією** (`order: [{ key: ADDRESS_CITY }]`); сортування результату агрегації за вкладеним об'єктом самого типу результату, як і раніше, відхиляється ([MIX-01](MIX-01-nested-row-sorting.md)).
- **Курсорні сторінки** — [MIX-04](MIX-04-aggregate-cursor-paging.md): поле рядка там ключ сторінок, як колонка.

## Перевірено

Модульні тести (28 у `NestedAggregateTests` і 1 у `NestedSortTests`) і Trino 435 (9): схема (значення enum, поля `keys`, типи за функціями, звужені налаштування, помилки схеми, збіг імен полів і значень enum, два поля з однією назвою типу, самоциклічний рядок, один тип у двох властивостях, рядок, який не зіставляється, тип пари `mapAgg`, масиви рядка), групування за полем рядка, рядок у рядку, рядок без назв полів, `char(n)`, ключі різних рядків, типові ключі, `timeBuckets`, `ROLLUP` і `rolledUp`, `GROUPING SETS`, `where` за тим самим рядком, `sum`/`avg`/`max`/`countDistinct`, `maxBy`/`arrayAgg`/`approxPercentile`, `having` і `order` за значенням поля рядка, права `Group` і `Aggregate`, маска, агрегат сервера й відмови виразів, відповіді на Trino (групи, `NULL`-рядок, підсумки, замаскований рядок). На живій Athena не запускалося.

## Пов'язані пункти

- [AGG-02](AGG-02-client-shaped-aggregations.md) — агрегація з GraphQL
- [AGG-01](AGG-01-aggregations.md) — агрегат, який пише сервер
- [AGG-21](AGG-21-aggregation-settings.md) — що сервер дозволяє в агрегації
- [AGG-12](AGG-12-grouping-sets.md) — довільні набори ключів
- [BUG-32](BUG-32-rollup-by-expression.md) — `ROLLUP` за виразом
- [FLT-02](FLT-02-array-and-nested-filters.md) — фільтри за полями рядка
- [MIX-01](MIX-01-nested-row-sorting.md) — сортування за полями рядка
- [TYPE-03](TYPE-03-row-subfield-projection.md) — проєкція підполів `row`

[Усі можливості](README.md) · [Чекліст](../checklist.md)
