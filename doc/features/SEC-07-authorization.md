# SEC-07. Авторизація

| | |
| --- | --- |
| Область | Безпека й авторизація |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

Бібліотека не дублює авторизацію Hot Chocolate, а дає їй точку опори в SQL.

**Доступ до поля чи колонки** — стандартний `[Authorize]` з пакета `HotChocolate.Authorization` на резолвері або на властивості типу. Без права на поле запит відхиляється до звернення в Athena.

**Доступ по рядках** — серверний предикат ([SEC-02](SEC-02-server-predicates.md)), значення якого береться з користувача. Клієнт не може його зняти чи послабити:

## Використання

```csharp
[UseFiltering]
public IExecutable<Event> GetEvents(IResolverContext context, ClaimsPrincipal user)
{
    var tenant = user.FindFirst("tenant")?.Value
        ?? throw new GraphQLException(ErrorBuilder.New()
            .SetMessage("The current user is not assigned to a tenant.")
            .SetCode("AUTH_NOT_AUTHORIZED")
            .Build());

    return context.AthenaQuery<Event>("events").Where(e => e.Tenant, tenant);
}
```

## Особливості й обмеження

Те саме діє для агрегацій (`g.Where(...)`), пагінації та запитів із DataLoader (`IAthenaQueryFactory.Query<T>(...).Where(...)`) — предикат потрібно додати в кожному місці, де читається таблиця.

Третій рубіж — права самої ролі AWS: IAM і Lake Formation обмежують те, що шлюз узагалі може прочитати, незалежно від згенерованого SQL.

## Пов'язані пункти

- [SEC-02](SEC-02-server-predicates.md) — Серверні предикати

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
