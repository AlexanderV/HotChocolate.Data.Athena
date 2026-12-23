# TEN-02. Квота сканування на орендаря чи користувача

| | |
| --- | --- |
| Область | Багато орендарів |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер задає квоти; клієнт бачить свій залишок у статистиці відповіді |

## Призначення

Межі вартості, які були досі, діють у межах одного запиту GraphQL: бюджет сканування ([COST-04](COST-04-scan-budget.md)) і кількість запитів Athena ([COST-05](COST-05-query-count-limit.md)). Клієнт, який надсилає тисячу дозволених запитів на годину, жодної з них не порушує.

Квота рахує просканований обсяг **суб'єкта** ([TEN-01](TEN-01-client-per-principal.md)) за календарну добу й календарний місяць. Коли квоту вичерпано, запити суб'єкта не стартують до початку наступного періоду й повертають помилку `ATHENA_QUOTA_EXCEEDED`.

## Використання

Однакова квота для всіх суб'єктів:

```csharp
builder.Services.AddAthenaPrincipal(sp =>
    sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.User.FindFirst("tenant")?.Value);

builder.Services.AddAthenaGateway(o =>
{
    o.DailyScanQuota = 50L * 1024 * 1024 * 1024;       // 50 ГБ на добу
    o.MonthlyScanQuota = 500L * 1024 * 1024 * 1024;    // 500 ГБ на місяць
});
```

Власні квоти суб'єктів — тарифи, пробний доступ, службовий обліковий запис без квоти:

```csharp
builder.Services.AddAthenaScanQuota((tenant, sp) => tenant switch
{
    null => null,                                                     // без суб'єкта — квота з налаштувань
    "reporting-service" => new AthenaScanQuota(null, null),           // без квоти
    _ => sp.GetRequiredService<IPlans>().Find(tenant) is { } plan
        ? new AthenaScanQuota(plan.DailyBytes, plan.MonthlyBytes)
        : null                                                        // квота з налаштувань
});
```

Лічильники, спільні для всіх екземплярів шлюзу, — у зареєстрованому `IDistributedCache`:

```csharp
builder.Services.AddStackExchangeRedisCache(o => o.Configuration = "…");
builder.Services.AddAthenaDistributedQuotaStore();
```

Відповідь, коли квоту вичерпано:

```json
{
  "errors": [{
    "message": "The daily scan quota of 53687091200 bytes is used up. It resets at 2026-10-08T00:00:00Z.",
    "extensions": {
      "code": "ATHENA_QUOTA_EXCEEDED",
      "period": "DAY",
      "limitBytes": 53687091200,
      "usedBytes": 53790212096,
      "resetsAt": "2026-10-08T00:00:00Z"
    }
  }]
}
```

### Що бачить клієнт

Клієнт квотою не керує, але бачить її стан у статистиці відповіді — коли сервер її ввімкнув (`IncludeStatisticsInExtensions` і `AddAthenaStatistics()`, [OBS-03](OBS-03-response-statistics-and-opentelemetry.md)):

```json
{
  "extensions": {
    "athena": {
      "queries": 1,
      "dataScannedInBytes": 4194304,
      "quota": [
        { "period": "DAY", "usedBytes": 8388608, "limitBytes": 53687091200, "resetsAt": "2026-10-08T00:00:00Z" }
      ]
    }
  }
}
```

### Що бачить код сервера

```csharp
public async Task<IReadOnlyList<AthenaScanQuotaUsage>> GetQuota(
    [Service] AthenaScanQuotaTracker quotas, [Service] ITenant tenant, CancellationToken ct)
    => await quotas.GetUsageAsync(tenant.Id, cancellationToken: ct);
```

`AthenaScanQuotaUsage`: `Period` (`DAY` / `MONTH`), `UsedBytes`, `LimitBytes`, `RemainingBytes`, `ResetsAt`. Другим аргументом передається власна квота суб'єкта, якщо вона не з налаштувань.

## Налаштування

| Налаштування | Типово | Що робить |
| --- | --- | --- |
| `AthenaOptions.DailyScanQuota` | `null` — без квоти | байтів на суб'єкта за календарну добу (UTC) |
| `AthenaOptions.MonthlyScanQuota` | `null` — без квоти | байтів на суб'єкта за календарний місяць (UTC) |
| `AddAthenaScanQuota((principal, sp) => …)` | немає | квота окремого суб'єкта; `null` лишає квоту з налаштувань, `new AthenaScanQuota(null, null)` знімає її |
| `AddAthenaDistributedQuotaStore()` | немає | лічильники в `IDistributedCache` замість пам'яті процесу |
| `IAthenaQuotaStore` | `MemoryAthenaQuotaStore` | власне сховище лічильників |
| `AthenaOptions.AllowQueriesWithoutQuotaStore` | `false` | виконувати запити, коли лічильники прочитати не вдалося |

## Особливості й обмеження

- **Це не жорстка стеля.** Квота перевіряється перед стартом запиту Athena, а обсяг додається після його завершення. Запит, що стартував із залишком в 1 байт, стартує; шлюз зупинить його, щойно статистика покаже, що залишок просканований ([COST-11](COST-11-stop-query-over-budget.md)), — помилка тоді теж `ATHENA_QUOTA_EXCEEDED`, а просканований обсяг зараховується. Запити, що виконуються паралельно, перевіряються проти того самого залишку й разом можуть його перевищити. Жорстку межу дає лише AWS: ліміти обсягу даних workgroup.
- **Що рахується.** Те саме, що в бюджеті запиту: `DataScannedInBytes` запитів, які справді виконала Athena, і обсяг зупинених запитів. Результат із кешу шлюзу й повторно використаний результат Athena не рахуються. Виконання, яке відповіло кільком однаковим одночасним запитам ([PERF-02](PERF-02-single-flight-and-cache.md)), рахується один раз (у межах одного процесу).
- **Періоди календарні, за UTC:** доба починається о 00:00 UTC, місяць — першого числа. Іншого часового поясу й ковзного вікна немає.
- **Без суб'єкта лічильник один на всіх.** Якщо `AddAthenaPrincipal` не зареєстровано або він повернув `null`, квота стає квотою шлюзу загалом — це теж корисна межа витрат.
- **Лічильники в пам'яті — на процес.** Після перезапуску вони починаються з нуля, а кожен екземпляр шлюзу рахує окремо: за N екземплярів суб'єкт може просканувати до N квот. Для кількох екземплярів потрібне спільне сховище.
- **`IDistributedCache` не має атомарного додавання.** `DistributedCacheAthenaQuotaStore` читає лічильник, додає й записує; у межах процесу записи впорядковані, але два екземпляри, що одночасно завершили запити одного суб'єкта, можуть втратити одне з додавань — лічильник вийде меншим. Якщо це неприйнятно, реалізуйте `IAthenaQuotaStore` над атомарним лічильником сховища (наприклад, `INCRBY` у Redis): два методи, `GetAsync` і `AddAsync`. З Redis чи іншим зовнішнім кешем цей клас не запускали — лише з `MemoryDistributedCache`.
- **Сховище недоступне.** Не вдалося прочитати лічильник — запит не стартує: помилка `ATHENA_REQUEST_FAILED`, `The scan quota cannot be checked, try again later.`; причина — у журналі. `AllowQueriesWithoutQuotaStore = true` пропускає такі запити без перевірки. Не вдалося додати обсяг уже виконаного запиту — у журнал пишеться помилка, а клієнт дістає свої дані: вони прочитані й оплачені.
- **Власна квота суб'єкта визначається раз на запит GraphQL**, як і сам суб'єкт.
- **Сторінки збереженого результату** ([API-04](API-04-stored-result-paging.md)): запуск запиту перевіряється й рахується, читання наступних сторінок нічого не сканує й квотою не обмежене.
- **Запити поза запитом GraphQL**, створені без `AthenaRequestScope`, квотою не охоплені.
- **Ключі лічильників** мають вигляд `<довжина>:<суб'єкт>:d:2026-10-07` і `…:m:2026-10`; у `IDistributedCache` — з префіксом `athena:quota:`. Ім'я суб'єкта там видно як є.
- Перевірено на підставному виконавці; як швидко жива Athena оновлює `DataScannedInBytes` запиту, що виконується (від цього залежить, наскільки зупинений запит перевищить залишок), — не перевірено.

## Пов'язані пункти

- [TEN-01](TEN-01-client-per-principal.md) — Клієнт Athena на орендаря чи користувача
- [COST-04](COST-04-scan-budget.md) — Бюджет сканування на GraphQL-запит
- [COST-11](COST-11-stop-query-over-budget.md) — Зупинка запиту, що перевищив бюджет
- [COST-23](COST-23-default-cost-limits.md) — Типові межі вартості
- [OBS-03](OBS-03-response-statistics-and-opentelemetry.md) — Статистика у відповіді та OpenTelemetry
- [OBS-12](OBS-12-statistics-on-demand.md) — Стан квоти показується за тим самим правилом

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
