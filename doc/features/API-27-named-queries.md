# API-27. Збережені запити Athena (named queries) як поля GraphQL

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано; перевірено модульними тестами на підставному клієнті AWS, на живій Athena не перевірено |
| Хто керує | сервер — які named queries шлюз виконує, що їхній текст може читати, який текст затверджено, скільки його тримати в пам'яті (`AddAthenaNamedQuery`, `AthenaOptions.NamedQueries`); клієнт — вибір полів, `where`, `order`, сторінки поверх тексту, як над таблицею; назвати чи перелічити named query клієнт не може |

## Призначення

Athena зберігає запити під іменем: named queries (збережені запити консолі). Корисно виконувати готовий звіт, який команда аналітиків веде в консолі Athena, як поле GraphQL, не копіюючи його текст у код. Але текст named query пише той, хто має право редагувати його в акаунті, а не розробник шлюзу: змінивши його, цей хтось змінює те, що шлюз виконає від імені застосунку. Тому пункт складений довкола безпеки. Сервер сам називає named queries, які шлюз виконує (жодного «усе, що є в акаунті»). Для кожного він каже, що текст може читати, і за потреби затверджує конкретний текст хешем. Текст проходить той самий guard «один `SELECT`», що й будь-який запит шлюзу, і стає джерелом запиту, як у [SRC-11](SRC-11-select-as-source.md): усе, що шлюз робить із таблицею, він робить і з таким джерелом.

## Використання

```csharp
builder.Services.AddAthenaGateway(o => o.WorkGroup = "analytics");

builder.Services
    .AddGraphQLServer()
    .AddQueryType(d => d.Name(OperationTypeNames.Query))
    .AddFiltering()
    .AddSorting()
    // поле monthlyReport: рядки named query "monthly-report" як MonthlyReport
    .AddAthenaNamedQuery<MonthlyReport>("monthlyReport", "monthly-report", q =>
    {
        q.Id = "9b5f2c1e-0000-0000-0000-000000000000";   // один виклик GetNamedQuery; без Id шукається за іменем у workgroup
        q.Tables.Add("sales.orders");                      // що текст має право читати
        q.Tables.Add("sales.visits");
        q.Sha256.Add("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");   // необов'язково: хеш тексту, який переглянули
    });
```

```graphql
{ monthlyReport(where: { visits: { gt: 1 } }, order: [{ visits: DESC }], take: 10) { id visits } }
```

```sql
SELECT "id", "visits" FROM (SELECT o.id AS id, count(*) AS visits FROM sales.orders o JOIN sales.visits v ON v.order_id = o.id GROUP BY o.id) WHERE "visits" > 1 ORDER BY "visits" DESC LIMIT 10
```

Оголошення можна прочитати з конфігурації (`Athena:NamedQueries:<ім'я>`), або додати без поля:

```json
{ "Athena": { "NamedQueryCacheTime": "00:05:00", "NamedQueries": { "monthly-report": { "Id": "9b5f2c1e-…", "WorkGroup": "analytics", "Tables": ["sales.orders", "sales.visits"], "Sha256": ["ba7816bf…"], "CacheTime": "00:01:00" } } } }
```

```csharp
builder.Services.AddAthenaNamedQuery("monthly-report", q => q.Tables.AddRange(["sales.orders", "sales.visits"]));
```

У власному резолвері, або там, де немає контексту запиту:

```csharp
// резолвер: ті самі правила, що й для поля, і запис відмови в аудит
public Task<AthenaPrestoExecutable<MonthlyReport>> GetReport(IResolverContext context, CancellationToken ct)
    => context.AthenaNamedQueryAsync<MonthlyReport>("monthly-report", ct);

// без контексту
var text = await namedQueries.GetAsync("monthly-report", ct);          // IAthenaNamedQueries
var rows = await factory.Sql<MonthlyReport>(text.Sql).Where(r => r.Visits > 1).ToListAsync(ct);
```

Поле повертає список (`[T!]!`) або, з `configure: o => o.Kind = AthenaFieldKind.Page` чи `Connection`, сторінку з `totalCount` (рахується як `SELECT count(*) FROM (текст)`) чи з'єднання з курсорами (потрібен ключ сутності, [GQL-09](GQL-09-entity-key.md)). Поле потрапляє в тип з іменем `Query`: так назвіть кореневий тип (`d.Name(OperationTypeNames.Query)` або `[GraphQLName("Query")]`), інакше старт зупиняється з поясненням.

| Що | Хто | Як |
| --- | --- | --- |
| які named queries шлюз виконує | сервер | оголошення `AddAthenaNamedQuery`: `Id` або `Name`; інших шлюз не читає |
| що текст може читати | сервер | `Tables`; без `Tables` потрібен `Sha256` (інакше старт зупиняється) |
| який текст затверджено | сервер | `Sha256`: хеші тексту; чужий текст не виконується |
| як довго тримати текст | сервер | `NamedQueryCacheTime` (5 хвилин), `CacheTime` оголошення |
| поля, умови, порядок, сторінки | клієнт | ті самі `where`, `order`, `skip`, `take`, що й над таблицею |
| яку named query виконати | сервер | поле прив'язане до оголошення; аргумента з іменем немає |

## Які перевірки діють над текстом, а які ні

| Перевірка | Над текстом | Як |
| --- | --- | --- |
| один запит ([SEC-01](SEC-01-sql-injection-protection.md)) | діє | той самий розбір: `DROP`, `INSERT`, `CREATE TABLE AS`, `EXPLAIN`, `UNLOAD`, дві інструкції, текст, що закриває дужку чи коментує хвіст, відхиляються з `ATHENA_INVALID_SQL` до звернення до Athena; кінцева `;` відкидається |
| `?` у тексті | відхиляється | `WHERE x = ?`, `LIMIT ?`, `OFFSET ?`: шлюз не підставляє значень у named query, а `?` у тексті зсунув би нумерацію параметрів виконання ([API-03](API-03-execution-parameters.md)) |
| таблиці тексту | діє список оголошення | будь-яка таблиця поза `Tables` (також у підзапиті й `JOIN`) і будь-яка табличова функція відхиляються; імена порівнюються як у тексті, регістр і лапки не мають значення, `WITH`-ім'я не таблиця |
| `AllowedTables` ([SEC-11](SEC-11-sql-source-check.md)) | не діє на таблиці тексту | таблиці запиту розробника пускає перевірка джерел ([SRC-11](SRC-11-select-as-source.md)); для named query їх обмежує `Tables` оголошення, а для затвердженого тексту без `Tables` — сам хеш |
| `DeniedFunctions`, `AllowedFunctions` ([SEC-11](SEC-11-sql-source-check.md)) | діє | функції тексту перевіряються як функції будь-якого запиту |
| права, маски, умови рядків сутності ([SEC-04](SEC-04-column-authorization.md), [SEC-10](SEC-10-column-masking.md), [SEC-03](SEC-03-row-filters.md)) | діє | над текстом, за іменами колонок, які він повертає |
| перевірка партицій ([COST-02](COST-02-partition-filter-guard.md)) | діє для сутності | умова клієнта поверх тексту; колонка партиції має бути в списку вибірки тексту ([SRC-11](SRC-11-select-as-source.md)); партиції таблиць усередині тексту шлюз не бачить, бо сутності для них немає |
| ліміти рядків, кількість запитів, бюджет і квота сканування, черга, кеш, аудит | діє | запит над named query — звичайний запит шлюзу |
| часова подорож, вибірка, умова за пов'язаною таблицею | не діє | як і для `SELECT` у [SRC-11](SRC-11-select-as-source.md) |
| вартість тексту | не діє | шлюз не знає, скільки читає текст: оцінка береться з налаштувань сутності, а за вартість відповідає той, хто затверджує текст |

## Особливості й обмеження

- **Виконується лише оголошене.** Шлюз не читає named query, якого немає в `AthenaOptions.NamedQueries`: `IAthenaNamedQueries.GetAsync` з невідомим іменем — `InvalidOperationException` без жодного виклику Athena. Поле не має аргумента з іменем named query, тож клієнт не вибирає чужий.
- **`ListNamedQueries` як поле клієнту не віддається.** Перелік named queries акаунта — це імена й ідентифікатори всіх збережених запитів, а їхні назви часто розповідають про бізнес. Тому жодного поля зі списком немає, а `ListNamedQueries` шлюз викликає лише всередині пошуку за іменем (див. нижче). Якщо такий перелік застосунку потрібен, він пише його сам через клієнта AWS.
- **`Id` чи `Name`.** З `Id` — один виклик `GetNamedQuery`; named query, видалений і створений знову, має інший `Id`, тож оголошення тоді не знаходить нічого. Athena не вміє шукати за іменем, тож з `Name` (або без `Id` й `Name`: тоді іменем є ключ оголошення) шлюз читає всі сторінки `ListNamedQueries` workgroup (по 50) і описує їх через `BatchGetNamedQuery`; це дорожче, а імена Athena не унікальні. Дві named queries з одним іменем — `ATHENA_NAMED_QUERY_NOT_FOUND`: шлюз не вгадує, яку виконати, і радить оголосити `Id`. Імена точні: `Monthly` не `monthly`. Для надійності вказуйте `Id`.
- **Workgroup.** Шлюз виконує запит у своєму workgroup (`AthenaOptions.WorkGroup` чи клас пріоритету, [PERF-14](PERF-14-priority-classes.md)), а не в тому, де named query збережений: його бюджети, результат, права — шлюзові. Workgroup named query лише звіряється: оголошення каже `WorkGroup` (інакше береться `AthenaOptions.WorkGroup`), у ньому шукається `Name`, а named query, який Athena віддає з іншого workgroup, відхиляється як не знайдений. Без workgroup у жодному місці перевірки немає, і для пошуку за іменем береться `primary`. Якщо Athena не повернула workgroup у відповіді, звірка пропускається.
- **База даних.** `Database` named query ігнорується: таблиці без бази текст читає в базі шлюзу (`AthenaOptions.Database`). Список `Tables` порівнюється з іменами в тексті як написано.
- **Затверджений текст.** `Sha256` — SHA-256 тексту точно як зберігає Athena (UTF-8, з коментарями, пробілами й завершальним переносом рядка; `AthenaNamedQueryText.Sha256Of` дає його малими шістнадцятковими). Текст з іншим хешем не виконується: `ATHENA_NAMED_QUERY_CHANGED`, поки сервер не затвердить новий. Хешів може бути кілька, щоб старий текст працював, поки розгортається новий; регістр цифр не важливий. Затверджений текст усе одно проходить guard, перевірку `?` і `Tables`, якщо вони вказані.
- **Без `Sha256` текст змінюється з боку Athena.** Тому `Tables` обов'язковий: старт зупиняється, якщо оголошення не каже ні `Tables`, ні `Sha256`. Зміну тексту шлюз помічає при наступному читанні й пише в журнал `Warning` із хешами; нової події чи метрики немає.
- **Пам'ять.** Прочитаний текст і відмова тримаються `CacheTime` оголошення чи `NamedQueryCacheTime` (5 хвилин); нуль читає з Athena на кожен запит і нічого не зберігає. Той, хто може редагувати named query, змінює виконуване за цей час, якщо текст не затверджено. Одночасні запити діляться одним читанням, а скасування одного не зупиняє читання для інших. Збій виклику (не відповідь) у пам'ять не потрапляє, наступний запит питає знову. Ключ пам'яті — оголошення й принципал ([TEN-01](TEN-01-client-per-principal.md)): текст читає клієнт принципала.
- **Помилки клієнту загальні.** `ATHENA_NAMED_QUERY_NOT_FOUND` («The named query "x" was not found.»), `ATHENA_NAMED_QUERY_CHANGED`, `ATHENA_INVALID_SQL` (не один запит, `?`, чужа таблиця), з розширенням `namedQuery` — іменем оголошення. Що сказав розбирач, яка таблиця чужа, який хеш, у якому workgroup named query — лише з `IncludeErrorDetails` і в журналі (`Warning`); без нього клієнт цього не бачить. Збій виклику API — `ATHENA_REQUEST_FAILED`, тротлінг, що не вщухає, — `ATHENA_THROTTLED`.
- **Виклики API — як усі інші.** `GetNamedQuery`, `ListNamedQueries`, `BatchGetNamedQuery` рахуються як `Other` ([API-25](API-25-api-rate-limit.md): чекають свого місця під `ApiRateLimits.Other`, подія й метрика `athena.api.rate_limited` з `call=other`), проходять через `IAthenaCallPolicy`, якщо застосунок його зареєстрував ([PERF-15](PERF-15-resilience-policy.md)), і повторюються при тротлінгу з подією `ApiThrottled` ([PERF-01](PERF-01-throttling-and-retries.md)). Ролі потрібні права IAM `athena:GetNamedQuery`, `athena:ListNamedQueries` (для пошуку за іменем) і `athena:BatchGetNamedQuery`.
- **Відмова записується в аудит.** Named query, відхилений ще до запиту (не знайдений, змінений, не один запит), лишає запис відмови ([OBS-13](OBS-13-audit-of-refusals.md)) з полем `Query.<поле>` і таблицею `named query "<ім'я>"`, без SQL. Запит, що виконався, пишеться як будь-який.
- **Перевіряється під час старту:** `Name` і `Id` разом, порожні `Name`, `Id`, `WorkGroup` і назви таблиць, назва таблиці, яку не розібрати, хеш не з 64 шістнадцяткових цифр, від'ємні `CacheTime` і `NamedQueryCacheTime`, оголошення без `Tables` і без `Sha256`. Ім'я поля має бути іменем GraphQL, а для з'єднання сутність має мати ключ.
- **Нічого не змінюється без оголошення.** Без `AddAthenaNamedQuery` шлюз named queries не читає, `IAthenaNamedQueries` не реєструється, `NamedQueries` порожній. Нових метрик чи подій немає.
- **Не зроблено: нетипізовані рядки.** Рядки named query читаються лише як сутність `T`. Описати колонки тексту без класу нічим (каталог їх не знає), а нетипізований результат обійшов би права, маски й типи колонок ([HC-10](HC-10-untyped-rows.md) читає таблицю з каталогу).
- **Не зроблено: підстановка значень.** Named query Athena не має параметрів; шлюз їх не вигадує, текст з `?` відхиляється. Значення у тексті сервер може підставити, лише написавши запит у коді ([SRC-11](SRC-11-select-as-source.md)).
- **Не перевірено на живій Athena.** Що `GetNamedQuery` для невідомого `Id` кидає `InvalidRequestException` (на цьому тримається «не знайдений»; інший збій — `ATHENA_REQUEST_FAILED`), що відповідь містить `WorkGroup`, що `BatchGetNamedQuery` описує всі id сторінки без `UnprocessedNamedQueryIds` і як текст зберігається в консолі (з завершальним `;` чи переносом, від чого залежить хеш), які квоти мають ці три виклики. Усе це перевірено лише на підставному клієнті AWS.
- **Перевірено модульними тестами** (103 випадки, `NamedQueryTests`, підставний `IAmazonAthena`; на 60 навмисних поломках правил, хешу й пам'яті, таблиць, `?` і `;`, виклику API та перевірок оголошення кожну ловить тест): пошук за `Id` й за іменем зі сторінками, незбіг регістру, неоднозначність, відсутній named query, workgroup і база, guard (не один запит, коментарі, `;`, `?`), чужі таблиці й табличні функції, затверджений текст (кілька хешів, регістр, зміна пробілу), пам'ять (строк, нуль, межа, відмова, збій, одночасні запити, принципали), виклики API (тип `Other`, політика, обмежувач, тротлінг), права, маски, фільтр рядків, партиції, ліміти, бюджет і кеш запиту над текстом, аудит відмов, схема (аргументи, сторінка, з'єднання, відсутність поля зі списком), оголошення (конфігурація, перевірка під час старту).

## Пов'язані пункти

- [SRC-11](SRC-11-select-as-source.md) — Довільний `SELECT` як джерело: на ньому тримається запит над текстом named query
- [SEC-01](SEC-01-sql-injection-protection.md) — Захист від SQL-ін'єкції: guard «один `SELECT`»
- [SEC-11](SEC-11-sql-source-check.md) — Що може читати й викликати згенерований SQL
- [API-25](API-25-api-rate-limit.md) — Виклики named queries входять у вид `Other`
- [PERF-15](PERF-15-resilience-policy.md) — Ці виклики проходять через політику застосунку
- [API-14](API-14-workgroup-per-query.md) — Workgroup запиту
- [TEN-01](TEN-01-client-per-principal.md) — Текст читає клієнт принципала
- [OBS-13](OBS-13-audit-of-refusals.md) — Відмова named query в аудиті

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
