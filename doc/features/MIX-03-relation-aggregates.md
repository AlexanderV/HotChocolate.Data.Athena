# MIX-03. Кількість і агрегати дочірніх рядків на кожного батька

| | |
| --- | --- |
| Область | SQL: джерела, зв'язки, формати таблиць |
| Стан | реалізовано; перевірено модульними тестами (33 у `RelationAggregateTests`) і на Trino 435 (8 у `RelationAggregateTrinoTests`); на живій Athena не запускалося |
| Хто керує | клієнт: які функції й колонки рахувати (вибором полів) і які рядки брати (`where`). Сервер: яка властивість є агрегатом зв'язку, ключі, умова зв'язку, що дозволено рахувати, права, маски, ліміти |

## Призначення

Зв'язок ([SRC-02](SRC-02-declarative-relations.md)) віддає самі дочірні рядки. Щоб показати лише «скільки їх» чи «на яку суму», клієнтові довелося б вантажити всі рядки, а серверові — читати їх з Athena. Агрегат зв'язку віддає один об'єкт на батька з числами, які рахує сама Athena, і всі батьки сторінки обслуговує один запит із `GROUP BY` за ключем зв'язку, а не по запиту на батька.

## Використання

Сервер оголошує властивість типу `AthenaAggregateRow` з `[AthenaRelationAggregate<TChild>]`. Ключі, таблиця, `Predicate`, `ParentPartition` і `ChildPartition`, `AllowFullScan` — ті самі, що в `[AthenaRelation]` ([SRC-29](SRC-29-relation-settings.md), [SRC-12](SRC-12-composite-relation-keys.md)):

```csharp
public class Zone
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    [AthenaRelationAggregate<AnimalLog>("logs", nameof(Id), nameof(AnimalLog.Zone))]
    public AthenaAggregateRow? Stats { get; set; }

    // Лише живі; тип називається інакше, бо дозволяє інше.
    [AthenaRelationAggregate<AnimalLog>("logs", nameof(Id), nameof(AnimalLog.Zone), Predicate = "\"alive\" = true",
        Name = "Narrow", Functions = AthenaAggregateFunctions.Count | AthenaAggregateFunctions.Max, AggregateFields = [nameof(AnimalLog.Weight)])]
    public AthenaAggregateRow? NarrowStats { get; set; }
}
```

Клієнт вибирає функції й колонки так само, як в агрегації сутності ([AGG-02](AGG-02-client-shaped-aggregations.md)), але без `keys`, `groupBy`, `having`, `order`, `skip` і `take`: об'єкт один на батька.

```graphql
{
  zones {
    name
    stats(where: { species: { neq: "x" } }) {
      count
      sum { weight }
      max { species }
      lions: count(where: { species: { eq: "lion" } })
    }
  }
}
```

```sql
SELECT "zone" AS "athena_pk0", count(*) AS "count", sum("weight") AS "sum_weight", max("species") AS "max_species", count(*) FILTER (WHERE "species" = 'lion') AS "count_f…"
FROM "logs" WHERE "species" <> 'x' AND "zone" IN ('A', 'B', 'C') GROUP BY "zone" LIMIT 1001
```

Поле типу результату не додається до фільтра й сортування батьків (`Zone.stats` немає ні в `ZoneFilterInput`, ні в `ZoneSortInput`), а в тип сутності воно не входить як колонка: запит `{ zones { id name } }` читає лише `id` і `name`.

## Особливості й обмеження

- **Один запит на вибір поля.** Усі батьки сторінки вибирають те саме поле однаково, тож їхні ключі збираються в один `IN` (складений ключ — `("region", "number") IN ((…), (…))`), а `GROUP BY` іде за ключем (або за ключем і партицією). Поля з різними `where` чи різним набором функцій — окремі запити, як і для зв'язку.
- **Батько без дочірніх рядків — група без рядків.** Для нього `count`, `countDistinct` і `approxDistinct` дорівнюють `0`, решта функцій — `null`, як Athena відповідає на агрегацію без ключів над порожньою множиною (перевірено на Trino 435). Те саме для батька без ключа (`null` у колонці ключа) або без партиції: до запиту він не входить, а коли такі всі батьки, запиту до дочірньої таблиці немає зовсім.
- **Партиції батьків.** З `ParentPartition` і `ChildPartition` дочірня таблиця читається з партицій, які мають батьки сторінки: `WHERE "day" IN (…) AND "orderid" IN (…) GROUP BY "orderid", "day"`; ключ одного батька в партиції іншого нікому не належить і відкидається. Дочірня таблиця з `[AthenaPartition]` без цього вимагає умови на партицію в `where` поля, якщо зв'язок не дозволяє повне сканування (`AllowFullScan = true`, [COST-02](COST-02-partition-filter-guard.md)).
- **Умови сервера діють усюди.** `Predicate` зв'язку ([SRC-29](SRC-29-relation-settings.md)), фільтри рядків дочірньої сутності ([SEC-03](SEC-03-row-filters.md)), право `Aggregate` на колонку функції й право `Filter` на колонки `where` поля ([SEC-04](SEC-04-column-authorization.md)), маски колонок ([SEC-10](SEC-10-column-masking.md)): функція над замаскованою колонкою рахує за маскою. `count` не потребує колонки, тому права на колонки його не зачіпають.
- **Скільки груп — стільки й рядків.** Результат — це не більше однієї групи на ключ батька (і партицію), тож ліміт `MaxLimit` (тисяча) для нього — це ліміт пакета батьків. Якщо груп більше за ліміт, запит не повертає обрізаний результат, а відмовляє з `ATHENA_RESULT_TRUNCATED` ([BUG-17](BUG-17-truncated-results.md)): неповна кількість — гірше за помилку. Запит бере на один рядок більше за ліміт (`LIMIT 1001`), щоб це розпізнати.
- **Налаштування як в агрегації сутності.** `Name` (початок назв типів, типово `{Тип}{Властивість}`: `ZoneStatsAggregate`, `ZoneStatsSumFields`), `Functions`, `AggregateFields`, `MaxCollected`, `FieldFilters`, `MaxFieldFilters` ([AGG-21](AGG-21-aggregation-settings.md)). Два поля, які дозволяють різне, потребують різних `Name`. Порожній дозвіл (`Functions = None`) зупиняє побудову схеми повідомленням «nothing to return».
- **Помилки оголошення зупиняють побудову схеми**, а не перший запит: властивість не типу `AthenaAggregateRow`, `Join`, `UniqueKey` і `MaxPerParent` (вони для самих рядків), ключ, якого немає в сутності, і ключі типів, яких не порівняти.
- **Не вміє.** Групувати рядки батька за чимось іншим, ніж ключ зв'язку (для цього — агрегація сутності з `where` за ключем), відсортувати чи відфільтрувати батьків за агрегатом (немає в `ZoneFilterInput` і `ZoneSortInput`; фільтр «є пов'язані рядки» — [SRC-08](SRC-08-filter-by-related-rows.md)), курсорні сторінки й `skip`/`take` (агрегат один на батька).
- **Що змінилося за замовчуванням.** Нічого для наявних схем: поле з'являється лише з новим атрибутом. `AthenaRelationAttribute` більше не `sealed` (від нього успадковано атрибут агрегата), а запит з `RequireComplete` для агрегації, який раніше ігнорувався, тепер перевіряє повноту результату (його вживає лише це поле).

## Перевірено

Модульні тести (33 у `RelationAggregateTests`) і Trino 435 (8 у `RelationAggregateTrinoTests`). Модульні: запит на всіх батьків (SQL), функції за вибором і відповіді з `null` для порожньої групи, непотрібне не рахується, лише ключ батька читається, `where` поля й функції, поля з різними умовами окремо, `Predicate`, батько без ключа (і без запиту, коли такі всі), складений ключ, партиції батьків, партиційна дочірня таблиця з `AllowFullScan`, більше груп за ліміт, права `Aggregate` і `Filter`, маска, фільтри рядків сервера, форма типу (немає `keys`, немає в `ZoneFilterInput` і `ZoneSortInput`), налаштування, помилки оголошення (тип, `Join` і `MaxPerParent`, ключі, типи ключів, порожній дозвіл), властивість не колонка. Trino: кількість і підсумки на кожного клієнта, клієнт без замовлень (нулі лише в лічильниках, решта `null`), `where` поля, `where` функції, `Predicate`, поле вкладеного рядка (`addressZip`), фільтр рядків сервера, один запит на всіх батьків (для двох полів — два). 40 мутацій: 38 спіймано, дві не міняли результату, і код, що їх допускав, прибрано (`Sortable = false` атрибута: сортування за зв'язком потребує `Join`, а він тут відхилений; `DefaultGroupBy = null`: він і так порожній). На живій Athena не запускалося.

## Пов'язані пункти

- [SRC-02](SRC-02-declarative-relations.md) — декларативні зв'язки
- [SRC-12](SRC-12-composite-relation-keys.md) — складені ключі зв'язків
- [SRC-29](SRC-29-relation-settings.md) — предикат і вікно пакетування зв'язку
- [AGG-02](AGG-02-client-shaped-aggregations.md) — агрегація з GraphQL
- [AGG-21](AGG-21-aggregation-settings.md) — що сервер дозволяє в агрегації
- [AGG-01](AGG-01-aggregations.md) — агрегат, який пише сервер
- [COST-02](COST-02-partition-filter-guard.md) — обов'язковий фільтр по партиціях
- [BUG-17](BUG-17-truncated-results.md) — повнота пакетних читань
- [MIX-09](MIX-09-aggregate-relations.md) — зв'язок у типі результату агрегації: агрегат рядків групи у типі результату
- [MIX-10](MIX-10-aggregation-key-relations.md) — Зв'язок у `keys` клієнтської агрегації: агрегат пов'язаних рядків групи
- [AGG-13](AGG-13-statistical-aggregates.md) — Агрегат зв'язаних рядків отримує ті самі статистичні поля

[Усі можливості](README.md) · [Чекліст](../checklist.md)
