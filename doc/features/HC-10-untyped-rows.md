# HC-10. Рядок без класу сутності: `AthenaRow`

| | |
| --- | --- |
| Область | Hot Chocolate |
| Стан | реалізовано; перевірено модульними тестами (145: розбір типів, клас і запит рядків, каталог) і на Trino 435 (4 тести); на живій Athena не запускалось |
| Хто керує | лише сервер: код сервера вирішує, яку таблицю читати. Клієнт цього не бачить: схема GraphQL від цього пункту не змінюється (схему з таких класів дає [HC-11](HC-11-dynamic-schema.md)) |

## Призначення

Усе в бібліотеці працює з класом сутності: права, маски, умови сервера, перевірка партицій, відображення типів. Для таблиці, яку сервер знає лише з каталогу, класу немає, і писати його вручну на кожну таблицю не завжди розумно. Бібліотека робить клас сама: за описом таблиці (імена й типи колонок) у пам'яті створюється клас, у якого є властивість на кожну колонку, і далі з ним усе працює, як із класом, написаним вручну. Рядок такого класу, `AthenaRow`, читається за назвою колонки, як словник.

## Використання

```csharp
builder.Services.AddAthenaGateway();

public class OpenOrders(IAthenaRowQueryFactory rows)
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // описом таблиці бібліотека питає каталог (GetTableMetadata): ні запиту, ні сканування
        var query = await rows.CreateAsync(AthenaTable.Parse("sales.orders"), cancellationToken);

        var list = await query
            .Where("status", "open")
            .Where("amount", AthenaRowOperator.GreaterOrEqual, 100)
            .OrderBy("created", descending: true)
            .Select("id", "amount", "tags")
            .Take(20)
            .ToListAsync(cancellationToken);

        foreach (var row in list)
        {
            long id = row.Get<long>("id");                  // значення потрібного типу, з перетворенням
            object? tags = row["tags"];                    // List<string>, як у властивості List<string>
        }
    }
}
```

Опис таблиці можна дати й самому, без каталогу:

```csharp
var definition = new AthenaTableDefinition(
    AthenaTable.Parse("sales.orders"),
    [
        new AthenaColumnDefinition("id", AthenaDataType.Parse("bigint")),
        new AthenaColumnDefinition("tags", AthenaDataType.Parse("array<string>")),
        new AthenaColumnDefinition("day", AthenaDataType.Parse("string"), IsPartition: true)
    ]);

var query = rows.Create(definition);
```

## Типи колонок

Тип колонки читається так, як його пише каталог (`array<string>`, `map<string,int>`, `struct<a:int,b:string>`, `decimal(10,2)`) і як його пише рушій (`array(varchar)`, `row(a integer, b varchar)`, `timestamp(3) with time zone`): `AthenaDataType.Parse(text)`. Текст, що не є типом, який бібліотека читає (`interval`, `hyperloglog`), — `FormatException` із назвою типу; `TryParse` дає `false`.

| Тип Athena | Властивість |
| --- | --- |
| `boolean` | `bool?` |
| `tinyint`, `smallint` | `short?` (бібліотека не читає `sbyte`) |
| `int`, `integer` | `int?` |
| `bigint` | `long?` |
| `float`, `real` | `float?` |
| `double` | `double?` |
| `decimal(p,s)` | `decimal?` до 28 цифр, понад них `AthenaDecimal?` |
| `string`, `varchar(n)` | `string` |
| `char(n)` | `string`, колонка з `FixedLength` (доповнення пробілами знімається, [BUG-13](BUG-13-char-padding.md)) |
| `binary`, `varbinary` | `byte[]` |
| `date` | `DateOnly?` |
| `time` | `TimeOnly?` |
| `timestamp` | `DateTime?` |
| `timestamp with time zone` | `DateTimeOffset?` |
| `json` | `JsonElement?` |
| `uuid` | `Guid?`, колонка з `Uuid` ([TYPE-06](TYPE-06-uuid-literal.md)) |
| `array<T>` | `List<T>`: елемент значущого типу може бути `NULL` (`List<long?>`) |
| `map<K,V>` | `Dictionary<K,V>`: значення значущого типу може бути `NULL` |
| `struct<…>`, `row(…)` | клас, що створюється так само, з властивістю на кожне поле; рядок без імен полів — `[AthenaRow(Positional = true)]`, поля — `Field1`, `Field2`, … |

Колонка, тип якої бібліотека не читає, до класу не входить: `AthenaTableDefinition.Unsupported` називає її. Таблиця, у якої немає жодної колонки, що читається, — помилка.

Клас має ім'я таблиці з великої літери (`sales_orders` — `SalesOrders`), властивість — слова імені колонки з великої літери (`order_id` — `OrderId`); дві колонки, у яких слова однакові, дістають номер (`OrderId2`). Справжня назва колонки лишається на властивості в `[AthenaColumn]`, і в запитах названа вона. Колонка `id` — ключ класу ([GQL-09](GQL-09-entity-key.md)); інший ключ дає `definition.WithKey("code")`. Ключі розділів каталогу стають `[AthenaPartition]`, тож перевірка партицій діє ([COST-02](COST-02-partition-filter-guard.md)).

## Рядок

`AthenaRow` — рядок, прочитаний із таблиці; він має ті колонки, які запит прочитав. Колонка, яку користувач не може читати, або яку запит залишив (`Select`), у рядку відсутня.

| Що | Як |
| --- | --- |
| значення колонки | `row["id"]` (регістр не важливий); `NULL` — `null`; колонки немає — `KeyNotFoundException` із назвою |
| значення потрібного типу | `row.Get<long>("qty")`: значення, якщо воно такого типу, інакше перетворення (`int` у `long`, будь-що у `string`); `NULL` — значення за замовчуванням; не перетворюється — `InvalidCastException` |
| чи є колонка | `row.Contains("id")`, `row.TryGetValue("id", out var value)` |
| які колонки є | `row.GetColumns()` (у порядку таблиці), `row.GetTable()` |
| словник | `row.ToDictionary()`; сам рядок — `IReadOnlyDictionary<string, object?>` |
| складні значення | `List<…>`, `Dictionary<…>` або об'єкт класу, створеного для `struct` (його властивості — за назвами полів, з великої літери) |

Властивості колонок у класі публічні й змінні, як у сутності; у `AthenaRow` власних властивостей немає, щоб назва колонки (`count`, `keys`, `table`) не конфліктувала з ним.

## Запит

`AthenaRowQuery` — це запит типізованої сутності, до якого колонки названі рядками. Кожен метод повертає новий запит, попередній не змінюється.

| Метод | Що робить |
| --- | --- |
| `Where(column, value)` | колонка дорівнює значенню; `null` — `IS NULL` |
| `Where(column, operator, value)` | `Equal`, `NotEqual`, `Greater`, `GreaterOrEqual`, `Less`, `LessOrEqual`; для тексту ще `StartsWith`, `EndsWith`, `Contains` (`LIKE`) |
| `WhereIn(column, values)` | `IN (…)`; `null` у списку не посилається |
| `OrderBy(column, descending, nullsFirst)` / `ThenBy(…)` | порядок; `OrderBy` замінює попередній |
| `Select(columns…)` | читати лише ці колонки (з тих, що користувачу можна читати) |
| `Skip(n)` / `Take(n)` | зсув і кількість; без `Take` діє `DefaultLimit` |
| `ToListAsync`, `FirstOrDefaultAsync`, `CountAsync` | читання; `Print()` показує інструкцію |

Значення приводиться до типу колонки: число — до її числового типу, текст `2024-03-04` — до `date`, текст — до `uuid`, `DateTime` — до `date` (день), `DateOnly` — до `timestamp`. Значення, що не підходить, і назва колонки, якої немає, — `ArgumentException` з назвою колонки. Умова `>` без значення, порівняння тексту з числом і текстовий оператор на не-тексті теж відмовляються.

## Що діє, як у запиті сутності

Запит рядків — це `IAthenaQueryFactory.Query<T>` для створеного класу, тому:

- **права на колонки** ([SEC-17](SEC-17-column-authorization-in-factory-queries.md)): `IAthenaColumnAuthorizer` дістає клас рядка й властивість; таблицю назвав `[AthenaTable]` на класі, колонку — `[AthenaColumn]` на властивості;
- **умови сервера**: `IAthenaQueryInterceptor` дістає клас рядка, таблицю читає `[AthenaTable]` (`AddAthenaRowFilter<T>` для класу, якого ще немає, не напишеш);
- **перевірка партицій** і ліміти (`DefaultLimit`) діють як завжди.

Клієнт у цьому не бере участі: запит створює код сервера.

## Каталог

`IAthenaTableCatalog` читає опис таблиць із каталогу методами API Athena (`GetTableMetadata`, `ListTableMetadata`, `ListDatabases`), нічого не скануючи:

| Метод | Що дає |
| --- | --- |
| `GetTableAsync(table)` | опис таблиці; таблиця без бази — база з `AthenaOptions.Database`; опис тримається `AthenaOptions.CatalogCacheTime` (5 хвилин, нуль — читати щоразу), одночасні виклики читають таблицю раз, збій не запам'ятовується |
| `ListTablesAsync(database, catalog)` | описи всіх таблиць бази, сторінка за сторінкою; таблиці без жодної колонки, що читається, пропускаються |
| `ListDatabasesAsync(catalog)` | назви баз |
| `Invalidate()` | забути прочитане |

Помилка каталогу — `InvalidOperationException` з назвою таблиці й текстом Athena.

## Особливості й обмеження

- Клас створюється під час виконання й не вивантажується: той самий опис дає той самий клас, а змінена таблиця — новий; старий лишається в пам'яті до кінця процесу.
- `varbinary` Athena віддає байтами через пробіл; Trino віддає інакше, тож на Trino бінарну колонку не перевіряли (юніт-тест читає формат Athena).
- Колонки, що з'явилися в таблиці після того, як опис прочитано, до рядка не потраплять, доки опис не оновиться: пройде `CatalogCacheTime` або буде `Invalidate()`.
- Рядок призначений для читання: як словник він нічого не змінює.

## Пов'язані пункти

- [SEC-17](SEC-17-column-authorization-in-factory-queries.md) — права на колонки в запитах фабрики
- [GQL-09](GQL-09-entity-key.md) — ключ сутності
- [API-07](API-07-table-check-at-startup.md) — порівняння сутностей із таблицями каталогу при старті
- [SRC-11](SRC-11-select-as-source.md) — запит із власним `SELECT` як джерелом
- [HC-02](HC-02-schema-without-code.md) — схема без коду
- [HC-11](HC-11-dynamic-schema.md) — динамічна схема з таких класів
- [HC-12](HC-12-entity-generation.md) — той самий клас, написаний як код проєкту
- [BUG-13](BUG-13-char-padding.md) — `char(n)` без доповнення пробілами
- [TYPE-06](TYPE-06-uuid-literal.md) — колонка `uuid`
- [COST-02](COST-02-partition-filter-guard.md) — перевірка партицій
- [TYPE-12](TYPE-12-interval-timespan.md) — `interval day to second` у рядках без класу
- [TYPE-13](TYPE-13-ipaddress.md) — `AthenaTypeKind.IpAddress`: колонка `ipaddress` читається як `IPAddress`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
