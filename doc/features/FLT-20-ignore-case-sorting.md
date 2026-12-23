# FLT-20. Сортування без урахування регістру

| | |
| --- | --- |
| Область | SQL: фільтри, сортування, оператори |
| Стан | реалізовано; перевірено модульними тестами (63 випадки в `IgnoreCaseSortTests` і 1 змінений в `ServerOrderTests`) і на Trino 435 (23 випадки в `IgnoreCaseSortTrinoTests`); на живій Athena не запускалося |
| Хто керує | клієнт: шість нових значень у `order` над текстовими полями. Сервер: чи є вони в схемі (`AddAthenaSorting(ignoreCase:)`), чи дозволені (`SortIgnoreCase` у шарах налаштувань), і порядок сервера з `IGNORE CASE` |

## Призначення

Рушій порівнює текст за кодами символів: `ORDER BY "name"` ставить `Zed` і `ALICE` перед `alice`, а `Émile` після `zed`. Для списку імен чи назв, який бачить людина, це порядок навиворіт. [FLT-03](FLT-03-string-operators.md) дав клієнтові порівняння без урахування регістру (`ieq`, `icontains`), а сортування лишалося лише точним. Тепер `order` має ще шість значень, які сортують текст за `lower(колонка)`.

## Використання

```csharp
builder.Services.AddGraphQLServer()
    .AddQueryType<Query>()
    .AddAthenaFiltering()
    .AddAthenaSorting();                 // шість значень є, коли не сказано ignoreCase: false
```

```graphql
{ people(order: [{ name: ASC_IGNORE_CASE }, { id: ASC }]) { name } }
```

```sql
SELECT "name" FROM "people" ORDER BY lower("name") ASC, "id" ASC LIMIT 100
```

| Значення | SQL |
| --- | --- |
| `ASC_IGNORE_CASE`, `ASC_NULLS_LAST_IGNORE_CASE` | `lower("name") ASC` |
| `DESC_IGNORE_CASE`, `DESC_NULLS_LAST_IGNORE_CASE` | `lower("name") DESC` |
| `ASC_NULLS_FIRST_IGNORE_CASE` | `lower("name") ASC NULLS FIRST` |
| `DESC_NULLS_FIRST_IGNORE_CASE` | `lower("name") DESC NULLS FIRST` |

Значення можна мішати в одному `order` зі звичайними: `[{ name: ASC_IGNORE_CASE }, { name: DESC }, { id: ASC }]` дає `ORDER BY lower("name") ASC, "name" DESC, "id" ASC`. Це способи розрізнити `bob` і `Bob`, які `lower` вважає рівними. Значення, яке читає клієнт, лишається таким, яким воно збережене: `lower` стоїть лише в `ORDER BY`.

Сервер керує цим на кількох рівнях:

```csharp
.AddAthenaSorting(ignoreCase: false)                              // у схемі значень немає взагалі

builder.Services.AddAthenaGateway(o =>
{
    o.SortIgnoreCase = false;                                      // у схемі є, але клієнт отримує відмову скрізь…
    o.Entities["Person"] = new() { SortIgnoreCase = false };       // …для сутності
    o.Fields["Query.people"] = new() { SortIgnoreCase = true };    // …а на цьому полі знову можна
    o.Operations["6f3c0b5e…"] = new() { Query = { SortIgnoreCase = false } };   // для відомої операції (COST-18)
});

[UseSorting]
[AthenaSettings(SortIgnoreCase = false)]                          // для одного поля
public IExecutable<Person> GetStrict(IResolverContext context) => context.AthenaQuery<Person>("people");

builder.Services.AddAthenaUserSettings(c => c.Principal == "free" ? new AthenaUserSettings { Query = { SortIgnoreCase = false } } : null);   // для користувача (TEN-04)
```

Порядок самого сервера ([GQL-16](GQL-16-server-sort-order.md)) теж може не зважати на регістр. У рядку налаштувань `IGNORE CASE` стоїть останнім, після напрямку й `NULLS FIRST` / `NULLS LAST`; у fluent-методах — аргумент `ignoreCase`:

```csharp
[AthenaSettings(DefaultOrder = "Name DESC NULLS FIRST IGNORE CASE, Id")]
[AthenaSettings(ForcedOrder = "Name IGNORE CASE")]

context.AthenaQuery<Person>("people").OrderByDefault(p => p.Name, descending: true, nullsFirst: true, ignoreCase: true).ThenByDefault(p => p.Id);
context.AthenaQuery<Person>("people").OrderBy(p => p.Name, ignoreCase: true).ThenBy(p => p.Id, descending: true);
```

## Особливості й обмеження

- **Лише текст.** Значення з `IGNORE_CASE` приймають колонки зі збереженим типом `string` (також `string?`), обчислювані колонки такого типу (`AthenaExpression`), текстові поля `row` ([MIX-01](MIX-01-nested-row-sorting.md)) і текстові колонки приєднаних зв'язків ([SRC-13](SRC-13-sort-by-related-column.md)). Для числа, дати чи нетекстового поля `row` (`address.zip`) клієнт дістає `ATHENA_INVALID_SORT`: «`age` is not text: only text can be sorted ignoring case.»; запиту до Athena немає. Порядок сервера з `IGNORE CASE` над не текстом — помилка налаштування сервера (`InvalidOperationException`), як і інша помилка в його порядку.
- **Відмова сервера.** Коли `SortIgnoreCase` вимкнено для сутності, поля, операції чи користувача, а клієнт обрав значення з `IGNORE_CASE`, він дістає `ATHENA_SORT_IGNORE_CASE_DISABLED`: «Sorting `name` ignoring case is not available here.»; запиту до Athena немає. Типове значення `true`: схема, у якій були `ASC_NULLS_FIRST` та інші, дістає ще шість значень, і жоден наявний запит не змінюється. Шари діють у порядку [API-20](API-20-settings-layers.md): вужчий шар може знову ввімкнути те, що вимкнув ширший. Звичайні значення (`ASC`, `DESC`, `*_NULLS_*`) цього параметра не стосується.
- **`.WithSettings(...)` у резолвері не діє на цей параметр.** Порядок клієнта читається, коли створюється запит, а `WithSettings` викликають уже після цього; тож він не може відмовити в порядку, який уже прочитано. Забороняти слід шарами, названими вище.
- **Що змінилося для наявного коду.** Запити, схеми й налаштування, які не вживають нових значень, дають ті самі інструкції. Текст помилки розбору порядку сервера тепер закінчується словами «, then `IGNORE CASE`.» (зміна одного очікуваного тексту в `ServerOrderTests`). `AddAthenaSorting`, `OrderBy` / `ThenBy` / `OrderByDefault` / `ThenByDefault` і `AthenaQueryDefinition.ServerSortItem` дістали останній необов'язковий параметр: вихідний код не змінюється, але зібрану проти старої версії збірку треба перекомпілювати.
- **Порядок сервера не обмежується цим параметром.** Сервер сортує за тим, що сам назвав: `SortIgnoreCase = false` не забороняє йому `Name IGNORE CASE` у `DefaultOrder` чи `ForcedOrder`.
- **Рівні за `lower` рядки.** `Bob`, `bob` і `BOB` рівні, і їхній порядок між собою не визначений, поки клієнт не додасть після значення звичайний елемент (`{ name: ASC }` чи `{ id: ASC }`). Сторінки з курсором ([GQL-05](GQL-05-cursor-paging.md)) завжди дописують ключ сутності в кінець порядку; якщо сам ключ текстовий і відсортований без урахування регістру, його звичайний порівняльний елемент дописується ще раз, і жоден рядок не губиться й не читається двічі.
- **Порядок сервера й порядок клієнта.** Колонка, відсортована з `IGNORE CASE` примусовим порядком, і та сама колонка у `order` клієнта без нього — два різні ключі: клієнт може розрізнити рівні за `lower` рядки (`ORDER BY lower("name") ASC, "name" DESC, "id" DESC`). Те саме значення з `IGNORE_CASE` над колонкою, яку сервер уже сортує з `IGNORE CASE`, відкидається, як і будь-яка повторна колонка ([GQL-16](GQL-16-server-sort-order.md)).
- **Курсори.** Курсор тримає значення так, як воно збережене (`["bob",2]`), а умова наступної сторінки порівнює `lower(колонка)` з `lower('bob')`: обидві сторони — та сама функція рушія. Це працює вперед і назад ([GQL-08](GQL-08-backward-cursor-paging.md)), з `NULLS FIRST` і `NULLS LAST`. Підписаний курсор ([SEC-08](SEC-08-signed-cursors.md)) прив'язаний до порядку з `lower`: курсор, узятий з іншого порядку, не приймається (`ATHENA_INVALID_CURSOR`). Сторінки за `skip` ([GQL-04](GQL-04-offset-paging.md)) і вкладені з'єднання на кожного батька ([HC-06](HC-06-nested-connections.md): `row_number() OVER (PARTITION BY … ORDER BY lower("name") DESC, "id" ASC)`, наступна сторінка — так само за `lower`) працюють так само.
- **`DISTINCT`** ([GQL-06](GQL-06-distinct.md)). Рушій відмовляє в `SELECT DISTINCT name … ORDER BY lower(name)` («ORDER BY expressions must appear in select list»; перевірено вручну на Trino 435). Тому бібліотека додає до `SELECT` прихований стовпець `lower("name") AS "athena_s1"`, сортує за ним і не віддає клієнтові; значення, яке він читає, лишається звичайним. У курсорних сторінках над `DISTINCT` до порядку дописується сама колонка: `bob` і `Bob` — різні рядки, і обидва мають потрапити на сторінки.
- **Колонки з правами й масками.** Сортувати за колонкою може той, хто має право `Sort` ([SEC-04](SEC-04-column-authorization.md)); без нього `ATHENA_COLUMN_FORBIDDEN` до запиту. Колонка з маскою ([SEC-10](SEC-10-column-masking.md)) сортується за `lower` її маски (`lower((IF(false, "name")))`), а коли її вибрано, — за `lower` її select-елемента: сортування не розкриває того, що маска приховала. Права й маски полів `row` і приєднаних колонок із `IGNORE_CASE` окремо не перевірялися.
- **Агрегація з текстовим ключем.** Групи агрегата, описаного кодом (`AthenaAggregate<TSource, TResult>` з `[UseSorting]`), сортуються так само: `GROUP BY "name" ORDER BY lower("name") ASC`. Агрегації, які клієнт збирає сам (`[UseAthenaAggregation]`, [AGG-02](AGG-02-client-shaped-aggregations.md)), мають власний тип порядку (`AthenaAggregateOrder`) і цього пункту не зачіпають.
- **Охоронці вартості.** Сортування не замінює умову за партицією: з `RequirePartitionFilter` запит із `order: [{ site: ASC_IGNORE_CASE }]` без `where` відхиляється ([COST-02](COST-02-partition-filter-guard.md)). `lower` стоїть у переліку вбудованих функцій перевірки джерел SQL ([SEC-11](SEC-11-sql-source-check.md)): `FakeRunner` модульних тестів звіряє з ним кожну інструкцію. Сортування за виразом не може спиратися на порядок, у якому лежать дані, а `lower` обчислюється для кожного рядка; витрат на це не вимірювано.
- **Що рушій робить з `lower` (Trino 435, перевірено тестами й вручну).** Текст порівнюється за кодами символів: `ALICE, Alice, Bob, Zed, _x, alice, bob, carl, zed, Émile, émile` — а `ORDER BY lower("name"), "id"` ставить поруч `_x, Alice, alice, ALICE, bob, Bob, carl, Zed, zed, Émile, émile`. Літери не з ASCII стоять після `z`: це порядок за результатом `lower` рушія, а не лінгвістичне впорядкування (`lower('İ')` дає рядок із двох символів). Тому обидві сторони порівняння курсора беруть `lower` рушія. Колонка `char(4)` сортується й обходиться курсором так само, доповнення пробілами в порівнянні не бере участі. Athena (її версія рушія, колації та `lower` для не-ASCII) не перевірялася.
- **Не охоплено: `QueryContext<T>` ([HC-05](HC-05-greendonut-data.md)).** Поле, що читає рядки через `QueryContext<T>`, дістає порядок як `SortDefinition`, який Hot Chocolate збирає сам і який знає лише напрям. Приклад HC-05 вживає `AddSorting()`, у якого нових значень немає, і там усе працює. З `AddAthenaSorting()` проба показала, що на такому полі `ASC_IGNORE_CASE` і `ASC_NULLS_FIRST` обидва дають `ORDER BY "name" DESC`: регістр не береться до уваги, а напрям змінюється. Те саме було й раніше зі значеннями [GQL-15](GQL-15-null-placement.md); тут не виправлено і тестом не закріплено.
- **Не охоплено: інше.** Fluent-запити динамічних рядків (`AthenaRowQuery.OrderBy`); порівняння за локаллю (`collate`) — рушій його не дає.

## Пов'язані пункти

- [FLT-03](FLT-03-string-operators.md) — Розширені оператори рядків
- [FLT-23](FLT-23-disable-filter-operators.md) — Вимкнення окремих операторів фільтра
- [GQL-02](GQL-02-sorting.md) — Сортування
- [GQL-15](GQL-15-null-placement.md) — Порядок `NULL` у сортуванні
- [GQL-16](GQL-16-server-sort-order.md) — Сортування з боку сервера
- [MIX-01](MIX-01-nested-row-sorting.md) — Сортування за вкладеними полями `row`
- [MIX-08](MIX-08-nested-sort-cursors.md) — Курсорні сторінки за полем рядка
- [SRC-13](SRC-13-sort-by-related-column.md) — Сортування батьківських рядків за колонкою пов'язаної таблиці
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань
- [COST-18](COST-18-operation-settings.md) — Налаштування й бюджет відомої операції
- [TEN-04](TEN-04-user-settings.md) — Шар користувача в налаштуваннях

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
