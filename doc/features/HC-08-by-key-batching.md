# HC-08. Пакетування полів «запис за ключем»

| | |
| --- | --- |
| Область | Hot Chocolate |
| Стан | реалізовано; перевірено модульними тестами (38: SQL пакета, відповідність ключів рядкам, права, маски, партиції, збій, перемикач) і на Trino 435 (6: один запит на пакет, `char`-ключ, ключ із двома рядками, `[UseFirstOrDefault]` / `[UseSingleOrDefault]`); на живій Athena не запускалось |
| Хто керує | сервер: типово увімкнено; `BatchByKey` — глобально, для сутності або поля (шари налаштувань, [API-20](API-20-settings-layers.md)); вікно — `RelationBatchWindow`. Клієнт нічого не вмикає: він бачить лише, що кілька полів за ключем в одному запиті коштують один запит |

## Призначення

Поле «запис за ключем» (`order(id: "…")` від `AddAthenaEntity`, [HC-02](HC-02-schema-without-code.md)) і поле, яке автор написав сам (власник кожного допису зі сторінки), читали Athena окремим запитом на кожне звертання. Запит до Athena коштує секунди й гроші, тож сторінка з п'ятдесяти дописів із власником у кожного була п'ятдесятьма запитами. Тепер ключі, які поля попросили в межах одного вікна, читаються одним `WHERE key IN (...)`, а кожне поле отримує свій рядок.

Усе це робить `BatchDataLoader` на кожну «форму» поля. Формою названо те, що в запиті, крім ключа, однакове: таблиця, вибрані колонки, умови сервера й клієнта.

## Використання

Згенероване поле нічого не вимагає: псевдоніми одного поля в одному запиті стають одним запитом.

```graphql
{
  a: order(id: "o-1") { id region }
  b: order(id: "o-2") { id region }
  c: order(id: "o-3") { id region }
}
```

```sql
SELECT "id", "region" FROM "sales"."orders" WHERE "id" IN ('o-1', 'o-2', 'o-3') LIMIT 1001
```

Поле, написане вручну, читає рядок за ключем через `AthenaByKeyAsync`: він і є завантажувачем.

```csharp
[ExtendObjectType(typeof(Post))]
public class PostFields
{
    // Колонку ключа, за яким читається власник, треба позначити, інакше вона не вибереться з допису.
    [AthenaRequires(nameof(Post.AuthorId))]
    public ValueTask<Author?> GetAuthor([Parent] Post post, IResolverContext context, CancellationToken cancellationToken)
        => context.AthenaByKeyAsync<Author>("db.authors", post.AuthorId, cancellationToken: cancellationToken);
}
```

```graphql
{ posts { id author { id name } } }
```

```sql
SELECT "id", "name" FROM "db"."authors" WHERE "id" IN ('a-1', 'a-2') LIMIT 1001
```

Ключ береться з `[AthenaKey]` сутності або з `Id` ([GQL-09](GQL-09-entity-key.md)). Колонку, яка не ключ, задає вираз; таких рядків може бути кілька, тоді поле отримує один із них:

```csharp
context.AthenaByKeyAsync<Author, string?>("db.authors", a => a.Email, post.AuthorEmail, cancellationToken: cancellationToken);
```

Умову, яку сервер ставить на рядок, додає третій параметр. Вона входить у пакет: поля з різними умовами читаються різними запитами.

```csharp
context.AthenaByKeyAsync<Author>("db.authors", post.AuthorId, q => q.Where(a => a.Active, true), cancellationToken);
```

```sql
SELECT "id" FROM "db"."authors" WHERE "active" = true AND "id" IN ('a-1', 'a-2') LIMIT 1001
```

## Що керує

| Що | Хто | Як |
| --- | --- | --- |
| вимкнути пакетування | сервер | `AddAthenaGateway(o => o.BatchByKey = false)`; для сутності — `Settings = s => s.BatchByKey = false` у `AddAthenaEntity`; для поля — `services.ConfigureAthenaField("Query.order", s => s.BatchByKey = false)`; `AthenaSettings.BatchByKey` і `[AthenaSettings(BatchByKey = false)]` на класі, методі чи властивості. Без пакетування кожне поле має запит `WHERE "id" = '…' LIMIT 1` |
| вікно, у яке збираються ключі | сервер | `RelationBatchWindow`, те саме, що в зв'язків ([BUG-21](BUG-21-relation-batch-window.md)): 50 мс типово |
| ключ, за яким читається | сервер | `[AthenaKey]` / `Id` сутності; друге перевантаження `AthenaByKeyAsync` — довільна колонка |
| умова на рядок | сервер | параметр `configure`, а для згенерованого поля — фільтр рядків сутності ([SEC-03](SEC-03-row-filters.md)); вирази умов — [SEC-09](SEC-09-server-predicate-expressions.md) |

## Як складається пакет

| Правило | Приклад |
| --- | --- |
| один запит на форму: поля з тими самими колонками, умовами й аргументами | `a: order(id: "o-1") { id }` і `b: order(id: "o-2") { id }` — один запит; `{ region }` у третього — запит із `"region", "id"` окремо |
| форма не залежить від ключа | ключі різних полів — це лише список `IN`; повторний ключ читається один раз |
| один ключ читається як завжди | `SELECT "id" FROM "sales"."orders" WHERE "id" = 'o-1' LIMIT 1` — запит не змінився |
| колонка ключа читається, навіть коли клієнт її не вибрав | `SELECT "region", "id" … WHERE "id" IN (…)`: рядки впізнають за ключем |
| ключ без рядка дає `null`, інші ключі свої рядки зберігають | `c: order(id: "none")` — `null` |
| ключів більше за `MaxLimit` — кілька запитів по `MaxLimit` ключів | при `MaxLimit = 2` п'ять ключів: два запити з двома ключами й один звичайний |
| довгий список розбивається за довжиною запиту ([SRC-12](SRC-12-composite-relation-keys.md)): кожна частина читається своїм запитом, ключі не губляться | `MaxQueryLength` менша за запит на чотири ключі — кілька запитів з частиною ключів |
| ключ іншого числового типу, ніж колонка, приводиться до типу колонки | `int` у допису й `long` у ключі власника: рядок знаходиться |
| ключ, що не приводиться до типу колонки, читається окремо | `WHERE "id" = … LIMIT 1`, без пакета |
| у ключа кілька рядків — поле бере перший | так само, як поле, що читає ключ окремо |
| `char(n)`-ключ знаходить рядок із будь-якими пробілами в кінці | `code: "abcde "` знаходить `abcde`: рядки приходять без доповнення, ключ порівнюється так само |

## Права, маски й обмеження

- Права діють на кожне поле окремо, ще до пакета: згенероване поле вимагає права фільтрувати за ключем, і користувач без нього отримує `ATHENA_COLUMN_FORBIDDEN` на кожен псевдонім, а запит не виконується ([SEC-04](SEC-04-column-authorization.md)). Поле, що просить колонку без права читання, отримує помилку, а решта полів читається своїм пакетом.
- Ключ, який користувач бачить замаскованим ([SEC-10](SEC-10-column-masking.md)), порівнюється й зіставляється так, як він його бачить: у `IN` стоїть вираз маски, рядки приходять із замаскованим ключем. Згенероване поле так і працює. У `AthenaByKeyAsync` ключ дає сервер, а не клієнт, і відкрити його реальне значення не можна, тому там замаскований ключ відхиляється з `ATHENA_COLUMN_FORBIDDEN` («…which it is loaded by, is masked»), як у зв'язків.
- Умова сервера (фільтр рядків сутності, `configure`) і перевірка партицій діють на пакет, як на звичайний запит. Ключ — не партиція, тож таблиця, що вимагає партиції, відхиляє поле за ключем, як і раніше.
- Збій запиту падає на всі поля пакета: кожне дає помилку й `null`.
- Ключ `null` у `AthenaByKeyAsync` не має рядка й не коштує запиту.
- Ключ, який не унікальний, читається так само, як одним полем: поле отримує один із рядків. У пакеті рядки читаються всі, і якщо їх більше за `MaxLimit`, запит відхиляється як `ATHENA_RESULT_TRUNCATED`, а не губить ключі мовчки.
- Пакет збирається за вікно: одне поле також чекає його (50 мс типово), бо не знає, чи прийдуть сусіди. `RelationBatchWindow = TimeSpan.Zero` не чекає, але все ще об'єднує поля, які рушій розв'язав разом.
- Завантажувач живе один запит GraphQL: два запити одного клієнта не об'єднуються.

## `[UseFirstOrDefault]` і `[UseSingleOrDefault]`

Поле, що повертає `IExecutable<T>` з цими атрибутами, працює: виконуваний запит бібліотеки читає один рядок із `LIMIT 1` для `UseFirstOrDefault` і два рядки з `LIMIT 2` для `UseSingleOrDefault`; два рядки там — помилка, ні одного — `null`. Умови клієнта (`where`) входять у запит як завжди.

```csharp
[UseFirstOrDefault, UseFiltering]
public IExecutable<Order> GetFirstOrder(IResolverContext context) => context.AthenaQuery<Order>("sales.orders");
```

```sql
SELECT "id", "region" FROM "sales"."orders" WHERE "id" = 'o-2' LIMIT 1
```

Такі поля пакетом не читаються: умова приходить у `where` і може бути будь-якою, а не рівністю ключа. Для пакета пишуть `AthenaByKeyAsync`.

## Пов'язані пункти

- [HC-02](HC-02-schema-without-code.md) — згенероване поле за ключем
- [HC-05](HC-05-greendonut-data.md) — `QueryContext<T>` і `Page<T>` у завантажувачі, який автор пише сам
- [HC-06](HC-06-nested-connections.md) — сторінка на кожного батька
- [SRC-01](SRC-01-relations-with-dataloader.md) — зв'язки через DataLoader
- [BUG-21](BUG-21-relation-batch-window.md) — вікно пакетування
- [GQL-09](GQL-09-entity-key.md) — ключ сутності

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
