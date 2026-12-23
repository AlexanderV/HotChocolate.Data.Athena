# SEC-09. Серверні предикати з довільними операторами

| | |
| --- | --- |
| Область | Безпека й авторизація |
| Стан | реалізовано |
| Хто керує | сервер — у коді резолвера, фільтра рядків або агрегації; клієнт має власний `where` |

## Призначення

Серверні предикати [SEC-02](SEC-02-server-predicates.md) вміли лише рівність (`Where(e => e.Tenant, tenant)`) і список (`WhereIn`). Діапазон дат, «не дорівнює», `or` між двома умовами доводилося віддавати клієнтові або не робити зовсім. Тепер предикат пишеться звичайним виразом C#, а бібліотека перекладає його на SQL:

```csharp
.Where(e => e.Day >= from && e.Day < to && e.Region != "internal")
```

Предикат об'єднується з фільтром клієнта через `AND`, і клієнт не може його послабити.

## Використання

У резолвері:

```csharp
[UseFiltering]
public IExecutable<Event> GetEvents(IResolverContext context, [GlobalState] string tenant)
{
    var from = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-30));

    return context.AthenaQuery<Event>("events")
        .Where(e => e.Tenant == tenant && e.Day >= from && e.Kind != "debug");
}
```

```sql
SELECT "id" FROM "events" WHERE "tenant" = 'acme' AND "day" >= DATE '2024-01-01' AND "kind" <> 'debug' LIMIT 100
```

У фільтрі рядків ([SEC-03](SEC-03-row-filters.md)) — діє на кожне читання сутності:

```csharp
builder.Services.AddAthenaRowFilter<Event>((filter, services) =>
{
    var user = services.GetRequiredService<ICurrentUser>();
    filter.Where(e => e.Tenant == user.Tenant && (e.Owner == user.Id || e.IsPublic));
});
```

В агрегації ([AGG-01](AGG-01-aggregations.md)) і в перехоплювачі запитів (`AthenaQueryDefinition.Where<T>(...)`):

```csharp
context.AthenaAggregate<Event, Stats>("events", a => a
    .Key(s => s.Kind, e => e.Kind)
    .Count(s => s.Count)
    .Where(e => e.Day >= from && e.Size > 0));
```

### Що перекладається

| C# | SQL |
| --- | --- |
| `e.Size == 1`, `!=`, `>`, `>=`, `<`, `<=` | `"size" = 1`, `<>`, `>`, `>=`, `<`, `<=` |
| `10 < e.Size` | `"size" > 10` — значення може стояти ліворуч |
| `a && b`, <code>a &#124;&#124; b</code>, `!a` | `a AND b`, `(a OR b)`, `NOT (a)` |
| `e.Region == null`, `e.Score != null`, `e.Score.HasValue` | `IS NULL`, `IS NOT NULL` |
| `e.Updated > e.Created` | `"updated" > "created"` — дві колонки |
| `e.Active`, `!e.Active` | `"active"`, `NOT "active"` |
| `e.Region.StartsWith("eu")`, `EndsWith`, `Contains` | `LIKE 'eu%' ESCAPE '\'` — `%` і `_` у значенні екрануються |
| `e.Region.CompareTo("m") >= 0`, `string.Compare(e.Region, "m") < 0` | `"region" >= 'm'`, `"region" < 'm'` — порядок тексту |
| `e.Region.Equals("eu")`, `string.IsNullOrEmpty(e.Region)` | `"region" = 'eu'`, `("region" IS NULL OR "region" = '')` |
| `regions.Contains(e.Region)` | `"region" IN ('eu', 'us')`; `null` у списку — `IS NULL`; порожній список — `false` |
| `!regions.Contains(e.Region)` | `"region" NOT IN ('eu', 'us')` |
| `e.Tags.Contains("new")` | `contains("tags", 'new')` — колонка-масив |
| `e.Place.City == "Kyiv"` | `"place"."city" = 'Kyiv'` — поле `row`; для `[AthenaRow(Positional = true)]` — `"point"[2]` |
| `e.Level == Level.High` | значення enum у тому вигляді, в якому його зберігає колонка ([BUG-08](BUG-08-enum-storage.md)) |
| `e.Ratio == double.NaN` | `is_nan("ratio")` |

Усе, що не читає властивість сутності, обчислюється в шлюзі в момент виклику `Where` і потрапляє в SQL літералом: змінні, властивості об'єктів, виклики методів (`from.AddDays(7)`, `user.Tenant.ToUpperInvariant()`). Умова, яка цілком не залежить від рядка, вирішується одразу:

```csharp
.Where(e => user.IsAdmin || e.Owner == user.Id)
// адміністратор: предиката немає; решта: "owner" = 'u-1'
```

## Особливості й обмеження

- **Партиції.** Умови, з'єднані `&&` на верхньому рівні, діють на кожен рядок, тож рівність, список і діапазон за колонкою партиції зараховуються перевіркою партицій ([COST-02](COST-02-partition-filter-guard.md)), а межі діапазону — перевіркою ширини ([COST-07](COST-07-partition-range-width.md)). Умова всередині `||` зараховується лише тоді, коли її має кожна гілка ([COST-19](COST-19-partition-filter-in-or-branches.md)); умова під `!`, а також `!=` і порівняння двох колонок нічого не звужують.
- **Дата партиції в іншому вигляді** ([COST-08](COST-08-partition-date-formats.md)) порівнюється зі збереженим виглядом: `e.Day >= from` для `[AthenaPartition(Format = "yyyy/MM/dd")]` дає `"dt" >= '2024/01/01'`.
- **Список на верхньому рівні** (`ids.Contains(e.Id)`) поводиться як `WhereIn`: якщо запит довший за межу Athena, він розбивається за цим списком ([API-08](API-08-query-length-limit.md)).
- **Що не перекладається** — відхиляється винятком `NotSupportedException` у момент виклику `Where`, із назвою частини виразу й переліком дозволеного. Не перекладаються: арифметика над колонкою (`e.Size + 1 > 3`), властивості й методи значення колонки (`e.Region.Length`, `e.Region.ToUpper()`, `e.Created.Year`), `StartsWith` з `StringComparison`, тернарний оператор, властивості без колонки (`[AthenaIgnore]`). Для такого лишається обчислювана колонка `[AthenaExpression]`, з якою предикат порівнює як зі звичайною: `e.RegionUpper == "EU"` дає `(upper("region")) = 'EU'`.
- **Порівняння з `null` за порядком** (`e.Score > limit`, де `limit` — `null`) відхиляється: у SQL воно не істинне для жодного рядка, і мовчки порожній результат приховав би помилку.
- **Текст порівнюється з урахуванням регістру.** `StartsWith` без урахування регістру клієнтові дає оператор `istartsWith` ([FLT-03](FLT-03-string-operators.md)), у серверному предикаті його немає.
- **`char(n)`**: для шаблонів (`StartsWith`, `EndsWith`, `Contains`) з колонки `[AthenaColumn(FixedLength = true)]` знімається доповнення пробілами ([BUG-13](BUG-13-char-padding.md)).
- **Авторизатор колонок** серверних предикатів не питає, як і для `Where` / `WhereIn`: це умова сервера, а не клієнта ([SEC-04](SEC-04-column-authorization.md)).
- **Межі складності фільтра** ([SEC-05](SEC-05-filter-complexity-limits.md)) стосуються `where` клієнта; серверний предикат ними не обмежений.
- Значення стають літералами тим самим кодом, що й значення фільтра клієнта, з тим самим екрануванням ([SEC-01](SEC-01-sql-injection-protection.md)).
- Результати перевірено на Trino 435; на живій Athena — ні.

## Пов'язані пункти

- [SEC-02](SEC-02-server-predicates.md) — Серверні предикати: рівність і список
- [SEC-03](SEC-03-row-filters.md) — Глобальні фільтри рядків
- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [COST-07](COST-07-partition-range-width.md) — Ширина діапазону партиції
- [COST-08](COST-08-partition-date-formats.md) — Дата в партиції в іншому вигляді
- [COST-19](COST-19-partition-filter-in-or-branches.md) — `||` з обмеженням партиції в кожній гілці зараховується

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
