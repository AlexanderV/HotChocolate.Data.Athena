# GQL-12. Вимоги партицій у схемі

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | сервер: на якому полі фільтр по партиціях обов'язковий; клієнт бачить це в інтроспекції |

## Призначення

Перевірка партицій ([COST-02](COST-02-partition-filter-guard.md), [COST-06](COST-06-partition-column-policy.md)) відхиляє запит без фільтра помилкою `ATHENA_PARTITION_FILTER_REQUIRED` — але про вимогу клієнт дізнається лише так: у схемі всі поля фільтра однакові й необов'язкові.

Тепер:

- опис поля фільтра по кожній колонці партиції каже, чого вимагає сервер;
- на полі, де сервер це оголосив, `where` і фільтри по обов'язкових партиціях — non-null. Запит без них не проходить валідацію GraphQL, а клієнтські генератори коду бачать обов'язкові поля типами.

## Використання

```csharp
public class Event
{
    public int Id { get; set; }

    [AthenaPartition(Required = true, MaxRange = 31)]
    public DateOnly Day { get; set; }

    [AthenaPartition(Equality = true)]
    public string Region { get; set; } = "";

    public string? Kind { get; set; }
}

public class Query
{
    [UseAthenaRequiredFiltering<Event>]                       // замість [UseFiltering]
    [UseSorting]
    public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

    [UseAthenaAggregation<Event>(RequiredFiltering = true)]   // агрегація
    public Task<IReadOnlyList<AthenaAggregateRow>> GetEventStats(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Event>("events").ExecuteAsync(ct);
}

// згенеровані поля (HC-02)
builder.Services.AddGraphQLServer().AddAthenaEntity<Event>("events", "events", o => o.RequiredFiltering = true);
```

Схема:

```graphql
events(where: EventRequiredFilterInput!, order: [EventSortInput!]): [Event!]!

input EventRequiredFilterInput {
  "Required. Partition column: unless the server allows a full scan, every query has to restrict it. A range needs both bounds and may be at most 31 wide."
  day: LocalDateOperationFilterInput!
  "Required. Partition column: unless the server allows a full scan, every query has to compare it with `eq` or `in`."
  region: StringOperationFilterInput!
  id: IntOperationFilterInput
  kind: StringOperationFilterInput
  and: [EventBranchFilterInput!]
  or: [EventBranchFilterInput!]
}
```

```graphql
{
  events(where: { day: { eq: "2024-01-01" }, region: { eq: "eu" }, or: [{ kind: { eq: "a" } }, { id: { gt: 1 } }] }) { id }
}
```

```sql
SELECT "id" FROM "events" WHERE "day" = DATE '2024-01-01' AND "region" = 'eu' AND ("kind" = 'a' OR "id" > 1) LIMIT 100
```

`{ events { id } }` і `{ events(where: { kind: { eq: "x" } }) { id } }` тепер помилки валідації; до Athena нічого не йде.

## Особливості й обмеження

- **Які колонки обов'язкові:** позначені `Required = true` чи `Equality = true`; якщо таких немає, а колонка партиції одна — вона. Кілька колонок партиції без жодної позначки — помилка побудови схеми.
- **`and` / `or`** суворого фільтра приймають умови типу `…BranchFilterInput`, у якому нічого не обов'язкове: інакше кожна гілка `or` мусила б повторювати партицію. Обов'язкову колонку клієнт задає на верхньому рівні `where` — навіть якщо хотів задати її всередині `and`. Колонку, яку має кожна гілка `or`, перевірка партицій теж зараховує ([COST-19](COST-19-partition-filter-in-or-branches.md)), але схема її обов'язковою не робить.
- **Схема каже лише «колонка є».** Що саме в ній — `day: {}`, діапазон там, де потрібне `eq`, надто широкий діапазон — і далі перевіряє перевірка партицій з помилкою `ATHENA_PARTITION_FILTER_REQUIRED`.
- **Контракт оголошується на полі, а не виводиться з атрибутів:** сервер може задовольнити вимогу сам (`.Where(...)` у резолвері, фільтр рядків), і тоді вимагати її від клієнта не треба. З тієї ж причини описи колонок кажуть «якщо сервер не дозволяє повного сканування». Налаштування `RequirePartitionFilter = false` і `.AllowFullScan()` схему не змінюють: на полі з обов'язковим фільтром `where` лишається обов'язковим.
- **Інші поля тієї самої сутності** лишаються зі звичайним `EventFilterInput`.
- **Описи** партиційних колонок з'являються в усіх типах фільтрів, зареєстрованих з `AddAthenaFiltering()`; вони беруться з атрибутів, а не з налаштувань сервера.
- **Потрібен `AddAthenaFiltering()`**, а не `AddFiltering()`. Атрибут стоїть там, де стояв би `[UseFiltering]`: після `[UsePaging]` і перед `[UseSorting]`. У code-first — `descriptor.UseFiltering<AthenaRequiredFilterInputType<Event>>()`; цей варіант тестом не перевірено.
- **Non-null `where`.** Hot Chocolate не бачить фільтра в аргументі, який не може бути `null`, тому бібліотека читає такий аргумент сама. Власний код, що читає фільтр через `context.GetFilterContext()`, на такому полі його не побачить.
- **Тільки для фільтра самого поля**: фільтри зв'язків і вкладені поля обов'язковими не робляться.
- Перевірено юніт-тестами (схема й точний SQL). SQL той самий, що зі звичайним фільтром, тому окремого прогону на Trino немає.

## Пов'язані пункти

- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [COST-06](COST-06-partition-column-policy.md) — Політика партицій на колонку
- [COST-07](COST-07-partition-range-width.md) — Ширина діапазону партиції
- [HC-02](HC-02-schema-without-code.md) — Схема без коду
- GQL-26 — відкритий пункт [чекліста](../checklist.md): згода клієнта на повне сканування
- [COST-19](COST-19-partition-filter-in-or-branches.md) — Колонка в кожній гілці `or`
- [GQL-21](GQL-21-scalar-specifications.md) — Описи скалярів у схемі

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
