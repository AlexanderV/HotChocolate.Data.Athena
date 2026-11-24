# AGG-10. Останній рядок на ключ

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | лише сервер: `LatestBy`, `LatestKey`, `LatestThenBy`, `WhereLatest` у C#-описі агрегата й у `AthenaAggregation<T>()`; клієнтський `where` лише вибирає рядки, серед яких береться останній |

## Призначення

Таблиця озера з потоку змін (CDC) зберігає кожну версію запису окремим рядком. Поточний стан — це найновіший рядок кожного ключа. Агрегувати всі рядки означало б рахувати й старі версії. `LatestBy` залишає для агрегації лише найновіший рядок кожного ключа.

## Використання

```csharp
context.AthenaAggregate<Change, RegionStats>("changes", g => g
    .Where(c => c.Tenant, tenant)                        // серверний предикат: рядки, з яких обирається
    .LatestBy(c => c.Id, c => c.Version)                 // найновіший рядок кожного id: за найбільшою version
    .WhereLatest(c => c.Op != "delete")                  // запис, чий останній рядок — видалення, не рахується
    .Key(r => r.Region, c => c.Region)
    .Count(r => r.Count)
    .Sum(r => r.Total, c => c.Amount));
```

```sql
SELECT "region" AS "region", count(*) AS "count", sum("amount") AS "total"
FROM (SELECT * FROM (SELECT *, row_number() OVER (PARTITION BY "id" ORDER BY "version" DESC) AS "athena_latest"
      FROM "changes" WHERE "tenant" = 'a') WHERE "athena_latest" = 1 AND "op" <> 'delete')
GROUP BY "region" LIMIT 100
```

Для запису зі складеним ключем — `.LatestKey(c => c.Tenant)` (додає колонку до `PARTITION BY`); коли версії можуть збігатися за порядком — `.LatestThenBy(c => c.Amount)`. `descending: false` у `LatestBy` бере найстаріший рядок. Те саме є в агрегації, якою керує клієнт ([AGG-02](AGG-02-client-shaped-aggregations.md)):

```csharp
[UseAthenaAggregation<Change>]
public Task<IReadOnlyList<AthenaAggregateRow>> GetChangesAggregate(IResolverContext context, CancellationToken ct)
    => context.AthenaAggregation<Change>("changes").LatestBy(c => c.Id, c => c.Version).WhereLatest(c => c.Op != "delete").ExecuteAsync(ct);
```

## Особливості й обмеження

- **Клієнтський `where` і серверні предикати вибирають рядки, серед яких береться найновіший.** Фільтр `status = 'open'` залишає лише відкриті версії, а потім береться найновіша з них: запис, закритий пізніше, потрапляє зі старою відкритою версією (перевірено на Trino: `c-1` має версії `open` 10 і `closed` 12, з фільтром «відкриті» рахується версія 10). Так зроблено навмисно: предикат на колонку партиції має відсікати дані ще під час читання, а не після віконної функції, інакше партиції перестали б зменшувати вартість ([COST-02](COST-02-partition-filter-guard.md)). Умову «останній стан задовольняє…» треба писати в `WhereLatest`, яку задає лише сервер.
- **`WhereLatest` — умова над вибраним рядком**, наприклад «не видалення». Вона не бачить інших версій. Перекладається так само, як серверні предикати ([SEC-09](SEC-09-server-predicate-expressions.md)); частину без перекладу відхиляє `NotSupportedException`.
- **Рівні версії.** Коли найбільша `version` повторюється, `row_number` обирає довільний рядок із рівних. Додайте `LatestThenBy` із колонкою, що розрізняє їх.
- **Порожнє значення порядку** (`NULL`) у обох напрямках стоїть наприкінці порядку (перевірено на Trino), тож рядок із ним обирається лише тоді, коли він єдиний у ключа.
- **Вартість.** Віконна функція читає й сортує всі рядки, що пройшли предикати, за ключем: на всій таблиці це дорого. Партиції й фільтр на сервері ([COST-02](COST-02-partition-filter-guard.md), [SEC-02](SEC-02-server-predicates.md)) діють так само, як без `LatestBy`: перевірка партицій дивиться на предикати, що вибирають рядки.
- Групи рахуються по тих самих найновіших рядках, `totalCount` і сторінки теж. З `ROLLUP` і `CUBE` за ключем-виразом похідна таблиця обгортає вже вибрані рядки (перевірено в SQL модульним тестом).
- **Лише агрегація.** Для звичайного списку рядків (`AthenaQuery<T>`) такого немає: курсорне сортування й сторінки потребують умов над результатом вікна — окремий випадок, не зроблений цим пунктом.
- Перевірено модульними тестами (SQL, фільтр клієнта, складений ключ, сторінки, `ROLLUP`, партиції, помилки порядку викликів) і на Trino 435 (усі версії проти поточного стану, видалення, фільтр клієнта, агрегація клієнта).

## Пов'язані пункти

- [AGG-01](AGG-01-aggregations.md) — Агрегації
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-05](AGG-05-window-functions.md) — Віконні функції над групами агрегації
- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [SEC-02](SEC-02-server-predicates.md) — Серверні предикати
- [AGG-11](AGG-11-group-by-array-elements.md) — Групування за елементами масиву

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
