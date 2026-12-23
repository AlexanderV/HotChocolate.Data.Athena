# GQL-13. Типовий `where` від сервера

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | сервер задає умову; клієнт замінює її власною умовою на ту саму колонку |

## Призначення

Таблиця, партиціонована за днями, відхиляє запит без фільтра по даті ([COST-02](COST-02-partition-filter-guard.md)), а найчастіше клієнтові потрібна саме остання доба. Раніше сервер міг лише накласти умову, яку клієнт не обійде (`.Where`), або вимагати її від клієнта.

Типова умова діє, коли клієнт про колонку нічого не сказав, і зникає, щойно він її називає у `where`.

## Використання

У резолвері — для одного поля:

```csharp
[UseFiltering]
public IExecutable<Event> GetEvents(IResolverContext context)
{
    var from = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));

    return context.AthenaQuery<Event>("events").WhereByDefault(e => e.Day >= from);
}
```

Для сутності — на всіх її полях, зокрема згенерованих ([HC-02](HC-02-schema-without-code.md)):

```csharp
builder.Services.AddAthenaDefaultFilter<Event>(services =>
{
    var from = DateOnly.FromDateTime(services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime.AddDays(-1));
    return e => e.Day >= from;
});
```

```graphql
{ events { id } }
{ events(where: { kind: { eq: "x" } }) { id } }
{ events(where: { day: { eq: "2020-01-01" } }) { id } }
```

```sql
SELECT "id" FROM "events" WHERE "day" >= DATE '2024-03-01' LIMIT 100
SELECT "id" FROM "events" WHERE "kind" = 'x' AND "day" >= DATE '2024-03-01' LIMIT 100
SELECT "id" FROM "events" WHERE "day" = DATE '2020-01-01' LIMIT 100
```

Вимкнути зареєстровані умови для сутності чи поля ([API-20](API-20-settings-layers.md)):

```csharp
[UseFiltering]
[AthenaSettings(DefaultFilters = false)]
public IExecutable<Event> GetEverything(IResolverContext context) => ...
```

## Особливості й обмеження

- **Це не захист.** Умова, яку клієнт не повинен обійти, — це `.Where` ([SEC-02](SEC-02-server-predicates.md)) чи фільтр рядків ([SEC-03](SEC-03-row-filters.md)).
- **Коли умова зникає:** `where` клієнта називає хоч одну колонку, яку вона читає, — на будь-якій глибині `and` / `or`, з будь-яким оператором. Навіть якщо умова клієнта не звужує партицію (гілка `or`): тоді перевірка партицій відхиляє запит, а не мовчки повертає останню добу. Фільтр за пов'язаною таблицею ([SRC-08](SRC-08-filter-by-related-rows.md)) колонок самої сутності не називає.
- **Кілька умов** — кілька викликів чи реєстрацій; кожна вмикається своїми колонками. Предикат має читати хоч одну колонку, інакше `ArgumentException`. Перекладається він, як будь-який серверний предикат ([SEC-09](SEC-09-server-predicate-expressions.md)).
- **Згода на повне сканування** ([GQL-26](GQL-26-full-scan-consent.md)) прибирає типові умови, що читають колонку партиції ([MIX-12](MIX-12-full-scan-defaults.md)); типові умови на інші колонки лишаються. Умова, яку не можна обійти й згодою, — це `.Where` чи фільтр рядків.
- **Партиції:** умова зараховується перевіркою партицій. Якщо колонка вимагає обох меж ([COST-07](COST-07-partition-range-width.md)), задайте обидві.
- **Де діє зареєстрована умова:** списки, сторінки з їхнім `totalCount`, агрегації, зв'язки (також з'єднані, [SRC-09](SRC-09-join-for-to-one-relations.md)), підтипи ієрархії над однією таблицею ([GQL-10](GQL-10-interfaces-and-unions.md)). **Не діє** на запити фабрики (`IAthenaQueryFactory`) і на підзапити фільтра за зв'язком. `DefaultFilters = false` не стосується `.WhereByDefault` у резолвері.
- **Значення, що змінюється** («остання доба»): функція реєстрації викликається для кожного запиту. Курсори сторінок і збережених результатів ([API-04](API-04-stored-result-paging.md)) прив'язані до колонок типової умови, а не до її значення, тому наступна сторінка не відхиляється, коли доба змінилася, — але читається вже з новою умовою. Курсор сторінки з типовою умовою не приймається там, де клієнт задав колонку сам.
- **Кеш** ([PERF-02](PERF-02-single-flight-and-cache.md)) бачить текст SQL: округлюйте момент часу (до дня, години), інакше кожен запит буде новим.
- **Клієнт не бачить умову** в схемі: напишіть про неї в описі поля (`[GraphQLDescription]`).
- Перевірено юніт-тестами (точний SQL). SQL — звичайний серверний предикат, тому окремого прогону на Trino немає.

## Пов'язані пункти

- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [SEC-02](SEC-02-server-predicates.md) — Серверні предикати
- [SEC-03](SEC-03-row-filters.md) — Глобальні фільтри рядків
- [GQL-12](GQL-12-partition-contract-in-the-schema.md) — Вимоги партицій у схемі
- [MIX-12](MIX-12-full-scan-defaults.md) — Згода на повне сканування прибирає типові умови на партиції
- [COST-19](COST-19-partition-filter-in-or-branches.md) — `or` з колонкою партиції в кожній гілці теж проходить перевірку

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
