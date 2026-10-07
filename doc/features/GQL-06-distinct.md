# GQL-06. `DISTINCT`

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | клієнт — у межах, які задає сервер |

## Призначення

`DISTINCT`.

## Використання

```csharp
public IExecutable<AnimalLog> GetSpeciesList(IResolverContext context)
    => context.AthenaQuery<AnimalLog>("logs").Distinct();
```

```graphql
{ speciesList { species zone } }
```

```sql
SELECT DISTINCT "species", "zone" FROM "logs" LIMIT 100
```

## Особливості й обмеження

- Унікальність рахується по запитаних колонках, тому той самий резолвер дає і список видів
  (`{ species }`), і список пар вид–зона. `totalCount` для такого поля — кількість унікальних рядків.
- Клієнт вмикає `DISTINCT` сам аргументом `distinct: true`, якщо сервер додав його
  ([GQL-07](GQL-07-query-options-as-arguments.md)).
- Курсорна пагінація: ключем сторінки стають усі запитані поля —
  [BUG-09](BUG-09-cursor-paging-over-distinct.md).
- Сортувати можна лише за запитаними полями — [BUG-11](BUG-11-distinct-sorting.md).
- Поле з власним резолвером має оголосити свої колонки —
  [BUG-10](BUG-10-distinct-with-resolver-fields.md).
- Якщо запитано поле зв'язку `[AthenaRelation]`, ключ батька теж потрапляє в порівняння: без нього
  пов'язані рядки не знайти.

## Пов'язані пункти

- [BUG-09](BUG-09-cursor-paging-over-distinct.md) — Курсорна пагінація унікальних рядків
- [BUG-10](BUG-10-distinct-with-resolver-fields.md) — `DISTINCT` і поля-резолвери
- [BUG-11](BUG-11-distinct-sorting.md) — `DISTINCT` і сортування

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
