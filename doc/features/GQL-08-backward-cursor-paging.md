# GQL-08. Курсорна пагінація назад

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | клієнт — у GraphQL-запиті |

## Призначення

`ToConnectionAsync` розуміє й `last` / `before`, якщо поле їх має (у `[UsePaging]` це типова поведінка; `AllowBackwardPagination = false` їх прибирає):

## Використання

```graphql
{ events(last: 2, before: "WyJjbGljayIsImUtMyJd", order: [{ kind: DESC }]) { nodes { id } pageInfo { hasPreviousPage startCursor } } }
```

```sql
SELECT "id", "kind" FROM "events"
WHERE ("kind" > 'click' OR ("kind" = 'click' AND "id" < 'e-3'))
ORDER BY "kind" ASC NULLS FIRST, "id" DESC LIMIT 3
```

## Особливості й обмеження

Запит виконується у зворотному порядку з умовою «перед курсором», а рядки розвертаються вже в шлюзі, тому клієнт отримує їх у звичному порядку. `NULLS FIRST` потрібен, бо Athena за замовчуванням ставить `NULL` останніми в обох напрямках, а зворотний порядок вимагає протилежного.

- `last` без `before` повертає останню сторінку.
- `hasPreviousPage` визначається зайвим рядком, `hasNextPage` дорівнює `true`, коли передано `before`.
- Одночасно `first` і `last` (або `after` і `before`) не підтримуються — помилка `ATHENA_INVALID_CURSOR`.

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
