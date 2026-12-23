# PERF-01. Тротлінг і повтори

| | |
| --- | --- |
| Область | Стійкість, кеш і продуктивність |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

Athena обмежує кількість одночасних запитів і частоту викликів API. Шлюз не передає ці обмеження клієнтові як помилки, поки може впоратися сам:

## Використання

| Ситуація | Поведінка |
| --- | --- |
| Запитів більше, ніж `MaxConcurrentQueries` | зайві чекають у черзі шлюзу, до Athena не надсилаються |
| `TooManyRequestsException` / `ThrottlingException` на будь-якому виклику | повтор цього виклику з подвоєнням паузи від `RetryDelay` (з випадковим відхиленням, [PERF-04](PERF-04-jitter.md)), до `MaxRetries` разів |
| Запит завершився `FAILED` з `AthenaError.Retryable = true` | запит запускається заново, до `MaxRetries` разів |
| Повтори вичерпано | помилка `ATHENA_THROTTLED`, `ATHENA_SERVICE_ERROR` або `ATHENA_QUERY_FAILED` ([SEC-14](SEC-14-client-error-policy.md)); кілька таких збоїв поспіль можуть відкрити circuit breaker ([PERF-05](PERF-05-circuit-breaker.md)) |

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.MaxConcurrentQueries = 10;              // за замовчуванням 10
    o.MaxRetries = 3;                         // за замовчуванням 3
    o.RetryDelay = TimeSpan.FromMilliseconds(500);
});
```

## Особливості й обмеження

Помилки запиту, які повтор не виправить (синтаксис, відсутня таблиця, права), не повторюються.

Якщо застосунок зареєстрував політику викликів ([PERF-15](PERF-15-resilience-policy.md), конвеєр Polly), повтори викликів API веде вона: `MaxRetries`, `RetryDelay` і `Jitter` на них не діють, а перезапуск запиту з `AthenaError.Retryable` лишається за `MaxRetries`.
- [API-25](API-25-api-rate-limit.md) — Обмежувач частоти викликів API
- [HC-09](HC-09-diagnostic-event-listener.md) — Повтори й тротлінг приходять слухачеві як `QueryRetried` і `ApiThrottled`
- [PERF-04](PERF-04-jitter.md) — Випадкове відхилення в паузах повторів: пауза тепер до чверті коротша за `RetryDelay` з подвоєнням
- [PERF-05](PERF-05-circuit-breaker.md) — Circuit breaker: збій, що пережив повтори, рахується, і після кількох поспіль шлюз перестає питати Athena
- [PERF-15](PERF-15-resilience-policy.md) — Політика викликів ззовні (Polly): повтори викликів веде конвеєр застосунку, а не `MaxRetries`
- [OBS-06](OBS-06-more-metrics.md) — Метрики повторів і тротлінгу: `athena.query.retries`, `athena.api.throttled`, `athena.polls`
- [DOC-04](../errors.md) — Довідник кодів помилок: що бачить клієнт, чи повторює шлюз, як рахує circuit breaker
- [DX-04](DX-04-testing-package.md) — Тротлінг, що пережив повтори, застосунок перевіряє через `AthenaFailures.Throttled()` у пакеті для тестів
- [API-32](API-32-sdk-retries.md) — `MaxRetries` рахує спроби шлюзу, а не запити до Athena, якщо SDK повторює сам (до 3 запитів на спробу)

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
