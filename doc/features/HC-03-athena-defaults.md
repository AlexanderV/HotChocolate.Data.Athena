# HC-03. Fluent API, schema-first і `AddAthenaDefaults()`

| | |
| --- | --- |
| Область | Hot Chocolate |
| Стан | реалізовано; на Trino і живій Athena не запускалося (SQL той самий, що в написаних вручну полів) |
| Хто керує | сервер: він вирішує, які поля мають `where`, `order` і пагінацію; клієнт користується аргументами в межах політики аргументів ([SRC-26](SRC-26-client-argument-policy.md)) |

## Призначення

Поле Athena, написане вручну, потребує трьох атрибутів у правильному порядку: `[UseAthenaArguments]`, `[UseFiltering]`, `[UseSorting]` (з `[UsePaging]` попереду, коли пагінація курсорна). Їх легко забути або переставити, а в коді без атрибутів (`ObjectType<T>`, `descriptor.Field(...)`) їх узагалі нема чим записати. Є три шляхи, і вони дають те саме:

- `field.UseAthena<T>(...)` — для типу, описаного в коді: один виклик ставить аргументи, фільтр, сортування й пагінацію в потрібному порядку; з таблицею поле ще й резолвиться бібліотекою без вашого резолвера.
- `AddAthenaDefaults()` — перехоплювач типів: поля, які повертають `IExecutable<T>` сутності Athena, отримують усе це самі, без атрибутів.
- `@athenaTable(name: "…")` — для схеми, написаної документом (schema-first): поле-список бере таблицю з директиви.

`AddAthenaEntity<T>` ([HC-02](HC-02-schema-without-code.md)) тепер будує свої поля через той самий `UseAthena`, тож три шляхи й згенеровані поля не розходяться.

## Використання

### Тип у коді: `UseAthena<T>`

```csharp
public class QueryType : ObjectType
{
    protected override void Configure(IObjectTypeDescriptor descriptor)
    {
        descriptor.Name(OperationTypeNames.Query);

        // Резолвер ваш: поле повертає список, який ви читаєте самі.
        descriptor.Field("zooLogs")
            .Type<NonNullType<ListType<NonNullType<ObjectType<AnimalLog>>>>>()
            .UseAthena<AnimalLog>()
            .Resolve(async c => await c.AthenaQuery<AnimalLog>("zoo_db.analytics_logs").ToListAsync(c.RequestAborted));

        // Резолвер бібліотеки: тип поля й читання таблиці вона ставить сама.
        descriptor.Field("zooLogsPage").UseAthena<AnimalLog>("zoo_db.analytics_logs", o => o.Kind = AthenaFieldKind.Page);
    }
}
```

`UseAthena<T>(configure)` лишає резолвер і тип вам. `UseAthena<T>(table, configure)` додає резолвер за `Kind` і для списку тип `[T!]!`; сторінка й курсорна пагінація задають свій тип самі. Поле з таблицею має ті самі правила, що згенероване `AddAthenaEntity`: авторизація колонок, маски, фільтри рядків, перевірка партицій, ліміти.

`AthenaFieldOptions`:

| Властивість | Що задає | Типово |
| --- | --- | --- |
| `Kind` | `List`, `Page` (зсув) або `Connection` (курсор); для поля з вашим резолвером має збігатися з тим, що він повертає | `List` |
| `Arguments` | `skip`, `take`, `distinct`, `asOf`, `asOfVersion`, `sample`, `sampleMethod`, `fullScan`; сторінка й курсорна пагінація мають свої `skip` / `take` або `first` / `after` | `Paging \| Distinct` |
| `Filtering`, `Sorting` | аргументи `where` і `order` | так |
| `RequiredFiltering` | `where` обов'язковий і має обмежити партиційні колонки ([GQL-12](GQL-12-partition-contract-in-the-schema.md)) | ні |
| `TotalCount`, `BackwardPaging` | `totalCount` на сторінці й курсорній пагінації; `last` і `before` | так |

### Значення за замовчуванням: `AddAthenaDefaults()`

```csharp
[AthenaTable("zoo_db.analytics_logs")]
public class AnimalLog { /* … */ }

public class Query
{
    // where, order, skip, take і distinct додає AddAthenaDefaults()
    public IExecutable<AnimalLog> GetZooLogs(IResolverContext context)
        => context.AthenaQuery<AnimalLog>("zoo_db.analytics_logs");
}

builder.Services
    .AddGraphQLServer()
    .AddQueryType<Query>()
    .AddAthenaFiltering()
    .AddSorting()
    .AddAthenaDefaults();
```

Яке поле бере значення за замовчуванням:

- воно повертає `IExecutable<T>`, `Task<IExecutable<T>>` або `ValueTask<IExecutable<T>>`, і `T` — сутність Athena: клас з `[AthenaTable]` або названий у виклику `AddAthenaDefaults(o => o.Entity<AnimalLog>())`. Для чужого `IExecutable<T>` (інше сховище) нічого не додається;
- поле може бути в будь-якому об'єктному типі, не лише в `Query`;
- поле, яке автор уже оформив, лишається як є: якщо воно має будь-який із аргументів `skip`, `take`, `distinct`, `first`, `last`, `after`, `before`, `where`, `order` або аргумент типу фільтра чи сортування, нічого не додається. Так само поле, зроблене `UseAthena` чи `AddAthenaEntity`. Власні аргументи поля (`region: String`) нічого не міняють: вони не заважають отримати решту;
- поля, що повертають `Connection<T>` чи `CollectionSegment<T>`, не чіпаються: їхню пагінацію автор поставив сам.

`AthenaDefaultsOptions`:

| Властивість | Що задає | Типово |
| --- | --- | --- |
| `Arguments` | аргументи списку | `Paging \| Distinct` |
| `Filtering`, `Sorting` | `where` і `order` | так |
| `RequiredFiltering` | `where` обов'язковий з партиційними колонками | ні |
| `Entity<T>(schemaName?)` | оголошує клас сутністю Athena; з `schemaName` ще й прив'язує до нього тип документа з цим іменем | немає |

Виклик потребує `AddAthenaFiltering()` (або `AddFiltering()`) і `AddSorting()`: без них схема не збереться, як і з атрибутами. Викликайте `AddAthenaDefaults()` один раз.

### Schema-first: `@athenaTable`

```csharp
builder.Services
    .AddGraphQLServer()
    .AddDocumentFromString("""
        type Query {
          logs: [Log!]! @athenaTable(name: "zoo_db.analytics_logs")
        }

        type Log {
          id: String!
          size: Int!
        }
        """)
    .AddAthenaFiltering()
    .AddSorting()
    .AddAthenaDefaults(o => o.Entity<AnimalLog>("Log"));
```

Поле з директивою читає таблицю з її аргументу `name` (`таблиця`, `база.таблиця` або `каталог.база.таблиця`) і отримує ті самі аргументи, що й решта: `where`, `order`, `skip`, `take`, `distinct`. Резолвер писати не треба.

```graphql
{ logs(where: { size: { gt: 0 } }, order: [{ size: DESC }], take: 2) { id size } }
```

```sql
SELECT "id", "size" FROM "zoo_db"."analytics_logs" WHERE "size" > 0 ORDER BY "size" DESC LIMIT 2
```

Правила для документа:

- тип поля — список, `[Log!]!`; для іншого типу схема не збирається, повідомлення каже, що директива читає список;
- бібліотеці потрібен клас, з якого будувати фільтр і сортування: тип `Log` треба оголосити в `AddAthenaDefaults(o => o.Entity<AnimalLog>("Log"))`. Той самий виклик прив'язує тип документа до класу (як `BindRuntimeType`), окремо прив'язувати не треба. Без оголошення схема не збирається, і повідомлення називає тип та пропонує виклик;
- директиву оголошувати в документі не треба, її додає `AddAthenaDefaults()`. Вона зветься `athenaTable`, а не `athena`: `@athena` уже є директивою операції ([GQL-25](GQL-25-request-directive.md));
- назва таблиці до клієнтів не доходить: бібліотека знімає директиву з поля, а її означення непублічне. Надрукована схема (`Schema.ToString()`) не містить ні `athenaTable`, ні імені таблиці, а інтроспекція `__schema { directives }` не повертає директиви;
- налаштування рівня поля діють так само: `services.ConfigureAthenaField("Query.logs", s => s.DefaultLimit = 7)` ([API-20](API-20-settings-layers.md)).

## Особливості й обмеження

- **Лише списки в документі.** Сторінку зі зсувом і курсорну пагінацію в документі описати не можна: Hot Chocolate сам будує їхні типи (`…CollectionSegment`, `…Connection`), а документ їх уже задав би. Для них є `UseAthena` з `Kind` і `AddAthenaEntity`.
- **Що вважається сутністю Athena.** Лише клас з `[AthenaTable]` або названий через `Entity<T>`. Це свідома обережність: `AddAthenaDefaults()` не додає `where` і `order` до полів Mongo чи EF з таким самим `IExecutable<T>`.
- **Таблиця для перевірки під час старту.** `UseAthena<T>(table)` і `@athenaTable` не реєструють пару «сутність — таблиця» для [API-07](API-07-table-check-at-startup.md), як це робить `AddAthenaEntity<T>`: зареєструйте її `AddAthenaTableCheck<T>`.
- **Список читається до кінця в резолвері.** Як і в згенерованих полів ([HC-02](HC-02-schema-without-code.md)): поле з таблицею повертає готовий список, а не `IExecutable`, тож серверного `.Where()` над ним немає. Серверну умову дає власний резолвер (`UseAthena<T>()` без таблиці або поле з `AddAthenaDefaults()`), а також фільтри рядків і маски.
- **Порядок перехоплювачів.** `AddAthenaDefaults()` працює над типами, коли вони вже описані атрибутами й дескрипторами, тому бачить поле, оформлене вручну, і не додає йому другого фільтра.
- **Не перевірено.** Інтерфейси й union над однією таблицею ([GQL-10](GQL-10-interfaces-and-unions.md)) через `UseAthena` і `@athenaTable` не пробувалися; зв'язки й агрегації (`[UseAthenaAggregation<T>]`) значення за замовчуванням не чіпають. На живій Athena поля, зроблені цими шляхами, не запускалися.

## Пов'язані пункти

- [HC-02](HC-02-schema-without-code.md) — `AddAthenaEntity<T>`: ті самі поля, тепер на одному з `UseAthena`
- [GQL-04](GQL-04-offset-paging.md), [GQL-05](GQL-05-cursor-paging.md), [GQL-07](GQL-07-query-options-as-arguments.md) — що саме дають `Kind` і `Arguments`
- [SRC-26](SRC-26-client-argument-policy.md) — що клієнт може робити з аргументами
- [GQL-12](GQL-12-partition-contract-in-the-schema.md) — `RequiredFiltering`
- [GQL-25](GQL-25-request-directive.md) — директива операції `@athena`, з якою `@athenaTable` не плутається
- [API-07](API-07-table-check-at-startup.md) — перевірка таблиць під час старту
- [API-20](API-20-settings-layers.md) — рівні налаштувань, у тому числі поля
- Відкриті пункти [чекліста](../checklist.md): HC-13 (`node(id:)`)
- [HC-04](HC-04-cost-weights.md) — ваги для аналізу вартості на поля, які створює `UseAthena`, `AddAthenaDefaults()` і `@athenaTable`
- [HC-05](HC-05-greendonut-data.md) — `QueryContext<T>`, `PagingArguments` і `Page<T>`: ті самі поля з завантажувачем
- [SRC-28](SRC-28-sample-method-argument.md) — аргумент `sampleMethod` і прапорці `SampleMethod` / `Sampling`
