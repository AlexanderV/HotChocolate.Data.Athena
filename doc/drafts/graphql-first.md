> **Чернетка.** Опис пунктів PERF-09, SRC-28 чекліста, написаний до реалізації (крок «документація»). Жодна з цих можливостей ще не реалізована. Після реалізації пункту його розділ переноситься в [features](../features).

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
