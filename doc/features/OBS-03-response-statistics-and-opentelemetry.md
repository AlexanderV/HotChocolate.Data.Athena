# OBS-03. Статистика у відповіді та OpenTelemetry

| | |
| --- | --- |
| Область | Спостережуваність і аудит |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

OpenTelemetry і статистика в `extensions` відповіді.

## Використання

```csharp
builder.Services.AddAthenaGateway(o => o.IncludeStatisticsInExtensions = true);
builder.Services.AddGraphQLServer().AddAthenaStatistics();
```

```json
{
  "data": { "zooLogs": [] },
  "extensions": {
    "athena": { "queries": 2, "dataScannedInBytes": 1048576, "engineExecutionTimeMs": 800, "queryExecutionIds": ["q-1", "q-2"] }
  }
}
```

Вимкнено за замовчуванням: ідентифікатори запитів і обсяги — службова інформація, яку не завжди варто показувати клієнтові.

Коли задано квоту сканування ([TEN-02](TEN-02-scan-quota.md)), у `athena` є ще й `quota` — періоди з `usedBytes`, `limitBytes` і `resetsAt`.

Трасування та метрики публікуються завжди, під іменем `HotChocolate.Data.Athena`:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(AthenaDiagnostics.Name))
    .WithMetrics(m => m.AddMeter(AthenaDiagnostics.Name));
```

| Сигнал | Назва | Зміст |
| --- | --- | --- |
| Span | `athena.query` | `db.system`, `db.statement`, `athena.query_execution_id`, `athena.data_scanned_bytes`, `athena.reused_previous_result`; статус `Error` при збої |
| Counter | `athena.queries` | кількість запитів, тег `outcome`: `succeeded`, `failed`, `cancelled`, `rejected`, `started` ([OBS-06](OBS-06-more-metrics.md)) |
| Counter | `athena.data_scanned` | просканований обсяг, байти |
| Histogram | `athena.query.duration` | повний час запиту, мс |
| UpDownCounter | `athena.queries.waiting` | запити, що чекають у черзі шлюзу ([PERF-01](PERF-01-throttling-and-retries.md)) |

Повний перелік метрик шлюзу (кеш, черга, повтори, тротлінг, розмір результату, опитування) — у [OBS-06](OBS-06-more-metrics.md).

## Особливості й обмеження

- Статистика у відповіді потребує обох кроків: опції `IncludeStatisticsInExtensions` і `AddAthenaStatistics()`.
- Тег `db.statement` за замовчуванням не містить значень фільтрів ([SEC-06](SEC-06-values-in-logs-and-traces.md)).
- Запит, узятий з кешу шлюзу ([PERF-02](PERF-02-single-flight-and-cache.md)), рахується в `queries`, але не додає просканованих байтів.

## Пов'язані пункти

- [PERF-01](PERF-01-throttling-and-retries.md) — Тротлінг і повтори
- [GQL-11](GQL-11-defer.md) — Статистика у відповіді частинами стоїть в останній
- [HC-09](HC-09-diagnostic-event-listener.md) — Власні події: що саме сталося з окремим запитом
- [OBS-05](OBS-05-metric-dimensions.md) — Виміри метрик: workgroup, таблиця, поле, операція, орендар, клас пріоритету
- [OBS-06](OBS-06-more-metrics.md) — Додаткові метрики: кеш, черга, повтори, тротлінг, розмір результату, опитування, `outcome = cancelled`
- [OBS-12](OBS-12-statistics-on-demand.md) — Правило `AddAthenaStatistics(request => …)` замість прапорця: кому показувати статистику

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
