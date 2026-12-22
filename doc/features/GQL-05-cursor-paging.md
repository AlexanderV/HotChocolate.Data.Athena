# GQL-05. Курсорна пагінація (Relay connections)

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | клієнт — у GraphQL-запиті |

## Призначення

`OFFSET` змушує Athena прочитати й відкинути всі пропущені рядки. Курсорна пагінація замість цього додає умову «після останнього рядка попередньої сторінки» (keyset), тому сторінка 1000 коштує стільки ж, скільки перша.

## Використання

```csharp
[UsePaging(IncludeTotalCount = true, AllowBackwardPagination = false)]
[UseFiltering]
[UseSorting]
public Task<Connection<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
    => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, cancellationToken);
```

Другий аргумент — унікальна колонка (лямбду можна не писати, якщо сутність оголошує ключ — [GQL-09](GQL-09-entity-key.md)). Вона дописується в кінець сортування, щоб порядок рядків був однозначним.

```graphql
{
  events(first: 2, after: "WyJjbGljayIsImUtMiJd", order: [{ kind: DESC }]) {
    edges { cursor node { id } }
    pageInfo { hasNextPage endCursor }
    totalCount
  }
}
```

```sql
SELECT "id", "kind" FROM "events"
WHERE (("kind" < 'click' OR "kind" IS NULL) OR ("kind" = 'click' AND "id" > 'e-2'))
ORDER BY "kind" DESC, "id" ASC LIMIT 3
```

## Особливості й обмеження

- Курсор — це base64 від JSON-масиву значень колонок сортування останнього рядка. Клієнт має вважати його непрозорим; значення з курсора екрануються так само, як значення фільтра.
- Колонки сортування додаються в `SELECT`, навіть якщо клієнт їх не запитував.
- `NULL` у колонках сортування враховується: Athena ставить такі рядки останніми в обох напрямках.
- Без `first` і `last` сторінка має `DefaultPageSize` поля (типово 10 у Hot Chocolate; `[UsePaging(DefaultPageSize = …)]`), не `DefaultLimit`; `MaxLimit` обрізає будь-який розмір.
- Підтримується лише рух уперед (`first` / `after`); `last` / `before` вимкніть через `AllowBackwardPagination = false`. `hasPreviousPage` дорівнює `true`, коли передано `after`.
- `totalCount` рахується без умови курсора і лише тоді, коли його запитано.
- Для агрегацій ([AGG-01](AGG-01-aggregations.md)) курсорні сторінки — окреме поле-з'єднання з `Connection = true` ([MIX-04](MIX-04-aggregate-cursor-paging.md)); поле-список читається зсувом (`skip`, `take`).
- Некоректний курсор повертає помилку `ATHENA_INVALID_CURSOR`.

## Пов'язані пункти

- [API-04](API-04-stored-result-paging.md) — Сторінки зі збереженого результату: наступна сторінка без нового запиту
- [AGG-01](AGG-01-aggregations.md) — Агрегації
- [MIX-04](MIX-04-aggregate-cursor-paging.md) — Курсорна пагінація для агрегацій
- [SEC-13](SEC-13-cursor-encryption.md) — Шифрування вмісту курсора
- [SEC-18](SEC-18-cursor-key-rotation.md) — Ротація ключа підпису курсорів
- [GQL-11](GQL-11-defer.md) — `@defer` для `totalCount`
- [GQL-15](GQL-15-null-placement.md) — Порядок `NULL` у сторінках
- [MIX-06](MIX-06-snapshot-cursors.md) — Знімок Iceberg у курсорі: усі сторінки з тієї самої версії таблиці
- [MIX-08](MIX-08-nested-sort-cursors.md) — Курсорні сторінки за полем рядка: курсор несе значення поля вкладеного рядка

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
