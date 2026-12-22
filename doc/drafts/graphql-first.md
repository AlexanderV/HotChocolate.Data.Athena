> **Чернетка.** Опис пункту SRC-28 чекліста, написаний до реалізації (крок «документація»). Ця можливість ще не реалізована. Після реалізації пункту його розділ переноситься в [features](../features). Пункт PERF-09 зроблено: [PERF-09](../features/PERF-09-max-age-argument.md).

## SRC-28. Метод вибірки

```csharp
[UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.Sample)]
public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");
```

```graphql
{ orders(sample: 5, sampleMethod: SYSTEM) { id } }
```
