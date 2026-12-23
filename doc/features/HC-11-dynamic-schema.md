# HC-11. Динамічна схема з каталогу таблиць

| | |
| --- | --- |
| Область | Hot Chocolate |
| Стан | реалізовано; перевірено модульними тестами (31) і на Trino 435 (2 тести); на живій Athena не запускалось |
| Хто керує | лише сервер: код сервера називає таблиці, що потрапляють у схему, і їхні імена. Клієнт бачить звичайну схему GraphQL і керує нею лише так, як усіма полями сутностей (`where`, `order`, `take`) |

## Призначення

Для кожної таблиці `AddAthenaEntity<T>` потребує класу, а клас — перекомпіляції, коли в таблиці з'явилася колонка. `AddAthenaDynamicSchema` бере таблиці з каталогу (Glue Data Catalog), для кожної робить клас так, як [HC-10](HC-10-untyped-rows.md), і додає поля сутності до схеми: список, сторінку, з'єднання, агрегат і поле за ключем. Коли таблиці в каталозі змінилися, Hot Chocolate будує нову схему; код не перекомпільовується.

## Використання

```csharp
builder.Services.AddAthenaGateway(o => o.Database = "sales");

builder.Services
    .AddGraphQLServer()
    .AddQueryType<Query>()
    .AddAthenaFiltering()
    .AddAthenaSorting()
    .AddAthenaDynamicSchema(o =>
    {
        o.Include("orders", "customers", "events_*");   // які таблиці
        o.Exclude("events_tmp");                        // крім цієї
        o.Table("customers", t =>
        {
            t.TypeName = "Client";                      // тип Client, поле clients
            t.FieldName = "clients";
            t.SingularName = "client";                  // поле client(id: …)
        });
        o.Table("events", t => t.Key = "code");         // ключ не id
        o.RefreshInterval = TimeSpan.FromMinutes(5);    // перечитувати каталог
    });
```

Запит до таблиці `orders`, у якої колонки `id`, `qty`, `tags` (`array<string>`) і `address` (`struct<city:string,zip:int>`):

```graphql
{
  orders(where: { qty: { gt: 5 } }, order: { qty: DESC }, take: 10) { id qty tags address { city zip } }
  ordersPage(take: 2) { items { id } totalCount }
  ordersConnection(first: 1) { nodes { id } pageInfo { hasNextPage } }
  ordersAggregate { count }
}
```

Поля додаються до типу `Query`, тож корінь запитів називається `Query`, а схема має `AddFiltering()` (або `AddAthenaFiltering()`) і `AddSorting()` (або `AddAthenaSorting()`), як і для `AddAthenaEntity`.

## Які таблиці потрапляють у схему

Лише названі. Без `Include`, `IncludeAll` або `Table` схема не додається: `AddAthenaDynamicSchema` відмовляє з `ArgumentException`, щоб нова таблиця бази не з'явилась у схемі, поки про неї ніхто не знає.

| Параметр | Що робить |
| --- | --- |
| `Include(patterns…)` | бере таблиці, назви яких підходять; `*` — будь-які символи (`sales_*`), регістр літер не важливий |
| `IncludeAll()` | бере всі таблиці бази: схема показує те, що є в базі зараз і з'явиться потім |
| `Exclude(patterns…)` | не бере таблиці, назви яких підходять, хоч би що казали `Include` і `Table` |
| `Table(name, configure)` | бере таблицю й задає її власне |
| `Database`, `Catalog` | база й каталог даних; без них — `AthenaOptions.Database` і `AthenaOptions.Catalog` шлюзу; бази немає ніде — помилка з назвою параметра |

Таблиця, яку названо, але в базі немає, у схему не потрапляє; схема будується. Таблиця, у якої немає жодної колонки, що читається, у каталозі не рахується ([HC-10](HC-10-untyped-rows.md)).

## Імена

| Що | Типово | Як змінити |
| --- | --- | --- |
| тип | назва таблиці зі словами з великої літери: `audit_log` — `AuditLog` | `Table(name, t => t.TypeName = …)`, `o.TypeName = table => …` |
| поле списку | назва типу з малої літери: `auditLog`; решта — `auditLogPage`, `auditLogConnection`, `auditLogAggregate`, а за назвою — `auditLogAggregateConnection` ([MIX-04](MIX-04-aggregate-cursor-paging.md)) | `t.FieldName`, `o.FieldName = table => …` |
| поле за ключем | немає | `t.SingularName` |
| ключ | колонка `id`, якщо вона є | `t.Key` |

Власна назва таблиці перемагає функцію `o.TypeName` / `o.FieldName`. Два типи або два поля з однією назвою — `InvalidOperationException`, що називає обидві таблиці й назву; назва, що не є ім'ям у GraphQL (літери, цифри, `_`, не з цифри), у полі, типі чи колонці — теж помилка з назвою таблиці й колонки. Колонка з такою назвою (`ціна`) не дає схемі збудуватися, доки її не прибрано з таблиці або не перейменовано в каталозі; якщо це сталося при оновленні, схема лишається попередньою (див. нижче).

Колонки стають полями так, як [HC-10](HC-10-untyped-rows.md): `order_total` — `orderTotal`, `struct` — вкладений тип `OrdersAddress`, `map` — список пар `key`/`value`, `array` — список.

## Що мають поля

Усе, що `AddAthenaEntity<T>` дає сутності: `where`, `order`, `skip`/`take`, сторінка із `totalCount`, з'єднання, агрегат ([HC-03](HC-03-athena-defaults.md)). Вибір полів і аргументів — `o.Entity = e => …` для всіх таблиць і `t.Entity = e => …` для однієї (після загального): ті самі `AthenaEntityOptions`, що й у `AddAthenaEntity`, зокрема `Fields`. З'єднання й поле за ключем потребують ключа; таблиця без ключа цих полів не має, а `Fields`, що їх називає явно, — помилка.

Налаштування сутності (ліміти, тайм-аути, політика аргументів) задаються не в `Entity.Settings`, бо таблиці ще не відомі, а в `AthenaOptions.Entities["Orders"]` за назвою типу, яку вони дістають: `Entity.Settings` у динамічній схемі — `InvalidOperationException`, що показує потрібний запис. Налаштування лишаються з таблицею, коли її колонки змінилися: назва типу та сама.

## Оновлення схеми

`IAthenaSchemaRefresher.RefreshAsync()` читає таблиці з каталогу й порівнює їх зі схемою, що побудована. Якщо колонки або набір таблиць інші — `true`, і Hot Chocolate будує нову схему; те саме відбувається, коли таблиця з'явилась чи зникла. Зміна таблиці, яку не названо, — не зміна: `false`, схема та сама.

| Як | Що |
| --- | --- |
| `RefreshAsync()` | викликає код сервера (подія в каталозі, адміністративна точка) |
| `RefreshInterval` | фонова служба перечитує каталог із цим інтервалом; без нього фонова служба каталог не читає |

Нова схема з'являється невдовзі, не в момент повернення `RefreshAsync`: Hot Chocolate будує її, побачивши зміну. Виконавець, який уже взято, і далі працює на старій схемі. Помилка при оновленні (каталог не читається, назва колонки не є ім'ям у GraphQL, дві таблиці з однією назвою) схему не змінює: `RefreshAsync` кидає `InvalidOperationException`, фонова служба пише попередження в журнал і наступного разу читає знову.

Таблиці для схеми читає `IAthenaTableCatalog.ListTablesAsync` ([HC-10](HC-10-untyped-rows.md)): список бази читається з каталогу щоразу, кеш `CatalogCacheTime` стосується лише `GetTableAsync`.

## Особливості й обмеження

- Схема показує всі колонки таблиць, які названо: імена колонок, яких клієнт не повинен знати, видно в схемі. Права на колонки ([SEC-17](SEC-17-column-authorization-in-factory-queries.md)) діють у запиті — колонка, яку не можна читати, дає `ATHENA_COLUMN_FORBIDDEN` без жодної інструкції, — але назви колонки в схемі не ховають; таблицю, яка не для клієнта, не називайте.
- Клас створюється під час виконання й не вивантажується ([HC-10](HC-10-untyped-rows.md)): кожна зміна таблиці лишає в пам'яті один клас.
- Поля додаються до типу, що називається `Query`; якщо корінь запитів названо інакше, побудова схеми — `InvalidOperationException`, що називає тип ([HC-02](HC-02-schema-without-code.md) пояснює, як його назвати).
- Каталог читається, коли схема будується вперше: якщо він не читається, схема не будується (як і при будь-якій помилці модуля типів).
- Динамічні таблиці в перевірку таблиць при старті ([API-07](API-07-table-check-at-startup.md), `AddAthenaTableCheck`) не потрапляють: її реєструють для сутностей, а схема сама й є опис каталогу.

## Пов'язані пункти

- [HC-10](HC-10-untyped-rows.md) — рядок без класу: клас, каталог, типи
- [HC-12](HC-12-entity-generation.md) — той самий клас як код проєкту: команда `athena-entities`
- [HC-02](HC-02-schema-without-code.md) — схема без коду
- [HC-03](HC-03-athena-defaults.md) — що дають поля сутності
- [SEC-17](SEC-17-column-authorization-in-factory-queries.md) — права на колонки
- [API-07](API-07-table-check-at-startup.md) — порівняння сутностей із таблицями каталогу при старті
- [GQL-09](GQL-09-entity-key.md) — ключ сутності
- [TYPE-12](TYPE-12-interval-timespan.md) — `interval day to second` у схемі з каталогу
- [TYPE-13](TYPE-13-ipaddress.md) — колонка `ipaddress` динамічної таблиці має тип `IPAddress`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
