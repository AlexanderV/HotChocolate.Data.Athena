# GQL-02. Сортування

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | клієнт — у GraphQL-запиті |

## Призначення

Клієнт задає порядок аргументом `order`, бібліотека перетворює його на `ORDER BY`.

## Використання

```csharp
builder.Services.AddGraphQLServer().AddQueryType<Query>().AddAthenaFiltering().AddSorting();

[UseSorting]
public IExecutable<AnimalLog> GetZooLogs(IResolverContext context)
    => context.AthenaQuery<AnimalLog>("zoo_db.analytics_logs");
```

```graphql
{ zooLogs(order: [{ age: DESC }, { id: ASC }]) { id } }
```

```sql
SELECT "id" FROM "zoo_db"."analytics_logs" ORDER BY "age" DESC, "id" ASC LIMIT 100
```

## Особливості й обмеження

- Порядок полів у списку `order` зберігається.
- Сортувати можна й за обчислюваною колонкою ([SRC-07](SRC-07-computed-and-pseudo-columns.md)).
- Сортування за складними колонками (`array`, `map`, `json`) не підтримується: у `order` їх немає ([HC-07](HC-07-untranslatable-schema.md)). Поля колонки `row` сортуються — [MIX-01](MIX-01-nested-row-sorting.md).
- Enum сортування Hot Chocolate має лише `ASC` і `DESC`, а Athena ставить `NULL` останніми. Місце `NULL` клієнт обирає з `AddAthenaSorting()` ([GQL-15](GQL-15-null-placement.md)).
- Без `order` порядок задає сервер, якщо задав ([GQL-16](GQL-16-server-sort-order.md)): типовий порядок, а примусовий стоїть перед `order` клієнта завжди. Без жодного порядку сторінки за `skip` сортуються за ключем сутності, решта рядків — у порядку, який вибере рушій.

## Пов'язані пункти

- [GQL-16](GQL-16-server-sort-order.md) — Сортування з боку сервера
- [GQL-15](GQL-15-null-placement.md) — Порядок `NULL` у сортуванні
- [MIX-01](MIX-01-nested-row-sorting.md) — Сортування за вкладеними полями `row`
- [SRC-07](SRC-07-computed-and-pseudo-columns.md) — Обчислювані колонки і псевдоколонки
- [MIX-08](MIX-08-nested-sort-cursors.md) — Курсорні сторінки за полем рядка

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
