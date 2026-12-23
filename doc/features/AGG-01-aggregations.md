# AGG-01. Агрегації

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

Агрегат — це окреме поле зі своїм типом результату. Резолвер описує, які властивості результату є ключами групування, а які — агрегатними функціями:

## Використання

```csharp
public class SpeciesStats
{
    public string? Species { get; set; }
    public long Count { get; set; }
    public double? AvgAge { get; set; }
    public int? MaxAge { get; set; }
    public long Zones { get; set; }
}

[UseFiltering(typeof(AnimalLog))]   // where — по вихідній таблиці
[UseSorting]                        // order — по результату
public IExecutable<SpeciesStats> GetSpeciesStats(IResolverContext context)
    => context.AthenaAggregate<AnimalLog, SpeciesStats>("logs", g => g
        .Key(s => s.Species, l => l.Species)
        .Count(s => s.Count)
        .Avg(s => s.AvgAge, l => l.Age)
        .Max(s => s.MaxAge, l => l.Age)
        .CountDistinct(s => s.Zones, l => l.Zone));
```

```graphql
{ speciesStats(where: { zone: { eq: "A" } }, order: [{ count: DESC }]) { species count avgAge } }
```

```sql
SELECT "species" AS "species", count(*) AS "count", avg("age") AS "avgage"
FROM "logs" WHERE "zone" = 'A' GROUP BY "species" ORDER BY "count" DESC LIMIT 100
```

## Особливості й обмеження

- Функції: `Count`, `CountDistinct`, `Sum`, `Avg`, `Min`, `Max`.
- Обчислюються лише ті агрегати, які клієнт запитав або за якими сортує; ключі групування — завжди.
- Без `Key` виходить один рядок із підсумками по всій вибірці.
- `where` фільтрує рядки до групування. Умови на результат (`HAVING`) — пункт [AGG-04](AGG-04-having-approximate-rollup.md).
- Перевірка партицій ([COST-02](COST-02-partition-filter-guard.md)) діє по вихідній таблиці. Серверні предикати ([SEC-02](SEC-02-server-predicates.md)) задаються в описі агрегата: `g.Where(l => l.Tenant, tenant)`, `g.WhereIn(...)`.
- `skip` / `take` та `ToCollectionSegmentAsync` працюють по групах; `totalCount` — кількість груп. Сторінка груп (список із `skip`, також нуль, чи `ToCollectionSegmentAsync`) завжди впорядкована: порядок клієнта, потім ключі групування за зростанням ([BUG-36](BUG-36-group-pages-without-order.md)).

## Пов'язані пункти

- [AGG-04](AGG-04-having-approximate-rollup.md) — `HAVING`, наближені агрегати, `ROLLUP`
- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [SEC-02](SEC-02-server-predicates.md) — Серверні предикати
- [AGG-05](AGG-05-window-functions.md) — Віконні функції над групами агрегації
- [AGG-09](AGG-09-computed-aggregate-fields.md) — Вирази над агрегатами
- [AGG-10](AGG-10-latest-row-per-key.md) — Останній рядок на ключ
- [MIX-02](MIX-02-nested-row-aggregates.md) — Ключі й значення за полями рядка: `o => o.Address.City`
- [AGG-11](AGG-11-group-by-array-elements.md) — Групування за елементами масиву
- [MIX-09](MIX-09-aggregate-relations.md) — Зв'язок у типі результату агрегації: рядок довідника за ключем групи
- [AGG-13](AGG-13-statistical-aggregates.md) — Статистичні функції в полях агрегації
- [TYPE-12](TYPE-12-interval-timespan.md) — Агрегати над `TimeSpan`
- [BUG-36](BUG-36-group-pages-without-order.md) — Сторінки груп за `skip` мають порядок: порядок клієнта й ключі групування
- [TYPE-13](TYPE-13-ipaddress.md) — ключ групи, `min`, `max`, `countDistinct`, `approxDistinct` для адрес; `sum`, `avg` і `approxPercentile` немає

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
