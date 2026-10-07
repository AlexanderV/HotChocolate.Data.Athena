# COST-11. Зупинка запиту, що перевищив бюджет

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — у налаштуваннях |

## Призначення

Бюджет сканування на GraphQL-запит ([COST-04](COST-04-scan-budget.md)) рахує байти вже після того, як
запит Athena завершився: перший дорогий запит він не зупиняє, лише не дає стартувати наступним. Тепер
шлюз дивиться на статистику запиту, поки той виконується. Athena повертає `DataScannedInBytes` у кожній
відповіді `GetQueryExecution`, якими шлюз і так опитує стан; щойно число перевищило бюджет, шлюз викликає
`StopQueryExecution` і повертає помилку.

Бюджет одного запиту Athena — менше з двох:

- `MaxScannedBytesPerQuery` — межа на один запит;
- залишок `MaxScannedBytesPerRequest` на момент старту — те, що GraphQL-запит іще не витратив.

`MaxScannedBytesPerRequest` типово дорівнює 10 ГБ ([COST-23](COST-23-default-cost-limits.md)), тож зупинка
діє й тоді, коли жодної межі не задано.

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.MaxScannedBytesPerQuery = 5L * 1024 * 1024 * 1024;      // 5 ГБ на один запит Athena
    o.MaxScannedBytesPerRequest = 20L * 1024 * 1024 * 1024;   // 20 ГБ на GraphQL-запит
});
```

Для сутності чи поля — шаром налаштувань ([API-20](API-20-settings-layers.md)):

```csharp
[AthenaSettings(MaxScannedBytesPerQuery = 50L * 1024 * 1024 * 1024)]
public class AccessLog { … }
```

```json
{
  "errors": [{
    "message": "The Athena query was stopped: it has scanned 5368790016 bytes, its budget is 5368709120 bytes.",
    "extensions": { "code": "ATHENA_SCAN_BUDGET_EXCEEDED", "queryExecutionId": "…", "dataScannedInBytes": 5368790016 }
  }]
}
```

## Особливості й обмеження

- **Це не жорстка стеля.** Шлюз бачить число лише під час опитування (`PollInterval` …
  `MaxPollInterval`, типово від 250 мс до 2 с), а зупинка не миттєва: запит просканує більше за бюджет, і
  за проскановане до зупинки доведеться заплатити. Жорстку межу дає лише `BytesScannedCutoffPerQuery` у
  workgroup; її наявність перевіряє старт застосунку ([API-06](API-06-workgroup-check-at-startup.md)).
- **Не перевірено на живій Athena**, що `DataScannedInBytes` зростає під час виконання, а не з'являється
  лише наприкінці. Якщо Athena оновлює його рідко або тільки по завершенні, зупинка спрацює пізно або не
  спрацює зовсім; логіку перевірено на підставному клієнті.
- Запит, який завершився раніше, ніж шлюз помітив перевищення, свій результат віддає: дані вже
  проскановано й оплачено, відмова лише додала б повторний запит.
- Проскановане зупиненим запитом додається до лічильника GraphQL-запиту: наступні запити Athena в ньому
  вже не стартують, якщо бюджет вичерпано.
- Залишок бюджету GraphQL-запиту береться на момент старту запиту Athena. Запити, що стартували одночасно
  (аліаси, зв'язки), дістають той самий залишок кожен і разом можуть його перевищити.
- Однакові запити, об'єднані в один запуск ([PERF-02](PERF-02-single-flight-and-cache.md)), виконуються з
  бюджетом того, хто стартував першим.
- Повторно використаний результат Athena ([API-02](API-02-idempotent-start-and-result-reuse.md)) нічого не
  сканує й під зупинку не потрапляє.
- `long.MaxValue` у шарі сутності чи поля знімає межу на запит; залишок бюджету GraphQL-запиту діє однаково.
- Власний `IAthenaQueryRunner` дістає бюджет у `AthenaStatement.MaxScannedBytes`.

## Пов'язані пункти

- [COST-04](COST-04-scan-budget.md) — Бюджет сканування на GraphQL-запит
- [COST-05](COST-05-query-count-limit.md) — Ліміт запитів на GraphQL-запит
- [API-06](API-06-workgroup-check-at-startup.md) — Перевірка workgroup під час старту
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
