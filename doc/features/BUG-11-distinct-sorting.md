# BUG-11. `DISTINCT` і сортування

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | клієнт — вибіркою полів і сортуванням |

## Призначення

SQL не дозволяє сортувати унікальні рядки за колонкою, якої немає у вибірці: для одного унікального
рядка таких значень може бути кілька. Раніше запит доходив до Athena й повертався з помилкою рушія.
Дописати колонку у вибірку самостійно бібліотека не може — це змінило б набір рядків.

Тепер такий запит відхиляється до старту, зі зрозумілою порадою.

## Використання

```graphql
{ orders(distinct: true, order: [{ amount: ASC }]) { customer } }          # помилка
{ orders(distinct: true, order: [{ amount: ASC }]) { customer amount } }   # працює
```

```sql
SELECT DISTINCT "customer", "amount" FROM "orders" ORDER BY "amount" ASC LIMIT 100
```

```json
{
  "message": "With `distinct` the rows can only be sorted by selected fields: select `Amount` or remove it from `order`.",
  "extensions": { "code": "ATHENA_INVALID_DISTINCT" }
}
```

## Особливості й обмеження

- Перевірка діє для списків, сторінок зі зсувом і курсорних сторінок.
- Запит до Athena не стартує, тож помилка нічого не коштує.
- Якщо потрібен порядок за значенням, якого у вибірці бути не має, це вже агрегація: «замовники за
  найбільшою сумою» — [AGG-02](AGG-02-client-shaped-aggregations.md) з групуванням і сортуванням за `max`.

## Пов'язані пункти

- [GQL-06](GQL-06-distinct.md) — `DISTINCT`
- [GQL-02](GQL-02-sorting.md) — Сортування
- [BUG-09](BUG-09-cursor-paging-over-distinct.md) — Курсорна пагінація унікальних рядків

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
