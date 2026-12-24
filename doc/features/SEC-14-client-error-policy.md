# SEC-14. Політика помилок для клієнта

| | |
| --- | --- |
| Область | Безпека й авторизація |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — у налаштуваннях і фільтром помилок; клієнт дістає код і ідентифікатор |

## Призначення

Текст, яким Athena пояснює збій (`StateChangeReason`), і тексти винятків AWS називають шляхи S3, бази й таблиці, ARN користувачів і ролей. Раніше вони потрапляли в повідомлення помилки GraphQL і в опис перевірки стану як є. Журнали й траси закрив [SEC-06](SEC-06-values-in-logs-and-traces.md), цей канал — ні.

Тепер клієнт типово дістає загальний текст, код `ATHENA_*` і `queryExecutionId`, за яким інженер знайде запит у консолі Athena. Повний текст іде в журнал сервера й у виняток помилки, де його бачить код сервера.

## Використання

Типова поведінка нічого не потребує:

```json
{
  "errors": [{
    "message": "The Athena query failed.",
    "extensions": {
      "code": "ATHENA_QUERY_FAILED",
      "queryExecutionId": "4f1c…",
      "errorCategory": "USER",
      "errorType": 1100,
      "retryable": false
    }
  }]
}
```

У журналі сервера (рівень `Warning`):

```text
Athena query 4f1c… failed: HIVE_CANNOT_OPEN_SPLIT: Error opening Hive split s3://acme-prod-datalake/… (category 2, type 1100)
```

Показати подробиці клієнтові — для середовища розробки:

```csharp
builder.Services.AddAthenaGateway(o => o.IncludeErrorDetails = builder.Environment.IsDevelopment());
```

```json
{ "message": "The Athena query failed: HIVE_CANNOT_OPEN_SPLIT: Error opening Hive split s3://acme-prod-datalake/…" }
```

Власний текст для окремих збоїв — фільтр помилок Hot Chocolate; подробиці лежать у винятку помилки:

```csharp
builder.Services.AddGraphQLServer().AddErrorFilter(error =>
    error.Exception is AthenaQueryException { ErrorCategory: 2 } failure && failure.Message.Contains("Access Denied")
        ? error.WithMessage("Дані цього звіту шлюзові недоступні.")
        : error);
```

### Коди

| Що сталося | Код | Повідомлення |
| --- | --- | --- |
| запит завершився станом `FAILED`, категорія помилки 2 (запит або дані), 3 чи невідома | `ATHENA_QUERY_FAILED` | `The Athena query failed.` |
| запит завершився станом `FAILED`, категорія 1 (сервіс) | `ATHENA_SERVICE_ERROR` | `Athena could not run the query, try again later.` |
| запит завершився станом `CANCELLED` — його зупинив хтось поза шлюзом | `ATHENA_QUERY_CANCELLED` | `The Athena query was cancelled.` |
| виклик API відхилено винятком (`AccessDeniedException`, `InvalidRequestException`, …) | `ATHENA_REQUEST_FAILED` | `Athena rejected the request.` |
| шлюз сам не надіслав SQL: не один `SELECT` ([SEC-01](SEC-01-sql-injection-protection.md)), чужа таблиця чи заборонена функція ([SEC-11](SEC-11-sql-source-check.md)) | `ATHENA_INVALID_SQL` | `The generated SQL was refused before it reached Athena.` |

У `extensions` помилки запиту: `queryExecutionId`, а коли Athena їх повернула — `errorCategory` (`SYSTEM` / `USER` / `OTHER`), `errorType` (число з довідника помилок Athena) і `retryable`. У відхиленого виклику API — `awsErrorCode`.

`AthenaQueryException` (властивість `Exception` помилки GraphQL): `Message` — повний текст, а також `QueryExecutionId`, `ErrorCategory`, `ErrorType`, `Retryable`, `AwsErrorCode`.

## Особливості й обмеження

- **Перевірка стану** (`AddHealthChecks().AddAthena()`): типово опис — `Athena is not reachable.` або `The workgroup is DISABLED.`, без тексту AWS і без назви workgroup; виняток лишається у результаті перевірки для коду сервера. З `IncludeErrorDetails` опис містить і назву, і текст.
- **Код за категорією, а не за типом.** `ErrorType` передається клієнтові числом, але на окремі коди `ATHENA_*` не розкладений: відповідність чисел причинам звірити без живої Athena не було чим. Розрізняйте типи у фільтрі помилок.
- **Зміна поведінки.** Повідомлення `Athena execution failed: …` більше немає; клієнт, який розбирав його текст, має перейти на `code` і `extensions`. Запит у стані `CANCELLED` тепер має код `ATHENA_QUERY_CANCELLED`, а не `ATHENA_QUERY_FAILED`. Виняток AWS, який раніше доходив до Hot Chocolate необробленим і ставав `Unexpected Execution Error`, тепер має код `ATHENA_REQUEST_FAILED`.
- **Вичерпані повтори.** Збій із `retryable: true`, який шлюз перезапускав до межі `MaxRetries` ([PERF-01](PERF-01-throttling-and-retries.md)), повідомляється так само — з кодом за категорією.
- **Чого політика не ховає.** Помилки, які бібліотека складає сама для клієнта, лишаються докладними, бо вони про його запит: перевірка партицій називає поля, які треба відфільтрувати; помилки читання значень називають колонку й рядок (без значення); межі (`ATHENA_OFFSET_TOO_LARGE`, `ATHENA_FILTER_TOO_COMPLEX`) називають числа. Тротлінг, черга й таймаути текстів AWS не містять.
- **Журнал.** Збій запиту пишеться рівнем `Warning`, відхилений виклик API — рівнем `Error` з винятком. Текст запиту в журналі — за правилами [SEC-06](SEC-06-values-in-logs-and-traces.md). Причина відхилення SQL самим шлюзом у журнал бібліотекою не пишеться: вона є лише у винятку помилки — підключіть фільтр помилок або слухач діагностики Hot Chocolate, якщо вона потрібна.
- **`IncludeExceptionDetails` Hot Chocolate теж показує подробиці.** Цей перемикач розробника друкує виняток кожної помилки в її `extensions` — зокрема й `AthenaQueryException` з повним текстом Athena. Типово він увімкнений лише під зневаджувачем; у робочому середовищі тримайте його вимкненим (`ModifyRequestOptions(o => o.IncludeExceptionDetails = false)`).
- Перевірено на підставному клієнті Athena; які саме `ErrorCategory` й `ErrorType` повертає жива Athena для конкретних збоїв — не перевірено.

## Пов'язані пункти

- [SEC-06](SEC-06-values-in-logs-and-traces.md) — Значення в журналах і трасах
- [SEC-11](SEC-11-sql-source-check.md) — Перевірка джерел у згенерованому SQL
- [API-01](API-01-query-lifecycle.md) — Життєвий цикл запиту
- [PERF-01](PERF-01-throttling-and-retries.md) — Тротлінг і повтори
- [DOC-04](../errors.md) — Довідник кодів помилок: що бачить клієнт, чи повторює шлюз, як рахує circuit breaker
- [OBS-11](OBS-11-deep-readiness-check.md) — Опис перевірки готовності не містить назв workgroup і тексту AWS
- [DX-02](DX-02-exception-types.md) — `AthenaException.Details` дає коду поза резолвером короткий шлях до `AthenaQueryException`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
