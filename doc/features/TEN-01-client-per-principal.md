# TEN-01. Клієнт Athena на орендаря чи користувача

| | |
| --- | --- |
| Область | Багато орендарів |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | лише сервер: суб'єкта визначає код сервера, клієнт його не обирає |

## Призначення

Досі всі запити шлюзу йшли в Athena одним клієнтом — з одними обліковими даними. Розмежувати доступ можна було лише в SQL: фільтрами рядків ([SEC-03](SEC-03-row-filters.md)), авторизацією й масками колонок. Якщо ж права виражено в IAM чи Lake Formation (роль на орендаря, session tags, окремий акаунт або регіон), запит має прийти від імені саме цього суб'єкта — інакше AWS застосує права шлюзу, а не його.

Тепер сервер називає **суб'єкта** запиту GraphQL (орендаря чи користувача) і дає **фабрику клієнтів**: інструкції суб'єкта виконуються його клієнтом. Разом із цим суб'єкт увійшов у все, що раніше було спільним: у ключ кешу шлюзу, в об'єднання однакових запитів, у курсор збереженого результату, а повторне використання результатів Athena для клієнтів суб'єктів типово вимкнено.

## Використання

### Назвати суб'єкта

```csharp
builder.Services.AddHttpContextAccessor();

builder.Services.AddAthenaPrincipal(sp =>
    sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.User.FindFirst("tenant")?.Value);
```

Функція дістає сервіси запиту й повертає ключ суб'єкта — рядок, який порівнюється як є. `null` означає «ні для кого окремо»: такий запит іде спільним клієнтом шлюзу. Функція викликається один раз на запит GraphQL, скільки б полів і зв'язків він не мав.

Самого лише суб'єкта вже досить, щоб результати різних орендарів не змішувалися в кеші шлюзу ([PERF-02](PERF-02-single-flight-and-cache.md)) — навіть коли клієнт Athena один на всіх.

### Дати кожному суб'єктові клієнта

Роль на орендаря; облікові дані поновлюються самі:

```csharp
builder.Services.AddAthenaClientFactory((tenant, sp) =>
{
    var roles = sp.GetRequiredService<ITenantDirectory>();          // довідник сервера: орендар → роль, регіон

    return new AmazonAthenaClient(
        new AssumeRoleAWSCredentials(
            FallbackCredentialsFactory.GetCredentials(),
            roles.RoleArn(tenant),
            roleSessionName: $"gateway-{tenant}"),
        roles.Region(tenant));
});
```

Session tags (права за тегами в IAM чи Lake Formation) — роль беруть викликом STS із тегами; такі облікові дані самі не поновлюються, тому клієнтові задають строк життя, коротший за строк сесії:

```csharp
builder.Services.AddAthenaGateway(o => o.PrincipalClientLifetime = TimeSpan.FromMinutes(45));

builder.Services.AddAthenaClientFactory((user, sp) =>
{
    var session = sp.GetRequiredService<IAmazonSecurityTokenService>().AssumeRoleAsync(new AssumeRoleRequest
    {
        RoleArn = "arn:aws:iam::123456789012:role/gateway-user",
        RoleSessionName = user,
        DurationSeconds = 3600,
        Tags = [new Tag { Key = "user", Value = user }]
    }).GetAwaiter().GetResult().Credentials;

    return new AmazonAthenaClient(
        new SessionAWSCredentials(session.AccessKeyId, session.SecretAccessKey, session.SessionToken));
});
```

Обидва приклади — схема: пакет `AWSSDK.SecurityToken` у цьому репозиторії не підключено, і з живим AWS їх не запускали.

Замість функцій можна зареєструвати власні `IAthenaPrincipalProvider` (scoped) і `IAthenaClientFactory` (singleton).

### Відмовити суб'єктові

Фабрика може кинути `GraphQLException` — клієнт побачить саме цю помилку:

```csharp
throw new GraphQLException(ErrorBuilder.New().SetMessage("Unknown tenant.").SetCode("TENANT_UNKNOWN").Build());
```

Будь-який інший виняток фабрики (STS недоступний, роль не береться) стає помилкою `ATHENA_REQUEST_FAILED` з текстом `Athena cannot be reached for this request.`; причина йде в журнал і у виняток помилки, а клієнтові — лише з `IncludeErrorDetails` ([SEC-14](SEC-14-client-error-policy.md)). Невдала спроба не запам'ятовується: наступний запит суб'єкта викличе фабрику знову.

## Налаштування

| Налаштування | Типово | Що робить |
| --- | --- | --- |
| `AddAthenaPrincipal(sp => …)` | немає | називає суб'єкта запиту |
| `AddAthenaClientFactory((principal, sp) => …)` | немає | створює клієнта суб'єкта |
| `AthenaOptions.MaxPrincipalClients` | 100 | скільки клієнтів суб'єктів шлюз тримає; першим іде той, яким найдовше не користувалися |
| `AthenaOptions.PrincipalClientLifetime` | `null` | через цей час суб'єкт дістає нового клієнта — для облікових даних, що не поновлюються самі |
| `AthenaOptions.ResultReuseForPrincipals` | `false` | дозволяє Athena повторно використовувати результати й для клієнтів суб'єктів |

З боку GraphQL керування немає і не буде: клієнт не може обирати, від чийого імені виконується запит.

## Що змінюється разом із суб'єктом

| Що | Як було | Як стало |
| --- | --- | --- |
| кеш шлюзу й об'єднання однакових запитів | ключ — SQL, параметри, workgroup, таймаути | у ключі ще й суб'єкт: запити різних суб'єктів не ділять ні результат, ні виконання |
| повторне використання результатів Athena (`ResultReuseMaxAge`, [API-02](API-02-idempotent-start-and-result-reuse.md)) | для всіх запитів | для інструкції, що йде клієнтом суб'єкта, — вимкнено, доки сервер не ввімкне `ResultReuseForPrincipals` |
| курсор збереженого результату ([API-04](API-04-stored-result-paging.md)) | підпис охоплює SQL, параметри, workgroup | підпис охоплює ще й суб'єкта: чужий курсор — `ATHENA_INVALID_CURSOR`; сторінки читаються клієнтом суб'єкта |
| зупинка запитів під час завершення роботи ([API-05](API-05-stop-queries-on-shutdown.md)) | спільним клієнтом | тим клієнтом, який запит запустив |

`AthenaStatement.Principal` бачить і власний `IAthenaQueryRunner`: декоратор з кешем чи обліком має розрізняти суб'єктів так само.

## Особливості й обмеження

- **Повторне використання результатів.** Athena шукає попередній результат за текстом запиту в межах workgroup, не зважаючи на те, хто його запускав. За документацією AWS вона перевіряє доступ до таблиць і не застосовує повторне використання до таблиць із дрібнозернистими правами Lake Formation — але перевірити це без живої Athena не було чим, тому типово для клієнтів суб'єктів воно вимкнене. Вмикайте `ResultReuseForPrincipals`, коли кожен суб'єкт має власну workgroup; workgroup на суб'єкта задасть шар користувача в налаштуваннях (TEN-04, ще не зроблено), а поки що — `.WithWorkGroup(...)` у резолвері.
- **Суб'єкт без фабрики** нічого не змінює в доступі: клієнт той самий, повторне використання лишається. Він лише розділяє кеш шлюзу.
- **Клієнтами володіє шлюз.** Клієнта, якого повернула фабрика, шлюз тримає для наступних запитів суб'єкта й сам звільняє (`Dispose`): коли клієнтів більше за `MaxPrincipalClients`, коли минув `PrincipalClientLifetime` і під час завершення роботи. Клієнт, яким зараз виконується запит, не звільняється, навіть якщо клієнтів більше за межу. Не повертайте з фабрики спільний екземпляр, який потрібен деінде.
- **Фабрика викликається синхронно**, перший запит суб'єкта чекає на неї; запити інших суб'єктів — ні. Для того самого суб'єкта вона одночасно виконується один раз.
- **Що йде спільним клієнтом шлюзу:** перевірки під час запуску ([API-06](API-06-workgroup-check-at-startup.md), [API-07](API-07-table-check-at-startup.md)), перевірка стану й запити без суб'єкта. Спільний клієнт шлюз не звільняє.
- **Черга й межа паралельних запитів** (`MaxConcurrentQueries`) спільні, але суб'єкти отримують вільні місця по черзі й можуть мати межу на суб'єкта — [TEN-06](TEN-06-fair-concurrency.md). Квота сканування на суб'єкта — TEN-02.
- **Запит поза запитом GraphQL.** Суб'єкта несе `AthenaRequestScope`; виконуваний запит, створений без нього (власноруч, не через `context.AthenaQuery` чи `IAthenaQueryFactory`), суб'єкта не має і йде спільним клієнтом.
- **Ключ суб'єкта в курсорі не зберігається** — він входить лише в підпис. У журнали й траси бібліотека його не пише.
- Перевірено на підставних клієнтах Athena. Чи справді IAM і Lake Formation застосовують права ролі суб'єкта, і як поводиться `GetQueryResults` для чужого запиту, — на живій Athena не перевірено.

## Пов'язані пункти

- [SEC-03](SEC-03-row-filters.md) — Фільтри рядків
- [PERF-13](PERF-13-cache-warmup.md) — Прогрівач виконує операції від імені названих суб'єктів
- [PERF-02](PERF-02-single-flight-and-cache.md) — Кеш шлюзу й об'єднання запитів
- [API-02](API-02-idempotent-start-and-result-reuse.md) — Ідемпотентний запуск і повторне використання результатів
- [API-04](API-04-stored-result-paging.md) — Сторінки зі збереженого результату
- [SEC-14](SEC-14-client-error-policy.md) — Політика помилок для клієнта
- [OBS-02](OBS-02-audit.md) — Аудит запитів; суб'єкт запиту є в кожному записі
- [TEN-03](TEN-03-output-location-per-principal.md) — Місце результатів на орендаря чи користувача
- [TEN-04](TEN-04-user-settings.md) — Шар користувача в налаштуваннях
- [TEN-05](TEN-05-table-sets.md) — Безпечний вибір таблиці: набір таблиць із білим списком
- [PERF-07](PERF-07-distributed-cache.md) — Суб'єкт входить у ключ розподіленого кешу
- [PERF-08](PERF-08-execution-index.md) — Результат у Athena читається клієнтом суб'єкта, який питає
- [API-32](API-32-sdk-retries.md) — клієнтам принципалів повтори SDK задає фабрика застосунку: `SdkRetries.ApplyTo(config)`
- [OBS-09](OBS-09-log-scopes.md) — суб'єкт запиту потрапляє в область журналювання лише з `LogScopePrincipal`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
