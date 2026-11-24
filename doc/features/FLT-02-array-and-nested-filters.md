# FLT-02. Фільтри за масивами і вкладеними структурами

| | |
| --- | --- |
| Область | SQL: фільтри, сортування, оператори |
| Стан | реалізовано |
| Хто керує | клієнт — у GraphQL-запиті |

## Призначення

Поля `row` фільтруються через розіменування, масиви — через лямбда-функції Trino:

## Використання

| GraphQL | SQL |
| --- | --- |
| `address: { city: { eq: "Kyiv" } }` | `"address"."city" = 'Kyiv'` |
| `tags: { some: { eq: "a" } }` | `any_match("tags", x -> x = 'a')` |
| `tags: { all: { startsWith: "a" } }` | `all_match("tags", x -> x LIKE 'a%' ESCAPE '\')` |
| `tags: { none: { in: ["a", "b"] } }` | `none_match("tags", x -> x IN ('a', 'b'))` |
| `tags: { any: true }` / `any: false` | `cardinality("tags") > 0` / `= 0` |
| `lines: { some: { sku: { eq: "s" }, qty: { gt: 1 } } }` | `any_match("lines", x -> x."sku" = 's' AND x."qty" > 1)` |

## Особливості й обмеження

- Вкладеність довільна: `row` у `row`, масив об'єктів, масив у масиві об'єктів.
- Умова на вкладене поле чи масив не зараховується як фільтр по партиції ([COST-02](COST-02-partition-filter-guard.md)).
- Мапи (`Dictionary<string, V>`) фільтруються окремо — [FLT-04](FLT-04-map-filters.md). Властивості, для яких Hot Chocolate не вміє побудувати тип фільтра (`JsonElement`, мапи з нерядковими ключами), потрібно виключити з типу фільтра або не ставити `[UseFiltering]` на такий тип без власного `FilterInputType`.
- Сортування за вкладеними полями не підтримується.

## Пов'язані пункти

- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [FLT-04](FLT-04-map-filters.md) — Фільтри за `map`
- [FLT-10](FLT-10-array-arguments.md) — Елементи масиву у відповіді
- [AGG-11](AGG-11-group-by-array-elements.md) — Групування за елементами масиву

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
