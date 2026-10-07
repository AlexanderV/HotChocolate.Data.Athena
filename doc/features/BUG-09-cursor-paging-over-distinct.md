# BUG-09. Курсорна пагінація унікальних рядків

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | клієнт — вибіркою полів і сортуванням |

## Призначення

Курсорна пагінація дописує в сортування унікальний ключ (наприклад, `id`), щоб порядок був однозначним.
З `DISTINCT` це не працює: ключ потрапляє у вибірку, і кожен рядок знову стає унікальним. Тому таке
поєднання було заборонене — резолвер кидав виняток.

Тепер для унікальних рядків ключем сторінки є самі запитані поля: разом вони й так унікальні.

## Використання

```csharp
[UsePaging(IncludeTotalCount = true)]
[UseSorting]
public Task<Connection<Order>> GetCustomerDays(IResolverContext context, CancellationToken ct)
    => context.AthenaQuery<Order>("orders").Distinct().ToConnectionAsync(context, o => o.Id, ct);
```

```graphql
{
  customerDays(first: 2, order: [{ day: DESC }]) {
    nodes { customer day }
    pageInfo { hasNextPage endCursor }
    totalCount
  }
}
```

```sql
SELECT DISTINCT "customer", "day" FROM "orders" ORDER BY "day" DESC, "customer" ASC LIMIT 3
SELECT count(*) FROM (SELECT DISTINCT "customer", "day" FROM "orders")
```

Наступна сторінка (`after: "<endCursor>"`):

```sql
SELECT DISTINCT "customer", "day" FROM "orders"
WHERE (("day" < 'd-2' OR "day" IS NULL) OR ("day" = 'd-2' AND ("customer" > 'globex' OR "customer" IS NULL)))
ORDER BY "day" DESC, "customer" ASC LIMIT 3
```

## Особливості й обмеження

- Запитані поля, яких немає в `order`, дописуються в сортування за зростанням; усі вони входять у курсор.
- Ключ, переданий у `ToConnectionAsync(context, o => o.Id, …)`, для унікальних рядків ігнорується.
  Той самий резолвер працює і з `distinct`, і без нього.
- Працюють обидва напрямки (`first` / `after`, `last` / `before`) і значення `NULL`.
- Запитувати можна лише прості поля. Масив, об'єкт чи двійкове значення частиною курсора бути не може —
  запит відхиляється з кодом `ATHENA_INVALID_DISTINCT`.
- Сортувати можна лише за запитаними полями — [BUG-11](BUG-11-distinct-sorting.md).
- Курсорна пагінація агрегацій з коду (`AthenaAggregate`) не підтримується, як і раніше.
- Перевірено на Trino 435: обхід усіх сторінок уперед, остання сторінка назад, рядки з `NULL`.

## Пов'язані пункти

- [GQL-06](GQL-06-distinct.md) — `DISTINCT`
- [GQL-05](GQL-05-cursor-paging.md) — Курсорна пагінація
- [GQL-08](GQL-08-backward-cursor-paging.md) — Курсорна пагінація назад

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
