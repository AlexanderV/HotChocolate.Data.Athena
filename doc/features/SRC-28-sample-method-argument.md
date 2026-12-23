# SRC-28. Метод вибірки з GraphQL: аргумент `sampleMethod`

| | |
| --- | --- |
| Область | SQL: джерела, зв'язки, формати таблиць |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | клієнт — аргументом `sampleMethod` поруч із `sample`, лише там, де сервер дав його полю; сервер — прапорцем аргументу, політикою `AthenaArgumentPolicy` (дозвіл, набір методів, типовий метод) і викликом `.Sample(percent, method)` |

## Призначення

`sample` ([SRC-06](SRC-06-time-travel-and-sampling.md)) давав клієнтові лише `TABLESAMPLE BERNOULLI`: метод `SYSTEM` був доступний тільки коду сервера (`.Sample(10, AthenaSampleMethod.System)`), а політика аргументів ([SRC-26](SRC-26-client-argument-policy.md)) про метод нічого не знала. Тепер сервер може дати полю аргумент `sampleMethod` (`BERNOULLI` або `SYSTEM`), вирішити, які методи клієнт може обирати, і який метод діє, коли клієнт не вибрав жодного.

Без нового прапорця нічого не змінюється: схема, SQL і поведінка полів лишаються як були, а `sample` клієнта дає `BERNOULLI`.

## Використання

```csharp
[UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.Sampling)]      // Sampling = Sample | SampleMethod
[AthenaSettings(MinSample = 1, MaxSample = 10)]
public IExecutable<AccessLog> GetAccessLogs(IResolverContext context)
    => context.AthenaQuery<AccessLog>("access_logs");
```

```graphql
{ accessLogs(sample: 5) { id } }                              # метод типовий
{ accessLogs(sample: 5, sampleMethod: SYSTEM) { id } }
query ($m: AthenaSampleMethod) { accessLogs(sample: 5, sampleMethod: $m) { id } }
```

```sql
SELECT "id" FROM "access_logs" TABLESAMPLE BERNOULLI (5) LIMIT 100
SELECT "id" FROM "access_logs" TABLESAMPLE SYSTEM (5) LIMIT 100
```

Для згенерованих полів ([HC-02](HC-02-schema-without-code.md)) прапорець вмикається в налаштуваннях сутності: `AddAthenaEntity<AccessLog>("accessLogs", "access_logs", o => o.Arguments |= AthenaArguments.Sampling)`; аргумент отримують і список, і сторінка, і з'єднання.

Сервер керує методом у політиці аргументів — глобально, для сутності, для поля, з конфігурації, з `[AthenaSettings]` чи під час старту:

```csharp
// SYSTEM типово, клієнт може обрати лише його (BERNOULLI буде відхилено)
[AthenaSettings(DefaultSampleMethod = AthenaSampleMethod.System, AllowedSampleMethods = AthenaSampleMethods.System)]

// відсоток фіксує сервер, а метод вибирає клієнт
[AthenaSettings(AllowSample = false, DefaultSample = 5)]
```

```json
{
  "Athena": {
    "Arguments": { "AllowedSampleMethods": "System" },
    "Fields": { "Query.accessLogs": { "Arguments": { "AllowedSampleMethods": "Bernoulli", "DefaultSampleMethod": "System" } } }
  }
}
```

```csharp
builder.Services
    .AddAthenaGateway(o => o.Arguments.DefaultSampleMethod = AthenaSampleMethod.System)
    .ConfigureAthenaField("Query.accessLogs", s => s.Arguments.AllowSampleMethod = false);
```

Відмова приходить до звернення до Athena:

```graphql
{ accessLogs(sample: 5, sampleMethod: SYSTEM) { id } }
```

```json
{ "errors": [{ "message": "`sampleMethod: SYSTEM` is not allowed here. Allowed: BERNOULLI.", "path": ["accessLogs"], "extensions": { "code": "ATHENA_ARGUMENT_NOT_ALLOWED" } }] }
```

Сервер у коді: `.Sample(10, AthenaSampleMethod.System)` у резолвері, як і раніше, не питає політики й заміняє значення клієнта.

## Керування

| Що | Де |
| --- | --- |
| є аргумент чи ні | прапорець `AthenaArguments.SampleMethod` у `[UseAthenaArguments]` і в `Arguments` налаштувань сутності `AddAthenaEntity`; зведений `Sampling` = `Sample \| SampleMethod`. Без прапорця аргументу в схемі немає, і тип `AthenaSampleMethod` теж. Прапорець без `Sample` — помилка схеми: метод діє на `sample` і сам нічого не вибирає |
| дозвіл | `AllowSampleMethod = false` у політиці: аргумент лишається в схемі, але запит із ним (навіть із методом, який і так типовий) відхиляється з `ATHENA_ARGUMENT_NOT_ALLOWED` |
| набір методів | `AllowedSampleMethods` (`AthenaSampleMethods`: `Bernoulli`, `System`, `All`, `None`): метод поза набором відхиляється з `ATHENA_ARGUMENT_NOT_ALLOWED`, повідомлення називає дозволені. `All` знімає межу вужчим шаром, `None` не дозволяє жодного (як `AllowSampleMethod = false`) |
| типовий метод | `DefaultSampleMethod`: метод, поки клієнт не обрав свій. Діє на `sample` клієнта й на `DefaultSample` кожного поля, що має `sample`, також без аргументу `sampleMethod`: так сервер вирішує метод і для полів, яким клієнт вибору не дає. Без нього — `BERNOULLI`, як раніше |
| шари | ті самі, що в [SRC-26](SRC-26-client-argument-policy.md) і [API-20](API-20-settings-layers.md): глобально, сутність, поле, конфігурація, код; шар користувача ([TEN-04](TEN-04-user-settings.md)) задає набір і типовий метод для кожного, хто звертається (перевірено); шар операції ([COST-18](COST-18-operation-settings.md)) читає ті самі `AthenaSettings` — окремого тесту на метод вибірки немає. В `[AthenaSettings]` — `AllowSampleMethod`, `AllowedSampleMethods`, `DefaultSampleMethod` |

## Особливості й обмеження

- **Метод без відсотка відхиляється.** `sampleMethod` без `sample` (і без `DefaultSample` сервера) дає помилку «there is no sample without `sample`» без коду `ATHENA_*`, до звернення до Athena: інакше клієнт, який просив вибірку, мовчки отримав би всю таблицю. З `DefaultSample` метод діє на типовий відсоток.
- **Явний `null` — те саме, що не надсилати;** змінна, якої клієнт не передав, теж. Змінні проходять ті самі перевірки, що й літерали: набір методів і дозвіл не обійти.
- **Типове значення — не межа.** `DefaultSampleMethod` не звіряється з `AllowedSampleMethods`: набір стосується лише того, що надіслав клієнт.
- **Відсоток і метод перевіряються окремо.** `MinSample`, `MaxSample` і `AllowSample` не залежать від методу; окремих меж на метод немає.
- **Сервер політикою не зв'язаний:** `.Sample(percent, method)` у резолвері не перевіряється, а аргументи клієнта після нього вже не читаються.
- **Політику не змінити в `.WithSettings(...)`,** як і решту політики аргументів: аргументи читаються раніше. Спроба дає `InvalidOperationException`.
- **Помилка політики — помилка сервера:** набір із неіснуючим методом (`(AthenaSampleMethods)8`) чи типовий метод, якого немає в переліку, дають `OptionsValidationException` на старті, як і решта хибних політик ([DX-01](DX-01-options-validation.md)); та сама хиба в `[AthenaSettings]` — `InvalidOperationException` на першому запиті до поля.
- **Партиції.** Вибірка не замінює фільтр по партиціях: поле з обов'язковою партицією без неї відхиляється й з `sample`, і з `sampleMethod: SYSTEM` (`ATHENA_PARTITION_FILTER_REQUIRED`, [COST-02](COST-02-partition-filter-guard.md)); з умовою на партицію вибірка читається за нею: `SELECT "id" FROM "events" TABLESAMPLE SYSTEM (10) WHERE "region" = 'eu' LIMIT 100`.
- **Вартість.** Оцінка сканування для бюджету ([COST-04](COST-04-scan-budget.md), `ScanEstimate`) від вибірки не зменшується: на полі з оцінкою 4096 байтів запит із `SYSTEM (10)` резервує ті самі 4096. Менше резервувати може лише сервер, меншою оцінкою для поля. Документація Athena каже, що `BERNOULLI` сканує всі фізичні блоки таблиці й пропускає рядки, а `SYSTEM` вибирає або пропускає цілі логічні сегменти даних і залежить від конектора; скільки байтів `SYSTEM` заощадить на живій Athena, не перевірено, тож на зменшення вартості покладатися не слід.
- **`SYSTEM` на малих таблицях грубий.** На Trino 435 (каталог Iceberg) три рядки одного файлу з `TABLESAMPLE SYSTEM (50)` приходили всі разом або жодного (15 запусків без часткового результату), а `BERNOULLI (50)` давав і часткові результати (1 або 2 рядки). Документація Athena так само називає `SYSTEM` вибіркою цілих сегментів, що не гарантує незалежної ймовірності для кожного рядка. Як саме сегменти ділять велику таблицю, не перевірено, а на живій Athena не перевірено нічого з цього.
- **Зв'язки.** Поле зв'язку ([SRC-03](SRC-03-rows-per-parent.md)) з прапорцем `Sampling` вибирає метод для пакетного запиту зв'язку (`FROM "logs" TABLESAMPLE SYSTEM (50) WHERE "zone" IN (...)`): вибірка стосується дочірньої таблиці в цілому, а не рядків кожного батька ([BUG-23](BUG-23-paging-arguments-on-relations.md)).
- **Аудит.** Відмова через `sampleMethod` записується в аудит як відхилена ([OBS-13](OBS-13-audit-of-refusals.md)); помилка вводу без коду (метод без `sample`) за правилом OBS-13 не записується.
- **Не зроблено:** окремі межі відсотка для кожного методу; аргумент на полях агрегації (вони `sample` не мають); метод у директиві `@athena` ([GQL-25](GQL-25-request-directive.md)).
- Перевірено юніт-тестами з підміненим виконавцем запитів (точний SQL, схема, шари, змінні, конфігурація, аудит, партиції) і на Trino 435 з каталогом Iceberg: обидва `TABLESAMPLE` приймаються разом із `FOR VERSION AS OF` / `FOR TIMESTAMP AS OF`, а поведінка `SYSTEM` на одному файлі — як описано вище. На живій Athena не перевірено.

## Пов'язані пункти

- [SRC-06](SRC-06-time-travel-and-sampling.md) — Iceberg time travel і вибірка
- [SRC-26](SRC-26-client-argument-policy.md) — Політика аргументів клієнта: сюди додано `AllowSampleMethod`, `AllowedSampleMethods`, `DefaultSampleMethod`
- [GQL-07](GQL-07-query-options-as-arguments.md) — Параметри запиту як аргументи поля
- [BUG-22](BUG-22-time-travel-with-sampling.md) — Time travel разом із вибіркою
- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [COST-04](COST-04-scan-budget.md) — Бюджет сканування на запит GraphQL
- [HC-02](HC-02-schema-without-code.md) — Згенеровані поля й прапорці аргументів
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
