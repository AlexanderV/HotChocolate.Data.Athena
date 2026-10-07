# Посібник з можливостей

Розділи відповідають пунктам [чекліста](checklist.md). Базове використання — у [README](../README.md).

## C1. Обов'язковий фільтр по партиціях

Athena бере гроші за просканований обсяг, тому запит без умови на партицію читає всю таблицю.
Позначте колонки партицій атрибутом — і бібліотека відхилятиме запити, які їх не обмежують:

```csharp
public class Event
{
    public string Id { get; set; } = "";

    [AthenaPartition]
    public string Day { get; set; } = "";
}
```

Запит приймається, якщо хоча б одна колонка партиції обмежена оператором, що звужує сканування
(`eq` з не-null значенням, `in`, `gt`, `gte`, `lt`, `lte`, `startsWith`), і ця умова обов'язкова для
всього запиту: стоїть на верхньому рівні `where` або всередині `and`. Умова всередині `or` чи
заперечення (`neq`, `nin`, …) партицію не обмежує, тому не зараховується.

```graphql
{ events(where: { day: { eq: "2024-01-15" } }) { id } }          # приймається
{ events(where: { or: [{ day: { eq: "2024-01-15" } }] }) { id } } # ATHENA_PARTITION_FILTER_REQUIRED
{ events { id } }                                                 # ATHENA_PARTITION_FILTER_REQUIRED
```

Відхилений запит до Athena не надсилається. Перевірку можна вимкнути:

- для одного поля — `context.AthenaQuery<Event>("events").AllowFullScan()`;
- глобально — `AthenaOptions.RequirePartitionFilter = false`.

Серверний предикат (C2) на колонку партиції теж зараховується.

## C2. Серверні предикати

Умови, які додає резолвер, об'єднуються з фільтром клієнта через `AND`, і клієнт не може їх
послабити — навіть через `or` у власному `where`. Це основа для multi-tenancy та обмеження
доступу по рядках:

```csharp
[UseFiltering]
public IExecutable<Event> GetEvents(IResolverContext context, [GlobalState] string tenant)
    => context.AthenaQuery<Event>("events")
        .Where(e => e.Tenant, tenant)              // "tenant" = 'acme'
        .WhereIn(e => e.Kind, ["click", "view"]);  // "kind" IN ('click', 'view')
```

```sql
SELECT "id" FROM "events" WHERE ("day" = '2024-01-15' OR "tenant" = 'other') AND "tenant" = 'acme' AND "kind" IN ('click', 'view')
```

- `Where(e => e.Prop, null)` дає `IS NULL`;
- `WhereIn` з порожнім списком дає `false` — запит не повертає рядків;
- значення екрануються так само, як значення клієнтського фільтра.

## C3. Тротлінг і повтори

Athena обмежує кількість одночасних запитів і частоту викликів API. Шлюз не передає ці
обмеження клієнтові як помилки, поки може впоратися сам:

| Ситуація | Поведінка |
| --- | --- |
| Запитів більше, ніж `MaxConcurrentQueries` | зайві чекають у черзі шлюзу, до Athena не надсилаються |
| `TooManyRequestsException` / `ThrottlingException` на будь-якому виклику | повтор цього виклику з подвоєнням паузи від `RetryDelay`, до `MaxRetries` разів |
| Запит завершився `FAILED` з `AthenaError.Retryable = true` | запит запускається заново, до `MaxRetries` разів |
| Повтори вичерпано | помилка `ATHENA_THROTTLED` або `ATHENA_QUERY_FAILED` |

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.MaxConcurrentQueries = 10;              // за замовчуванням 10
    o.MaxRetries = 3;                         // за замовчуванням 3
    o.RetryDelay = TimeSpan.FromMilliseconds(500);
});
```

Помилки запиту, які повтор не виправить (синтаксис, відсутня таблиця, права), не повторюються.

## C4. Статистика і журналювання

Кожний виконаний запит повертає `AthenaResultSet.Statistics`:

| Поле | Значення |
| --- | --- |
| `QueryExecutionId` | ідентифікатор запиту в Athena |
| `DataScannedInBytes` | просканований обсяг — те, за що виставляється рахунок |
| `EngineExecutionTime`, `QueueTime`, `TotalExecutionTime` | час у рушії, у черзі, загальний |
| `ReusedPreviousResult` | результат узято з кешу Athena (C5) |

`AthenaQueryRunner` пише ці дані в `ILogger`: успішний запит — рівень `Information`,
невдалий — `Warning` з причиною. Текст SQL пишеться на рівні `Debug`.

## C5. Ідемпотентний старт і повторне використання результатів

- Кожний запуск має `ClientRequestToken`. Якщо `StartQueryExecution` повторюється через мережевий
  збій чи тротлінг, Athena не запускає другий запит.
- `ResultReuseMaxAge` дозволяє Athena повернути результат такого самого запиту, виконаного не
  раніше вказаного часу, без повторного сканування даних:

```csharp
builder.Services.AddAthenaGateway(o => o.ResultReuseMaxAge = TimeSpan.FromMinutes(10));
```

Повторне використання працює лише тоді, коли текст SQL збігається байт у байт; нормалізація SQL
через ANTLR саме це й забезпечує для однакових GraphQL-запитів. Вимагає Athena engine v3.

## C6. Можливості мови GraphQL

Усе, що впливає на форму запиту, враховується при побудові SQL:

| Можливість GraphQL | Що відбувається в Athena |
| --- | --- |
| Аліаси поля (`a: logs(...)`, `b: logs(...)`) | кожний аліас — окремий запит зі своїм фільтром і своїми колонками |
| Аліас колонки (`identifier: id`) | вибирається колонка `id`, у відповіді ключ `identifier` |
| Іменовані та inline-фрагменти | поля фрагментів додаються до списку колонок |
| `@skip` / `@include` | виключене поле не потрапляє в `SELECT` |
| Повтор поля | колонка вибирається один раз |
| Лише `__typename` | вибирається одна колонка, а не вся таблиця |
| Змінні (скаляри, цілий `where`, значення за замовчуванням) | підставляються в SQL як екрановані літерали |

Обмеження Hot Chocolate: якщо весь `where` передано однією змінною, аналіз вартості не бачить
вмісту фільтра, бере найгірший випадок і відхиляє запит з «The maximum allowed field cost was
exceeded». Щоб дозволити такі запити, підніміть ліміт:

```csharp
builder.Services.AddGraphQLServer().ModifyCostOptions(o => o.MaxFieldCost = 100_000);
```

Змінні всередині фільтра (`where: { age: { gte: $min } }`) цього не потребують.

## H8. Складні типи

| Тип Athena | Властивість .NET | Як читається |
| --- | --- | --- |
| `array<T>` | `List<T>`, `T[]` | `CAST(col AS JSON)` → `System.Text.Json` |
| `map<varchar, T>` | `Dictionary<string, T>` | те саме |
| `row(...)` / `struct<...>` | клас із властивостями | те саме, імена полів без урахування регістру |
| `json` | `JsonElement` або клас | те саме |
| `varbinary` | `byte[]` | шістнадцятковий рядок Athena → байти |

```csharp
public class Order
{
    public string Id { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public Address? Address { get; set; }          // row(city varchar, zip integer)
    public Dictionary<string, string>? Attributes { get; set; }
    public byte[]? Payload { get; set; }

    [AthenaIgnore]
    public string? Computed { get; set; }          // не колонка
}
```

```graphql
{ orders { id tags address { city } } }
```

```sql
SELECT "id", CAST("tags" AS JSON) AS "tags", CAST("address" AS JSON) AS "address" FROM "orders" LIMIT 100
```

- Кожна записувана властивість вважається колонкою. Властивість, якої в таблиці немає, позначайте `[AthenaIgnore]`.
- Вкладений об'єкт читається цілком, навіть якщо запитано одне його поле.
- `row` перетворюється на JSON-об'єкт з іменами полів лише в Athena engine v3: це зафіксовано в
  [переліку змін engine v3](https://docs.aws.amazon.com/athena/latest/ug/engine-versions-reference-0003.html) («Casting a struct to JSON now
  returns field names») і перевірено на Trino 435 (інтеграційні тести).
- Поля типів `time`, `varbinary` та `uuid` всередині `row` / `array` / `map` не підтримуються:
  рушій відхиляє `CAST(... AS JSON)` для таких типів, і запит завершується помилкою (N119).
- Фільтрація за складними колонками — пункт H13. Сортування за ними не підтримується.

## H9. Offset-пагінація з `totalCount`

`[UseOffsetPaging]` додає полю аргументи `skip` / `take` і тип сторінки з `items`, `pageInfo`,
`totalCount`. Резолвер повертає готову сторінку:

```csharp
[UseOffsetPaging(IncludeTotalCount = true)]
[UseFiltering]
[UseSorting]
public Task<CollectionSegment<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
    => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, cancellationToken);
```

```graphql
{
  events(skip: 20, take: 10, order: [{ id: ASC }]) {
    items { id }
    pageInfo { hasNextPage hasPreviousPage }
    totalCount
  }
}
```

```sql
SELECT "id" FROM "events" ORDER BY "id" ASC OFFSET 20 LIMIT 11   -- сторінка
SELECT count(*) FROM "events"                                    -- лише якщо запитано totalCount
```

- Запитується на один рядок більше, ніж розмір сторінки: так `hasNextPage` визначається без окремого запиту.
- `count(*)` виконується паралельно зі сторінкою і тільки тоді, коли клієнт запитав `totalCount`.
- Якщо клієнт запитав лише `totalCount`, запит сторінки не виконується.
- Розмір сторінки обмежують `AthenaOptions.DefaultLimit` і `MaxLimit`. Перед цим Hot Chocolate сам
  відхиляє `take`, більший за `MaxPageSize` атрибута (типово 50) або за ліміт вартості запиту.
- Без `order` порядок рядків в Athena не гарантований — сторінки можуть перетинатися. Завжди сортуйте.
- `OFFSET` в Athena все одно читає пропущені рядки. Для глибокої пагінації призначена курсорна (H12).

## H10. Зв'язки між таблицями без N+1

Зв'язок — це поле з власним резолвером, яке читає дочірні рядки через DataLoader. Скільки б
батьківських рядків не повернув запит, до Athena йде один дочірній запит з `IN (...)`, а не по
запиту на кожний рядок. Поза резолвером поля запит створює `IAthenaQueryFactory`:

```csharp
public class Zone
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }

    public async Task<IEnumerable<AnimalLog>> GetLogsAsync(LogsByZoneDataLoader loader, CancellationToken ct)
        => await loader.LoadAsync(Id, ct) ?? [];
}

public class LogsByZoneDataLoader(IAthenaQueryFactory athena, IBatchScheduler scheduler, DataLoaderOptions options)
    : GroupedDataLoader<string, AnimalLog>(scheduler, options)
{
    protected override async Task<ILookup<string, AnimalLog>> LoadGroupedBatchAsync(
        IReadOnlyList<string> keys, CancellationToken ct)
    {
        var logs = await athena.Query<AnimalLog>("logs").WhereIn(l => l.Zone, keys).Take(1000).ToListAsync(ct);
        return logs.ToLookup(l => l.Zone);
    }
}
```

```graphql
{ zones { name logs { id } } }
```

```sql
SELECT "id", "name" FROM "zones" LIMIT 100
SELECT "id", "zone", "species" FROM "logs" WHERE "zone" IN ('A', 'B') LIMIT 1000
```

- Якщо батьківський тип має поле з резолвером, для нього вибираються всі колонки: резолверу може
  знадобитися будь-яка з них (тут — `id`).
- `IAthenaQueryFactory.Query<T>` вибирає всі колонки і не бачить аргументів поля; фільтр і
  сортування клієнта до дочірнього запиту не застосовуються.
- Пакетний запит теж обмежений `MaxLimit`. Якщо дочірніх рядків більше, решта мовчки не
  потрапить у відповідь, тому ставте `Take` і `MaxLimit` з запасом або обмежуйте батьківську сторінку.
- SQL-`JOIN` не генерується: кожна таблиця читається окремим запитом.

## H11. Агрегації

Агрегат — це окреме поле зі своїм типом результату. Резолвер описує, які властивості результату
є ключами групування, а які — агрегатними функціями:

```csharp
public class SpeciesStats
{
    public string? Species { get; set; }
    public long Count { get; set; }
    public double? AvgAge { get; set; }
    public int? MaxAge { get; set; }
    public long Zones { get; set; }
}

[UseFiltering(typeof(AnimalLog))]   // where — по вихідній таблиці
[UseSorting]                        // order — по результату
public IExecutable<SpeciesStats> GetSpeciesStats(IResolverContext context)
    => context.AthenaAggregate<AnimalLog, SpeciesStats>("logs", g => g
        .Key(s => s.Species, l => l.Species)
        .Count(s => s.Count)
        .Avg(s => s.AvgAge, l => l.Age)
        .Max(s => s.MaxAge, l => l.Age)
        .CountDistinct(s => s.Zones, l => l.Zone));
```

```graphql
{ speciesStats(where: { zone: { eq: "A" } }, order: [{ count: DESC }]) { species count avgAge } }
```

```sql
SELECT "species" AS "species", count(*) AS "count", avg("age") AS "avgage"
FROM "logs" WHERE "zone" = 'A' GROUP BY "species" ORDER BY "count" DESC LIMIT 100
```

- Функції: `Count`, `CountDistinct`, `Sum`, `Avg`, `Min`, `Max`.
- Обчислюються лише ті агрегати, які клієнт запитав або за якими сортує; ключі групування — завжди.
- Без `Key` виходить один рядок із підсумками по всій вибірці.
- `where` фільтрує рядки до групування. Умови на результат (`HAVING`) — пункт M24.
- Перевірка партицій (C1) діє по вихідній таблиці. Серверні предикати (C2) задаються в описі
  агрегата: `g.Where(l => l.Tenant, tenant)`, `g.WhereIn(...)`.
- `skip` / `take` та `ToCollectionSegmentAsync` працюють по групах; `totalCount` — кількість груп.

## H14. `DISTINCT`

```csharp
public IExecutable<AnimalLog> GetSpeciesList(IResolverContext context)
    => context.AthenaQuery<AnimalLog>("logs").Distinct();
```

```graphql
{ speciesList { species zone } }
```

```sql
SELECT DISTINCT "species", "zone" FROM "logs" LIMIT 100
```

Унікальність рахується по запитаних колонках, тому той самий резолвер дає і список видів
(`{ species }`), і список пар вид–зона. `totalCount` для такого поля — кількість унікальних рядків.

## H12. Курсорна пагінація (Relay connections)

`OFFSET` змушує Athena прочитати й відкинути всі пропущені рядки. Курсорна пагінація замість
цього додає умову «після останнього рядка попередньої сторінки» (keyset), тому сторінка 1000
коштує стільки ж, скільки перша.

```csharp
[UsePaging(IncludeTotalCount = true, AllowBackwardPagination = false)]
[UseFiltering]
[UseSorting]
public Task<Connection<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
    => context.AthenaQuery<Event>("events").ToConnectionAsync(context, e => e.Id, cancellationToken);
```

Другий аргумент — унікальна колонка. Вона дописується в кінець сортування, щоб порядок рядків був
однозначним.

```graphql
{
  events(first: 2, after: "WyJjbGljayIsImUtMiJd", order: [{ kind: DESC }]) {
    edges { cursor node { id } }
    pageInfo { hasNextPage endCursor }
    totalCount
  }
}
```

```sql
SELECT "id", "kind" FROM "events"
WHERE (("kind" < 'click' OR "kind" IS NULL) OR ("kind" = 'click' AND "id" > 'e-2'))
ORDER BY "kind" DESC, "id" ASC LIMIT 3
```

- Курсор — це base64 від JSON-масиву значень колонок сортування останнього рядка. Клієнт має
  вважати його непрозорим; значення з курсора екрануються так само, як значення фільтра.
- Колонки сортування додаються в `SELECT`, навіть якщо клієнт їх не запитував.
- `NULL` у колонках сортування враховується: Athena ставить такі рядки останніми в обох напрямках.
- Підтримується лише рух уперед (`first` / `after`); `last` / `before` вимкніть через
  `AllowBackwardPagination = false`. `hasPreviousPage` дорівнює `true`, коли передано `after`.
- `totalCount` рахується без умови курсора і лише тоді, коли його запитано.
- Для агрегацій (H11) курсорна пагінація не підтримується — використовуйте offset.
- Некоректний курсор повертає помилку `ATHENA_INVALID_CURSOR`.

## H13. Фільтри за масивами і вкладеними структурами

Поля `row` фільтруються через розіменування, масиви — через лямбда-функції Trino:

| GraphQL | SQL |
| --- | --- |
| `address: { city: { eq: "Kyiv" } }` | `"address"."city" = 'Kyiv'` |
| `tags: { some: { eq: "a" } }` | `any_match("tags", x -> x = 'a')` |
| `tags: { all: { startsWith: "a" } }` | `all_match("tags", x -> x LIKE 'a%' ESCAPE '\')` |
| `tags: { none: { in: ["a", "b"] } }` | `none_match("tags", x -> x IN ('a', 'b'))` |
| `tags: { any: true }` / `any: false` | `cardinality("tags") > 0` / `= 0` |
| `lines: { some: { sku: { eq: "s" }, qty: { gt: 1 } } }` | `any_match("lines", x -> x."sku" = 's' AND x."qty" > 1)` |

- Вкладеність довільна: `row` у `row`, масив об'єктів, масив у масиві об'єктів.
- Умова на вкладене поле чи масив не зараховується як фільтр по партиції (C1).
- Властивості, для яких Hot Chocolate не вміє побудувати тип фільтра (`Dictionary`, `JsonElement`),
  потрібно виключити з типу фільтра або не ставити `[UseFiltering]` на такий тип без власного `FilterInputType`.
- Сортування за вкладеними полями не підтримується.

## H16. Авторизація

Бібліотека не дублює авторизацію Hot Chocolate, а дає їй точку опори в SQL.

**Доступ до поля чи колонки** — стандартний `[Authorize]` з пакета `HotChocolate.Authorization`
на резолвері або на властивості типу. Без права на поле запит відхиляється до звернення в Athena.

**Доступ по рядках** — серверний предикат (C2), значення якого береться з користувача. Клієнт не
може його зняти чи послабити:

```csharp
[UseFiltering]
public IExecutable<Event> GetEvents(IResolverContext context, ClaimsPrincipal user)
{
    var tenant = user.FindFirst("tenant")?.Value
        ?? throw new GraphQLException(ErrorBuilder.New()
            .SetMessage("The current user is not assigned to a tenant.")
            .SetCode("AUTH_NOT_AUTHORIZED")
            .Build());

    return context.AthenaQuery<Event>("events").Where(e => e.Tenant, tenant);
}
```

Те саме діє для агрегацій (`g.Where(...)`), пагінації та запитів із DataLoader
(`IAthenaQueryFactory.Query<T>(...).Where(...)`) — предикат потрібно додати в кожному місці,
де читається таблиця.

Третій рубіж — права самої ролі AWS: IAM і Lake Formation обмежують те, що шлюз узагалі може
прочитати, незалежно від згенерованого SQL.

## H15. Параметризоване виконання

За замовчуванням значення фільтрів вбудовуються в SQL як екрановані літерали. З увімкненою
опцією вони передаються окремо через `ExecutionParameters`, а в тексті запиту лишаються `?`:

```csharp
builder.Services.AddAthenaGateway(o => o.UseExecutionParameters = true);
```

```sql
SELECT "id" FROM "logs" WHERE "species" = ? AND "age" > ? AND "zone" LIKE ? ESCAPE '\' LIMIT 100
-- ExecutionParameters: 'lion', 3, 'A%'
```

- Параметрами стають рядкові й числові літерали. Літерали з типом (`DATE '2024-01-15'`),
  символ `ESCAPE`, `LIMIT` та `OFFSET` лишаються в тексті.
- Заміна виконується на дереві розбору ANTLR після перевірки запиту, тому не залежить від того,
  яка частина бібліотеки згенерувала умову.
- Це другий рубіж проти ін'єкцій поверх екранування, а не його заміна.
- Опція вимкнена за замовчуванням. Позиції `?` перевірено запуском на Trino 435 (`EXECUTE IMMEDIATE …
  USING`): фільтри за скалярами, вкладеними полями й масивами (лямбда-функції з H13), `IN`, `LIKE`,
  `HAVING`, аргументи агрегатних функцій, курсорна пагінація та зв'язки дають ті самі відповіді, що й
  із вбудованими значеннями. На живій Athena не перевірено: її документація описує лише приклад
  `WHERE x = ?`, тож перед увімкненням у production проженіть свої запити на реальному workgroup.

## M19. Iceberg time travel і вибірка

```csharp
context.AthenaQuery<Event>("events").AsOf(DateTimeOffset.Parse("2024-01-15T10:30:00Z"));
// FROM "events" FOR TIMESTAMP AS OF TIMESTAMP '2024-01-15 10:30:00.000 UTC'

context.AthenaQuery<Event>("events").AsOfVersion(4218657654876543210);
// FROM "events" FOR VERSION AS OF 4218657654876543210

context.AthenaQuery<Event>("events").Sample(10);
// FROM "events" TABLESAMPLE BERNOULLI (10)

context.AthenaQuery<Event>("events").Sample(10, AthenaSampleMethod.System);
// FROM "events" TABLESAMPLE SYSTEM (10)
```

- Time travel працює лише для таблиць Iceberg; для інших Athena поверне помилку запиту.
- `BERNOULLI` відбирає рядки, але читає всю таблицю; `SYSTEM` відбирає цілі фрагменти даних і
  справді зменшує просканований обсяг, зате вибірка грубіша.
- Ці значення не стають параметрами виконання (H15).

## M21. Workgroup, каталог і база на рівні запиту

```csharp
context.AthenaQuery<Event>("AwsDataCatalog.analytics.events")   // каталог.база.таблиця
    .WithWorkGroup("reports");                                   // замість AthenaOptions.WorkGroup
```

Каталог і база задаються в імені таблиці; кожна частина береться в лапки окремо. Workgroup
визначає ліміти сканування, розташування результатів і версію рушія, тому різним полям схеми
можна дати різні бюджети.

## M26. Обчислювані колонки і псевдоколонки

```csharp
public class AnimalLog
{
    public string Id { get; set; } = "";

    [AthenaExpression("upper(\"species\")")]
    public string? SpeciesUpper { get; set; }

    [AthenaColumn("$path")]
    public string? Path { get; set; }          // файл S3, з якого прочитано рядок
}
```

```sql
SELECT "id", upper("species") AS "speciesupper", "$path" FROM "logs"
WHERE (upper("species")) = 'LION' ORDER BY (upper("species")) ASC LIMIT 100
```

- За обчислюваною колонкою можна фільтрувати й сортувати; у курсорній пагінації вона може бути
  ключем сортування, в агрегації — ключем групування чи аргументом функції.
- Вираз пише розробник, а не клієнт, і він потрапляє в SQL як є. Не підставляйте в нього дані
  користувача. ANTLR-перевірка все одно відхилить вираз, який ламає структуру запиту.
- Так підключаються будь-які функції Trino: рядкові, дати, JSON, геофункції.

## X2. Об'єднання однакових запитів і кеш шлюзу

Між резолвером і Athena стоїть `CachingAthenaQueryRunner`:

- **Single-flight.** Якщо кілька GraphQL-запитів одночасно породжують той самий SQL (ті самі
  параметри й workgroup), до Athena йде один запит, а результат отримують усі. Увімкнено завжди.
  Запит в Athena скасовується лише тоді, коли від нього відмовилися всі, хто чекав.
- **Кеш результатів.** З `CacheDuration` результат зберігається в пам'яті шлюзу, і повторний
  запит протягом цього часу до Athena не звертається взагалі:

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.CacheDuration = TimeSpan.FromSeconds(30);   // за замовчуванням вимкнено
    o.CacheMaxEntries = 1000;                     // найстаріші записи витісняються
});
```

Відмінність від C5: повторне використання результатів Athena працює між екземплярами шлюзу, але
кожний запит усе одно проходить старт і опитування. Кеш шлюзу відповідає миттєво, зате живе в
пам'яті одного процесу. Помилки не кешуються. Кеш спільний для всіх користувачів, і це безпечно:
серверні предикати (C2) є частиною тексту SQL, тому різні орендарі мають різні ключі.

## X3. Бюджет сканування на GraphQL-запит

Один GraphQL-запит може породити багато запитів Athena: аліаси, зв'язки, `totalCount`. Бюджет
обмежує їх сумарний просканований обсяг:

```csharp
builder.Services.AddAthenaGateway(o => o.MaxScannedBytesPerRequest = 10L * 1024 * 1024 * 1024);
```

Після кожного запиту його `DataScannedInBytes` додається до лічильника GraphQL-запиту. Коли
лічильник досяг ліміту, наступні запити Athena в цьому GraphQL-запиті не стартують і повертають
помилку `ATHENA_SCAN_BUDGET_EXCEEDED`.

- Athena не вміє зупиняти запит за обсягом з боку клієнта, тому бюджет діє між запитами, а не
  всередині одного. Жорстку межу на окремий запит задає ліміт workgroup в AWS.
- Результат із кешу шлюзу (X2) і повторно використаний результат Athena (C5) бюджет не витрачають.
- Лічильник живе в `AthenaRequestScope` — сервісі з областю дії запиту. У резолвері беріть його з
  `context.RequestServices`: поля `Query` мають власну DI-область, і звичайна ін'єкція дала б окремий лічильник.

## M22. Статистика у відповіді та OpenTelemetry

```csharp
builder.Services.AddAthenaGateway(o => o.IncludeStatisticsInExtensions = true);
builder.Services.AddGraphQLServer().AddAthenaStatistics();
```

```json
{
  "data": { "zooLogs": [] },
  "extensions": {
    "athena": { "queries": 2, "dataScannedInBytes": 1048576, "engineExecutionTimeMs": 800, "queryExecutionIds": ["q-1", "q-2"] }
  }
}
```

Вимкнено за замовчуванням: ідентифікатори запитів і обсяги — службова інформація, яку не завжди
варто показувати клієнтові.

Трасування та метрики публікуються завжди, під іменем `HotChocolate.Data.Athena`:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(AthenaDiagnostics.Name))
    .WithMetrics(m => m.AddMeter(AthenaDiagnostics.Name));
```

| Сигнал | Назва | Зміст |
| --- | --- | --- |
| Span | `athena.query` | `db.system`, `db.statement`, `athena.query_execution_id`, `athena.data_scanned_bytes`, `athena.reused_previous_result`; статус `Error` при збої |
| Counter | `athena.queries` | кількість запитів, тег `outcome` = `succeeded` / `failed` |
| Counter | `athena.data_scanned` | просканований обсяг, байти |
| Histogram | `athena.query.duration` | повний час запиту, мс |
| UpDownCounter | `athena.queries.waiting` | запити, що чекають у черзі шлюзу (C3) |

## X24. Health check

```csharp
builder.Services.AddHealthChecks().AddAthena();
app.MapHealthChecks("/health");
```

Перевірка викликає `GetWorkGroup` для налаштованого workgroup (або `primary`): це підтверджує
облікові дані, регіон і доступ до Athena й нічого не сканує. Вимкнений workgroup дає `Degraded`,
помилка виклику — `Unhealthy`.

## X17. Курсорна пагінація назад

`ToConnectionAsync` розуміє й `last` / `before`, якщо поле їх має (у `[UsePaging]` це типова
поведінка; `AllowBackwardPagination = false` їх прибирає):

```graphql
{ events(last: 2, before: "WyJjbGljayIsImUtMyJd", order: [{ kind: DESC }]) { nodes { id } pageInfo { hasPreviousPage startCursor } } }
```

```sql
SELECT "id", "kind" FROM "events"
WHERE ("kind" > 'click' OR ("kind" = 'click' AND "id" < 'e-3'))
ORDER BY "kind" ASC NULLS FIRST, "id" DESC LIMIT 3
```

Запит виконується у зворотному порядку з умовою «перед курсором», а рядки розвертаються вже в
шлюзі, тому клієнт отримує їх у звичному порядку. `NULLS FIRST` потрібен, бо Athena за
замовчуванням ставить `NULL` останніми в обох напрямках, а зворотний порядок вимагає протилежного.

- `last` без `before` повертає останню сторінку.
- `hasPreviousPage` визначається зайвим рядком, `hasNextPage` дорівнює `true`, коли передано `before`.
- Одночасно `first` і `last` (або `after` і `before`) не підтримуються — помилка `ATHENA_INVALID_CURSOR`.

## M20 / X21. Розширені та власні оператори фільтра

`AddAthenaFiltering()` замінює `AddFiltering()` і додає до рядкових полів оператори, яких немає
у стандартному наборі Hot Chocolate:

```csharp
builder.Services.AddGraphQLServer().AddQueryType<Query>().AddAthenaFiltering().AddSorting();
```

| GraphQL | SQL |
| --- | --- |
| `species: { matches: "^li.n$" }` | `regexp_like("species", '^li.n$')` |
| `species: { ieq: "Lion" }` | `lower("species") = lower('Lion')` |
| `species: { icontains: "IO" }` | `lower("species") LIKE lower('%IO%') ESCAPE '\'` |
| `species: { istartsWith: "LI" }` | `lower("species") LIKE lower('LI%') ESCAPE '\'` |
| `species: { iendsWith: "ON" }` | `lower("species") LIKE lower('%ON') ESCAPE '\'` |

Оператори працюють і всередині масивів (`tags: { some: { matches: "^v" } }`).

Власний оператор додається у два кроки: зареєструвати його в конвенції фільтрів і навчити
транслятор його SQL-формі.

```csharp
public sealed class MyFilterVisitor : PrestoFilterVisitor
{
    public const int SoundsLike = 2001;

    protected override string VisitOperation(string column, IFilterOperationInfo operation)
        => operation.Field.Id == SoundsLike
            ? $"soundex({column}) = soundex({PrestoSqlFormatter.FormatValue(((IFilterValue)operation.Value!).Value)})"
            : base.VisitOperation(column, operation);
}

builder.Services.AddSingleton<PrestoFilterVisitor, MyFilterVisitor>();
builder.Services.AddGraphQLServer().AddAthenaFiltering(c =>
{
    c.Operation(MyFilterVisitor.SoundsLike).Name("soundsLike");
    c.Configure<StringOperationFilterInputType>(t => t.Operation(MyFilterVisitor.SoundsLike).Type<StringType>());
});
```

Значення завжди форматуйте через `PrestoSqlFormatter` — так воно буде екрановане.

Сортування з явним `NULLS FIRST / LAST` з боку клієнта не реалізовано: enum сортування
Hot Chocolate має лише `ASC` і `DESC`.

## M24. `HAVING`, наближені агрегати, `ROLLUP`

```csharp
context.AthenaAggregate<AnimalLog, SpeciesStats>("logs", g => g
    .Key(s => s.Zone, l => l.Zone)
    .Key(s => s.Species, l => l.Species)
    .Count(s => s.Count)
    .ApproxDistinct(s => s.Visitors, l => l.VisitorId)       // approx_distinct("visitorid")
    .ApproxPercentile(s => s.MedianAge, l => l.Age, 0.5)     // approx_percentile("age", 0.5)
    .Having(s => s.Count, AthenaComparison.GreaterThan, minCount)
    .Rollup());
```

```sql
SELECT "zone" AS "zone", "species" AS "species", count(*) AS "count", ...
FROM "logs" GROUP BY ROLLUP ("zone", "species") HAVING count(*) > 5
```

- `Having` порівнює агрегат із значенням; кілька умов об'єднуються через `AND`. Умову задає
  резолвер — значення можна взяти з аргументу поля. Агрегат з `Having` обчислюється завжди.
- `approx_distinct` і `approx_percentile` у рази дешевші за точні на великих таблицях; похибка
  `approx_distinct` типово 2,3 %.
- `Rollup()` додає підсумкові рядки: у них ключі, за якими підсумовано, дорівнюють `NULL`.
  `Cube()` дає підсумки за всіма комбінаціями ключів.

## G1. Агрегації, якими керує GraphQL-запит

`[UseAthenaAggregation<T>]` генерує з типу сутності схему агрегації. Що групувати, які функції
рахувати, як фільтрувати групи й сортувати — вирішує клієнт у запиті; резолвер лише називає таблицю.

```csharp
[UseAthenaAggregation<Order>]
public Task<IReadOnlyList<AthenaAggregateRow>> GetOrdersAggregate(IResolverContext context, CancellationToken ct)
    => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
```

```graphql
{
  ordersAggregate(
    where: { day: { eq: "2024-01-15" } }                           # рядки до групування
    groupBy: [CUSTOMER]
    having: [{ function: COUNT, gte: 2 }]                          # групи після агрегації
    order: [{ function: SUM, field: AMOUNT, direction: DESC }]
    grouping: ROLLUP
    take: 10
  ) {
    keys { customer }
    count
    sum { amount qty }
    avg { qty }
    max { created }
    countDistinct { day }
    approxDistinct { day }
  }
}
```

```sql
SELECT "customer" AS "k_customer", count(*) AS "count", sum("amount") AS "sum_amount", sum("qty") AS "sum_qty",
       avg("qty") AS "avg_qty", max("created") AS "max_created",
       count(DISTINCT "day") AS "countdistinct_day", approx_distinct("day") AS "approxdistinct_day"
FROM "orders" WHERE "day" = '2024-01-15'
GROUP BY ROLLUP ("customer") HAVING count(*) >= 2 ORDER BY sum("amount") DESC LIMIT 10
```

Згенерована схема для сутності `Order`:

| Елемент | Зміст |
| --- | --- |
| `OrderField` | enum скалярних колонок: `CUSTOMER`, `AMOUNT`, … |
| `OrderAggregate` | `keys`, `count`, `countDistinct`, `approxDistinct`, `sum`, `avg`, `min`, `max` |
| `OrderAggregateKeys` | значення ключів групування; колонка поза `groupBy` дорівнює `null` |
| `sum`, `avg` | лише числові колонки; `sum` цілих — `Long`, `avg` — `Float` |
| `min`, `max` | усі скалярні колонки, тип як у колонки |
| `having` | `{ function, field, eq, neq, gt, gte, lt, lte }`; `field` не потрібне лише для `COUNT` |
| `order` | `{ key }` для ключа групування або `{ function, field }` для агрегата, плюс `direction` |
| `grouping` | `DEFAULT`, `ROLLUP`, `CUBE` |

- Обчислюється лише те, що клієнт вибрав; `having` і `order` можуть посилатися на агрегати, яких
  немає у відповіді.
- Без `groupBy` повертається один рядок із підсумками.
- Сервер зберігає контроль: `context.AthenaAggregation<Order>("orders").Where(o => o.Tenant, tenant)`
  додає предикат, який клієнт не може зняти (C2). Перевірка партицій (C1), ліміт рядків, бюджет
  сканування (X3) і ANTLR-guard діють так само, як для звичайних запитів.
- Складні колонки (`array`, `map`, `row`) в агрегації не беруть участі.
- `AthenaAggregate<TSource, TResult>` з H11 лишається для випадків, коли агрегат має бути
  зафіксований на сервері й клієнт не повинен його змінювати.

## G2. Параметри запиту як аргументи поля

`[UseAthenaArguments]` додає полю аргументи, а `context.AthenaQuery<T>()` застосовує їх сам:

```csharp
[UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.Distinct | AthenaArguments.TimeTravel | AthenaArguments.Sample)]
[UseFiltering]
[UseSorting]
public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");
```

```graphql
{ orders(distinct: true, take: 20, skip: 40) { customer day } }
{ orders(asOf: "2024-01-15T10:30:00Z") { id } }
{ orders(asOfVersion: "4218657654876543210") { id } }
{ orders(sample: 5) { id amount } }
```

| Прапорець | Аргументи | Дія |
| --- | --- | --- |
| `Paging` | `skip: Int`, `take: Int` | `OFFSET` / `LIMIT` |
| `Distinct` | `distinct: Boolean` | `SELECT DISTINCT` по запитаних колонках |
| `TimeTravel` | `asOf: DateTime`, `asOfVersion: Long` | знімок таблиці Iceberg |
| `Sample` | `sample: Float` | `TABLESAMPLE BERNOULLI (n)` |

За замовчуванням увімкнено `Paging | Distinct`. Time travel і вибірку розробник вмикає явно:
вони мають сенс не для кожної таблиці. Аргументи з такими самими іменами, оголошені в резолвері
вручну, теж застосовуються автоматично.

## Посилення безпеки й коректності

### N55. Глобальні фільтри рядків

Предикат (C2) у резолвері легко забути в одному з місць, де читається таблиця. Фільтр рядків
реєструється один раз на тип сутності й застосовується до кожного читання: звичайний запит,
обидва види агрегацій, `totalCount`, сторінки, запити з DataLoader.

```csharp
builder.Services.AddAthenaRowFilter<Event>((filter, services) =>
{
    var tenant = services.GetRequiredService<ITenantAccessor>().TenantId
        ?? throw new GraphQLException("The current user is not assigned to a tenant.");

    filter.Where(e => e.Tenant, tenant);
});
```

Фільтр закритий за замовчуванням: якщо він кидає виняток, запит не виконується. Сервіси
беруться з області дії поточного GraphQL-запиту.

### N56. Авторизація колонок у фільтрах, сортуванні й групуванні

`[Authorize]` на властивості захищає лише її читання. Через `where`, `order` чи `groupBy`
значення забороненої колонки можна вгадати перебором умов. `IAthenaColumnAuthorizer` перевіряє
кожне використання колонки:

```csharp
public sealed class SalaryAuthorizer(IHttpContextAccessor http) : IAthenaColumnAuthorizer
{
    public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
        => property.Name != nameof(Employee.Salary) || http.HttpContext!.User.IsInRole("hr");
}

builder.Services.AddScoped<IAthenaColumnAuthorizer, SalaryAuthorizer>();
```

`usage` — `Select`, `Filter`, `Sort`, `Group` або `Aggregate`. Відмова повертає
`ATHENA_COLUMN_FORBIDDEN`, запит до Athena не надсилається.

### N57. Підписані курсори

З `CursorSigningKey` курсор keyset-пагінації підписується HMAC-SHA256, і підпис прив'язаний до
сортування та фільтра. Курсор, змінений клієнтом або перенесений в інший запит, відхиляється.

```csharp
builder.Services.AddAthenaGateway(o => o.CursorSigningKey = Convert.FromBase64String(configuration["Athena:CursorKey"]!));
```

Ключ має бути однаковим на всіх екземплярах шлюзу. Без ключа курсори лишаються непідписаними.
Вміст курсора не шифрується: значення колонок сортування в ньому можна прочитати.

### N33. Повнота пакетних читань

`RequireComplete()` перетворює мовчазне обрізання на помилку `ATHENA_RESULT_TRUNCATED`: запит бере
на один рядок більше за ліміт і відмовляє, якщо той рядок існує. Обов'язково для DataLoader (H10):

```csharp
await athena.Query<AnimalLog>("logs").WhereIn(l => l.Zone, keys).Take(1000).RequireComplete().ToListAsync(ct);
```

### N34. Ліміт запитів на GraphQL-запит

```csharp
builder.Services.AddAthenaGateway(o => o.MaxQueriesPerRequest = 10);
```

На відміну від бюджету сканування (X3), ліміт діє до виконання: одинадцятий запит Athena в межах
одного GraphQL-запиту не стартує й повертає `ATHENA_QUERY_LIMIT_EXCEEDED`.

### N180. Обмежена черга шлюзу

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.MaxQueuedQueries = 50;                      // більше — одразу відмова
    o.QueueTimeout = TimeSpan.FromSeconds(10);    // довше не чекаємо
});
```

Коли всі `MaxConcurrentQueries` зайняті, нові запити чекають. Без меж черга росте разом з
навантаженням; з межами зайві запити одразу отримують `ATHENA_BUSY`.

### N2. Зупинка запитів при зупинці хоста

`AthenaQueryRunner` пам'ятає запущені запити й при звільненні (`DisposeAsync`, його викликає
контейнер під час зупинки застосунку) надсилає їм `StopQueryExecution`. Запити, що виконувалися
під час деплою, більше не догорають за ваш рахунок.

### N1, N116. Виправлені дефекти

- **Рядок заголовка.** Перший рядок результату відкидається за типом запиту, який повідомляє Athena
  (`StatementType`), а не за збігом з іменами колонок. Рядок даних, що випадково дорівнює іменам
  колонок, більше не губиться.
- **Точність часу.** Значення часу передаються літералом `TIMESTAMP '2024-01-15 10:30:00.123456 UTC'`
  з усіма дробовими цифрами замість `from_iso8601_timestamp(...)` з мілісекундами. Це прибирає
  дублювання й пропуск рядків на межі сторінок курсорної пагінації для колонок `timestamp(6)`.

## X18 / N152 / N153. Декларативні зв'язки

Зв'язок оголошується атрибутом на властивості — без ручного DataLoader і резолвера (H10):

```csharp
public class Zone
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public string? KeeperId { get; set; }

    [AthenaRelation("logs", nameof(Id), nameof(AnimalLog.Zone))]     // один до багатьох
    [UseFiltering]
    [UseSorting]
    public List<AnimalLog> Logs { get; set; } = [];

    [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id))] // багато до одного
    public Keeper? Keeper { get; set; }
}
```

Аргументи атрибута: таблиця дочірньої сутності, властивість-ключ батьківської сутності,
властивість-ключ дочірньої. Тип властивості визначає кратність: колекція — «до багатьох»,
одиничний тип — «до одного».

```graphql
{ zones { name logs(where: { species: { neq: "x" } }, order: [{ id: ASC }]) { id species } keeper { name } } }
```

```sql
SELECT "name", "id", "keeperid" FROM "zones" LIMIT 100
SELECT "id", "species", "zone" FROM "logs" WHERE "species" <> 'x' AND "zone" IN ('A', 'B') ORDER BY "id" ASC LIMIT 1001
SELECT "name", "id" FROM "keepers" WHERE "id" IN ('k-1') LIMIT 1001
```

- На кожний зв'язок іде один запит на всю сторінку батьківських рядків, скільки б їх не було.
- Дочірній запит керується клієнтом так само, як звичайний: вибираються лише запитані колонки
  (плюс ключ зв'язку), діють `where` і `order` поля зв'язку.
- З батьківської таблиці для зв'язку читається лише його ключ, а не всі колонки.
- Діють глобальні фільтри рядків (N55), авторизація колонок (N56), перевірка партицій (C1) і
  бюджети (X3, N34). Якщо дочірня таблиця партиціонована, а ключ зв'язку — не партиція, клієнт має
  додати фільтр по партиції в `where` зв'язку, або зв'язок оголошується з `AllowFullScan = true`.
- Пакетний запит читає не більше `MaxLimit` дочірніх рядків і повертає `ATHENA_RESULT_TRUNCATED`,
  якщо їх більше (N33), — мовчазного обрізання немає. Обмеження «не більше N на кожного батька»
  поки не підтримується.
- Властивість зі зв'язком не є колонкою: вона не вибирається з батьківської таблиці. Фільтр
  батьківських рядків за дочірніми (`zones(where: { logs: { some: … } })`) — пункт X4a.
