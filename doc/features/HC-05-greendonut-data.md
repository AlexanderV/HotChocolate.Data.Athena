# HC-05. Інтеграція з `GreenDonut.Data`: `QueryContext<T>`, `PagingArguments`, `Page<T>`

| | |
| --- | --- |
| Область | Hot Chocolate |
| Стан | реалізовано; перевірено на Trino 435 (збіг з власним фільтром бібліотеки на 16 видах `where`); на живій Athena не запускалося |
| Хто керує | сервер: він вирішує, чи читає поле через `QueryContext`; клієнт керує аргументами поля (`where`, `order`, `first`, `after`), з яких Hot Chocolate збирає контекст |

## Призначення

Hot Chocolate 16 збирає з поля, що просить рядки, три речі й дає їх резолверу параметрами: `QueryContext<T>` (які властивості вибрано, яка умова в `where`, який порядок в `order`), `PagingArguments` (`first`, `after`, `last`, `before`) і `Page<T>` як результат. Для `DataLoader` це єдиний спосіб прочитати рядки так, як хоче поле: завантажувач працює пізніше й поза полем, самих аргументів не бачить. Без цього завантажувач читає всі колонки таблиці, а Athena бере гроші за прочитане (колонки, які ніхто не просив, теж).

Бібліотека вміє застосувати `QueryContext<T>` до свого запиту й прочитати `Page<T>` із курсорами; обидва методи на `AthenaPrestoExecutable<T>`, тож працюють і з `context.AthenaQuery<T>(...)`, і з `IAthenaQueryFactory.Query<T>(...)` у `DataLoader`.

## Використання

### Поле зі сторінкою

```csharp
public class Query
{
    [UsePaging]
    [UseFiltering]
    [UseSorting]
    public Task<Connection<Log>> GetLogs(
        QueryContext<Log> query,
        PagingArguments paging,
        IAthenaQueryFactory factory,
        CancellationToken cancellationToken)
        => factory.Query<Log>("db.logs")
            .With(query)
            .ToPageAsync(paging, cancellationToken)
            .ToConnectionAsync();
}

builder.Services
    .AddGraphQLServer()
    .AddQueryType<Query>()
    .AddAthenaFiltering()
    .AddSorting()
    .AddPagingArguments();
```

```graphql
{ logs(first: 2, where: { size: { gt: 1 } }, order: [{ size: DESC }]) { nodes { id } pageInfo { hasNextPage endCursor } } }
```

```sql
SELECT "id", "size" FROM "db"."logs" WHERE "size" > 1 ORDER BY "size" DESC, "id" ASC LIMIT 3
```

Читається `id` (його просили) і `size` (за ним впорядковано: з нього будується курсор), а решта колонок таблиці не читається. Рядків на один більше за сторінку: так видно, чи є наступна. `endCursor`, який отримав клієнт, повертається як `after`, і наступна сторінка додає до `WHERE` умову ключа за значеннями останнього рядка (`size` і `id`) при тому самому `ORDER BY`.

- `AddPagingArguments()` — реєстрація Hot Chocolate: без неї `PagingArguments` стає аргументом GraphQL. `QueryContext<T>` реєструвати не треба.
- Поле повертає `Connection<T>` через `.ToConnectionAsync()` Hot Chocolate. Повернути `PageConnection<T>` (неявне перетворення з `Page<T>`) із цією схемою не вдалося: `pageInfo` не читається, бо тип `PageInfo<T>` не збігається з тим, що очікує тип сторінки (перевірено).

### DataLoader

`DataLoader` отримує контекст поля методом `With(queryContext)`, а під час вибірки забирає його з `DataLoaderFetchContext`:

```csharp
public class LogLoader(IAthenaQueryFactory factory, IBatchScheduler scheduler, DataLoaderOptions options)
    : DataLoaderBase<string, Log>(scheduler, options)
{
    protected override async ValueTask FetchAsync(
        IReadOnlyList<string> keys,
        Memory<Result<Log>> results,
        DataLoaderFetchContext<Log> context,
        CancellationToken cancellationToken)
    {
        var rows = await factory.Query<Log>("db.logs")
            .WhereIn(l => l.Id, keys)
            .With(context.GetQueryContext())
            .Include(l => l.Id)               // ключ, за яким завантажувач розкладає рядки: потрібен, хоч би що вибрало поле
            .ToListAsync(cancellationToken);

        var byId = rows.ToDictionary(l => l.Id);

        for (var i = 0; i < keys.Count; i++)
        {
            results.Span[i] = byId.TryGetValue(keys[i], out var row) ? row : null!;
        }
    }
}

public class Query
{
    public Task<Log?> GetLog(string id, QueryContext<Log> query, LogLoader loader, CancellationToken cancellationToken)
        => loader.With(query).LoadAsync(id, cancellationToken);
}

builder.Services.AddGraphQLServer().AddQueryType<Query>().AddDataLoader<LogLoader>();
```

```graphql
{ log(id: "a") { id size } }
```

```sql
SELECT "id", "size" FROM "db"."logs" WHERE "id" IN ('a') LIMIT 100
```

Готовий завантажувач за ключем — `context.AthenaByKeyAsync<T>(table, key)` ([HC-08](HC-08-by-key-batching.md)); власний пишеться за цими ланками, а сторінки на кожного батька — [HC-06](HC-06-nested-connections.md): вони читаються власним запитом із вікном, а не через `DataLoader`. Тут лише з'єднувальні ланки, за якими такий завантажувач пишеться.

### Що робить `With(QueryContext<T>)`

| Частина контексту | Що відбувається в запиті | Чого не дозволено |
| --- | --- | --- |
| `Selector` | колонки звужуються до властивостей, які названо. `Include(...)` додає потрібне завантажувачу. Колонки, що не є колонками сутності (зріз масиву, обчислюване), лишаються. Сутність з підтипами ([GQL-10](GQL-10-interfaces-and-unions.md)) читає дискримінатор у будь-якому разі. Селектор без властивостей (`x => x`) нічого не міняє; з `x => new T()` читається одна колонка | колонку, яку користувачеві не можна читати ([SEC-04](SEC-04-column-authorization.md)), селектор не додає: властивість лишається зі значенням за замовчуванням |
| `Predicate` | умова `where`. Це умова клієнта, не сервера: перевіряється право фільтрувати за колонкою, замаскована колонка порівнюється так, як її бачить користувач ([SEC-10](SEC-10-column-masking.md)), діють межі складності фільтра ([SEC-05](SEC-05-filter-complexity-limits.md)), умова рахується для перевірки партицій ([COST-02](COST-02-partition-filter-guard.md)), а типова умова сервера ([GQL-13](GQL-13-default-filter.md)) поступається колонці, яку названо в умові | умову, яку не можна виразити в SQL, зокрема на пов'язаній таблиці (`some` / `all` / `none`), не перекладено: вона дає `NotSupportedException`, як і в серверного `Where` |
| `Sorting` | порядок клієнта: замінює той, що клієнт уже дав. Порядок сервера ([GQL-16](GQL-16-server-sort-order.md)) діє, як завжди: примусовий стоїть першим, типовий замінює порожній. Колонку впорядкування користувач повинен мати право впорядковувати за нею, замаскована колонка впорядковується за маскою | порядок за колонкою пов'язаного рядка |

`null` і `QueryContext<T>.Empty` нічого не міняють.

### `ToPageAsync(PagingArguments)`

Читає сторінку з курсором за ключем ([GQL-05](GQL-05-cursor-paging.md)) і дає `Page<T>`: `Items`, `HasNextPage`, `HasPreviousPage`, `TotalCount` (лише з `IncludeTotalCount`), `CreateCursor(entry)`. Рядки впорядковує запит, а далі ключ сутності (властивість з `[AthenaKey]` або `Id`). Курсор той самий, що й у `ToConnectionAsync`: чинний для порядку й умови, для яких створений, і підписаний, якщо задано `CursorSigningKey` ([SEC-08](SEC-08-signed-cursors.md)). `last` / `before` читають сторінку з кінця й розвертають.

## Особливості й обмеження

- **Захист застосовано до умови клієнта, а не до всієї політики поля.** Не діють: перемикачі операторів під час виконання (`AthenaOptions.FilterOperators` шарів сутності, поля, користувача); оператор, якого сервер не лишив у схемі (`AddAthenaFiltering(disabledOperators: …)`), клієнт і так не пошле. Не діє `NegationMatchesNull`: `neq` і `nin` в умові, як у серверного `Where`, не збігаються з `NULL`, навіть коли опцію ввімкнено. Політика аргументів клієнта ([SRC-26](SRC-26-client-argument-policy.md)) теж лежить на самому полі, а не на завантажувачі.
- **Межі складності лічать за виразом.** Умова — порівняння, пошук тексту, список; ланцюжок `&&` — один рівень, його перший, верхній, рівнем не вважається, як поля поруч у `where` клієнта; `||` усередині — перший рівень, `&&` усередині нього — другий. Лічба може відрізнятися від лічби `where` на одиницю-дві, межі ті самі.
- **Підписаний курсор прив'язаний до порядку й умови.** З `CursorSigningKey` сторінка з іншою умовою чи порядком відхиляє курсор, як і в `ToConnectionAsync`; без ключа курсор тільки читається.
- **`PagingArguments.EnableRelativeCursors` не підтримано.** Відносні курсори потребують номера сторінки, а сторінки Athena йдуть за ключем останнього рядка: з `EnableRelativeCursors` метод кидає `NotSupportedException`. `NullOrdering` ігнорується: де стоїть `NULL`, каже порядок ([GQL-15](GQL-15-null-placement.md)).
- **Обмежений підрахунок.** Якщо `MaxTotalCount` обрізав кількість ([COST-14](COST-14-capped-total-count.md)), `Page<T>.TotalCount` дорівнює межі, і сторінка цього не позначає (тип сторінки Hot Chocolate не має ознаки обрізання).
- **Відкладений підрахунок (`@defer`) не діє:** `totalCount` читається разом зі сторінкою.
- **Аналіз вартості.** Поле, що повертає `Connection<T>`, `AddAthenaCostWeights` за таблицею не впізнає: воно шукає `[AthenaTable]` у сутності лише для полів, що повертають `IExecutable<T>` ([HC-04](HC-04-cost-weights.md)). Вагу такого поля задайте за назвою, `Field("Query.logs", 200)`.
- **Не перевірено.** Інтерфейси й union з `QueryContext` (вибір колонок підтипів); сторінка зі зв'язками в селекторі (вкладені властивості-зв'язки селектор бачить, але колонок для них не додає: їх читають свої завантажувачі, [SRC-01](SRC-01-relations-with-dataloader.md)). На живій Athena `ToPageAsync` не запускався.

## Пов'язані пункти

- [GQL-04](GQL-04-offset-paging.md), [GQL-05](GQL-05-cursor-paging.md) — сторінки зі зсувом і курсорні, з яких складено `ToPageAsync`
- [HC-03](HC-03-athena-defaults.md) — `UseAthena` і `AddAthenaDefaults()`: поля, що читають свій контекст самі
- [SEC-04](SEC-04-column-authorization.md), [SEC-05](SEC-05-filter-complexity-limits.md), [SEC-09](SEC-09-server-predicate-expressions.md) — що діє на колонки, межі фільтра й перекладені вирази
- [SRC-01](SRC-01-relations-with-dataloader.md), [SRC-03](SRC-03-rows-per-parent.md) — зв'язки через DataLoader і рядки на батька
- [HC-06](HC-06-nested-connections.md) — сторінка на кожного батька
- [HC-08](HC-08-by-key-batching.md) — готове пакетування запису за ключем
- [MIX-08](MIX-08-nested-sort-cursors.md) — Курсорні сторінки за полем рядка: DataLoader-сторінки з `SortDefinition` за полем рядка
- [FLT-20](FLT-20-ignore-case-sorting.md) — Значення `*_IGNORE_CASE` і GQL-15 на полі з `QueryContext<T>` не працюють: `SortDefinition` знає лише напрям
