> **Чернетка.** Опис пунктів PERF-09, GQL-15, GQL-16, SRC-28 чекліста, написаний до реалізації (крок «документація»). Жодна з цих можливостей ще не реалізована. Після реалізації пункту його розділ переноситься в [features](../features).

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
