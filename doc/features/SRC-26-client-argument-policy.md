# SRC-26. Політика аргументів клієнта

| | |
| --- | --- |
| Область | SQL: джерела, зв'язки, формати таблиць |
| Стан | реалізовано; політика на користувача — [TEN-04](TEN-04-user-settings.md), політика `sampleMethod` — [SRC-28](SRC-28-sample-method-argument.md); `maxAge` — [PERF-09](PERF-09-max-age-argument.md), `fullScan` — [GQL-26](GQL-26-full-scan-consent.md) |
| Хто керує | сервер — `AthenaArgumentPolicy` у шарах налаштувань; клієнт лише користується тим, що йому лишили |

## Призначення

`[UseAthenaArguments]` додає полю аргументи, якими клієнт керує запитом ([GQL-07](GQL-07-query-options-as-arguments.md)), але раніше лише вмикав їх: `sample: 100` чи `asOf` десятирічної давнини нічим не обмежувалися, `skip` і `take` вмикалися лише разом, а типового значення не мав жоден аргумент, крім `take`. Тепер сервер для кожного аргументу вирішує, чи клієнт може ним скористатися, що буде, коли клієнт його не надішле, і як далеко він може зайти.

Політика живе в тих самих шарах, що й решта серверних налаштувань ([API-20](API-20-settings-layers.md)): глобально, для сутності, для поля. Вужчий шар може як заборонити, так і знову дозволити.

## Використання

Які аргументи є в схемі, вирішує прапорець у `[UseAthenaArguments]`: `Skip`, `Take`, `Distinct`, `AsOf`, `AsOfVersion`, `Sample` і зведені `Paging` (`Skip | Take`) та `TimeTravel` (`AsOf | AsOfVersion`). Що з цього клієнтові дозволено, вирішує політика:

```csharp
[UseAthenaArguments(AthenaArguments.Take | AthenaArguments.AsOf | AthenaArguments.Sample)]
[AthenaSettings(
    MaxAsOfAgeDays = 30,                          // asOf не глибше за 30 діб від зараз
    MinSample = 1, MaxSample = 10, DefaultSample = 5)]
public IExecutable<AccessLog> GetAccessLogs(IResolverContext context)
    => context.AthenaQuery<AccessLog>("access_logs");
```

Те саме з конфігурації (без збірки) і з коду під час старту:

```json
{
  "Athena": {
    "Arguments": { "AllowSkip": false },
    "Entities": { "AccessLog": { "Arguments": { "MaxAsOfAge": "30.00:00:00" } } },
    "Fields": { "Query.accessLogs": { "Arguments": { "MaxSample": 10, "DefaultSample": 5 } } }
  }
}
```

```csharp
builder.Services
    .AddAthenaGateway(o => o.Arguments.DefaultDistinct = true)
    .ConfigureAthenaEntity<AccessLog>(s => s.Arguments.AllowSample = false)
    .ConfigureAthenaField("Query.accessLogs", s => s.Arguments.MaxSample = 10);
```

Відмова приходить до звернення до Athena, з кодом у `extensions.code`:

```graphql
{ accessLogs(sample: 50) { id } }
```

```json
{ "errors": [{ "message": "`sample` has to be at most 10 percent.", "path": ["accessLogs"], "extensions": { "code": "ATHENA_ARGUMENT_OUT_OF_RANGE" } }] }
```

| Аргумент | Дозвіл | Типове значення | Межі |
| --- | --- | --- | --- |
| `skip` | `AllowSkip` | — | `MaxOffset`: більший `skip` відхиляється (`ATHENA_OFFSET_TOO_LARGE`) |
| `take` | `AllowTake` | `DefaultLimit` | `MaxLimit`: більший `take` типово зменшується до межі, сервер може його відхиляти ([COST-22](COST-22-limit-overflow-policy.md)) |
| `distinct` | `AllowDistinct` | `DefaultDistinct`: рядки без дублікатів, поки клієнт не надішле `distinct: false` | — |
| `asOf` | `AllowAsOf` | — | `MinAsOf` — найраніший момент; `MaxAsOfAge` — як давно від зараз |
| `asOfVersion` | `AllowAsOfVersion` | — | відхиляється, поки діє `MinAsOf` або `MaxAsOfAge` |
| `sample` | `AllowSample` | `DefaultSample`: відсоток рядків, поки клієнт не надішле свій | `MinSample`, `MaxSample` у відсотках |
| `sampleMethod` | `AllowSampleMethod`, `AllowedSampleMethods` | `DefaultSampleMethod`: метод, поки клієнт не обрав свій | набір методів; відмова `ATHENA_ARGUMENT_NOT_ALLOWED` ([SRC-28](SRC-28-sample-method-argument.md)) |

Код помилки: `ATHENA_ARGUMENT_NOT_ALLOWED` — аргумент вимкнено або `asOfVersion` під межею за часом; `ATHENA_ARGUMENT_OUT_OF_RANGE` — значення за межами `MinAsOf`, `MaxAsOfAge`, `MinSample`, `MaxSample`.

## Особливості й обмеження

- **«Є» і «дозволено» — різне.** Прапорець `[UseAthenaArguments]` прибирає аргумент зі схеми зовсім (поле з `AthenaArguments.Skip` не має `take`). `Allow…` залишає аргумент у схемі, але відхиляє запит, який його надіслав: так можна вимикати аргумент для сутності чи середовища без зміни схеми. Аргумент, якого в схемі немає, політика не торкається.
- **Вимкнений аргумент відхиляється за самою наявністю**, навіть із нейтральним значенням (`distinct: false`). Явний `null` — те саме, що не надсилати.
- **Шари** накладаються, як у API-20: глобально (`AthenaOptions.Arguments`) → `[AthenaSettings]` на класі сутності → `Entities` → `[AthenaSettings]` на полі → `Fields`. Значення, яке шар не задав, береться з попереднього. Вужчий шар може й послабити: `AllowSample = true` на полі скасовує `AllowSample = false` глобально.
- **Як зняти межу вужчим шаром:** `MaxSample = 100`, `MinSample = 0`, `MaxAsOfAge = Timeout.InfiniteTimeSpan`, `MinAsOf = DateTimeOffset.MinValue`, `DefaultSample = 0`, `DefaultDistinct = false`. В атрибуті `[AthenaSettings]` — `MaxAsOfAgeDays` (від'ємне число знімає межу) і `MinAsOf` рядком у форматі ISO 8601 (дата без зсуву — це UTC).
- **`asOfVersion` і межа за часом.** У знімка немає відомого моменту, тож `MinAsOf` і `MaxAsOfAge` на нього не поширюються. Щоб межу не можна було обійти, `asOfVersion` відхиляється, поки діє будь-яка з них. Знімок за версією сервер усе одно читає сам: `.AsOfVersion(id)`.
- **Поточний час** для `MaxAsOfAge` береться з `TimeProvider`, зареєстрованого в DI, інакше з системного годинника. Момент рівно на межі дозволено.
- **Типового значення в `skip`, `asOf` і `asOfVersion` немає навмисно:** значення за замовчуванням тихо віддавало б застарілі дані чи пропускало рядки. Сервер, якому це потрібно, викликає `.AsOf(...)` сам.
- **Типове значення — не межа.** `DefaultSample` не перевіряється на `MinSample` і `MaxSample`: межі стосуються лише того, що надіслав клієнт.
- **Сервер політикою не зв'язаний.** `.Take()`, `.Skip()`, `.Distinct()`, `.AsOf()`, `.AsOfVersion()` і `.Sample()` у резолвері не перевіряються і заміняють значення клієнта, як і раніше.
- **Помилка політики — помилка сервера.** `MinSample` більший за `MaxSample`, відсоток поза 0…100 чи недодатний `MaxAsOfAge` дають `InvalidOperationException` із поясненням на першому ж запиті до будь-якого поля, що створює запит через `context.AthenaQuery<T>()`.
- **`.WithSettings(...)` у резолвері політику змінити не може:** аргументи читаються, коли `context.AthenaQuery<T>()` створює запит, а `.WithSettings` стоїть після нього. Спроба задати `Arguments` там дає `InvalidOperationException`, а не мовчазну відсутність дії; решта налаштувань у `.WithSettings` працює як раніше. Політику задають в `[AthenaSettings]` і в `Entities` / `Fields`.
- **Поля зв'язку** ([SRC-03](SRC-03-rows-per-parent.md)) мають свою політику: `[AthenaSettings(AllowTake = false)]` чи `Fields["Zone.logs"]` на властивості зі зв'язком вимикає `take` саме цього зв'язку.
- **Не стосується** полів `[UseAthenaAggregation]` (їхні `skip` і `take` та межі налаштовує [AGG-21](AGG-21-aggregation-settings.md)) і полів `[UseOffsetPaging]` (`skip` / `take` пагінації Hot Chocolate).
- **Користувач.** Політика діє однаково для всіх, хто звертається до поля. Окремі значення для користувача чи орендаря задає шар користувача [TEN-04](TEN-04-user-settings.md): він отримує вже злиті налаштування разом із `Arguments` і повертає змінені.
- **Політика `sampleMethod`** — [SRC-28](SRC-28-sample-method-argument.md). Дозвіл на `fullScan` уже є: `AllowFullScan` ([GQL-26](GQL-26-full-scan-consent.md)); для `maxAge` — `AllowMaxAge`, `MinMaxAge`, `DefaultMaxAge` ([PERF-09](PERF-09-max-age-argument.md)).
- Перевірено юнит-тестами з підміненим виконавцем запитів; політика лише вирішує, які аргументи дійдуть до SQL, тож сам SQL і Athena не змінюються.

## Пов'язані пункти

- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань
- [GQL-07](GQL-07-query-options-as-arguments.md) — Параметри запиту як аргументи поля
- [SRC-06](SRC-06-time-travel-and-sampling.md) — Iceberg time travel і вибірка
- [BUG-22](BUG-22-time-travel-with-sampling.md) — Time travel разом із вибіркою
- [SRC-03](SRC-03-rows-per-parent.md) — Не більше N дочірніх рядків на кожного батька
- [AGG-21](AGG-21-aggregation-settings.md) — Налаштування агрегації з GraphQL
- [HC-17](HC-17-final-query-stage.md) — рішення за користувачем над тим, що клієнт вибрав
- [OBS-13](OBS-13-audit-of-refusals.md) — Аудит відмов до запиту: недозволений аргумент має запис аудиту
- ARCH-07 — відкритий пункт [чекліста](../checklist.md)
- [PERF-09](PERF-09-max-age-argument.md) — `maxAge` у політиці аргументів
- [SRC-17](SRC-17-consistent-read.md) — Єдиний момент часу: політика `asOf` діє й на момент директиви
- [GQL-26](GQL-26-full-scan-consent.md) — `AllowFullScan` у політиці аргументів

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
