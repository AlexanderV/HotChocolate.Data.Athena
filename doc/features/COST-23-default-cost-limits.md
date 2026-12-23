# COST-23. Типові межі вартості

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях; клієнт цих меж не бачить |

## Призначення

Чотири межі, що захищають рахунок і сам шлюз, раніше були вимкнені, доки розробник не задасть їх сам: шлюз «із коробки» не обмежував ні обсяг сканування, ні кількість запитів Athena на GraphQL-запит, ні чергу. Тепер кожна має обережне типове значення, а вимкнення — явне рішення розробника.

| Налаштування | Типово | Що обмежує | Помилка |
| --- | --- | --- | --- |
| `MaxScannedBytesPerRequest` | 10 ГБ (10 737 418 240 байтів) | суму просканованого всіма запитами Athena одного GraphQL-запиту ([COST-04](COST-04-scan-budget.md)) | `ATHENA_SCAN_BUDGET_EXCEEDED` |
| `MaxQueriesPerRequest` | 20 | кількість запитів Athena одного GraphQL-запиту ([COST-05](COST-05-query-count-limit.md)) | `ATHENA_QUERY_LIMIT_EXCEEDED` |
| `MaxQueuedQueries` | 100 | скільки запитів чекає вільного місця в шлюзі ([PERF-03](PERF-03-bounded-queue.md)) | `ATHENA_BUSY` |
| `QueueTimeout` | 30 секунд | скільки запит чекає вільного місця | `ATHENA_BUSY` |
| `MaxResultBytes` | 100 МіБ (104 857 600 байтів) | пам'ять, яку займають значення одного результату ([COST-16](COST-16-result-size-limit.md)); додано пізніше за інші чотири | `ATHENA_RESULT_TOO_LARGE` |

Разом із бюджетом GraphQL-запиту запрацювала й зупинка запиту під час виконання ([COST-11](COST-11-stop-query-over-budget.md)): бюджет одного запиту Athena — це залишок бюджету GraphQL-запиту, тож і без `MaxScannedBytesPerQuery` запит, що просканував понад 10 ГБ, шлюз зупиняє.

## Використання

Змінити межу:

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.MaxScannedBytesPerRequest = 50L * 1024 * 1024 * 1024;   // 50 ГБ
    o.MaxQueriesPerRequest = 40;
    o.MaxQueuedQueries = 500;
    o.QueueTimeout = TimeSpan.FromSeconds(10);
});
```

Те саме з конфігурації:

```json
{
  "Athena": {
    "MaxScannedBytesPerRequest": 53687091200,
    "MaxQueriesPerRequest": 40,
    "MaxQueuedQueries": 500,
    "QueueTimeout": "00:00:10"
  }
}
```

```csharp
builder.Services.Configure<AthenaOptions>(builder.Configuration.GetSection("Athena"));
```

Вимкнути межу — присвоїти `null` у коді:

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.MaxScannedBytesPerRequest = null;   // без бюджету сканування
    o.MaxQueriesPerRequest = null;        // без ліміту кількості запитів
    o.MaxQueuedQueries = null;            // черга росте без межі
    o.QueueTimeout = null;                // запит чекає, доки його не скасують
});
```

## Особливості й обмеження

- **Бюджет сканування — не жорстка стеля.** Лічильник GraphQL-запиту оновлюється, коли запит Athena завершився, а запит, що виконується, шлюз зупиняє лише після чергового опитування стану, коли той уже просканував більше за залишок. Тому один запит може просканувати помітно більше за 10 ГБ, і за це буде заплачено. Справжню стелю на один запит задає `BytesScannedCutoffPerQuery` у workgroup: його застосовує сама Athena. Чи є він у workgroup, перевіряє [API-06](API-06-workgroup-check-at-startup.md) — увімкніть цю перевірку (`WorkGroupCheck.Mode`), вона типово вимкнена.
- **Паралельні запити** одного GraphQL-запиту стартують до того, як лічильник оновився, і кожен дістає той самий залишок бюджету. Розділити залишок між ними можна оцінками сканування, які займають бюджет до старту, — [COST-13](COST-13-scan-budget-reservation.md); без оцінок, як типово, паралельні запити разом можуть перевищити бюджет.
- **Що рахується запитом.** Кожен старт у Athena: поле з аліасом, пакетний запит зв'язку, `totalCount`, кожна частина розбитого за довжиною запиту ([API-08](API-08-query-length-limit.md)). Результат із кешу шлюзу теж рахується в `MaxQueriesPerRequest`, але бюджет байтів не витрачає.
- **Вимкнути межу з конфігурації не можна:** відсутній ключ лишає типове значення, а не знімає межу. Вимикайте в коді — виклик `AddAthenaGateway(o => …)` після `Configure` має останнє слово. Це навмисно: зняття межі вартості видно в коді й на рев'ю.
- **Межі не діляться на шари.** Вони стосуються всього GraphQL-запиту або всього шлюзу, тому сутність чи поле їх не змінюють ([API-20](API-20-settings-layers.md)); сутність із `MaxScannedBytesPerQuery = 0` знімає лише власну межу запиту, залишок бюджету GraphQL-запиту діє й на неї. Межі для користувача чи орендаря — [TEN-04](TEN-04-user-settings.md), звуження клієнтом — GQL-25, для відомої операції — COST-18.
- **Зміна поведінки.** Шлюз, який цих меж не задавав, після оновлення відхилятиме GraphQL-запит, що просканував 10 ГБ або запустив понад 20 запитів Athena, а під навантаженням відповідатиме `ATHENA_BUSY` замість нескінченного очікування. Якщо ваші запити законно більші — підніміть межі явно.
- Значення підібрано без вимірювань на живій Athena: 10 ГБ — це близько 5 центів за ціною 5 доларів за терабайт; 30 секунд — типовий `ExecutionTimeout` Hot Chocolate, довше клієнт усе одно не чекає.

## Пов'язані пункти

- [COST-13](COST-13-scan-budget-reservation.md) — Резервування бюджету для паралельних запитів
- [COST-04](COST-04-scan-budget.md) — Бюджет сканування на GraphQL-запит
- [COST-05](COST-05-query-count-limit.md) — Ліміт запитів на GraphQL-запит
- [COST-11](COST-11-stop-query-over-budget.md) — Зупинка запиту, що перевищив бюджет
- [PERF-03](PERF-03-bounded-queue.md) — Обмежена черга шлюзу
- [API-06](API-06-workgroup-check-at-startup.md) — Перевірка workgroup під час старту
- [DX-06](DX-06-configuration-binding.md) — Межі з `appsettings.json`: `AddAthenaGateway(section)` перевіряє ключі

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
