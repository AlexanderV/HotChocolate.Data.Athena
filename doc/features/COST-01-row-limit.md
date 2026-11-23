# COST-01. Ліміт рядків: `skip` і `take`

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано |
| Хто керує | клієнт — у межах, які задає сервер |

## Призначення

Кожен запит до Athena має `LIMIT`, навіть якщо клієнт його не просив: шлюз не віддає таблицю цілком.

## Використання

```csharp
[UseFiltering]
[UseSorting]
public IExecutable<AnimalLog> GetZooLogs(IResolverContext context, int? skip, int? take)
    => context.AthenaQuery<AnimalLog>("zoo_db.analytics_logs").Skip(skip).Take(take);
```

```graphql
{ zooLogs(skip: 20, take: 10) { id } }
```

```sql
SELECT "id" FROM "zoo_db"."analytics_logs" OFFSET 20 LIMIT 10
```

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.DefaultLimit = 100;   // коли клієнт не вказав take
    o.MaxLimit = 1000;      // більше не дістане жоден запит
});
```

## Особливості й обмеження

- `take`, більший за `MaxLimit`, типово зменшується до `MaxLimit`; сервер може його відхиляти, а клієнт — попросити відмову (`@athena(strict: true)`) — [COST-22](COST-22-limit-overflow-policy.md).
- Аргументи `skip` і `take` можна не оголошувати в резолвері, а додати атрибутом — [GQL-07](GQL-07-query-options-as-arguments.md).
- Великий `take` може відхилити ще аналіз вартості Hot Chocolate, до виклику резолвера.
- `OFFSET` в Athena не безкоштовний: пропущені рядки все одно читаються. Тому `skip` має межу `MaxOffset` — [COST-03](COST-03-offset-limit.md). Для глибокого гортання призначена курсорна пагінація — [GQL-05](GQL-05-cursor-paging.md).

## Пов'язані пункти

- [COST-03](COST-03-offset-limit.md) — Межа для `skip`
- [GQL-05](GQL-05-cursor-paging.md) — Курсорна пагінація (Relay connections)
- [GQL-07](GQL-07-query-options-as-arguments.md) — Параметри запиту як аргументи поля

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
