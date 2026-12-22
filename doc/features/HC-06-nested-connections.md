# HC-06. Пагінація вкладених зв'язків: `Connection<T>` на кожного батька

| | |
| --- | --- |
| Область | Hot Chocolate |
| Стан | реалізовано; перевірено на Trino 435 (сторінки вперед і назад, порядок із `NULL`, зв'язок за партицією, лічильники); на живій Athena не запускалося |
| Хто керує | клієнт — `first`, `after`, `last`, `before`, `where`, `order` на полі зв'язку, де сервер їх оголосив; сервер — сам зв'язок типу `Connection<T>`, `[UsePaging]`, межі `MaxPerParent`, `MaxLimit`, `DefaultPageSize` |

## Призначення

[SRC-03](SRC-03-rows-per-parent.md) дає на полі зв'язку `skip` і `take` для кожного батька, але це зсув, а не курсор: сторінку «після цього запису» так не попросити, а `totalCount` і `pageInfo` не мають де взятися. Тут той самий зв'язок читається як `Connection<T>`: кожен батьківський рядок отримує власну сторінку з курсорами, `pageInfo` і, коли її вибрано, `totalCount`. Сторінки всіх батьків сторінки зон читаються одним запитом до Athena, а підрахунок — другим, так що запитів не стає більше з кількістю батьків.

## Використання

Зв'язок оголошується властивістю типу `Connection<T>` з `[AthenaRelation]` і `[UsePaging]`; `[UseFiltering]` і `[UseSorting]` додають `where` і `order`.

```csharp
public class Zone
{
    public string Id { get; set; } = "";

    [AthenaRelation("logs", nameof(Id), nameof(AnimalLog.Zone))]
    [UsePaging(IncludeTotalCount = true)]
    [UseFiltering]
    [UseSorting]
    public Connection<AnimalLog> Logs { get; set; } = null!;
}
```

```graphql
{
  zones {
    id
    logs(first: 2, order: [{ species: DESC }]) {
      edges { cursor node { id species } }
      pageInfo { hasNextPage hasPreviousPage endCursor }
      totalCount
    }
  }
}
```

```sql
SELECT * FROM (
  SELECT "id", "species", "zone", row_number() OVER (PARTITION BY "zone" ORDER BY "species" DESC, "id" ASC) AS "athena_rn"
  FROM "logs" WHERE "zone" IN ('A', 'B')
) WHERE "athena_rn" <= 3 ORDER BY "athena_rn" LIMIT 1001

SELECT "zone", count(*) AS "athena_total" FROM "logs" WHERE "zone" IN ('A', 'B') GROUP BY "zone"
```

Рядків на один більше за сторінку: так видно, чи є наступна. Другий запит є лише тоді, коли клієнт вибрав `totalCount`; а коли вибрано самий `totalCount` без `edges`, `nodes` і `pageInfo`, не читається перший. `endCursor`, який отримав батько, повертається як `after`, і сторінка продовжується умовою ключа, яка стоїть у `WHERE` пакета: `("species" < 'wolf' OR "species" IS NULL) OR ("species" = 'wolf' AND "id" > 'l-5')`.

| Що | Хто | Як |
| --- | --- | --- |
| є сторінки в зв'язку | сервер | властивість типу `Connection<T>` і `[UsePaging]` на ній |
| `first`, `after`, `last`, `before` | клієнт | як на будь-якому полі сторінок; сторінка кожного батька рахується окремо |
| `where`, `order` | клієнт | якщо сервер поставив `[UseFiltering]`, `[UseSorting]`; діють на сторінки й на лічильники всіх батьків |
| розмір сторінки без `first` і `last` | сервер | `DefaultPageSize` у `[UsePaging]` (за замовчуванням 10), не більше `MaxLimit` |
| не більше стількох рядків у сторінці | сервер | `[AthenaRelation(MaxPerParent = n)]`: це межа розміру сторінки (на відміну від списку SRC-03, де це межа всіх рядків батька); клієнт може попросити менше, не більше |
| `first` або `last` понад `MaxLimit` | сервер | зменшується до `MaxLimit` або відхиляється (`TakeOverLimit`, `@athena(strict: true)`, [COST-22](COST-22-limit-overflow-policy.md)) |
| межі й умови зв'язку | сервер | `[AthenaSettings]` на властивості, `Predicate`, типові й примусові умови сервера ([SRC-29](SRC-29-relation-settings.md)) |
| підписані курсори | сервер | `CursorSigningKey`, як на звичайному полі |

## Особливості й обмеження

- **Один запит на всіх батьків.** Вікно `row_number() OVER (PARTITION BY ключ ORDER BY порядок, ключ сутності)` нумерує рядки кожного батька, а відбираються перші `first + 1`. Порядок такий самий, як у `ToConnectionAsync` для поля верхнього рівня: порядок із `order`, а за ним ключ дочірньої сутності (`[AthenaKey]` або `Id`), тож сторінки слідують одна за одною. Для `last` / `before` порядок обернений, а сторінка розгорнута назад.
- **`hasNextPage` і `hasPreviousPage`** такі самі, як на полі верхнього рівня: вперед `hasNextPage` каже, що в батька є ще рядки, а `hasPreviousPage` — що передано `after`; назад навпаки. Батько без рядків отримує порожню сторінку.
- **Курсор прив'язаний до порядку й фільтра, а не до батька й пакета.** Підпис (якщо є `CursorSigningKey`) бере порядок і умови поля без списку ключів пакета, тому курсор лишається чинним, коли наступну сторінку читає інший пакет (наприклад, сторінку одного батька). Курсор одного батька можна передати й полю іншого: він означає місце в порядку, а не батька. Змінений курсор відхиляється з `INVALID_CURSOR`, запит до таблиці не йде.
- **Пакет усіх батьків обмежений.** Усі `first + 1` рядки всіх батьків разом мають вміститися в `MaxLimit` (глобально чи `[AthenaSettings]` на властивості); інакше поле повертає `ATHENA_RESULT_TRUNCATED` ([BUG-17](BUG-17-truncated-results.md)), а не мовчки обрізану сторінку. Це значить, що `first` великого розміру на сторінці з багатьма батьками треба зменшити.
- **`totalCount`** рахується другим запитом `count(*) … GROUP BY ключ` без курсора й без `first`: це кількість усіх рядків батька, що задовольняють `where`. Він читає таблицю вдруге, тому його оплачує лише той запит, що його вибрав. `MaxTotalCount` обрізає число, а `totalCountCapped` каже про це, як на звичайних сторінках. `@defer` на `totalCount` лічильник не відкладає: його прочитано разом зі сторінкою.
- **Фільтр батьків за пов'язаними рядками** працює, як для списку: `zones(where: { logs: { some: { … } } })`. Hot Chocolate розгортає `Connection<T>` у `some`, `none`, `all`, `any`. Сортувати батьків за рядками такого зв'язку не можна, як і за списком без `Join`.
- **Зв'язок за партицією** (`ParentPartition`, `ChildPartition`) нумерує й рахує рядки кожної пари «ключ, партиція», а читає лише партиції батьків ([COST-10](COST-10-relation-partition-pushdown.md)). Складені ключі ([SRC-12](SRC-12-composite-relation-keys.md)) теж працюють.
- **Довгі запити** діляться за батьками й для сторінок, і для лічильників ([API-08](API-08-query-length-limit.md)); кожен батько опиняється в одній частині, частини складаються разом.
- **Що схема відхиляє.** Властивість `Connection<T>` без `[UsePaging]` (немає `first`), з аргументами `skip`, `take` чи `distinct` (`[UseAthenaArguments]`), з `Join` чи `UniqueKey` — схема не збирається з поясненням. `distinct` на сторінках батьків не підтримано: рядки нумеруються й рахуються такими, які вони є.
- **Маски.** Ключ, за яким рядки знаходять батьків, не може бути маскованим (як і для списку): поле повертає `COLUMN_FORBIDDEN`, запит до таблиці не йде.
- **Вартість.** Вікно `row_number()` рушій рахує над усіма рядками батьків сторінки, тож обсяг сканування такий самий, як без `first`; менше лише рядків у відповіді. Кожна глибша сторінка читає це знову.
- Перевірено лише на Trino 435 і з підробленим виконавцем запитів; на живій Athena не запускалося.

## Пов'язані пункти

- [SRC-03](SRC-03-rows-per-parent.md) — `skip` і `take` на кожного батька
- [SRC-02](SRC-02-declarative-relations.md) — Декларативні зв'язки
- [SRC-08](SRC-08-filter-by-related-rows.md) — Фільтр батьківських рядків за пов'язаною таблицею
- [SRC-12](SRC-12-composite-relation-keys.md) — Складені ключі зв'язків
- [COST-10](COST-10-relation-partition-pushdown.md) — Партиції батьків у запиті зв'язку
- [COST-22](COST-22-limit-overflow-policy.md) — Поведінка `first` / `take` понад межу
- [BUG-17](BUG-17-truncated-results.md) — Повнота пакетних читань
- [SRC-29](SRC-29-relation-settings.md) — Налаштування зв'язку
- [HC-05](HC-05-greendonut-data.md) — `Page<T>` і `PagingArguments` для сторінок верхнього рівня й завантажувачів
- [MIX-08](MIX-08-nested-sort-cursors.md) — Курсорні сторінки за полем рядка: з'єднання рядків кожного батька

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
