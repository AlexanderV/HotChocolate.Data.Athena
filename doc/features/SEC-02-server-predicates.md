# SEC-02. Серверні предикати

| | |
| --- | --- |
| Область | Безпека й авторизація |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

Умови, які додає резолвер, об'єднуються з фільтром клієнта через `AND`, і клієнт не може їх послабити — навіть через `or` у власному `where`. Це основа для multi-tenancy та обмеження доступу по рядках:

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
- значення екрануються так само, як значення клієнтського фільтра;
- діапазони, «не дорівнює», `or` та інші оператори — предикат-вираз `.Where(e => e.Day >= from && e.Kind != "debug")`, [SEC-09](SEC-09-server-predicate-expressions.md).

## Пов'язані пункти

- [SEC-09](SEC-09-server-predicate-expressions.md) — Серверні предикати з довільними операторами
- [SEC-03](SEC-03-row-filters.md) — Глобальні фільтри рядків
- [SRC-29](SRC-29-relation-settings.md) — Налаштування зв'язку на сервері: предикат на пов'язані рядки
- [GQL-13](GQL-13-default-filter.md) — Умова, яку клієнт замінює власною

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
