# TYPE-13. Тип `ipaddress` як `IPAddress`

| | |
| --- | --- |
| Область | Типи даних і мапінг |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | бібліотека — автоматично за типом властивості `IPAddress` / `IPAddress?`; клієнт бачить скаляр `IpAddress` і його фільтр; сервер вибирає, як читати текстову колонку з адресами (`[AthenaColumn(TryCast = true)]` або `AthenaIpAddressTextConverter`), і керує `InvalidValueHandling` для значень, які не читаються ([BUG-05](BUG-05-invalid-values.md)) |

## Призначення

Адреса IPv4 або IPv6 — це `ipaddress` у Trino й Athena. Раніше для властивості `IPAddress` скаляра не було: за кодом читання вона йшла як складний тип, тобто запитом `CAST("колонка" AS JSON)`, а на Trino 435 такого перетворення немає (`Cannot cast ipaddress to json`). Тепер `IPAddress` — звичайний скаляр: читається з тексту рушія, пишеться в умовах літералом `IPADDRESS '…'`, сортується, гортається курсором, групується й дає `min` / `max`.

Документація Athena (сторінка Data types, перевірена 2026-12-23) називає `IPADDRESS` лише серед типів запитів DML, а в стовпці DDL стоїть «Not available»: колонкою таблиці Glue такий тип бути не може. На Athena адреса з'являється як результат виразу, найчастіше `TRY_CAST("client_ip" AS ipaddress)` над текстовою колонкою: це робить `[AthenaColumn(TryCast = true)]`. Колонки `ipaddress` у таблицях пам'яті Trino потрібні лише для тестів, тож усе тут перевірено на них.

## Використання

```csharp
public class Lease
{
    public string Id { get; set; } = "";
    public IPAddress? Ip { get; set; }                  // ipaddress у таблиці Trino або результат виразу
    public List<IPAddress?>? Hops { get; set; }

    [AthenaColumn("client_ip", TryCast = true)]         // текстова колонка, яку рушій перетворює на ipaddress
    public IPAddress? Client { get; set; }
}

context.AthenaQuery<Lease>("leases").Where(l => l.Ip == IPAddress.Parse("10.0.0.1"));
```

```graphql
{ leases(where: { ip: { gte: "10.0.0.0" } }, order: [{ ip: DESC_NULLS_FIRST }]) { id ip hops } }
```

```json
{ "data": { "leases": [{ "id": "l-2", "ip": "2001:db8::1", "hops": ["10.0.0.2", null] }] } }
```

```sql
SELECT "id", "ip", CAST(transform("hops", x0 -> CAST(x0 AS varchar)) AS JSON) AS "hops" FROM "leases" WHERE "ip" >= IPADDRESS '10.0.0.0' ORDER BY "ip" DESC NULLS FIRST LIMIT 100
```

## Особливості й обмеження

- **Що читається.** `ipaddress` у `IPAddress` і `IPAddress?`, а також у `List<IPAddress?>`, `Dictionary<string, IPAddress?>` і в полях `row`: вкладена адреса перед `JSON` перетворюється на текст (`CAST(transform("hops", x0 -> CAST(x0 AS varchar)) AS JSON)`, `transform_values` для map, `CAST("route"."next" AS varchar)` для поля row), бо сама адреса в `JSON` не перетворюється (Trino 435: `Cannot cast array(ipaddress) to json`).
- **Текст рушія.** Рушій тримає адресу у 16 байтах, IPv4 — як `::ffff:a.b.c.d`, а друкує IPv4 крапками (`192.168.0.1`), решту — стиснено в нижньому регістрі (`2001:db8::1`). Адреса `::ffff:1.2.3.4` друкується як `1.2.3.4`, тож у `IPAddress` вона повертається як IPv4 (перевірено на Trino); ці два записи рушій вважає однією адресою.
- **Читання строге.** Читання приймає тільки те, що читає й рушій: чотири десяткові числа 0–255 без ведучих нулів, IPv6 у будь-якій формі (великі й малі літери, `::`, IPv4-хвіст). Не читаються `1`, `1.2.3`, `1.2.3.04`, пробіли, `1.2.3.4/24`, `1.2.3.4:80`, дужки, префікс, зона (`fe80::1%2`) і число `2130706433`, хоча .NET частину з цього прийняв би. Рушій теж відхиляє `1`, `1.2.3`, `1.2.3.04`, ` 1.2.3.4` і `1.2.3.4/24` (`Cannot cast value to IPADDRESS`, перевірено на Trino); решту форм відхиляє лише бібліотека. Зону рушій у літералі приймає й відкидає, а друкує завжди без неї, тож читання зони не потребує.
- **Значення, які не читаються** ([BUG-05](BUG-05-invalid-values.md)): помилка `ATHENA_INVALID_VALUE` з ім'ям колонки й номером рядка, без самого тексту (`The value of `ip` in row 1 cannot be read as IPAddress. The column is ipaddress in Athena.`); з `InvalidValueHandling.UseNull` таке значення стає `null`, кожна заміна додає одиницю до лічильника `athena.values.replaced`. Текст, який не адреса, в елементі масиву, map чи поля row дає ту саму помилку з назвою місця.
- **Літерал** — `IPADDRESS '10.0.0.1'`, `IPADDRESS '2001:db8::1'`; збирається з `IPAddress`, а не з тексту клієнта ([SEC-01](SEC-01-sql-injection-protection.md)), у канонічній формі. Зона IPv6 (`fe80::1%7`) не пишеться: рушій її відкидає, і Trino дає ту саму адресу `fe80::1` (перевірено). Літерал, який пише бібліотека, рушій читає назад тією самою адресою (дев'ять адрес від `0.0.0.0` до `ffff:…:ffff` перевірено на Trino). Текст із адресою не порівнюється: `ipaddress = '10.0.0.1'` рушій відхиляє (`Cannot apply operator: ipaddress = varchar`), тому літерал завжди типізований.
- **Скаляр GraphQL** — `IpAddress`: рядок. Вхід такий самий строгий, як читання; число, булеве значення, масив, текст не за формою й адреса із зоною чи префіксом скаляр відхиляє, запит до Athena не йде. У відповіді адреса має канонічний вигляд (`2001:0db8:0:0:0:0:0:1` стає `2001:db8::1`), зона не повертається.
- **Фільтр** — `IpAddressOperationFilterInput`: `eq`, `neq`, `gt`, `ngt`, `gte`, `ngte`, `lt`, `nlt`, `lte`, `nlte`, `in`, `nin`, `eq: null` і нуль-безпечні `neqOrNull` / `ninOrNull` ([FLT-01](FLT-01-scalar-filters.md), [FLT-07](FLT-07-null-safe-negation.md)). Фільтр є для поля, для поля вкладеного `row` (`hop: { ip: … }`) і для елементів масиву (`ips: { some: { gt: "2001:db8::" } }`); обидва перевірено на Trino. Фільтра за значеннями `map` з адресами немає, як і для інших типів поза `string`, `int`, `long`, `double` і `bool`.
- **Порядок.** Рушій порівнює й сортує адреси за 16 байтами: спершу `::`, `::1` і подібні, потім усі IPv4, потім IPv6 вище `::ffff:…`. Порядок за текстом був би іншим (`1.2.3.4, 10.0.0.1, 2001:db8::1, 9.0.0.1, ::1`); сортування, `gt` і `lt` йдуть за адресою, не за текстом. Місце `NULL` — як у [GQL-15](GQL-15-null-placement.md). Курсорні сторінки вперед і назад за всіма чотирма порядками (`ASC` / `DESC`, `NULLS FIRST` / `NULLS LAST`) перевірено на Trino; курсор зберігає адресу текстом, канонічним, а курсор із текстом не за формою (`not an address`, число, об'єкт, зона) відхиляється як `ATHENA_INVALID_CURSOR`.
- **Умови в C#.** У `Where` працюють `p.Ip == адреса`, `p.Ip != адреса` і `WhereIn(p => p.Ip, список)`: усе пишеться літералами. `<` і `>` над `IPAddress` у C# не компілюються (в класу немає операторів), тож діапазони пишуться фільтром GraphQL або умовами `AthenaRowQuery`.
- **Агрегація** ([AGG-01](AGG-01-aggregations.md), [AGG-08](AGG-08-collecting-aggregates.md), [AGG-11](AGG-11-group-by-array-elements.md)): ключ `groupBy` (у порядку адрес), `count`, `min` і `max` (найменша — `::1`, найбільша — IPv6; за 16 байтами, перевірено на Trino), `countDistinct`, `approxDistinct`, `arrayAgg` (список `IpAddress`; адреси перед `JSON` стають текстом, як і вкладені значення) і `listAgg` (CAST у `varchar`, текст адрес за порядком). Групування за елементами масиву адрес (`groupByElement`) перевірено на Trino: `NULL`-елемент — окрема група в кінці. Немає `sum`, `avg` і `approxPercentile`: у Trino `sum(ipaddress)` не існує, а адреса не число; у схемі цих полів для `IPAddress` немає.
- **Текстова колонка з адресами.** Властивість `IPAddress` над колонкою `varchar` без пояснення не працює: порівняння `varchar = ipaddress` рушій відхиляє (`Cannot apply operator: varchar = ipaddress`, перевірено), тож звірка таблиці ([API-07](API-07-table-check-at-startup.md)) називає це невідповідністю й підказує два способи. `[AthenaColumn(TryCast = true)]` ([SRC-07](SRC-07-computed-and-pseudo-columns.md)): рушій сам перетворює колонку (`TRY_CAST("client_ip" AS ipaddress)`), текст не за формою стає `NULL`, а адреси порівнюються й сортуються як адреси (великі літери тексту `2001:DB8::1` рушій читає як `2001:db8::1`; перевірено). `[AthenaConverter(typeof(AthenaIpAddressTextConverter))]` ([TYPE-05](TYPE-05-value-converters.md)): колонка лишається текстом, пишеться канонічна форма адреси, порівняння йде як порівняння тексту, тож колонка з іншим записом тієї самої адреси (`2001:DB8::1`) умові `2001:db8::1` не відповідає (перевірено), а `gt` і `lt` йдуть за порядком тексту; текст, який не адреса, читається помилкою `ATHENA_INVALID_VALUE` (перевірено).
- **Властивість `string` над колонкою `ipaddress`** звірка таблиці приймає, як і раніше.
- **Параметри виконання.** З `ParameterizeTypedLiterals` ([API-21](API-21-typed-literal-parameters.md)) літерал адреси параметром не стає: він лишається в тексті запиту, а решта значень іде параметрами (перевірено на Trino); у журналі аудиту літерал замінюється на `?`.
- **Рядки без класу й каталог** ([HC-10](HC-10-untyped-rows.md), [HC-11](HC-11-dynamic-schema.md), [HC-12](HC-12-entity-generation.md)): `AthenaDataType.Parse("ipaddress")` дає `AthenaTypeKind.IpAddress` (новий член переліку, останній), значення — `IPAddress`; `SHOW COLUMNS` Trino повертає `ipaddress`, `array(ipaddress)`, тож колонки з адресами лишаються в таблиці каталогу, а не в `Unsupported`; генератор сутностей пише `IPAddress` / `IPAddress?` і `using System.Net;` (клас компілюється Roslyn); умови `AthenaRowQuery` (`Greater`, `GreaterOrEqual`, `Less`, `LessOrEqual`, `Equal`, `NotEqual`, `WhereIn`) приймають `IPAddress` або текст, а текст не за формою — `ArgumentException`. Ім'я типу `ipaddress` у `columns[].type` відповіді REST Trino перевірено вручну; розбору `ColumnInfo` Athena тестами не було.
- **Тести бібліотеки.** `AthenaResults` (пакет `Testing`) пише `IPAddress` так, як друкує рушій (`::ffff:1.2.3.4` як `1.2.3.4`, без зони), і `AthenaRowMapper` читає це назад.
- **Схема без того, що не транслюється** ([HC-07](HC-07-untranslatable-schema.md)): властивість `IPAddress` лишається в `where` і `order`; поля класу (`AddressFamily`, `ScopeId`, `IsIPv6LinkLocal`, …) у схемі не з'являються.
- **Що змінилося для наявних схем.** Властивість `IPAddress` раніше була складним типом, тепер вона скаляр `IpAddress` з фільтром `IpAddressOperationFilterInput` і полем сортування `SortEnumType`; `AddAthenaTypes()` (його викликає `AddAthenaFiltering()`) прив'язує скаляр, фільтр і сортування. Звірка таблиці тепер називає невідповідністю властивість `IPAddress` над колонкою, яка не `ipaddress` (над текстовою — з підказкою про `TryCast` і конвертер); раніше такі властивості вона не перевіряла. Новий член `AthenaTypeKind.IpAddress` стоїть у кінці переліку.
- **Не зроблено.** Підмережі й CIDR (`contains(cidr, ip)`) — окремий пункт FLT-19; колонка розділу типу `ipaddress` і ключі зв'язків типу `IPAddress` не перевірялися; `[AthenaArgument]` типу `IPAddress` для виразів не робився; фільтра за значеннями `map` з адресами немає.
- **Не перевірено на живій Athena:** форма тексту адреси, ім'я типу в `ColumnInfo` і поведінка `TRY_CAST(… AS ipaddress)` узяті з Trino 435. Документація Athena називає типи DML іменами Trino, але запусків на AWS не було.
- Перевірено модульними тестами (читання, помилки й `UseNull`, вкладені значення, літерали, схема, фільтри, змінні, сортування, курсори, агрегація, текстові колонки, звірка таблиці, динамічні типи, каталог, рядки без класу, генератор, схема без того, що не транслюється) і на Trino 435 (читання, фільтри за полем, `row` і масивом, сортування в чотирьох порядках, курсори вперед і назад, групи, `min` / `max`, `arrayAgg` / `listAgg`, `groupByElement`, колонка з `TryCast`, колонка з конвертером, відмова рушія для текстової колонки, літерали й зона, строгі перетворення рушія, параметри виконання, рядки без класу).

## Пов'язані пункти

- [TYPE-01](TYPE-01-scalar-types.md) — Скалярні типи
- [TYPE-02](TYPE-02-complex-types.md) — Складні типи: `array`, `map`, `row`
- [TYPE-05](TYPE-05-value-converters.md) — Конвертери значень
- [TYPE-06](TYPE-06-uuid-literal.md) — Літерал `uuid`
- [TYPE-12](TYPE-12-interval-timespan.md) — `interval day to second` як `TimeSpan`
- [BUG-05](BUG-05-invalid-values.md) — Значення, які не вдається прочитати
- [API-07](API-07-table-check-at-startup.md) — Звірка таблиць під час запуску
- [API-21](API-21-typed-literal-parameters.md) — Дати й час як параметри виконання
- [SRC-07](SRC-07-computed-and-pseudo-columns.md) — Обчислювані колонки
- [HC-07](HC-07-untranslatable-schema.md) — Схема без того, що не транслюється
- [HC-10](HC-10-untyped-rows.md), [HC-11](HC-11-dynamic-schema.md), [HC-12](HC-12-entity-generation.md) — Рядки без класу, схема й сутності з каталогу

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
