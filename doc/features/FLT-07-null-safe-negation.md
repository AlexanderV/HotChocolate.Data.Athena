# FLT-07. `neq` і `nin`, які бачать рядки без значення

| | |
| --- | --- |
| Область | SQL: фільтри, сортування, оператори |
| Стан | реалізовано |
| Хто керує | клієнт — обирає оператори `neqOrNull` / `ninOrNull`; сервер — задає, як поводяться звичайні `neq` / `nin`, глобально, на сутність і поле |

## Призначення

У SQL `<>` і `NOT IN` ніколи не істинні для `NULL`, тому `{ customer: { neq: "acme" } }` не повертає замовлень без клієнта, хоча для людини «не acme» означає й «без клієнта». Клієнт GraphQL зазвичай чекає саме цього, а отримує менше рядків без жодного попередження. Тепер клієнт може попросити рядки без значення окремим оператором, а сервер — зробити так поведінку звичайних `neq` / `nin`.

## Використання

Оператори з'являються з `AddAthenaFiltering()` поруч із кожним `neq` і `nin`: у рядків, чисел, дат, enum і булевих полів.

```graphql
{ orders(where: { customer: { neqOrNull: "acme" } }) { id } }
{ orders(where: { customer: { ninOrNull: ["acme", "globex"] } }) { id } }
```

```sql
SELECT "id" FROM "orders" WHERE ("customer" IS NULL OR "customer" <> 'acme') LIMIT 100
SELECT "id" FROM "orders" WHERE ("customer" IS NULL OR "customer" NOT IN ('acme', 'globex')) LIMIT 100
```

Сервер робить так звичайні `neq` і `nin` — глобально, на сутність чи поле ([API-20](API-20-settings-layers.md)):

```csharp
builder.Services.AddAthenaGateway(o => o.NegationMatchesNull = true);

[UseFiltering]
[AthenaSettings(NegationMatchesNull = true)]
public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");

o.Entities[nameof(Order)] = new AthenaSettings { NegationMatchesNull = true };
```

Значення `false` на полі чи сутності повертає SQL-поведінку там, де глобально ввімкнено нову.

## Особливості й обмеження

- **`null` у значенні просить рядки зі значенням.** `neqOrNull: null` — це `IS NOT NULL`, як і `neq: null`. Список із `null` (`ninOrNull: ["acme", null]`) виключає й рядки без значення: `"customer" NOT IN ('acme')`. Так само поводяться `neq` і `nin`, коли сервер увімкнув `NegationMatchesNull`.
- Порожній список (`ninOrNull: []`, а з `NegationMatchesNull` і `nin: []`) лишає всі рядки: `true`.
- **Масиви:** у `some` / `all` / `none` оператори діють на елементи: `tags: { some: { neqOrNull: "x" } }` → `any_match("tags", x -> (x IS NULL OR x <> 'x'))`. `NegationMatchesNull` діє й там.
- Інші заперечення (`ncontains`, `nstartsWith`, `ngt`…) лишаються такими, як у SQL: рядки без значення вони не повертають.
- **Партиції:** заперечення не звужує партицію, тож ні `neqOrNull`, ні `ninOrNull` не задовольняють перевірку фільтра по партиціях ([COST-02](COST-02-partition-filter-guard.md)). Для дати в партиції, що зберігається в іншій формі ([COST-08](COST-08-partition-date-formats.md)), порівняння пишеться з її збереженою формою, як і для `neq`.
- Список `ninOrNull` рахується в межу довжини списку фільтра ([SEC-05](SEC-05-filter-complexity-limits.md)).
- **Агрегації:** `where` поля агрегації поводиться так само.
- Фільтр перекладається в SQL під час створення запиту, тому `NegationMatchesNull` задається атрибутом, шаром сутності чи поля або глобально; `.WithSettings(...)` у коді резолвера його вже не змінює.
- Оператори додає `TypeInterceptor` до кожного типу фільтра, де є `neq` / `nin`; власний `PrestoFilterVisitor` ([FLT-06](FLT-06-custom-filter-operators.md)) отримує нові оператори з ідентифікаторами `AthenaFilterOperations.NotEqualsOrNull` і `NotInOrNull`. Звичайні `neq` / `nin` з `NegationMatchesNull` бібліотека загортає сама, тож перевизначений `VisitOperation` для них отримує операцію як є. Вимкнути оператори окремо можна: [FLT-23](FLT-23-disable-filter-operators.md).
- Перевірено на Trino 435: рядки без значення повертаються саме в описаних випадках.

## Пов'язані пункти

- [FLT-01](FLT-01-scalar-filters.md) — Скалярні фільтри
- [FLT-02](FLT-02-array-and-nested-filters.md) — Масиви і вкладені структури
- [FLT-03](FLT-03-string-operators.md) — Розширені оператори рядків
- [FLT-06](FLT-06-custom-filter-operators.md) — Власні оператори фільтра
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
