# COST-03. Межа для `skip`

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано |
| Хто керує | клієнт — у межах, які задає сервер |

## Призначення

`OFFSET` в Athena не безкоштовний: рушій читає й відкидає пропущені рядки, тож `skip: 5000000` коштує майже як читання всієї таблиці, хоча клієнт дістає одну сторінку. Запит із `skip`, більшим за межу, відхиляється до старту — Athena його не бачить.

## Використання

Клієнт задає `skip` як завжди ([COST-01](COST-01-row-limit.md)):

```graphql
{ zooLogs(skip: 20, take: 10) { id } }          # працює
{ zooLogs(skip: 5000000, take: 10) { id } }     # ATHENA_OFFSET_TOO_LARGE
```

Сервер задає межу глобально:

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.MaxOffset = 10_000;   // типове значення; null знімає межу
});
```

і на окремому полі — значення поля замінює глобальне, у більший чи менший бік:

```csharp
[UseAthenaArguments]
public IExecutable<AnimalLog> GetZooLogs(IResolverContext context)
    => context.AthenaQuery<AnimalLog>("zoo_db.analytics_logs").WithMaxOffset(500);

// Мала таблиця-довідник: гортати можна до кінця.
[UseOffsetPaging]
public Task<CollectionSegment<Species>> GetSpecies(IResolverContext context, CancellationToken ct)
    => context.AthenaQuery<Species>("zoo_db.species").WithMaxOffset(int.MaxValue).ToCollectionSegmentAsync(context, ct);
```

Те саме для агрегацій, які формує клієнт ([AGG-02](AGG-02-client-shaped-aggregations.md)): `context.AthenaAggregation<Order>("orders").WithMaxOffset(500)`.

Відповідь на завеликий `skip`:

```json
{ "errors": [{ "message": "`skip` must not exceed 10000: the rows that are skipped are still read and paid for. Use cursor paging or a narrower filter to reach rows this deep.", "extensions": { "code": "ATHENA_OFFSET_TOO_LARGE" } }] }
```

## Особливості й обмеження

- Типова межа — 10 000 рядків. `skip`, що дорівнює межі, ще приймається.
- Завеликий `skip` — це помилка, а не зменшення до межі: зі зменшеним `skip` клієнт дістав би інші рядки, ніж просив, і не дізнався б про це. Так поводиться межа типово; сервер може обрати зменшення (`SkipOverLimit = Clamp`), а клієнт — попросити відмову для всієї операції (`@athena(strict: true)`) — [COST-22](COST-22-limit-overflow-policy.md).
- Межа діє скрізь, де з'являється `OFFSET`: аргумент `skip` ([GQL-07](GQL-07-query-options-as-arguments.md)), `.Skip(...)` у коді резолвера, сторінки `[UseOffsetPaging]` ([GQL-04](GQL-04-offset-paging.md)) і агрегації. Код сервера, якому потрібен глибший `skip`, підіймає межу через `.WithMaxOffset(...)`.
- Запит лише за `totalCount` рядків не пропускає, тому межа його не стосується.
- Курсорна пагінація ([GQL-05](GQL-05-cursor-paging.md)) `OFFSET` не використовує і межі не має — це й є спосіб дістатися далеких рядків.
- Межу на сутність і поле задають також шари налаштувань ([API-20](API-20-settings-layers.md)); на користувача — [TEN-04](TEN-04-user-settings.md).

## Пов'язані пункти

- [COST-01](COST-01-row-limit.md) — Ліміт рядків: `skip` і `take`
- [GQL-04](GQL-04-offset-paging.md) — Пагінація зі зміщенням
- [GQL-05](GQL-05-cursor-paging.md) — Курсорна пагінація
- [GQL-07](GQL-07-query-options-as-arguments.md) — Параметри запиту як аргументи поля
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, які формує клієнт
- [COST-22](COST-22-limit-overflow-policy.md) — Що робити з `take` і `skip` понад межу
- [OBS-13](OBS-13-audit-of-refusals.md) — Аудит відмов до запиту: `skip` понад межу має запис аудиту

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
