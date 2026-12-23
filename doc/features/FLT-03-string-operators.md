# FLT-03. Розширені оператори рядків

| | |
| --- | --- |
| Область | SQL: фільтри, сортування, оператори |
| Стан | реалізовано |
| Хто керує | клієнт — у GraphQL-запиті |

## Призначення

`AddAthenaFiltering()` замінює `AddFiltering()` і додає до рядкових полів оператори, яких немає у стандартному наборі Hot Chocolate:

## Використання

```csharp
builder.Services.AddGraphQLServer().AddQueryType<Query>().AddAthenaFiltering().AddSorting();
```

| GraphQL | SQL |
| --- | --- |
| `species: { matches: "^li.n$" }` | `regexp_like("species", '^li.n$')` |
| `species: { ieq: "Lion" }` | `lower("species") = lower('Lion')` |
| `species: { icontains: "IO" }` | `lower("species") LIKE lower('%IO%') ESCAPE '\'` |
| `species: { istartsWith: "LI" }` | `lower("species") LIKE lower('LI%') ESCAPE '\'` |
| `species: { iendsWith: "ON" }` | `lower("species") LIKE lower('%ON') ESCAPE '\'` |

## Особливості й обмеження

Оператори працюють і всередині масивів (`tags: { some: { matches: "^v" } }`).
- [FLT-23](FLT-23-disable-filter-operators.md) — Вимкнення окремих операторів фільтра
- [FLT-13](FLT-13-like-operator.md) — `like`, `nlike`, `ilike`, `nilike`
- [FLT-20](FLT-20-ignore-case-sorting.md) — Сортування без урахування регістру

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
