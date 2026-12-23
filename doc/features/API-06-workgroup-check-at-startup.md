# API-06. Перевірка workgroup під час старту

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — у налаштуваннях |

## Призначення

Частина налаштувань, від яких залежать вартість і працездатність шлюзу, живе не в ньому, а у workgroup Athena: версія рушія, межа сканування на запит, місце для результатів. Помилку в них видно лише з першим запитом клієнта, а відсутню межу сканування — з першим рахунком. Перевірка читає конфігурацію workgroup (`GetWorkGroup`, нічого не сканує) під час старту хоста й або попереджає в журналі, або не дає застосунку запуститися.

| Що перевіряється | Знахідка |
| --- | --- |
| стан workgroup | не `ENABLED` — Athena відхиляє його запити |
| версія рушія (`EffectiveEngineVersion`) | не та, що в `RequiredEngineVersion` (типово 3: шлюз генерує SQL для неї) |
| `BytesScannedCutoffPerQuery` | не задано (`RequireBytesScannedCutoff`, типово вимагається) або більше за `MaxBytesScannedCutoff` |
| `EnforceWorkGroupConfiguration` | вимкнено, а `RequireEnforcedConfiguration` вимагає |
| місце результатів | workgroup нав'язує свою конфігурацію, і `OutputLocation` шлюзу ігнорується; або місця немає ніде |

## Використання

Типово перевірка вимкнена: шлюз не звертається до Athena до першого запиту.

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.WorkGroup = "reports";

    o.WorkGroupCheck.Mode = AthenaStartupCheckMode.Fail;       // Off | Warn | Fail
    o.WorkGroupCheck.MaxBytesScannedCutoff = 100_000_000_000;  // межа у workgroup не більша за 100 ГБ
    o.WorkGroupCheck.RequireEnforcedConfiguration = true;
    o.WorkGroupCheck.AdditionalWorkGroups.Add("adhoc");        // ті, що передаються у .WithWorkGroup(...)
});
```

У режимі `Warn` кожна знахідка — попередження в журналі (категорія `HotChocolate.Data.Athena.AthenaStartupCheck`), застосунок запускається. У режимі `Fail` хост не стартує:

```text
InvalidOperationException: The Athena workgroup check failed:
The workgroup `reports` has no BytesScannedCutoffPerQuery: nothing stops a query that scans too much.
The workgroup `adhoc` runs `Athena engine version 2`, the gateway needs Athena engine version 3.
```

Ту саму перевірку можна викликати самому — наприклад, у кроці розгортання:

```csharp
var findings = await app.Services.GetRequiredService<AthenaWorkGroupChecker>().CheckAsync();
```

## Особливості й обмеження

- Потрібен дозвіл IAM `athena:GetWorkGroup`. Якщо workgroup прочитати не вдалося (немає дозволу, мережі, такого workgroup), це теж знахідка: у режимі `Fail` застосунок не запуститься.
- Перевірка працює як `IHostedService`, тобто лише там, де є хост (`WebApplication`, `Host`). Старт хоста чекає на її завершення.
- Перевіряється `AthenaOptions.WorkGroup` (або `primary`, якщо не задано), workgroup класів пріоритету ([PERF-14](PERF-14-priority-classes.md)) і перелічені в `AdditionalWorkGroups`. Workgroup, який резолвер передає у `.WithWorkGroup(...)`, бібліотека наперед не знає — додайте його в перелік.
- Перевірка одноразова. Якщо workgroup змінили після старту, про це скаже лише health check ([OBS-04](OBS-04-health-check.md)) — і тільки про стан.
- `BytesScannedCutoffPerQuery` — єдина межа, що зупиняє запит під час виконання; бюджет шлюзу ([COST-04](COST-04-scan-budget.md)) рахує байти вже після завершення запиту.
- Правила задаються глобально, для всіх перевірюваних workgroup однакові.
- На живій Athena не перевірено: поля відповіді `GetWorkGroup` узято з моделі AWS SDK, формат `EffectiveEngineVersion` («Athena engine version 3») — з документації AWS.

## Пов'язані пункти

- [API-07](API-07-table-check-at-startup.md) — Звірка сутностей із таблицями під час старту
- [OBS-04](OBS-04-health-check.md) — Health check
- [COST-04](COST-04-scan-budget.md) — Бюджет сканування на GraphQL-запит
- [API-01](API-01-query-lifecycle.md) — Життєвий цикл запиту
- [TEN-03](TEN-03-output-location-per-principal.md) — Місце результатів на орендаря чи користувача
- [OBS-11](OBS-11-deep-readiness-check.md) — Той самий набір workgroup читає перевірка готовності

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
