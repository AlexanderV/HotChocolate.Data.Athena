# COST-05. Ліміт запитів на GraphQL-запит

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

Обмеження кількості запитів Athena на один GraphQL-запит (`MaxQueriesPerRequest`) — доповнює бюджет байтів [COST-04](COST-04-scan-budget.md), який спрацьовує лише після виконання.

## Використання

```csharp
builder.Services.AddAthenaGateway(o => o.MaxQueriesPerRequest = 10);
```

Типово ліміт — 20 запитів; `null` його знімає ([COST-23](COST-23-default-cost-limits.md)).

## Особливості й обмеження

На відміну від бюджету сканування ([COST-04](COST-04-scan-budget.md)), ліміт діє до виконання: одинадцятий запит Athena в межах одного GraphQL-запиту не стартує й повертає `ATHENA_QUERY_LIMIT_EXCEEDED`.

## Пов'язані пункти

- [COST-04](COST-04-scan-budget.md) — Бюджет сканування на GraphQL-запит
- [COST-23](COST-23-default-cost-limits.md) — Типові межі вартості
- [SEC-16](SEC-16-sql-manifest.md) — Відмову цієї перевірки видно в маніфесті до випуску

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
