# SEC-02. Серверні предикати

| | |
| --- | --- |
| Область | Безпека й авторизація |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

Умови, які додає резолвер, об'єднуються з фільтром клієнта через `AND`, і клієнт не може їх
послабити — навіть через `or` у власному `where`. Це основа для multi-tenancy та обмеження
доступу по рядках:

## Використання

```csharp
[UseFiltering]
public IExecutable<Event> GetEvents(IResolverContext context, [GlobalState] string tenant)
    => context.AthenaQuery<Event>("events")
        .Where(e => e.Tenant, tenant)              // "tenant" = 'acme'
        .WhereIn(e => e.Kind, ["click", "view"]);  // "kind" IN ('click', 'view')
```

```sql
SELECT "id" FROM "events" WHERE ("day" = '2024-01-15' OR "tenant" = 'other') AND "tenant" = 'acme' AND "kind" IN ('click', 'view')
```

## Особливості й обмеження

- `Where(e => e.Prop, null)` дає `IS NULL`;
- `WhereIn` з порожнім списком дає `false` — запит не повертає рядків;
- значення екрануються так само, як значення клієнтського фільтра.

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
