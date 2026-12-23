# GQL-04. Offset-пагінація з `totalCount`

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | клієнт — у GraphQL-запиті |

## Призначення

`[UseOffsetPaging]` додає полю аргументи `skip` / `take` і тип сторінки з `items`, `pageInfo`, `totalCount`. Резолвер повертає готову сторінку:

## Використання

```csharp
[UseOffsetPaging(IncludeTotalCount = true)]
[UseFiltering]
[UseSorting]
public Task<CollectionSegment<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
    => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, cancellationToken);
```

```graphql
{
  events(skip: 20, take: 10, order: [{ id: ASC }]) {
    items { id }
    pageInfo { hasNextPage hasPreviousPage }
    totalCount
  }
}
```

```sql
SELECT "id" FROM "events" ORDER BY "id" ASC OFFSET 20 LIMIT 11   -- сторінка
SELECT count(*) FROM "events"                                    -- лише якщо запитано totalCount
```

## Особливості й обмеження

- Запитується на один рядок більше, ніж розмір сторінки: так `hasNextPage` визначається без окремого запиту.
- `count(*)` виконується паралельно зі сторінкою і тільки тоді, коли клієнт запитав `totalCount`.
- Якщо клієнт запитав лише `totalCount`, запит сторінки не виконується.
- Без `take` сторінка має `DefaultPageSize` поля (типово 10 у Hot Chocolate; `[UseOffsetPaging(DefaultPageSize = …)]`), `DefaultLimit` діє лише на поля без сторінок. `MaxLimit` обрізає будь-який розмір. Перед цим Hot Chocolate сам відхиляє `take`, більший за `MaxPageSize` атрибута (типово 50) або за ліміт вартості запиту. `MaxPageSize` більший за `MaxLimit` дає сторінки, мовчки відрізані до `MaxLimit`; на це вказує перевірка [HC-01](HC-01-settings-consistency-check.md).
- Без `order` і без порядку сервера сторінки сортуються за ключем сутності ([GQL-16](GQL-16-server-sort-order.md)), рядки без дублікатів — за вибраними колонками; сутність без ключа лишається без порядку, і її сторінки можуть перетинатися. Коли порядок є, ключ у кінець не дописується: рядки, рівні за порядком, можуть переходити між сторінками — додайте ключ в `order`.
- `OFFSET` в Athena все одно читає пропущені рядки, тому `skip` понад `MaxOffset` (типово 10 000) відхиляється — [COST-03](COST-03-offset-limit.md). Для глибокої пагінації призначена курсорна ([GQL-05](GQL-05-cursor-paging.md)).

## Пов'язані пункти

- [GQL-05](GQL-05-cursor-paging.md) — Курсорна пагінація (Relay connections)
- [HC-01](HC-01-settings-consistency-check.md) — Узгодження `MaxPageSize` і `MaxLimit`
- [GQL-16](GQL-16-server-sort-order.md) — Сортування з боку сервера
- [GQL-11](GQL-11-defer.md) — `@defer` для `totalCount`
- [BUG-36](BUG-36-group-pages-without-order.md) — Те саме правило для сторінок груп агрегації

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
