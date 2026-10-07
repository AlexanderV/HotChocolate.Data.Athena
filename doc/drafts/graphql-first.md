> **Чернетка.** Опис пунктів HC-02, GQL-09, SRC-03, PERF-09, GQL-15, GQL-16, SRC-28 чекліста, написаний до реалізації (крок «документація»). Жодна з цих можливостей ще не реалізована. Після реалізації пункту його розділ переноситься в [features](../features).

## HC-02. Схема без коду

`AddAthenaEntity<T>` генерує для сутності повний набір полів кореневого типу `Query`. Резолвери писати не потрібно — усе вибирає клієнт; повна матриця «хто чим керує» — у [control.md](../control.md).

```csharp
builder.Services
    .AddGraphQLServer()
    .AddQueryType(d => d.Name(OperationTypeNames.Query))
    .AddAthenaFiltering()
    .AddAthenaSorting()
    .AddAthenaEntity<Order>("orders", "sales.orders", o => o.SingularName = "order");
```

| Поле | Що дає |
| --- | --- |
| `orders(where, order, skip, take, distinct)` | список |
| `ordersPage(where, order, skip, take)` | сторінка з `items`, `pageInfo`, `totalCount` |
| `ordersConnection(where, order, first, after, last, before)` | курсорна пагінація |
| `ordersAggregate(where, groupBy, timeBuckets, having, order, grouping, skip, take)` | агрегація ([AGG-02](../features/AGG-02-client-shaped-aggregations.md), [AGG-03](../features/AGG-03-percentiles-time-buckets-null-order.md)) |
| `order(id)` | один запис за ключем; генерується, якщо задано `SingularName` |

`AthenaEntityOptions.Fields` обирає, які поля генерувати, `Arguments` — які аргументи має список (GQL-07, PERF-09). Глобальні фільтри рядків, авторизація колонок, перевірка партицій і всі ліміти діють на згенеровані поля так само, як на написані вручну. Власні резолвери можна додавати поруч.

## GQL-09. Ключ сутності

```csharp
public class Order
{
    [AthenaKey]
    public string OrderNo { get; set; } = "";
}
```

Ключ — унікальна колонка. Без атрибута ключем вважається властивість `Id`. Він потрібен курсорній пагінації (`ToConnectionAsync(context)` більше не вимагає лямбди) та полю «за ключем».

## SRC-03. Не більше N дочірніх рядків на кожного батька

```graphql
{ zones { name logs(order: [{ id: DESC }], take: 3) { id } } }
```

```sql
SELECT * FROM (
  SELECT "id", "zone", row_number() OVER (PARTITION BY "zone" ORDER BY "id" DESC) AS "athena_rn"
  FROM "logs" WHERE "zone" IN ('A', 'B')
) WHERE "athena_rn" <= 3 ORDER BY "athena_rn" LIMIT 1001
```

Аргумент `take` є в кожного зв'язку «до багатьох». Це все ще один запит на всю сторінку батьків. Без `order` рядки нумеруються за ключем дочірньої сутності.

## PERF-09. Свіжість даних і метод вибірки

```csharp
[UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.Freshness | AthenaArguments.Sample)]
public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");
```

```graphql
{ orders(maxAge: 0) { id } }                       # свіжі дані: повз кеш шлюзу й повторне використання Athena
{ orders(maxAge: 60) { id } }                      # згоден на результат не старший за хвилину
{ orders(sample: 5, sampleMethod: SYSTEM) { id } }
```

`maxAge` (секунди) лише **звужує** серверні налаштування `CacheDuration` і `ResultReuseMaxAge`: клієнт може попросити свіжіші дані, але не старіші, ніж дозволив сервер.

## GQL-15. Порядок `NULL` у сортуванні

`AddAthenaSorting()` замінює `AddSorting()` і додає до enum сортування значення `ASC_NULLS_FIRST`, `ASC_NULLS_LAST`, `DESC_NULLS_FIRST`, `DESC_NULLS_LAST`:

```graphql
{ orders(order: [{ customer: ASC_NULLS_FIRST }, { id: DESC }]) { id } }
```

```sql
SELECT "id" FROM "orders" ORDER BY "customer" ASC NULLS FIRST, "id" DESC LIMIT 100
```

Курсорна пагінація враховує обраний порядок `NULL` в обох напрямках.

## GQL-16. Типове сортування з боку сервера

```csharp
context.AthenaQuery<Order>("orders").OrderByDefault(o => o.Created, descending: true);
```

Діє лише тоді, коли клієнт не передав `order`; порядок клієнта завжди має перевагу.
