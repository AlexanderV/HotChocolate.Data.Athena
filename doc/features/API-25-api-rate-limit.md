# API-25. Обмежувач частоти викликів API

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — `AthenaOptions.ApiRateLimits`, лише глобально |

## Призначення

Квоти Athena на виклики API різні: для запуску запитів (`StartQueryExecution`) вони менші, ніж для опитування стану чи читання результату, залежать від акаунта й регіону, і їх можна збільшити. Виклик, який Athena відхилила за частотою, коштує повтору з паузою ([PERF-01](PERF-01-throttling-and-retries.md)), а під навантаженням повтори самі додають викликів. Обмежувач на боці шлюзу тримає власні виклики під межею, яку задав застосунок, тож Athena до відмов за частотою доходить рідше.

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    // Межі вашого акаунта й регіону з Service Quotas, з запасом
    o.ApiRateLimits.Start = new AthenaApiRate { CallsPerSecond = 15, Burst = 40 };
    o.ApiRateLimits.Status = new AthenaApiRate { CallsPerSecond = 80, Burst = 150 };
    o.ApiRateLimits.Results = new AthenaApiRate { CallsPerSecond = 80, Burst = 150 };
});
```

Види викликів:

| Властивість | Виклики |
| --- | --- |
| `Start` | `StartQueryExecution` (також запуск у фоні, [API-10](API-10-long-running-queries.md)) |
| `Status` | `GetQueryExecution`, `BatchGetQueryExecution` (опитування стану, [API-09](API-09-batch-status-polling.md)) |
| `Results` | `GetQueryResults` (читання результату й сторінки збереженого результату) |
| `Other` | `StopQueryExecution`, `ListQueryExecutions`, `GetQueryRuntimeStatistics` ([API-16](API-16-query-history.md)), `GetNamedQuery`, `ListNamedQueries`, `BatchGetNamedQuery` ([API-27](API-27-named-queries.md)) |

## Особливості й обмеження

- **Вимкнено за замовчуванням, лише сервер.** `null` не обмежує вид викликів. Числа в прикладі умовні: справжні квоти залежать від акаунта й регіону, тож типових значень немає.
- **Токен-бакет.** У відрі `Burst` токенів, повертається `CallsPerSecond` на секунду. Виклик бере токен; якщо їх немає, він стає в чергу й чекає, коли токен надійде. Черга справедлива: виклики обслуговуються в порядку надходження. Виклик, скасований під час очікування, повертає токен.
- **Кожна спроба проходить обмежувач.** Виклик, який Athena все-таки відхилила, і його повтор після паузи беруть токени окремо.
- **Очікування входить у загальний строк запиту** (`TotalTimeout`) і скасовується разом із запитом.
- **Один набір на весь шлюз.** Принципали з власними клієнтами ([TEN-01](TEN-01-client-per-principal.md)) діляться тими самими обмежувачами, навіть якщо їхні ролі в різних акаунтах мають окремі квоти: межа консервативна. Окремі обмежувачі на принципала не робляться.
- Перевіряється під час старту: `CallsPerSecond` має бути скінченним числом більше нуля, `Burst` не менше 1.
- **Метрика:** `athena.api.rate_limited` (тег `call`: `start`, `status`, `results`, `other`) рахує виклики, що чекали на токен. Якщо вона росте постійно, межа замала для навантаження або запити слід розвантажити ([PERF-01](PERF-01-throttling-and-retries.md), `MaxConcurrentQueries`).
- Читання файла з S3 ([API-13](API-13-result-from-s3.md)) обмежувача не проходить: це виклик S3, а не Athena.
- **Не перевірено на живій Athena:** які квоти діють у вашому акаунті й регіоні та чи достатньо цих чотирьох видів: Athena може рахувати `GetQueryExecution` і `BatchGetQueryExecution` окремо. Перевірено на підставному клієнті AWS.

## Пов'язані пункти

- [API-09](API-09-batch-status-polling.md) — Спільне опитування стану
- [PERF-01](PERF-01-throttling-and-retries.md) — Тротлінг і повтори
- [OBS-01](OBS-01-statistics-and-logging.md) — Статистика запиту й журналювання
- [PERF-15](PERF-15-resilience-policy.md) — Політика викликів ззовні: кожна спроба конвеєра чекає свого місця під обмежувачем
- [HC-09](HC-09-diagnostic-event-listener.md) — Виклик, який чекав обмежувача, приходить слухачеві як `ApiThrottled` із `Source = Gateway`
- [API-32](API-32-sdk-retries.md) — обмежувач бачить лише спроби шлюзу, запити SDK токен не беруть; з `MaxErrorRetry = 0` кожен запит бере токен
- [API-27](API-27-named-queries.md) — виклики named queries входять у вид `Other`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
