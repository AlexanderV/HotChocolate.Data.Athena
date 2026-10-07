# BUG-25. `totalCount` понад 2 147 483 647

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | бібліотека — завжди |

## Призначення

Hot Chocolate оголошує `totalCount` як `Int`. Для таблиці, в якій рядків більше, ніж вміщує `Int`,
бібліотека падала сирим винятком переповнення .NET — без коду помилки й без пояснення.

Тепер це помилка з кодом і порадою.

## Використання

```json
{
  "message": "The query has more rows than `totalCount` can hold (2147483647). Narrow the filter or read the count through an aggregation, which returns a Long.",
  "extensions": { "code": "ATHENA_VALUE_OUT_OF_RANGE" }
}
```

Кількість без обмеження дає агрегація — її `count` має тип `Long`:

```graphql
{ eventsAggregate { count } }
```

## Особливості й обмеження

- Стосується `totalCount` сторінок зі зсувом і курсорних сторінок, а також `CountAsync()` у коді.
- Помилку дістає все поле сторінки, а не лише `totalCount`: сторінка й лічильник читаються одним
  резолвером. Без `totalCount` у вибірці лічильник не запитується, і сторінка повертається.
- Власні типи сторінки з `totalCount: Long` і лічильник з верхньою межею («понад N») — пункт COST-14.

## Пов'язані пункти

- [GQL-04](GQL-04-offset-paging.md) — Пагінація зі зсувом
- [GQL-05](GQL-05-cursor-paging.md) — Курсорна пагінація
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує клієнт
- COST-14 — відкритий пункт [чекліста](../checklist.md)

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
