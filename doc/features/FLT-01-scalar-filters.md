# FLT-01. Фільтрація за скалярними полями

| | |
| --- | --- |
| Область | SQL: фільтри, сортування, оператори |
| Стан | реалізовано |
| Хто керує | клієнт — у GraphQL-запиті |

## Призначення

Клієнт описує умову в аргументі `where`, бібліотека перетворює її на `WHERE`.

## Використання

```csharp
builder.Services.AddGraphQLServer().AddQueryType<Query>().AddAthenaFiltering();

[UseFiltering]
public IExecutable<AnimalLog> GetZooLogs(IResolverContext context)
    => context.AthenaQuery<AnimalLog>("zoo_db.analytics_logs");
```

```graphql
{ zooLogs(where: { age: { gt: 3 }, or: [{ species: { eq: "lion" } }, { zone: { in: ["A", "B"] } }] }) { id } }
```

```sql
SELECT "id" FROM "zoo_db"."analytics_logs" WHERE "age" > 3 AND ("species" = 'lion' OR "zone" IN ('A', 'B')) LIMIT 100
```

| GraphQL | SQL |
| --- | --- |
| `eq: "x"` / `eq: null` | `= 'x'` / `IS NULL` |
| `neq: "x"` / `neq: null` | `<> 'x'` / `IS NOT NULL` |
| `gt`, `gte`, `lt`, `lte` | `>`, `>=`, `<`, `<=` |
| `ngt`, `ngte`, `nlt`, `nlte` | `NOT (col > …)` і так далі |
| `in: [...]` / `nin: [...]` | `IN (...)` / `NOT IN (...)` |
| `contains`, `startsWith`, `endsWith` | `LIKE '%x%'`, `LIKE 'x%'`, `LIKE '%x'` з `ESCAPE` |
| `ncontains`, `nstartsWith`, `nendsWith` | `NOT LIKE …` |
| `and: [...]`, `or: [...]` | `AND`, `OR` з дужками |

## Особливості й обмеження

- Кілька полів в одному об'єкті `where` об'єднуються через `AND`.
- `null` у списку `in` / `nin` означає «значення відсутнє» і стає `IS NULL` / `IS NOT NULL` — [BUG-01](BUG-01-null-in-lists.md).
- `neq`, `nin` та інші заперечення не повертають рядків з порожнім значенням — так працює SQL. Рядки без значення дають `neqOrNull` / `ninOrNull`, а сервер може так налаштувати й `neq` / `nin` — [FLT-07](FLT-07-null-safe-negation.md).
- Якщо весь `where` передано однією змінною, запит може відхилити аналіз вартості Hot Chocolate.
- Розмір фільтра обмежено: кількість умов, вкладеність, довжина списку `in` і шаблону — [SEC-05](SEC-05-filter-complexity-limits.md).
- Масиви і вкладені структури — [FLT-02](FLT-02-array-and-nested-filters.md), regex і порівняння без урахування регістру — [FLT-03](FLT-03-string-operators.md).

## Пов'язані пункти

- [BUG-01](BUG-01-null-in-lists.md) — `null` у списках `in` / `nin`
- [FLT-02](FLT-02-array-and-nested-filters.md) — Фільтри за масивами і вкладеними структурами
- [FLT-03](FLT-03-string-operators.md) — Розширені оператори рядків
- [FLT-08](FLT-08-relative-time-bounds.md) — Відносні межі часу
- [FLT-09](FLT-09-date-part-filters.md) — Фільтр за частинами дати
- [FLT-13](FLT-13-like-operator.md) — `like` із шаблоном клієнта
- [TYPE-13](TYPE-13-ipaddress.md) — фільтр `IpAddressOperationFilterInput` для адрес

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
