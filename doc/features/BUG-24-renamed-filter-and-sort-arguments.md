# BUG-24. Перейменовані аргументи фільтра й сортування

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | бібліотека — за конвенціями Hot Chocolate |

## Призначення

Hot Chocolate дозволяє назвати аргументи фільтра й сортування по-своєму (`filter` замість `where`, `sort` замість `order`). Бібліотека шукала аргументи саме за іменами `where` і `order`, тому в схемі з іншими іменами не знаходила їх: предикат і порядок мовчки зникали з SQL, запит ішов без фільтра. Клієнт діставав не ті рядки, а Athena сканувала більше, ніж треба.

Тепер аргументи впізнаються за типом, а не за іменем.

## Використання

```csharp
builder.Services.AddGraphQLServer()
    .AddAthenaFiltering(convention => convention.ArgumentName("filter"))
    .AddSorting(convention => convention.AddDefaults().ArgumentName("sort"));
```

```graphql
{ logs(filter: { species: { eq: "lion" } }, sort: [{ species: DESC }]) { species } }
```

```sql
SELECT "species" FROM "logs" WHERE "species" = 'lion' ORDER BY "species" DESC LIMIT 100
```

## Особливості й обмеження

- Діє для списків, сторінок, агрегацій (`[UseAthenaAggregation]`) і зв'язків (`[AthenaRelation]`).
- Аргументи `[UseAthenaArguments]` (`skip`, `take`, `distinct`, `asOf`, `asOfVersion`, `sample`) мають імена, які задає сама бібліотека; перейменування для них не передбачене, а імена в одному місці зведе ARCH-07.
- Аргумент `order` в агрегаціях — власний тип бібліотеки, конвенція сортування його не стосується.

## Пов'язані пункти

- [FLT-01](FLT-01-scalar-filters.md) — Фільтрація за скалярними полями
- [GQL-02](GQL-02-sorting.md) — Сортування

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
