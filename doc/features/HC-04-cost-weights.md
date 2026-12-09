# HC-04. Ваги для аналізу вартості Hot Chocolate

| | |
| --- | --- |
| Область | Hot Chocolate |
| Стан | реалізовано; розмір Iceberg-таблиці з `"таблиця$files"` перевірено на Trino 435; властивості таблиці в Glue (`totalSize`, `sizeKey`, `numRows`, `recordCount`) і `$files` на живій Athena не перевірено |
| Хто керує | сервер: ваги й межі задає він; клієнт ваги не змінює, а в надрукованій схемі бачить `@cost(weight: …)` |

## Призначення

Аналіз вартості Hot Chocolate дає кожному полю з резолвером вагу 10, що б воно не читало: запит до таблиці в п'ять терабайтів важить стільки ж, скільки запит до довідника з п'яти рядків. Тож `MaxFieldCost` не відрізняє дешеве від дорогого. З `AddAthenaCostWeights` таблиця має власну вагу, задану вами або виведену з розміру, і поле, що її читає, отримує цю вагу. Запит до важкої таблиці перевищує `MaxFieldCost` ще до того, як піде SQL.

Без виклику `AddAthenaCostWeights` нічого не змінюється: ваги лишаються тими, що дає Hot Chocolate.

## Використання

```csharp
builder.Services
    .AddGraphQLServer()
    .AddAthenaEntity<Order>("orders", "shop.orders")
    .AddAthenaEntity<Country>("countries", "shop.countries")
    .AddAthenaCostWeights(o => o
        .Table("shop.orders", 400)               // кожне поле, що читає таблицю
        .Field("Query.ordersAggregate", 150));   // одне поле, за його координатами в схемі
```

```graphql
type Query {
  orders(…): [Order!]! @cost(weight: "400")
  ordersAggregate(…): OrderAggregate! @cost(weight: "150")
  countries(…): [Country!]!                       # вага Hot Chocolate, 10
}
```

Межі задає сам Hot Chocolate, вага лише входить у його розрахунок:

```csharp
builder.Services.AddGraphQLServer().ModifyCostOptions(o =>
{
    o.EnforceCostLimits = true;
    o.MaxFieldCost = 1000;
});
```

```graphql
{ orders { id } }
```

Відповідь на такий запит із вагою 400 і `MaxFieldCost = 100` — помилка Hot Chocolate «The maximum allowed field cost was exceeded», а Athena не бачить жодного запиту.

### Вага таблиці

`Table(table, weight)` зважує всі поля, що читають таблицю: список, сторінку зі зсувом, курсорну пагінацію, агрегацію й запис за ключем ([HC-02](HC-02-schema-without-code.md)), поля `UseAthena` з таблицею й поля документа з `@athenaTable` ([HC-03](HC-03-athena-defaults.md)). Таблиця пишеться так, як її пишуть поля: `таблиця`, `база.таблиця` або `каталог.база.таблиця`, у будь-якому регістрі. Пропущену частину бібліотека бере з `AthenaOptions` (`Database`, `Catalog`), тож `"sales"` у полі й `"shop.sales"` у вазі — одна таблиця за `Database = "shop"`.

Поле, яке ви резолвите самі, таблицю зі свого резолвера не видає: вона названа в коді, коли схема вже збудована. Таке поле знаходиться за `[AthenaTable]` свого типу (`IExecutable<Log>`, де `Log` має `[AthenaTable("db.logs")]`). Поле без `[AthenaTable]` на типі зважується лише за назвою (`Field`).

### Вага поля

`Field("Тип.поле", weight)` зважує одне поле за його координатами в схемі, `Query.orders`. Ця вага сильніша за решту, зокрема за `[Cost]` автора. Назва, якій не відповідає жодне поле, зупиняє збирання схеми й називає цю назву: помилка в написанні не повинна лишити поле з вагою 10.

### Вага з розміру таблиці

```csharp
.AddAthenaCostWeights(o => o.FromTableSizes())
```

Таблиця, якій не задано власної ваги, отримує її з розміру: `ceil(байти / BytesPerWeight)`, не менше `MinWeight` і не більше `MaxWeight`. Бібліотека читає розмір:

- з властивостей таблиці в каталозі (Glue `Parameters`): `totalSize` або `sizeKey` для байтів, `numRows` або `recordCount` для рядків. Їх пишуть краулер Glue і `ANALYZE`; читання не сканує нічого;
- для Iceberg-таблиці, з суми по прихованій таблиці `"таблиця$files"` поточного знімка: `SELECT sum("file_size_in_bytes"), sum("record_count") FROM "db"."таблиця$files"`. Це запит до метаданих, як читання партицій ([COST-12](COST-12-partition-metadata.md)): бюджет і аудит діють.

Формулу задає сервер:

| Властивість | Що задає | Типово |
| --- | --- | --- |
| `BytesPerWeight` | байти однієї одиниці ваги | 1 ГіБ (1 073 741 824) |
| `MinWeight` | найменша вага таблиці, що має розмір: таблиця не легша за довільне поле з резолвером | 10 |
| `MaxWeight` | найбільша вага, яку може дати розмір | без межі |
| `UnknownWeight` | вага таблиці, чий розмір невідомий; без значення поле лишає вагу Hot Chocolate | немає |
| `Weight` | своя функція `AthenaTableSize → double?` замість формули; `null` лишає вагу Hot Chocolate. Викликається лише для таблиці з розміром | немає |

```csharp
.AddAthenaCostWeights(o => o
    .FromTableSizes(s =>
    {
        s.BytesPerWeight = 5L * 1024 * 1024 * 1024;   // одиниця ваги — 5 ГіБ
        s.MaxWeight = 900;                            // жодна таблиця не стає недосяжною
        s.UnknownWeight = 200;                        // розмір невідомий — вважати таблицю важкою
    })
    .Table("shop.countries", 10));                    // довідник легкий, що б не казав каталог
```

### Свій розмір: `IAthenaTableSizes`

Якщо розмір десь інакше (інвентар, дашборд), підміняється сервіс:

```csharp
public class Inventory : IAthenaTableSizes
{
    public Task<AthenaTableSize> GetAsync(AthenaTable table, CancellationToken cancellationToken = default)
        => Task.FromResult(new AthenaTableSize(table, Bytes: 7L << 40, Rows: null, Source: "inventory"));
}

builder.Services.AddSingleton<IAthenaTableSizes, Inventory>();
```

Таблиця, розмір якої невідомий, повертає `AthenaTableSize` з `Bytes = null`, а не помилку.

## Яка вага перемагає

Від сильнішої до слабшої:

1. `Field("Тип.поле", …)`: перебиває й `[Cost]` автора;
2. `[Cost]` або `@cost` автора на самому полі: решта ваг його не змінює;
3. `Table(…)`;
4. вага з розміру таблиці (`FromTableSizes`);
5. вага Hot Chocolate (10).

## Особливості й обмеження

- **Розмір читається один раз, під час збирання схеми.** Кожна таблиця читається один раз, хоч скільки полів її бере, і не оновлюється, доки не буде перестворено виконавця (перезапуск, зміна схеми). Збирання схеми чекає на відповідь Athena: читання розмірів варто мати на старті, не на гарячому шляху. Помилка читання зупиняє схему й називає таблицю.
- **`FromTableSizes` суворий.** Вага таблиці в п'ять терабайтів — 5120, а `MaxFieldCost` типово 1000: жоден запит до неї не пройде. Це свідомо; якщо таблиця має лишитися досяжною, задайте `MaxWeight` чи вагу таблиці напряму.
- **Вага стосується всієї таблиці.** Запит, що обмежує партиції, важить стільки ж, як без обмежень: вага не знає, скільки таблиці прочитає запит. Справжній захист обсягу сканування — партиційна перевірка ([COST-02](COST-02-partition-filter-guard.md)) і бюджети ([COST-04](COST-04-scan-budget.md)); вага відсікає найважчі таблиці раніше.
- **Невідомий розмір.** Нема властивості в каталозі й не Iceberg — поле лишає вагу Hot Chocolate, або отримує `UnknownWeight`, якщо її задано. Без `UnknownWeight` у журнал іде попередження з назвою таблиці.
- **Джерело розміру залежить від рушія.** Ключі властивостей (`totalSize`, `sizeKey`, `numRows`, `recordCount`) — ті, які пишуть краулер Glue й рушії на кшталт Hive; на живому Glue бібліотека їх не перевіряла, і таблиця без них вважається такою, що розміру не має. Розмір Iceberg-таблиці з `$files` на Trino 435 збігся з очікуваним (4 рядки поточного знімка), на Athena сума по `$files` не пробувалася.
- **Що не зважується.** Лише поля, які читають таблицю самі. Вкладені поля зв'язків і поля без відомої бібліотеці таблиці лишаються з вагою 10; їх можна зважити через `Field`.
- **Реєстрація.** Пакет бібліотеки тепер залежить від `HotChocolate.CostAnalysis`: з нього береться `CostDirective`. Сам `AddAthenaCostWeights` аналіз вартості не вмикає і не змінює його межі.

## Пов'язані пункти

- [HC-02](HC-02-schema-without-code.md), [HC-03](HC-03-athena-defaults.md): поля, які отримують вагу таблиці
- [COST-02](COST-02-partition-filter-guard.md), [COST-04](COST-04-scan-budget.md), [COST-12](COST-12-partition-metadata.md): що ще береже від важких запитів і звідки береться метадані таблиці
- [COST-23](COST-23-default-cost-limits.md): типові межі вартості шлюзу
- [GQL-03](GQL-03-graphql-language-features.md): `MaxFieldCost` і запит, у якому весь `where` — змінна
- Відкритий пункт [чекліста](../checklist.md): HC-16 (опт-ін Hot Chocolate на запит із важкою вагою)
- [HC-05](HC-05-greendonut-data.md) — поле з `QueryContext<T>` повертає `Connection<T>`: його вагу задають за назвою
