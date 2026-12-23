# AGG-11. Групування за елементами масиву

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | клієнт — аргументом `groupByElement` ([AGG-02](AGG-02-client-shaped-aggregations.md)); сервер — `KeyOfElements` у C#-описі агрегата і переліком `GroupByFields` ([AGG-21](AGG-21-aggregation-settings.md)) |

## Призначення

«Скільки замовлень на кожен тег», «яких товарів продано найбільше» — за значеннями всередині масиву, а не за самим масивом. SQL розгортає масив у рядки (`CROSS JOIN UNNEST`) і групує за елементом. Це єдиний пункт агрегацій, де один рядок таблиці потрапляє в кілька груп.

## Використання

**З GraphQL** у агрегації з `[UseAthenaAggregation<T>]` поле-масив із простих значень (рядки, числа, дати, `bool`, `Guid`, enum) отримує аргумент `groupByElement`; значення елемента — у `keys` під назвою масиву:

```graphql
{
  ordersAggregate(groupByElement: TAGS, order: [{ element: TAGS }]) {
    keys { tags }
    count
    sum { qty }
  }
}
```

```sql
SELECT "athena_e" AS "k_tags", count(*) AS "count", sum("qty") AS "sum_qty"
FROM "orders" CROSS JOIN UNNEST ("tags") AS "athena_u" ("athena_e")
GROUP BY "athena_e" ORDER BY "athena_e" ASC LIMIT 100
```

`groupByElement` поєднується з `groupBy`, `timeBuckets`, `where`, `having`, `order` (у `order` елемент називається полем `element`).

**У C#-описі агрегата:**

```csharp
context.AthenaAggregate<Order, TagCount>("orders", g => g
    .KeyOfElements(r => r.Tag, o => o.Tags)                 // CROSS JOIN UNNEST("tags")
    .Count(r => r.Count));

// рядки без тегів теж потрапляють у групу з ключем NULL
.KeyOfElements(r => r.Tag, o => o.Tags, keepEmpty: true)    // LEFT JOIN UNNEST("tags") ... ON TRUE
```

## Особливості й обмеження

- **Рядок рахується один раз на кожен елемент.** Замовлення з двома тегами потрапляє в дві групи й рахується в обох, тому сума по групах тегів може відрізнятися від суми по таблиці: одні рядки враховані кілька разів, інші (без елементів) — жодного.
- **Рядок із порожнім або відсутнім масивом зникає з результату** (перевірено на Trino: `o-3` з `ARRAY[]` і `o-5` без масиву в групи не потрапили). У C# `keepEmpty: true` лишає їх групою з ключем `NULL`; з GraphQL цього немає.
- **Один масив у запиті.** Два розгорнуті масиви дали б декартів добуток елементів у кожному рядку, тому `groupByElement` приймає одне значення; другий масив у C# відхиляє `InvalidOperationException`.
- **Лише масиви простих значень.** Рядок на елемент масиву, зокрема об'єктів, дає сутність з `[AthenaUnnest]` ([SRC-10](SRC-10-unnest-as-rows.md)); `groupByElement` разом із нею не вживається. Масив об'єктів (`List<Line>`), мапа чи масив масивів не мають елемента-ключа: `KeyOfElements` кидає `ArgumentException`, а `GroupByFields` з такою властивістю дає помилку схеми.
- **Серверні межі.** Масив називається в `GroupByFields` разом з іншими колонками, за якими клієнт може групувати: без переліку (`null`) доступні всі масиви простих значень, з переліком — лише названі, а `GroupByFields = []` прибирає й `groupByElement`, й `groupBy`. Елемент рахується серед ключів: `MaxGroupKeys` його враховує. Масив проходить перевірку `IAthenaColumnAuthorizer` як `Group`, маска користувача діє на нього ([SEC-04](SEC-04-column-authorization.md), [SEC-10](SEC-10-column-masking.md)).
- **Нове в схемі.** Кожна сутність із масивом простих значень отримує аргумент `groupByElement`, enum `{Сутність}ElementField`, поле `element` в `order` і поле назви масиву в `keys` (тип елемента). Наявні enum `groupBy` і `{Сутність}Field` не змінюються. Прибрати нове можна переліком `GroupByFields` без масивів.
- **Розгортання над найновішими рядками.** З `LatestBy` ([AGG-10](AGG-10-latest-row-per-key.md)) масив розгортається після вибору найновішого рядка (це перевірено лише SQL модульним тестом). Предикати, серверні й клієнтські, діють на рядки таблиці, а не на елементи, тож перевірка партицій ([COST-02](COST-02-partition-filter-guard.md)) дивиться на ті самі предикати, що й без розгортання.
- **Вартість.** Розгортання множить рядки на кількість елементів до групування; на великих масивах це повільніше за агрегацію без масиву.
- Перевірено модульними тестами (SQL, схема, межі, доступ до колонки, помилки) і на Trino 435 (підрахунок за тегом, порожні масиви, елемент разом з іншим ключем, `having`).

## Пов'язані пункти

- [AGG-01](AGG-01-aggregations.md) — Агрегації
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-21](AGG-21-aggregation-settings.md) — Що сервер дозволяє в агрегації з GraphQL
- [AGG-10](AGG-10-latest-row-per-key.md) — Останній рядок на ключ
- [FLT-02](FLT-02-array-and-nested-filters.md) — Фільтри за масивами й вкладеними структурами
- [AGG-12](AGG-12-grouping-sets.md) — `GROUPING SETS` з довільними наборами ключів
- [SRC-10](SRC-10-unnest-as-rows.md) — `UNNEST`: розгортання масиву в рядки як окреме поле
- [TYPE-13](TYPE-13-ipaddress.md) — `groupByElement` за елементами масиву адрес

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
