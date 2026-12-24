# PERF-05. Circuit breaker на збої Athena

| | |
| --- | --- |
| Область | Стійкість, кеш і продуктивність |
| Стан | реалізовано |
| Хто керує | сервер — глобально (`CircuitBreaker`, типово вимкнено); клієнтської ручки немає |

## Призначення

Коли Athena не відповідає, кожен запит клієнта чекає свого збою: повтори з паузами ([PERF-01](PERF-01-throttling-and-retries.md)), місце в черзі шлюзу, що займають запити, які все одно впадуть, і нове навантаження на сервіс, якому й так погано. Circuit breaker після кількох збоїв поспіль перестає надсилати запити в Athena: нові запити одразу отримують `ATHENA_CIRCUIT_OPEN`. Через заданий час шлюз пропускає один запит, щоб дізнатися, чи Athena ожила.

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.CircuitBreaker = new AthenaCircuitBreakerOptions
    {
        FailureThreshold = 5,                       // скільки запитів поспіль мають впасти з вини Athena; типово 5
        BreakDuration = TimeSpan.FromSeconds(30)    // як довго нові запити відхиляються; типово 30 с
    };
});
```

Без `CircuitBreaker` (так за замовчуванням) нічого не змінюється.

## Стани

| Стан | Що відбувається |
| --- | --- |
| закритий | запити йдуть в Athena; збої рахуються підряд |
| відкритий | після `FailureThreshold` збоїв поспіль; запит відхиляється одразу, не стає в чергу шлюзу й не доходить до Athena (`ATHENA_CIRCUIT_OPEN`, розширення `retryAfterSeconds` — скільки лишилося до проби) |
| напіввідкритий | минув `BreakDuration`: один запит іде в Athena як проба, решту відхиляє `ATHENA_CIRCUIT_OPEN`; проба вдалася — коло закривається, впала — відкривається ще на `BreakDuration`; проба, яку скасували, місце звільняє |

## Що вважається збоєм

- Athena притримує запити й повтори не допомогли (`ATHENA_THROTTLED`).
- Запит завершився помилкою сервісу (`ATHENA_SERVICE_ERROR`, категорія 1) або помилкою, яку Athena позначила `Retryable`, і перезапуски вичерпано.
- Виклик API відповів `InternalServerException` чи кодом 5xx; з'єднання розірвано (`HttpRequestException`, `SocketException`, `IOException`, `TimeoutException`).

Усе інше — відповідь: помилка самого запиту (синтаксис, відсутня таблиця, права, перевищений бюджет сканування), відхилений виклик (`InvalidRequestException`) — Athena працює, і лічильник збоїв починається спочатку. Запит, що не вклався в `QueryTimeout`, і запит, який скасували, не кажуть про Athena нічого: вони не рахуються й не обнуляють лічильник.

## Особливості й обмеження

- **Один запит — один збій:** запит, який вичерпав свої повтори, дає один збій у лічильнику, а не по збою на кожну спробу.
- **Запити, що вже йдуть,** закінчуються, як і раніше; запит, який почався ще до відкриття кола й завершився потім, не закриває його й не займає місця проби.
- **Кеш шлюзу** ([PERF-02](PERF-02-single-flight-and-cache.md)) стоїть перед circuit breaker'ом: відповідь, яка лежить у кеші, видається, поки коло відкрите; новий запит відхиляється.
- Відхилений запит закінчується подією `QueryCompleted` з кодом `ATHENA_CIRCUIT_OPEN` і нулем спроб, у метриці `athena.queries` він має `outcome=rejected`.
- **З політикою викликів** ([PERF-15](PERF-15-resilience-policy.md)) збоєм запиту, як і раніше, є тротлінг, що пережив конвеєр (`ATHENA_THROTTLED`): лічильник рахує запити, а не спроби конвеєра.
- Перехід між станами — подія `CircuitStateChanged` ([HC-09](HC-09-diagnostic-event-listener.md)) з новим і попереднім станом, числом збоїв і тим, як довго коло відкрите.
- Годинник — `TimeProvider` із контейнера, якщо його зареєстровано.
- Відхилений виклик (`InvalidRequestException`: невідомий workgroup, немає доступу) — відповідь Athena, а не збій: `AthenaCircuitBreaker.IsAnswer` приймає будь-який `AmazonAthenaException`, лічильник збоїв починається спочатку. Перевіряє тест `A_call_that_athena_rejected_is_an_answer_and_starts_the_count_of_failures_again` у `ErrorReferenceTests`.
- Коло одне на весь шлюз: воно не розрізняє робочі групи й суб'єктів.
- `FailureThreshold` має бути не менше 1, `BreakDuration` додатний, інакше застосунок не стартує — [DX-01](DX-01-options-validation.md).
- Не зроблено: окреме коло для кожної робочої групи; частка збоїв у вікні замість збоїв поспіль; стан кола в `AthenaHealthCheck`; перевірено лише на підставних клієнтах, справжню Athena не питали.

## Пов'язані пункти

- [PERF-01](PERF-01-throttling-and-retries.md) — Тротлінг і повтори: збій, що пережив повтори, йде до circuit breaker'а
- [PERF-02](PERF-02-single-flight-and-cache.md) — Кеш шлюзу віддає відповіді й при відкритому колі
- [PERF-03](PERF-03-bounded-queue.md) — Відхилений запит не займає місця в черзі
- [HC-09](HC-09-diagnostic-event-listener.md) — Подія `CircuitStateChanged`
- [DX-01](DX-01-options-validation.md) — Перевірка `CircuitBreaker` під час старту
- [DOC-04](../errors.md) — Довідник кодів помилок: що бачить клієнт, чи повторює шлюз, як рахує circuit breaker
- [DX-04](DX-04-testing-package.md) — `AthenaFailures.CircuitOpen(retryAfter)` дає ту саму помилку
- [OBS-11](OBS-11-deep-readiness-check.md) — Готовність читає стан кола; проба коло не чіпає
- [API-32](API-32-sdk-retries.md) — коло рахує запити, а не спроби й не запити SDK
- [OBS-09](OBS-09-log-scopes.md) — рядок про відкриття кола несе область запиту, що його відкрив
- [DX-02](DX-02-exception-types.md) — Відкрите коло кидає `AthenaFailureException`, у якого `RetryAfter` і `IsTransient` читаються з властивостей

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
