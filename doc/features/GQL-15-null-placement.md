# GQL-15. Порядок `NULL` у сортуванні

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | клієнт у межах сервера: сервер вмикає значення в схемі, клієнт обирає місце `NULL`; порядок сервера теж може його задати |

## Призначення

Athena ставить `NULL` останніми в обох напрямках, а enum сортування Hot Chocolate має лише `ASC` і `DESC`. Показати спершу рядки без значення — незаповнені, ще не оброблені — було неможливо.

## Використання

```csharp
builder.Services.AddGraphQLServer()
    .AddQueryType<Query>()
    .AddAthenaFiltering()
    .AddAthenaSorting();                 // замість AddSorting()
```

```graphql
{ orders(order: [{ customer: ASC_NULLS_FIRST }, { id: DESC }]) { id } }
```

```sql
SELECT "id" FROM "orders" ORDER BY "customer" ASC NULLS FIRST, "id" DESC LIMIT 100
```

| Значення | SQL |
| --- | --- |
| `ASC`, `ASC_NULLS_LAST` | `ASC` |
| `DESC`, `DESC_NULLS_LAST` | `DESC` |
| `ASC_NULLS_FIRST` | `ASC NULLS FIRST` |
| `DESC_NULLS_FIRST` | `DESC NULLS FIRST` |

Порядок сервера ([GQL-16](GQL-16-server-sort-order.md)) задає місце `NULL` так само:

```csharp
[AthenaSettings(ForcedOrder = "Customer ASC NULLS FIRST, Id DESC")]

context.AthenaQuery<Order>("orders").OrderByDefault(o => o.Customer, descending: true, nullsFirst: true);
```

## Особливості й обмеження

- **Курсорні сторінки** ([GQL-05](GQL-05-cursor-paging.md), [GQL-08](GQL-08-backward-cursor-paging.md)) тримаються обраного порядку вперед і назад. Курсор прив'язаний до порядку: взятий з одним місцем `NULL`, він не приймається з іншим, коли курсори підписані ([SEC-08](SEC-08-signed-cursors.md)).
- **`NaN`** (колонки `double` / `real`): `NULLS FIRST` переносить лише `NULL`; `NaN` лишається там, де був, тобто найбільшим числом. Щоб рушій не пересунув і його, такий порядок пишеться як `"score" IS NULL DESC, "score" ASC`. З `NonFiniteNumberHandling = UseNull` `NaN` у курсорних сторінках стоїть разом з `NULL`.
- **Зв'язки.** У порядку за колонкою пов'язаного рядка ([SRC-13](SRC-13-sort-by-related-column.md)) батьки без пов'язаного рядка рахуються як `NULL`, хоч би що дозволяла сама колонка.
- **Колонки, що не бувають `NULL`** (властивість не nullable): `NULLS FIRST` у SQL не пишеться — переставляти нічого.
- **Агрегації** мають власний аргумент `nulls: FIRST | LAST` ([AGG-03](AGG-03-percentiles-time-buckets-null-order.md)); цей пункт його не змінює.
- **Сервер** лишає лише `ASC` і `DESC`, реєструючи `AddSorting()`, або обмежує окреме поле власним enum сортування Hot Chocolate. Власні `ASC` / `DESC` конвенції лишаються; нові значення мають ідентифікатори `AthenaSortOperations`.
- Перевірено юніт-тестами і на Trino 435: обхід курсорними сторінками вперед і назад для кожного з чотирьох значень над рядками з `NULL`, повторами й `NaN`. Порядок `NaN` на живій Athena не перевірено.

## Пов'язані пункти

- [GQL-02](GQL-02-sorting.md) — Сортування
- [GQL-16](GQL-16-server-sort-order.md) — Сортування з боку сервера
- [GQL-05](GQL-05-cursor-paging.md) — Курсорна пагінація
- [BUG-30](BUG-30-cursor-paging-over-nan.md) — Курсорна пагінація за колонкою з `NaN`
- [FLT-20](FLT-20-ignore-case-sorting.md) — Шість значень з `IGNORE_CASE` мають ті самі `NULLS FIRST` / `NULLS LAST`; через `QueryContext<T>` (HC-05) значення поза `ASC` / `DESC` Hot Chocolate передає неправильно: проба `ASC_NULLS_FIRST` дала `ORDER BY "name" DESC`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
