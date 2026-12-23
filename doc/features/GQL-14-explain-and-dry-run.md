# GQL-14. SQL і план запиту у відповіді, режим «не виконувати»

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | клієнт у межах сервера: клієнт просить в операції, сервер вирішує для кожного запиту, кому це дозволено |

## Призначення

Щоб зрозуміти, чому запит повільний, дорогий чи повертає не те, потрібен SQL, який шлюз із нього зробив, і план Athena. Досі це можна було побачити лише в журналах сервера. А щоб перевірити фільтр по партиціях, права чи складання `where`, доводилося запускати запит і платити за сканування.

## Використання

```csharp
builder.Services.AddAthenaExplain(request =>
    request.User?.IsInRole("developer") == true ? AthenaExplainAccess.Plan : AthenaExplainAccess.None);

builder.Services.AddGraphQLServer()
    .AddQueryType<Query>()
    .AddAthenaDirective(o =>
    {
        o.Explain = true;          // @athena(explain:) у схемі
        o.DryRun = true;           // @athena(dryRun:)
    });
```

```graphql
query @athena(explain: true) {
  orders(where: { customer: { eq: "acme" } }) { id }
}
```

```json
{
  "data": { "orders": [{ "id": 1 }] },
  "extensions": {
    "athena": {
      "explain": [
        {
          "field": "orders",
          "sql": "SELECT \"id\" FROM \"orders\" WHERE \"customer\" = 'acme' LIMIT 100",
          "workGroup": null,
          "executed": true,
          "plan": "Fragment 0 [SINGLE]\n  ...",
          "queryExecutionId": "…"
        }
      ]
    }
  }
}
```

`@athena(dryRun: true)` пише й перевіряє SQL так само, як звичайний запит, — права, фільтри рядків, перевірку партицій, межі фільтра, захист SQL, — але до Athena його не надсилає: поля отримують порожні списки й нульові `totalCount`, а `executed` дорівнює `false`. Разом з `explain: true` виконується лише `EXPLAIN`.

| `AthenaExplainAccess` | Що бачить запит |
| --- | --- |
| `None` (типово, також без `AddAthenaExplain`) | `explain` і `dryRun` відхиляються з `ATHENA_ARGUMENT_NOT_ALLOWED`, нічого не виконується |
| `Statements` | SQL, де всі значення замінено на `?`, як у журналах ([SEC-06](SEC-06-values-in-logs-and-traces.md)); плану немає |
| `Plan` | SQL, як його надіслано, з параметрами виконання, і план `EXPLAIN` |

Функція отримує сервіси запиту, `ClaimsPrincipal`, суб'єкта ([TEN-01](TEN-01-client-per-principal.md)) та ім'я операції. Попросити пояснення чи холостий прогін може й сервер — полями `Explain` і `DryRun` у `IAthenaRequestLimitsProvider`.

## Особливості й обмеження

- **`Plan` — лише для розробників.** SQL і план містять усе, що в запит поклав сервер: значення фільтрів рядків (номер орендаря), сіль маски `Sha256`, імена таблиць, баз і workgroup. У плані значення не приховуються.
- **`Statements`** приховує значення, але не імена таблиць і колонок.
- **План — окремий запит Athena** (`EXPLAIN …`): він рахується в `MaxQueriesPerRequest`, лишає запис аудиту й займає місце шлюзу; даних він не сканує. Обсяг, який просканує сам запит, `EXPLAIN` не повертає. Помилка плану не зупиняє запит: вона стає полем `planError`.
- **Параметри виконання** ([API-03](API-03-execution-parameters.md)): рушій не прив'язує параметри всередині `EXPLAIN`, тому план знімається з тексту, де значення стоять на місцях.
- **Холостий прогін** показує інструкції, які шлюз міг скласти без даних: зв'язки й вкладені поля порожніх списків не виконуються, тож їхнього SQL немає. Власний резолвер, який чекає на рядки, дістане порожньо. Аудиту й витрат бюджету та квоти від самих запитів даних немає.
- **Без холостого прогону** лишаються потоки ([API-11](API-11-streaming-results.md)), завдання ([API-10](API-10-long-running-queries.md)) і сторінки збережених результатів ([API-04](API-04-stored-result-paging.md)): вони відхиляються.
- **Куди діє.** На запити полів і фабрики (`IAthenaQueryFactory`), отриманої в полі. Аргументи директиви читаються на початку операції; вимога сервера через `IAthenaRequestLimitsProvider` — з першим запитом поля.
- **Відповідь:** `extensions.athena.explain` є і без `IncludeStatisticsInExtensions`; `AddAthenaDirective` з увімкненими `explain` чи `dryRun` сам додає слухача статистики. Порядок записів — порядок, у якому запити стартували.
- Перевірено юніт-тестами і на Trino 435: план `EXPLAIN`, з параметрами виконання теж, і холостий прогін. **На живій Athena не перевірено:** у якому вигляді вона повертає рядки `EXPLAIN` (бібліотека склеює перший стовпчик усіх рядків і відкидає перший, коли він повторює назву стовпчика).

## Пов'язані пункти

- [GQL-25](GQL-25-request-directive.md) — Директива операції `@athena`
- [SEC-06](SEC-06-values-in-logs-and-traces.md) — Приховування значень у журналах і трасах
- [OBS-03](OBS-03-response-statistics-and-opentelemetry.md) — Статистика у відповіді
- OBS-12 — відкритий пункт [чекліста](../checklist.md): статистика у відповіді на вимогу
- [OBS-12](OBS-12-statistics-on-demand.md) — Статистика у відповіді на вимогу: така сама модель
- [SEC-16](SEC-16-sql-manifest.md) — Маніфест SQL збережених операцій побудовано на сухому запуску й доступі до інструкцій (`Statements`/`Plan`), без політики explain і директиви

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
