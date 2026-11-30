# SEC-03. Глобальні фільтри рядків

| | |
| --- | --- |
| Область | Безпека й авторизація |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

Предикат ([SEC-02](SEC-02-server-predicates.md)) у резолвері легко забути в одному з місць, де читається таблиця. Фільтр рядків реєструється один раз на тип сутності й застосовується до кожного читання: звичайний запит, обидва види агрегацій, `totalCount`, сторінки, запити з DataLoader.

## Використання

```csharp
builder.Services.AddAthenaRowFilter<Event>((filter, services) =>
{
    var tenant = services.GetRequiredService<ITenantAccessor>().TenantId
        ?? throw new GraphQLException("The current user is not assigned to a tenant.");

    filter.Where(e => e.Tenant, tenant);
});
```

## Особливості й обмеження

Фільтр закритий за замовчуванням: якщо він кидає виняток, запит не виконується. Сервіси беруться з області дії поточного GraphQL-запиту.

## Пов'язані пункти

- [SEC-02](SEC-02-server-predicates.md) — Серверні предикати
- [SEC-09](SEC-09-server-predicate-expressions.md) — Серверні предикати з довільними операторами: `filter.Where(e => …)`
- [GQL-10](GQL-10-interfaces-and-unions.md) — Фільтри базового типу в ієрархії над однією таблицею

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
