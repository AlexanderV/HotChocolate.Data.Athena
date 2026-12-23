# OBS-01. Статистика і журналювання

| | |
| --- | --- |
| Область | Спостережуваність і аудит |
| Стан | реалізовано |
| Хто керує | бібліотека — автоматично |

## Призначення

Кожний виконаний запит повертає `AthenaResultSet.Statistics`:

## Використання

| Поле | Значення |
| --- | --- |
| `QueryExecutionId` | ідентифікатор запиту в Athena |
| `DataScannedInBytes` | просканований обсяг — те, за що виставляється рахунок |
| `EngineExecutionTime`, `QueueTime`, `TotalExecutionTime` | час у рушії, у черзі, загальний |
| `ReusedPreviousResult` | результат узято з кешу Athena ([API-02](API-02-idempotent-start-and-result-reuse.md)) |

## Особливості й обмеження

`AthenaQueryRunner` пише ці дані в `ILogger`: успішний запит — рівень `Information`, невдалий — `Warning` з причиною. Текст SQL пишеться на рівні `Debug`.

## Пов'язані пункти

- [API-02](API-02-idempotent-start-and-result-reuse.md) — Ідемпотентний старт і повторне використання результатів
- [OBS-02](OBS-02-audit.md) — Аудит запитів: хто що прочитав

- [API-19](API-19-full-statistics.md) — Повна статистика запиту
- [API-16](API-16-query-history.md) — Історія запитів і статистика етапів
- [COST-17](COST-17-cost-estimate.md) — Оцінка вартості в грошах
- [OBS-09](OBS-09-log-scopes.md) — рядки шлюзу несуть область журналювання: операція, поле, шлях, workgroup

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
