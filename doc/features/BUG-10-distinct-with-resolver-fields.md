# BUG-10. `DISTINCT` і поля-резолвери

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | сервер — оголошенням колонок поля |

## Призначення

`DISTINCT` порівнює рядки за вибраними колонками. Якщо серед запитаних полів було поле з власним
резолвером, бібліотека не знала, які колонки йому потрібні, і вибирала всі. Тоді `DISTINCT` порівнював
рядки за всіма колонками таблиці — клієнт просив список унікальних замовників, а діставав майже всі
рядки з повторами.

Тепер поле-резолвер або оголошує свої колонки, або з `DISTINCT` його запитати не можна.

## Використання

```csharp
public class Order
{
    public string? Customer { get; set; }
    public string? Day { get; set; }

    [AthenaRequires(nameof(Customer), nameof(Day))]
    public string GetLabel() => $"{Customer}@{Day}";
}
```

```graphql
{ orders(distinct: true) { customer label } }
```

```sql
SELECT DISTINCT "customer", "day" FROM "orders" LIMIT 100
```

Без `[AthenaRequires]` той самий запит повертає помилку і до Athena не доходить:

```json
{
  "message": "With `distinct` the field `label` cannot be selected: it is computed on the server and the columns it reads are not declared, so the rows cannot be compared by the selected fields.",
  "extensions": { "code": "ATHENA_INVALID_DISTINCT" }
}
```

## Особливості й обмеження

- Колонки, оголошені полем-резолвером, беруть участь у порівнянні рядків: унікальність рахується за
  всім, що читається.
- Без `DISTINCT` поле без оголошення працює як раніше — вибираються всі колонки.
- Як оголошувати колонки — [SRC-05](SRC-05-resolver-field-columns.md).

## Пов'язані пункти

- [GQL-06](GQL-06-distinct.md) — `DISTINCT`
- [SRC-05](SRC-05-resolver-field-columns.md) — Колонки для полів-резолверів

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
