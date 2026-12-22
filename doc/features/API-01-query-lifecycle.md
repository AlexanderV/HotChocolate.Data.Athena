# API-01. Життєвий цикл запиту

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано |
| Хто керує | бібліотека — автоматично |

## Призначення

Кожен SQL-запит проходить в Athena три кроки, і бібліотека веде його через усі: старт (`StartQueryExecution`), очікування завершення (`GetQueryExecution`) і читання всіх сторінок результату (`GetQueryResults`).

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.PollInterval = TimeSpan.FromMilliseconds(250);  // перша пауза між перевірками стану
    o.MaxPollInterval = TimeSpan.FromSeconds(2);      // паузи зростають до цього значення
    o.Jitter = 0.25;                                  // частина кожної паузи — випадкова (PERF-04)
    o.QueryTimeout = TimeSpan.FromMinutes(2);         // довше один запуск в Athena не чекаємо
    o.TotalTimeout = TimeSpan.FromMinutes(3);         // усе разом: черга, повтори, перезапуски
});
```

## Особливості й обмеження

- Результат читається повністю, сторінка за сторінкою, а не лише перша тисяча рядків.
- Якщо запит не встиг за `QueryTimeout`, він зупиняється в Athena (`StopQueryExecution`), а клієнт отримує помилку `ATHENA_QUERY_TIMEOUT`.
- `QueryTimeout` стосується одного запуску; дедлайн на весь шлях запиту з чергою й перезапусками — `TotalTimeout` і `.WithTimeout(…)` на полі, [BUG-12](BUG-12-total-timeout.md).
- Якщо клієнт скасував GraphQL-запит, запит Athena теж зупиняється і не сканує дані далі.
- Запит, який Athena завершила з помилкою, дає `ATHENA_QUERY_FAILED` (або `ATHENA_SERVICE_ERROR`, `ATHENA_QUERY_CANCELLED`) з ідентифікатором виконання; текст Athena клієнтові типово не показується — [SEC-14](SEC-14-client-error-policy.md).
- Під навантаженням стан запитів, що чекають, можна питати одним викликом — [API-09](API-09-batch-status-polling.md).
- Повтори при тротлінгу — [PERF-01](PERF-01-throttling-and-retries.md), черга шлюзу — [PERF-03](PERF-03-bounded-queue.md), зупинка при зупинці хоста — [API-05](API-05-stop-queries-on-shutdown.md).

## Пов'язані пункти

- [API-05](API-05-stop-queries-on-shutdown.md) — Зупинка запитів при зупинці хоста
- [API-09](API-09-batch-status-polling.md) — Спільне опитування стану запитів
- [API-10](API-10-long-running-queries.md) — Тривалі запити: старт без очікування
- [API-11](API-11-streaming-results.md) — Потокове читання результату
- [BUG-12](BUG-12-total-timeout.md) — Загальний дедлайн запиту
- [PERF-01](PERF-01-throttling-and-retries.md) — Тротлінг і повтори
- [PERF-03](PERF-03-bounded-queue.md) — Обмежена черга шлюзу
- [PERF-04](PERF-04-jitter.md) — Випадкове відхилення в паузах між перевірками стану

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
