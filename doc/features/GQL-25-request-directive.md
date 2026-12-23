# GQL-25. Директива операції `@athena`

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано; через шлюзи федерації не перевірено |
| Хто керує | клієнт — звужує межі всього запиту; сервер — додає директиву, вимикає її аргументи, може сам задати ті самі межі з іншого джерела |

## Призначення

Бюджет сканування, кількість запитів до Athena і загальний дедлайн стосуються всього GraphQL-запиту, а не одного поля, тож аргументом поля бути не можуть. Клієнт, який не хоче чекати довше за 10 секунд чи витрачати на себе понад гігабайт, раніше не мав як про це сказати. Директива операції дає таку змогу, а сервер лишається головним: береться менше зі значення клієнта й значення з налаштувань, тож клієнт може тільки звузити.

## Використання

Директиви немає в схемі, доки сервер її не додасть:

```csharp
builder.Services
    .AddGraphQLServer()
    .AddAthenaDirective();                            // усі шість аргументів
```

```csharp
.AddAthenaDirective(o => o.MaxAge = false);           // без аргументу maxAge: його немає в схемі
```

```graphql
query @athena(timeout: 10, maxScannedBytes: 1000000000, maxQueries: 3, maxAge: 60) {
  orders(take: 20) { id }
}

query ($budget: Long) @athena(maxScannedBytes: $budget) { orders { id } }
```

| Аргумент | Що обмежує | Менше з двох |
| --- | --- | --- |
| `timeout` (секунди, від 1) | час усіх запитів до Athena в операції разом; відлік — від першого такого запиту | `TotalTimeout` запиту й залишок цього часу |
| `maxScannedBytes` (від 1) | байти, які операція може просканувати | `MaxScannedBytesPerRequest` |
| `maxQueries` (від 1) | кількість запитів до Athena в операції | `MaxQueriesPerRequest` |
| `maxAge` (секунди, від 0) | вік результату: з кешу шлюзу й з повторного використання в Athena | `CacheDuration` і `ResultReuseMaxAge` |
| `priority` (ім'я класу) | клас запитів у черзі шлюзу й його workgroup ([PERF-14](PERF-14-priority-classes.md)); лише клас, який сервер дозволив обирати й який не терміновіший за призначений; аргумент є, лише коли такий клас оголошено | клас, який призначив сервер |
| `asOf` (дата й час) | момент, на який Iceberg-таблиці операції читаються в усіх її запитах ([SRC-17](SRC-17-consistent-read.md)) | `ConsistentRead` сутності; `MinAsOf` і `MaxAsOfAge` її політики |
| `strict` (`true` / `false`) | `take` понад `MaxLimit` і `skip` понад `MaxOffset` відхиляються, а не зменшуються ([COST-22](COST-22-limit-overflow-policy.md)) | `TakeOverLimit` і `SkipOverLimit`: відмова будь-якої зі сторін |

Значення поза діапазоном відхиляються з кодом `ATHENA_ARGUMENT_OUT_OF_RANGE` ще до першого запиту. Вичерпані межі дають ті самі помилки, що й межі сервера: `ATHENA_QUERY_LIMIT_EXCEEDED`, `ATHENA_SCAN_BUDGET_EXCEEDED`, а коли вийшов час — `ATHENA_QUERY_TIMEOUT`.

**Те саме від сервера.** Межі можна задати й без директиви: з заголовка за шлюзом федерації, з claims користувача, з тарифного плану. Для цього реєструється `IAthenaRequestLimitsProvider`; його питають один раз на запит, а результат звужує налаштування так само, як директива (береться менше з обох):

```csharp
public sealed class HeaderLimits(IHttpContextAccessor http) : IAthenaRequestLimitsProvider
{
    public AthenaRequestLimits? GetLimits(IResolverContext context)
        => http.HttpContext?.Request.Headers.TryGetValue("X-Max-Queries", out var value) == true
            ? new AthenaRequestLimits { MaxQueries = int.Parse(value!) }
            : null;
}

builder.Services.AddSingleton<IAthenaRequestLimitsProvider, HeaderLimits>();
```

## Особливості й обмеження

- **Лише звуження.** Клієнт не може підняти межу сервера: `maxQueries: 5` при `MaxQueriesPerRequest = 1` лишає один запит. Коли в сервера межі немає (`null`), клієнт може її поставити.
- **Куди діє.** На запити, які поля створюють через `context.AthenaQuery<T>()`, агрегації й зв'язки. Запити з `IAthenaQueryFactory` директиву не читають.
- **Час** рахується від першого запиту до Athena в операції, а не від початку HTTP-запиту. Кожному наступному запиту дається те, що лишилося; коли час вичерпано, нові запити не стартують. Запити з різними залишками часу не об'єднуються між запитами клієнтів (single-flight, [PERF-02](PERF-02-single-flight-and-cache.md)), тож `timeout` зменшує спільне використання виконань.
- **`maxAge`** діє на кожен запит до Athena в операції; на одне поле є однойменний аргумент [PERF-09](PERF-09-max-age-argument.md), а коли є обидва, діє коротший вік. Він лише скорочує вже налаштований строк: кеш чи повторне використання, яких сервер не вмикав, `maxAge` не вмикає. Athena рахує вік повторного використання цілими хвилинами, тому `maxAge` менший за 60 секунд вимикає його. `maxAge: 0` вимикає і кеш шлюзу, і повторне використання, тобто просить свіжі дані.
- **`strict`** лише звужує: `strict: false` не скасовує відмову, яку обрав сервер. Провайдер меж може зробити запит суворим сам (`Strict = true`).
- **Змінні** допускаються в аргументах.
- **Розташування:** операції `query` і `mutation`. Підписок немає.
- **Сервер вимикає директиву цілком** (не викликає `AddAthenaDirective`) або окремі аргументи (`AthenaDirectiveOptions`); вимкнений аргумент зі схеми зникає, тож запит із ним не проходить валідацію. Провайдер меж працює й без директиви.
- **Не перевірено:** чи проходять операційні директиви через шлюзи федерації; на живій Athena значення не пробувалися, лише на підміненому виконавці запитів.

## Пов'язані пункти

- [COST-04](COST-04-scan-budget.md) — Бюджет сканування на запит GraphQL
- [COST-05](COST-05-query-count-limit.md) — Ліміт кількості запитів
- [BUG-12](BUG-12-total-timeout.md) — Загальний дедлайн запиту
- [SRC-26](SRC-26-client-argument-policy.md) — Політика аргументів клієнта
- [PERF-09](PERF-09-max-age-argument.md) — аргумент `maxAge` поля, коротший з двох віків діє; OBS-12 — відкритий пункт [чекліста](../checklist.md); [COST-18](COST-18-operation-settings.md) і [TEN-04](TEN-04-user-settings.md) — зроблено
- [SRC-17](SRC-17-consistent-read.md) — Єдиний момент часу для запитів одного GraphQL-запиту
- [GQL-14](GQL-14-explain-and-dry-run.md) — `explain` і `dryRun` директиви
- [PERF-14](PERF-14-priority-classes.md) — аргумент `priority`: клас запитів у черзі шлюзу
- [OBS-12](OBS-12-statistics-on-demand.md) — Аргумент `statistics` просить статистику; рішення за правилом сервера

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
