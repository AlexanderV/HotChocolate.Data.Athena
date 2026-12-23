# AGG-21. Що сервер дозволяє в агрегації з GraphQL

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано |
| Хто керує | сервер — властивостями `[UseAthenaAggregation<T>]`; клієнт бачить дозволене у схемі |

## Призначення

Без налаштувань поле агрегації ([AGG-02](AGG-02-client-shaped-aggregations.md), [AGG-03](AGG-03-percentiles-time-buckets-null-order.md)) віддає клієнтові все, що вміє бібліотека: будь-яку функцію над будь-якою колонкою, будь-які ключі, `CUBE`. Властивості атрибута звужують це для конкретного поля. Заборонене зникає зі схеми: клієнт бачить контракт в інтроспекції, а запит поза ним не проходить валідацію GraphQL і до Athena не доходить.

## Використання

```csharp
[UseAthenaAggregation<Order>(
    Name = "Sales",
    Functions = AthenaAggregateFunctions.Count | AthenaAggregateFunctions.Sum | AthenaAggregateFunctions.Avg,
    GroupByFields = [nameof(Order.Day), nameof(Order.Customer), nameof(Order.Created)],
    AggregateFields = [nameof(Order.Amount)],
    Groupings = AthenaGroupings.Rollup,
    MaxGroupKeys = 2,
    DefaultGroupBy = [nameof(Order.Day)],
    TimeUnits = AthenaTimeUnits.Day | AthenaTimeUnits.Month,
    TimeZones = ["UTC", "Europe/Kyiv"],
    DefaultTimeZone = "Europe/Kyiv")]
[AthenaSettings(DefaultLimit = 50, MaxLimit = 500)]
public Task<IReadOnlyList<AthenaAggregateRow>> GetSalesAggregate(IResolverContext context, CancellationToken ct)
    => context.AthenaAggregation<Order>("orders").ExecuteAsync(ct);
```

| Властивість | Що задає | Без неї |
| --- | --- | --- |
| `Name` | префікс згенерованих типів (`SalesAggregate`, `SalesKeyField`, …) | назва сутності |
| `Functions` | функції, які клієнт може рахувати, а також називати в `having` та `order` | усі |
| `GroupByFields` | властивості, за якими можна групувати (`groupBy`, `timeBuckets`, `order.key`); назва масиву дозволяє групувати за його елементами (`groupByElement`, [AGG-11](AGG-11-group-by-array-elements.md)) | усі скалярні колонки й усі масиви простих значень |
| `AggregateFields` | властивості, до яких можна застосувати функцію | усі скалярні колонки |
| `Groupings` | проміжні підсумки: `Rollup`, `Cube`, `Sets` ([AGG-12](AGG-12-grouping-sets.md)), будь-яка їх комбінація або `None`; без жодного з них немає й поля `rolledUp` ([AGG-25](AGG-25-rolled-up-marks.md)) | усі три |
| `MaxGroupingSets` | найбільше наборів у `groupingSets` | 32 |
| `MaxGroupKeys` | найбільша кількість ключів, `groupBy` і `timeBuckets` разом | без межі |
| `MaxBuckets` | найбільше кошиків: `count` у `valueBuckets` і `buckets` у `numericHistogram` ([AGG-14](AGG-14-histograms.md)); не менше 2 | 100 |
| `ValueBuckets` | чи є аргумент `valueBuckets` і поле групи `buckets` ([AGG-14](AGG-14-histograms.md)) | `true` |
| `MaxCollected` | найбільше значень, які `arrayAgg` повертає для групи, і типовий `limit` ([AGG-08](AGG-08-collecting-aggregates.md)); так само для записів `mapAgg` ([AGG-24](AGG-24-map-aggregate.md)) | 100 |
| `FieldFilters` | поля функцій і `count` приймають `where` ([AGG-23](AGG-23-conditions-on-aggregate-fields.md)); `false` прибирає аргумент | `true` |
| `MaxFieldFilters` | найбільше полів з `where` в одному запиті; `0` — без межі | 8 |
| `DefaultGroupBy` | ключі запиту, який не назвав жодного | підсумки без групування |
| `TimeUnits` | одиниці кошиків `timeBuckets`; `None` прибирає аргумент | усі |
| `TimeZones` | часові пояси, які приймає `timeBuckets` | будь-який відомий |
| `DefaultTimeZone` | пояс кошика, для якого клієнт пояс не назвав | як зберігається значення |
| `[AthenaSettings(DefaultLimit, MaxLimit)]` на полі | типова й найбільша кількість груп у відповіді ([API-20](API-20-settings-layers.md)) | глобальні `DefaultLimit` / `MaxLimit` |

Схема поля з прикладу:

```graphql
enum SalesKeyField { DAY CUSTOMER CREATED }
enum SalesValueField { AMOUNT }
enum SalesTimeField { DAY CREATED }
enum SalesAggregateFunction { COUNT SUM AVG }
enum SalesGroupingMode { DEFAULT ROLLUP }
enum SalesTimeUnit { DAY MONTH }

type SalesAggregate {
  keys: SalesAggregateKeys!
  count: Long
  sum: SalesSumFields!      # лише amount
  avg: SalesAvgFields!
}
```

```graphql
{ salesAggregate { keys { day } count } }                    # типові ключі: GROUP BY "day"
{ salesAggregate(groupBy: []) { count } }                    # порожній список — підсумки без групування
{ salesAggregate(timeBuckets: [{ field: CREATED, unit: DAY }]) { count } }
```

```sql
SELECT "day" AS "k_day", count(*) AS "count" FROM "orders" GROUP BY "day" LIMIT 50
SELECT count(*) AS "count" FROM "orders" LIMIT 50
SELECT date_trunc('day', "created" AT TIME ZONE 'Europe/Kyiv') AS "k_created", count(*) AS "count" FROM "orders" GROUP BY date_trunc('day', "created" AT TIME ZONE 'Europe/Kyiv') LIMIT 50
```

Те саме для поля, описаного в коді:

```csharp
descriptor.Field("report")
    .UseAthenaAggregation<Order>(s =>
    {
        s.Name = "Report";
        s.Functions = AthenaAggregateFunctions.Count | AthenaAggregateFunctions.Max;
        s.GroupByFields = [nameof(Order.Region)];
    })
    .Resolve(async context => await context.AthenaAggregation<Order>("orders").ExecuteAsync(context.RequestAborted));
```

## Особливості й обмеження

- **Що діє через схему, а що під час виконання.** Функції, колонки, режими `grouping` й одиниці часу звужують типи схеми — запит поза ними відхиляє валідація. `MaxGroupKeys`, `TimeZones`, `DefaultGroupBy` і `DefaultTimeZone` перевіряються й застосовуються під час виконання, до звернення до Athena.
- **Назви типів.** Enum, що містить усі значення, зберігає загальну назву (`OrderField`, `AthenaAggregateFunction`, `AthenaGroupingMode`, `AthenaTimeUnit`); звужений отримує назву з префіксом поля й призначенням (`SalesKeyField`, `SalesValueField`, `SalesAggregateFunction`, `SalesGroupingMode`, `SalesTimeUnit`). Поле без налаштувань над сутністю з числовими колонками має ту саму схему, що й раніше; у сутності без них enum функцій тепер звужений до придатних (`NoteAggregateFunction` без `SUM`, `AVG`, `APPROX_PERCENTILE`). Загальну назву `AthenaAggregateFunction` має лише набір із восьми функцій (від `COUNT` до `APPROX_PERCENTILE`): у сутності з булевою колонкою до нього додаються `COUNT_IF`, `BOOL_AND`, `BOOL_OR` ([AGG-06](AGG-06-conditional-aggregates.md)), і enum отримує назву `{Сутність}AggregateFunction`. Функції `MIN_BY`, `MAX_BY` ([AGG-07](AGG-07-min-by-max-by.md)), `ARRAY_AGG` і `LIST_AGG` ([AGG-08](AGG-08-collecting-aggregates.md)) у цей enum не входять: їм потрібні дві колонки або вони повертають багато значень, і вони є лише полями типу групи.
- **Два поля над однією сутністю.** Якщо вони дозволяють те саме, вони ділять типи. Якщо різне — одному з них потрібен `Name`, інакше схема не збирається з поясненням, який тип конфліктує.
- Аргумент, у якому нема з чого вибирати, зникає: `grouping` — коли підсумки заборонені або нема ключів; `timeBuckets` — коли нема одиниць чи колонок дати й часу серед ключів; `groupBy` і поле `keys` — коли `GroupByFields` порожній; `having` — коли не лишилося жодної функції.
- Функція, для якої серед `AggregateFields` нема придатної колонки (наприклад `Sum` без числових), зникає разом зі своїм полем і значенням enum.
- `DefaultGroupBy` діє лише тоді, коли запит не назвав ні `groupBy`, ні `timeBuckets`. Типові ключі мають бути серед `GroupByFields` і не перевищувати `MaxGroupKeys`.
- `DefaultTimeZone` до колонки дати (`DateOnly`) не застосовується. З `TimeZones` приймаються лише перелічені рядки буквально: `+02:00` і `Europe/Kyiv` — різні значення.
- Помилка в налаштуваннях — невідома властивість, складна колонка (`array`, `map`, `row` цілком) серед полів (поле рядка називається через крапку: `Origin.City`, [MIX-02](MIX-02-nested-row-aggregates.md)), невідомий часовий пояс, поле, якому не дозволено ні ключів, ні функцій — зупиняє побудову схеми з поясненням.
- **Кого це не стосується.** Налаштування однакові для всіх користувачів поля. Доступ конкретного користувача до колонки вирішує `IAthenaColumnAuthorizer` ([SEC-04](SEC-04-column-authorization.md)); рішення для користувача щодо функцій і режимів — другий етап перехоплювача після аргументів клієнта ([HC-17](HC-17-final-query-stage.md)).
- Кількість умов `having` обмежує `MaxPredicates` ([SEC-05](SEC-05-filter-complexity-limits.md)). Кількість елементів `order` не обмежується.
- Узагальнені класи типів (`AthenaAggregateType<T>`, `AthenaFieldEnumType<T>`, `AthenaAggregateFieldsType<T, TFunction>` та інші) прибрано з публічного API: типи тепер будуються з налаштувань поля.

## Пов'язані пункти

- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-03](AGG-03-percentiles-time-buckets-null-order.md) — Перцентилі, групування за часом, порядок `NULL`
- [API-20](API-20-settings-layers.md) — Шари налаштувань: сутність, поле, запит
- [SEC-04](SEC-04-column-authorization.md) — Авторизація колонок
- [SEC-05](SEC-05-filter-complexity-limits.md) — Межі складності фільтра
- [AGG-06](AGG-06-conditional-aggregates.md) — Умовні агрегати
- [AGG-07](AGG-07-min-by-max-by.md) — `min_by` / `max_by`
- [AGG-08](AGG-08-collecting-aggregates.md) — Збиральні агрегати
- [AGG-11](AGG-11-group-by-array-elements.md) — Групування за елементами масиву
- [AGG-25](AGG-25-rolled-up-marks.md) — Позначка підсумкового рядка в `ROLLUP`, `CUBE` і `GROUPING SETS`
- [AGG-13](AGG-13-statistical-aggregates.md) — Прапорці `StddevSamp` … `RegrIntercept` (біти 16–27) і набори `Statistics`, `Correlations`; `All` тепер 268435455 (було 65535)
- [AGG-14](AGG-14-histograms.md) — прапорці `Histogram`, `NumericHistogram`, `Histograms` у `Functions` (`All` тепер 1073741823), межа `MaxBuckets` і перемикач `ValueBuckets`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
