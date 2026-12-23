# SEC-05. Обмеження складності фільтра

| | |
| --- | --- |
| Область | Безпека й авторизація |
| Стан | реалізовано |
| Хто керує | сервер — у налаштуваннях і атрибутом на полі |

## Призначення

Аргумент `where` — це дерево довільного розміру, яке шлюз перетворює на SQL. Без меж один клієнт може надіслати список `in` на сотні тисяч значень, тисячі умов, вкладених одна в одну, або регулярний вираз на кілька кілобайтів: рушій витратить час на розбір і виконання, а текст запиту впреться в межу Athena. Фільтр, що перевищує одну з чотирьох меж, відхиляється до старту — Athena його не бачить.

| Межа | Що рахується | Типово |
| --- | --- | --- |
| `MaxPredicates` | умови у `where`: кожен оператор кожного поля (`eq`, `gt`, `in`…), також усередині `some` / `all` / `none` | 100 |
| `MaxDepth` | вкладеність `and` / `or` / `some` / `all` / `none` одне в одне | 8 |
| `MaxListSize` | кількість значень в одному списку `in` / `nin` | 1000 |
| `MaxPatternLength` | довжина рядка в `contains`, `startsWith`, `endsWith`, їхніх запереченнях і варіантах без урахування регістру, у `like`, `nlike`, `ilike`, `nilike` ([FLT-13](FLT-13-like-operator.md)) та в `matches` | 256 |
| `MaxRelationFilters` | умови на пов'язану таблицю (`logs: { some: … }`): кожна — підзапит, який читає ту таблицю; `0` вимикає такі умови ([SRC-08](SRC-08-filter-by-related-rows.md)) | 4 |

## Використання

Клієнтові вмикати нічого не потрібно і вимкнути він нічого не може. Сервер задає межі глобально:

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.FilterLimits.MaxPredicates = 50;
    o.FilterLimits.MaxDepth = 4;
    o.FilterLimits.MaxListSize = 500;
    o.FilterLimits.MaxPatternLength = null;   // null знімає межу
});
```

і на окремому полі — атрибутом поруч із `[UseFiltering]`. Задані в ньому значення замінюють глобальні, у більший чи менший бік; решта лишається глобальною:

```csharp
// Поле експорту: клієнт передає довгий список ідентифікаторів.
[UseFiltering]
[AthenaFilterLimits(MaxListSize = 20_000)]
public IExecutable<Order> GetOrdersByIds(IResolverContext context)
    => context.AthenaQuery<Order>("orders");

// Публічне поле: лише прості фільтри.
[UseFiltering]
[AthenaFilterLimits(MaxPredicates = 5, MaxDepth = 1, MaxPatternLength = 32)]
public IExecutable<Product> GetProducts(IResolverContext context)
    => context.AthenaQuery<Product>("products");
```

Атрибут працює також на властивості зі зв'язком ([SRC-02](SRC-02-declarative-relations.md)) і на полі агрегації ([AGG-02](AGG-02-client-shaped-aggregations.md)). Щоб зняти межу на полі, задайте `AthenaFilterLimitsAttribute.Unlimited`.

```graphql
{ products(where: { or: [{ and: [{ name: { contains: "a" } }] }] }) { id } }
```

```json
{ "errors": [{ "message": "The filter is nested deeper than 1 level of `and` / `or` / `some` / `all` / `none`.", "extensions": { "code": "ATHENA_FILTER_TOO_COMPLEX" } }] }
```

## Особливості й обмеження

- Глибина рахується так: `where: { a: { eq: 1 } }` — 0, `where: { or: [...] }` — 1, `or` усередині `and` — 2. Вкладений об'єкт `row` глибини не додає.
- `any` на масиві й кожен оператор усередині `some` / `all` / `none` — окремі умови.
- У власному операторі ([FLT-06](FLT-06-custom-filter-operators.md)) список перевіряється за `MaxListSize`, а рядок — за `MaxPatternLength`.
- Аргумент `having` агрегації ([AGG-04](AGG-04-having-approximate-rollup.md)) рахується окремо від `where` за тією самою межею `MaxPredicates`: кожне порівняння (`gt`, `lte`…) — одна умова.
- Довжина рядка в `eq`, `neq`, `in`, `nin` та `ieq` не обмежується: це значення, а не шаблон. Текст запиту загалом обмежує сама Athena (262 144 байти).
- Межі стосуються лише того, що надіслав клієнт. Серверні предикати ([SEC-02](SEC-02-server-predicates.md)), фільтри рядків ([SEC-03](SEC-03-row-filters.md)) і список ключів пакетного запиту зв'язку не рахуються.
- Hot Chocolate має власний аналіз вартості запиту, який може відхилити великий фільтр раніше, зі своєю помилкою; ці межі діють після нього.
- Межі на сутність задають шари налаштувань ([API-20](API-20-settings-layers.md)): `MaxFilterPredicates`, `MaxFilterDepth`, `MaxFilterListSize`, `MaxFilterPatternLength`, `MaxFilterRelations`; `[AthenaFilterLimits]` на полі сильніший за них. На користувача — ще ні (TEN-04). Кількість ключів групування в агрегації обмежує `MaxGroupKeys` ([AGG-21](AGG-21-aggregation-settings.md)); кількість ключів сортування не обмежується.

## Пов'язані пункти

- [FLT-01](FLT-01-scalar-filters.md) — Фільтрація за скалярними полями
- [FLT-02](FLT-02-array-and-nested-filters.md) — Фільтри за масивами і вкладеними структурами
- [FLT-03](FLT-03-string-operators.md) — Розширені оператори рядків
- [FLT-06](FLT-06-custom-filter-operators.md) — Власні оператори фільтра
- [COST-03](COST-03-offset-limit.md) — Межа для `skip`
- [OBS-13](OBS-13-audit-of-refusals.md) — Аудит відмов до запиту: фільтр понад межу має запис аудиту
- [SRC-08](SRC-08-filter-by-related-rows.md) — Фільтр батьківських рядків за пов'язаною таблицею
- [FLT-13](FLT-13-like-operator.md) — `MaxPatternLength` діє й на `like`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
