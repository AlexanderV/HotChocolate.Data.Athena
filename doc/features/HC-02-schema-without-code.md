# HC-02. Схема без коду: `AddAthenaEntity<T>`

| | |
| --- | --- |
| Область | Hot Chocolate |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | клієнт у межах сервера: клієнт вибирає серед згенерованих полів, сервер каже, що генерувати |

## Призначення

Для кожної таблиці автор шлюзу пише одні й ті самі п'ять резолверів: список, сторінки зі зсувом, курсорну пагінацію, агрегат і запис за ключем. `AddAthenaEntity<T>` генерує їх із класу сутності й імені таблиці. Резолвер писати не треба, все вибирає клієнт; усе, що бібліотека робить для написаних вручну полів (авторизація колонок, маски, фільтри рядків, перевірка партицій, ліміти), діє на згенеровані так само, бо вони викликають ті самі `AthenaQuery<T>` і `AthenaAggregation<T>`.

## Використання

```csharp
[AthenaTable("sales.orders")]
public class Order
{
    public string Id { get; set; } = "";
    public string? Region { get; set; }
    public int Amount { get; set; }
}

builder.Services.AddAthenaGateway();
builder.Services
    .AddGraphQLServer()
    .AddQueryType(d => d.Name(OperationTypeNames.Query))
    .AddAthenaFiltering()
    .AddSorting()
    .AddAthenaEntity<Order>("orders", configure: o => o.SingularName = "order");
```

Таблицю можна й назвати в виклику: `AddAthenaEntity<Order>("orders", "sales.orders")`; назва з виклику сильніша за атрибут `[AthenaTable]`. Тип таблиці — `AthenaTable`, тож рядок читається як `таблиця`, `база.таблиця` або `каталог.база.таблиця`.

| Поле | Що дає | Коли є |
| --- | --- | --- |
| `orders(where, order, skip, take, distinct)` | список | `Fields` містить `List` |
| `ordersPage(where, order, skip, take, distinct)` | сторінка зі зсувом: `items`, `pageInfo`, `totalCount` | `Page` |
| `ordersConnection(where, order, first, after, last, before, distinct)` | курсорна пагінація за ключем сутності | `Connection`, потрібен ключ |
| `ordersAggregate(where, groupBy, …)` | агрегація таблиці ([AGG-02](AGG-02-client-shaped-aggregations.md)) | `Aggregate` |
| `order(id)` | один рядок за ключем, `null`, якщо рядка немає; кілька таких полів в одному запиті читаються одним `IN (...)` ([HC-08](HC-08-by-key-batching.md)) | `ByKey`, потрібні ключ і `SingularName` |

```graphql
{
  orders(where: { region: { eq: "eu" } }, order: [{ amount: DESC }], take: 5) { id amount }
  order(id: "o-1") { id region }
}
```

```sql
SELECT "id", "amount" FROM "sales"."orders" WHERE "region" = 'eu' ORDER BY "amount" DESC LIMIT 5
SELECT "id", "region" FROM "sales"."orders" WHERE "id" = 'o-1' LIMIT 1
```

### Що вирішує сервер

`AthenaEntityOptions`:

| Властивість | Що задає | Типово |
| --- | --- | --- |
| `Fields` | які поля генерувати (`List`, `Page`, `Connection`, `Aggregate`, `ByKey`, `AggregateConnection`) | усі, що сутність може мати, крім `AggregateConnection`: групи сторінками з курсорами просять за назвою ([MIX-04](MIX-04-aggregate-cursor-paging.md)) |
| `SingularName` | ім'я поля за ключем; без нього такого поля немає | немає |
| `Arguments` | аргументи списку: `skip`, `take`, `distinct`, `asOf`, `asOfVersion`, `sample`, `sampleMethod`; сторінка й курсорна пагінація мають ті самі, крім `skip` / `take` | `Paging \| Distinct` |
| `Filtering`, `Sorting` | аргументи `where` і `order` | так |
| `TotalCount` | `totalCount` на сторінці й у курсорній пагінації | так |
| `BackwardPaging` | `last` і `before` у курсорній пагінації | так |
| `Description` | опис полів у схемі | немає |
| `Settings` | налаштування сутності, як `ConfigureAthenaEntity<T>`: ліміти, таймаути, політика аргументів ([API-20](API-20-settings-layers.md), [SRC-26](SRC-26-client-argument-policy.md)) | немає |
| `Aggregation` | що дозволено в агрегаті ([AGG-21](AGG-21-aggregation-settings.md)) | усе |

```csharp
.AddAthenaEntity<Order>("orders", "sales.orders", o =>
{
    o.SingularName = "order";
    o.Fields = AthenaEntityFields.List | AthenaEntityFields.Connection | AthenaEntityFields.ByKey;
    o.Arguments = AthenaArguments.Take | AthenaArguments.TimeTravel;
    o.Settings = s => s.MaxLimit = 500;
    o.Aggregation = a => a.Functions = AthenaAggregateFunctions.Count | AthenaAggregateFunctions.Sum;
})
```

Що клієнт може робити з аргументами (межі `take`, `asOf`, вибірка), каже політика аргументів, а не ці прапорці: прапорці лише вирішують, чи аргумент є в схемі.

## Особливості й обмеження

- **Кореневий тип має називатися `Query`.** Поля додаються розширенням типу з цим іменем. Якщо кореневий тип зареєстровано класом (`AddQueryType<MyQuery>()`), він зветься `MyQuery`, і Hot Chocolate тихо не додає поля розширення. Тому бібліотека після створення схеми перевіряє, що поля з'явилися, і зупиняє виконавець винятком із порадою: `AddQueryType(d => d.Name(OperationTypeNames.Query))` або `[GraphQLName("Query")]` на класі. Поля, написані вручну, стоять поруч із згенерованими.
- **Розміри сторінок.** Hot Chocolate відхиляє `take` і `first` більші за свій `MaxPageSize` (типово 50) раніше, ніж запит дійде до шлюзу; змінюють його `ModifyPagingOptions`. Узгодженість із `MaxLimit` перевіряє [HC-01](HC-01-settings-consistency-check.md).
- **Ключ.** Курсорна пагінація й поле за ключем потребують ключа сутності: властивості з `[AthenaKey]` або `Id` ([GQL-09](GQL-09-entity-key.md)). Якщо `Fields` не задано, поля, яким потрібен ключ або `SingularName`, просто не генеруються. Якщо ви їх назвали явно, а ключа чи імені немає, виклик `AddAthenaEntity` кидає виняток під час побудови схеми. Складений ключ ([MIX-05](MIX-05-composite-key-paging.md)) дає курсорні сторінки, але не поле за ключем: за замовчуванням його немає, а назване явно — помилка.
- **Поле за ключем.** Аргумент називається як властивість ключа (`id`), тип береться з неї і ніколи не `null`. Ключ — умова, яку обирає клієнт, тож користувач має мати право фільтрувати за цією колонкою ([SEC-04](SEC-04-column-authorization.md)), інакше запит не виконується; маску колонки враховано. Рядок читається одним запитом з `LIMIT 1`.
- **Партиціонована таблиця.** Перевірка партицій діє на згенеровані поля. Поле за ключем не може задати партицію, тож для таблиці з `[AthenaPartition]` воно відхиляється з `ATHENA_PARTITION_FILTER_REQUIRED`. Дозволити його можна налаштуванням поля: `services.ConfigureAthenaField("Query.order", s => s.RequirePartitionFilter = false)`, але тоді пошук за ключем скануватиме таблицю. Для списків достатньо `where` із партицією.
- **Налаштування поля.** Згенерованому полю можна задати налаштування за його координатами (`Query.orders`, `Query.ordersPage`, …) через `ConfigureAthenaField`; атрибут `[AthenaSettings]` на ньому поставити нікуди.
- **Перевірка таблиць.** Пара «сутність — таблиця» реєструється для перевірки під час старту ([API-07](API-07-table-check-at-startup.md)) без `AddAthenaTableCheck<T>`; якщо вона зареєстрована й там, таблицю перевірено один раз. Аргументи `asOf` / `asOfVersion` роблять таблицю Iceberg-таблицею для цієї перевірки. Сама перевірка працює, лише коли її режим не `Off`.
- **Список читається до кінця в резолвері.** Згенероване поле повертає готовий список, а не `IExecutable`, тож проміжного етапу над запитом (як у `IExecutable<T>`) немає: запит змінюють рівні налаштувань, фільтри рядків і маски, але не `.Where()` у резолвері. Власний резолвер залишається там, де потрібне серверне `.Where()`.
- **Власний `ObjectType<T>`.** Тип сутності, описаний явно (`class OrderType : ObjectType<Order>`), використовується згенерованими полями.
- **Що не генерується.** Зв'язки між сутностями ([SRC-03](SRC-03-rows-per-parent.md)), мутації, поле `node(id:)` ([HC-13](../checklist.md)), перейменування згенерованих полів: імена фіксовані (`orders`, `ordersPage`, `ordersConnection`, `ordersAggregate`).
- **Не перевірено.** Згенеровані поля перевірено на підставному виконавці запитів; на Trino і живій Athena не запускалися: їхній SQL той самий, що в написаних вручну полів. Аргумент ключа типів, відмінних від рядка й цілих чисел, не пробувався.

## Пов'язані пункти

- [GQL-04](GQL-04-offset-paging.md), [GQL-05](GQL-05-cursor-paging.md), [GQL-07](GQL-07-query-options-as-arguments.md), [AGG-02](AGG-02-client-shaped-aggregations.md) — поля, які генеруються
- [GQL-09](GQL-09-entity-key.md) — ключ сутності
- [API-07](API-07-table-check-at-startup.md) — перевірка таблиць під час старту
- [API-20](API-20-settings-layers.md) — рівні налаштувань; `Settings` записується в шар сутності
- [HC-01](HC-01-settings-consistency-check.md) — звірка розмірів сторінок
- Відкриті пункти [чекліста](../checklist.md): HC-13 (`node(id:)`), SRC-18 (запис за ключем)
- [GQL-10](GQL-10-interfaces-and-unions.md) — Інтерфейси та union над таблицею з дискримінатором
- [GQL-12](GQL-12-partition-contract-in-the-schema.md) — `RequiredFiltering` у згенерованих полів
- [HC-03](HC-03-athena-defaults.md) — `UseAthena<T>` і `AddAthenaDefaults()`: ті самі поля для типів у коді й для документа
- [HC-08](HC-08-by-key-batching.md) — поле за ключем читається пакетом
- [HC-10](HC-10-untyped-rows.md) — таблиця без класу: рядок як словник, клас створюється за описом із каталогу
- [HC-11](HC-11-dynamic-schema.md) — ті самі поля для таблиць каталогу без класів: `AddAthenaDynamicSchema`
- [HC-12](HC-12-entity-generation.md) — клас сутності з каталогу для `AddAthenaEntity<T>`: команда `athena-entities`
- [HC-04](HC-04-cost-weights.md) — ваги для аналізу вартості на поля, які створює `AddAthenaEntity<T>`
- [SRC-28](SRC-28-sample-method-argument.md) — аргумент `sampleMethod` і прапорці `SampleMethod` / `Sampling`
