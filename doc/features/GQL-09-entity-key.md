# GQL-09. Ключ сутності

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано для курсорної пагінації й рядків зв'язку; запис за ключем — із записом ([SRC-18](../checklist.md)), поле «за ключем» — [HC-13](../checklist.md) |
| Хто керує | розробник — атрибутом `[AthenaKey]` на властивості; клієнт ключа не бачить і не змінює |

## Призначення

Курсорна пагінація ([GQL-05](GQL-05-cursor-paging.md)) дописує в кінець сортування унікальну колонку, щоб сторінки не перетиналися. Досі її треба було називати лямбдою в кожному резолвері: `ToConnectionAsync(context, e => e.Id)`. Тепер сутність один раз оголошує свій ключ, і лямбда не потрібна. Той самий ключ задає порядок рядків зв'язку, коли клієнт не надіслав `order` ([SRC-03](SRC-03-rows-per-parent.md)), і порядок сторінок за `skip`, коли порядку не задали ні клієнт, ні сервер ([GQL-16](GQL-16-server-sort-order.md)).

## Використання

```csharp
public class Order
{
    [AthenaKey]
    public string OrderNo { get; set; } = "";

    public string? Customer { get; set; }
}

[UsePaging]
public Task<Connection<Order>> GetOrders(IResolverContext context, CancellationToken ct)
    => context.AthenaQuery<Order>("orders").ToConnectionAsync(context, ct);
```

```graphql
{ orders(first: 2) { nodes { customer } pageInfo { endCursor } } }
```

```sql
SELECT "customer", "orderno" FROM "orders" ORDER BY "orderno" ASC LIMIT 3
```

Без `[AthenaKey]` ключем вважається властивість `Id`. Поза резолвером, у запиті з `IAthenaQueryFactory`, сторінку читають так: `ToConnectionAsync(first: 20, after: cursor)`. Лямбда, як і раніше, працює й має перевагу: `ToConnectionAsync(context, e => e.Code)` сортує за `Code`, хоч би який ключ оголошено.

## Особливості й обмеження

- **Ключ — одна властивість чи кілька.** Дві властивості з `[AthenaKey]` — складений ключ, місце колонки задає `Order` ([MIX-05](MIX-05-composite-key-paging.md)); раніше це була помилка сутності.
- **Ключ має бути колонкою.** `[AthenaKey]` на властивості з `[AthenaIgnore]`, без сеттера або з `[AthenaRelation]` — теж помилка з поясненням.
- **Унікальність бібліотека не перевіряє.** Ключ, що повторюється, змушує сторінки перекриватися або губити рядки.
- **Сутність без ключа** (немає ні `[AthenaKey]`, ні `Id`) не читається сторінками без лямбди: `InvalidOperationException` із підказкою. Рядки зв'язку без `order` у такому разі лишає в порядку, який вибере рушій.
- **`Distinct()`** ключа не потребує: рядки без дублікатів ідентифікуються всіма колонками, тож сутність без ключа читається сторінками.
- **Маскований ключ** відхиляється, як і раніше: курсор містив би справжнє значення.
- **Запис за ключем** з'явиться разом із записом ([SRC-18](../checklist.md)), поле «за ключем» і глобальні ID Relay — з [HC-13](../checklist.md); обидва спиратимуться на ту саму властивість.
- Перевірено юніт-тестами з підміненим виконавцем запитів; SQL сторінок не змінився.

## Пов'язані пункти

- [GQL-05](GQL-05-cursor-paging.md) — Курсорна пагінація
- [GQL-08](GQL-08-backward-cursor-paging.md) — Курсорна пагінація назад
- [SRC-03](SRC-03-rows-per-parent.md) — Не більше N дочірніх рядків на кожного батька
- [GQL-16](GQL-16-server-sort-order.md) — Сортування з боку сервера
- [MIX-05](MIX-05-composite-key-paging.md) — Складений ключ: кілька колонок у курсорі
- SRC-18, HC-13 — відкриті пункти [чекліста](../checklist.md)
- [DX-03](DX-03-roslyn-analyzers.md) — `ATHENA003`: сторінки над сутністю без ключа й без порядку

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
