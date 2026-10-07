# SRC-05. Колонки для полів-резолверів

| | |
| --- | --- |
| Область | SQL: джерела, зв'язки, формати таблиць |
| Стан | реалізовано |
| Хто керує | сервер — атрибутом на полі; клієнт — вибіркою полів |

## Призначення

Бібліотека читає лише ті колонки, які клієнт запитав. Але поле з власним резолвером (метод сутності,
поле з типу-розширення) обчислюється в коді, і бібліотека не знає, які властивості воно читає. Тому
досі одне таке поле у вибірці змушувало читати всі колонки таблиці — а Athena бере гроші за прочитане.

`[AthenaRequires]` називає властивості, потрібні полю, і вибираються лише вони.

## Використання

```csharp
public class Order
{
    public string Id { get; set; } = "";
    public string? Customer { get; set; }
    public string? Day { get; set; }
    public decimal? Amount { get; set; }

    [AthenaRequires(nameof(Customer), nameof(Day))]
    public string GetLabel() => $"{Customer}@{Day}";      // читає дві колонки

    [AthenaRequires]
    public string GetSource() => "athena";                // не читає жодної
}

[ExtendObjectType<Order>]
public class OrderExtensions
{
    [AthenaRequires(nameof(Order.Id))]
    public string GetLink([Parent] Order order) => $"/orders/{order.Id}";
}
```

```graphql
{ orders { id label } }
```

```sql
SELECT "id", "customer", "day" FROM "orders" LIMIT 100
```

## Особливості й обмеження

- Атрибут ставиться на метод або властивість, що є полем GraphQL; назви — це властивості сутності
  (`nameof`), а не колонки.
- Поле без атрибута працює як раніше: вибираються всі колонки. З `DISTINCT` таке поле запитати не можна —
  [BUG-10](BUG-10-distinct-with-resolver-fields.md).
- Назва, якої немає серед властивостей сутності, дає помилку на першому запиті з цим полем.
- Властивості, які запит не прочитав, у резолвері мають значення за замовчуванням: якщо поле читає
  більше, ніж оголосило, воно мовчки дістане порожні значення.
- Авторизація колонок ([SEC-04](SEC-04-column-authorization.md)) перевіряє й оголошені колонки: якщо
  користувачеві не можна читати `customer`, поле `label`, яке його потребує, поверне
  `ATHENA_COLUMN_FORBIDDEN`. Для поля без оголошення заборонені колонки просто не читаються.
- Для зв'язків `[AthenaRelation]` атрибут не потрібен: читається лише ключ батька.

## Пов'язані пункти

- [GQL-01](GQL-01-projection.md) — Проєкція
- [BUG-10](BUG-10-distinct-with-resolver-fields.md) — `DISTINCT` і поля-резолвери
- [SRC-02](SRC-02-declarative-relations.md) — Декларативні зв'язки

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
