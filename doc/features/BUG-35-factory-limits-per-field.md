# BUG-35. Запити фабрики рахувалися окремо для кожного поля

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | бібліотека — застосунок нічого не налаштовує |

## Призначення

Межі кількості запитів і сканованого обсягу, дедлайн і статистика належать усьому GraphQL-запиту й живуть в `AthenaRequestScope`. Hot Chocolate дає кожному полю типу `Query` власну область сервісів, тому `IAthenaQueryFactory`, отримана там звичайною ін'єкцією, мала власний `AthenaRequestScope`:

```csharp
public async Task<int> OrderCount([Service] IAthenaQueryFactory factory, CancellationToken ct)
    => await factory.Query<Order>("orders").CountAsync(ct);
```

```graphql
{ a: orderCount b: orderCount c: orderCount }
```

З `MaxQueriesPerRequest = 1` усі три запити виконувалися: кожен рахував себе першим. Так само обходився бюджет сканування `MaxScannedBytesPerRequest` — досить було повторити поле під аліасами. У `extensions.athena` цих запитів не було зовсім. Те саме стосувалося `IAthenaJobs`, `IAthenaHistory`, `IAthenaPartitions` і `IAthenaTables`, отриманих у полі.

Тепер сервіси поля дістають область GraphQL-запиту.

## Використання

Від застосунку нічого не потрібно: `AddAthenaGateway` реєструє ініціалізатор області Hot Chocolate (`IServiceScopeInitializer`).

## Особливості й обмеження

- **Поведінка стала суворішою:** запит, який раніше вкладався в межі лише тому, що фабрика в різних полях рахувала окремо, тепер може отримати `ATHENA_QUERY_LIMIT_EXCEEDED` чи `ATHENA_SCAN_BUDGET_EXCEEDED`.
- Статистика ([OBS-03](OBS-03-response-statistics-and-opentelemetry.md)) тепер є й у відповіді на запит, усі звернення якого до Athena йдуть через фабрику.
- **Власна ін'єкція `AthenaRequestScope`** у полі, як і раніше, дає окремий об'єкт: беріть його з `context.RequestServices` ([COST-04](COST-04-scan-budget.md)).
- Директиву `@athena` ([GQL-25](GQL-25-request-directive.md)) запити фабрики, як і раніше, самі не читають.
- Перевірено юніт-тестами (межа кількості запитів і статистика).

## Пов'язані пункти

- [COST-04](COST-04-scan-budget.md) — Бюджет сканування на GraphQL-запит
- [COST-05](COST-05-query-count-limit.md) — Обмеження кількості запитів на GraphQL-запит

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
