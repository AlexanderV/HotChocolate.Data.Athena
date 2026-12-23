# PERF-15. Політика повторів ззовні: Polly і Microsoft.Extensions.Resilience

| | |
| --- | --- |
| Область | Стійкість, кеш і продуктивність |
| Стан | реалізовано: гачок `IAthenaCallPolicy` у ядрі й пакет `HotChocolate.Data.Athena.Resilience`; без `AddAthenaResilience` нічого не змінюється |
| Хто керує | сервер — реєструє конвеєр; клієнтської ручки немає |

## Призначення

Повтори шлюзу вбудовані: один вид помилки (тротлінг), одна пауза з подвоєнням від `RetryDelay`, одне число `MaxRetries` ([PERF-01](PERF-01-throttling-and-retries.md)). Застосунок, що вже живе на Polly (`Microsoft.Extensions.Resilience`), хоче інше: повторювати ще й `InternalServerException` і 5xx, обмежувати кожен виклик таймаутом, ділити circuit breaker із рештою застосунку, налаштовувати все це в одному місці й з телеметрією Polly. Тепер політику задає застосунок: шлюз проганяє кожен виклик API Athena через його конвеєр.

## Використання

```csharp
builder.Services
    .AddAthenaGateway(o => { /* … */ })
    .AddAthenaResilience(pipeline => pipeline
        .AddRetry(new RetryStrategyOptions
        {
            ShouldHandle = new PredicateBuilder().Handle<AmazonAthenaException>(AthenaTransientErrors.IsTransient),
            MaxRetryAttempts = 5,
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            Delay = TimeSpan.FromMilliseconds(300)
        })
        .AddTimeout(TimeSpan.FromSeconds(30)));      // на кожну спробу виклику
```

Або конвеєр, оголошений деінде в застосунку:

```csharp
builder.Services.AddResiliencePipeline("athena-calls", pipeline => pipeline.AddRetry(/* … */));
builder.Services.AddAthenaResilience("athena-calls");
```

Пакет — `HotChocolate.Data.Athena.Resilience`; ядро `HotChocolate.Data.Athena` Polly не потребує. Без пакета ту саму роль виконує власна реалізація `IAthenaCallPolicy` — інтерфейс із одним методом, `ExecuteAsync(AthenaApiCall call, Func<CancellationToken, Task<T>> action, CancellationToken ct)`.

## Особливості й обмеження

- **Без `AddAthenaResilience` нічого не змінюється:** тротлінг повторює сам шлюз, як описано в [PERF-01](PERF-01-throttling-and-retries.md).
- **З політикою вбудовані повтори викликів не працюють:** `MaxRetries`, `RetryDelay` і `Jitter` ([PERF-04](PERF-04-jitter.md)) на повтори викликів не діють, що повторювати й коли, вирішує конвеєр. Конвеєр без повтору віддає тротлінг як `ATHENA_THROTTLED` з першого разу.
- **Перезапуск запиту лишається за шлюзом:** запит, який Athena завершила помилкою з `AthenaError.Retryable`, шлюз запускає заново за `MaxRetries`, як і раніше, — це не виклик API й до конвеєра не належить.
- **Одне `ClientRequestToken` на всі спроби `StartQueryExecution`:** повторений старт не породжує другого запиту в Athena.
- **Кожна спроба конвеєра, і перша, і повтори, чекає свого місця під обмежувачем частоти** ([API-25](API-25-api-rate-limit.md)): конвеєр, що повторює без пауз, не обійде межу шлюзу.
- **Вид виклику лежить у контексті конвеєра:** `context.Properties.GetValue(AthenaResilience.CallKey, default)` дає `AthenaApiCall.Start`, `Status`, `Results` або `Other`, тож стратегія може, наприклад, повторювати лише старт.
- **Токен конвеєра доходить до виклику AWS:** таймаут Polly скасовує виклик, а скасування запиту клієнта скасовує виклик.
- **Які виклики проходять конвеєр:** `StartQueryExecution` (`Start`); `GetQueryExecution` і `BatchGetQueryExecution`, також спільне опитування ([API-09](API-09-batch-status-polling.md)) та історія (`Status`); `GetQueryResults` (`Results`); зупинка запиту, `ListQueryExecutions`, статистика виконання й метадані таблиці партицій (`Other`). Не проходять: перевірки при старті (workgroup, таблиці), каталог таблиць динамічної схеми ([HC-11](HC-11-dynamic-schema.md)), читання файла з S3 ([API-13](API-13-result-from-s3.md)) і спроба зупинити запит, що вийшов за свій строк.
- **Що виходить із конвеєра:** тротлінг Athena — `ATHENA_THROTTLED`; решта помилок Athena — `ATHENA_REQUEST_FAILED`, як і без політики. Винятки самого Polly (наприклад, `TimeoutRejectedException` таймауту) шлюз не перекладає: вони виходять як є, і застосунок сам вирішує, як їх показати.
- **Події** ([HC-09](HC-09-diagnostic-event-listener.md)): кожна спроба, яку Athena притримала, дає `ApiThrottled` із `Source = Athena` і `GaveUp = false`; якщо тротлінг пережив конвеєр, приходить ще одна, з `GaveUp = true` і номером останньої спроби. `Delay` у цих подіях нуль: паузу веде конвеєр і шлюз її не знає. Очікування під обмежувачем, як і раніше, дає подію з `Source = Gateway`.
- **Circuit breaker шлюзу** ([PERF-05](PERF-05-circuit-breaker.md)) рахує запити, а не спроби: тротлінг, що пережив конвеєр, — один збій запиту, як і тротлінг, що пережив повтори шлюзу.
- **Реєстрація:** `AddAthenaResilience("назва")` бере конвеєр з реєстру застосунку (`AddResiliencePipeline`); якщо конвеєра з такою назвою немає, перший виклик падає з `KeyNotFoundException` і в Athena нічого не йде; порожня назва — `ArgumentException`. Остання реєстрація політики заміщує попередню.
- **Які помилки вважати тимчасовими:** `AthenaTransientErrors.IsTransient(exception)` — тротлінг (`TooManyRequestsException`, код `ThrottlingException` чи `TooManyRequestsException`), `InternalServerException`, відповіді AWS 5xx, 408 і 429, `HttpRequestException`, `IOException`, `TimeoutException`. Не тимчасові: скасування, відмови Athena (`InvalidRequestException`, решта 4xx) і помилки самого шлюзу.
- **Пакет:** `HotChocolate.Data.Athena.Resilience` залежить від `Microsoft.Extensions.Resilience` 8.10.0 (net8.0); ядро Polly не потребує.
- Змінено за замовчуванням: нічого.
- Не зроблено: переклад винятків Polly (таймаут, розімкнене коло) у помилки GraphQL; перевірка під час старту, що конвеєр оголошено (зараз це видно на першому виклику); конвеєр для каталогу динамічної схеми, перевірок при старті й читання з S3; окремі конвеєри для кожного виду виклику (одним конвеєром це робиться через `CallKey`); перевірка на справжній Athena.

## Пов'язані пункти

- [PERF-01](PERF-01-throttling-and-retries.md) — Вбудовані повтори: коли є політика, вони для викликів API не працюють
- [PERF-04](PERF-04-jitter.md) — Випадкове відхилення пауз; у політиці це `UseJitter` Polly
- [PERF-05](PERF-05-circuit-breaker.md) — Circuit breaker шлюзу рахує запити, а не виклики; Polly може мати свій
- [API-25](API-25-api-rate-limit.md) — Обмежувач частоти викликів: кожна спроба політики чекає на своє місце
- [HC-09](HC-09-diagnostic-event-listener.md) — Подія `ApiThrottled`
- [DX-04](DX-04-testing-package.md) — Пакет для тестів лишає клієнта AWS осторонь; підставного `IAmazonAthena` немає
- [API-32](API-32-sdk-retries.md) — з політикою повтори SDK варто вимкнути (`SdkRetries.MaxErrorRetry = 0`), інакше кожна спроба конвеєра — кілька запитів; старт попереджає
- [API-27](API-27-named-queries.md) — виклики named queries (`GetNamedQuery`, `ListNamedQueries`, `BatchGetNamedQuery`, вид `Other`) проходять `IAthenaCallPolicy`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
