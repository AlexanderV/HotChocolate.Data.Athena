# COST-22. Що робити з `take` і `skip` понад межу

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано |
| Хто керує | сервер — обирає «зменшити» чи «відмовити» глобально, на сутність і поле; клієнт — може попросити відмову для всієї операції (`@athena(strict: true)`) |

## Призначення

`take` понад `MaxLimit` мовчки зменшувався до межі: клієнт просив 5000 рядків, отримував 1000 і не знав, що решту відкинуто, — список без пагінації виглядав повним. `skip` понад `MaxOffset` навпаки завжди відхилявся. Тепер для кожної межі сервер сам обирає, що з нею робити, а клієнт, якому неповна відповідь гірша за помилку, може попросити помилку сам.

## Використання

Сервер задає поведінку глобально:

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.TakeOverLimit = AthenaLimitHandling.Refuse;   // типово Clamp: зменшити до MaxLimit
    o.SkipOverLimit = AthenaLimitHandling.Refuse;   // типово Refuse: відмовити
});
```

на сутність чи поле — тими самими шарами, що й інші налаштування ([API-20](API-20-settings-layers.md)):

```csharp
[UseAthenaArguments]
[AthenaSettings(TakeOverLimit = AthenaLimitHandling.Refuse)]
public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");

// у коді резолвера
context.AthenaQuery<Order>("orders").WithSettings(s => s.SkipOverLimit = AthenaLimitHandling.Clamp);

// у конфігурації
o.Fields["Query.orders"] = new AthenaSettings { TakeOverLimit = AthenaLimitHandling.Refuse };
```

Клієнт просить відмову для всієї операції директивою `@athena` ([GQL-25](GQL-25-request-directive.md)):

```graphql
query @athena(strict: true) {
  orders(take: 5000) { id }     # ATHENA_LIMIT_TOO_LARGE, а не 1000 рядків
}
```

Відповідь на завеликий `take`:

```json
{ "errors": [{ "message": "`take` must not exceed 1000: the server returns at most 1000 rows per query. Read the rest page by page.", "extensions": { "code": "ATHENA_LIMIT_TOO_LARGE" } }] }
```

Для завеликого `skip` помилка та сама, що й раніше: `ATHENA_OFFSET_TOO_LARGE` ([COST-03](COST-03-offset-limit.md)). Зменшений `skip` дає в SQL `OFFSET`, рівний межі: `{ orders(skip: 20000) { id } }` при `SkipOverLimit = Clamp` → `... OFFSET 10000 LIMIT 100`.

## Особливості й обмеження

- **Типова поведінка не змінилася:** `take` зменшується, `skip` відхиляється. Хто не задав нових налаштувань, побачить те саме, що й раніше.
- **Де діє `take`:** аргумент `take` списку й агрегації, `take` сторінки `[UseOffsetPaging]`, `first` і `last` курсорної сторінки (у помилці названо саме той аргумент), `first` сторінки збереженого результату, `take` поля зв'язку (рахує рядки кожного батька, [SRC-03](SRC-03-rows-per-parent.md)). Значення, яке сервер задав у коді (`.Take(5000)`), перевіряється так само, бо запит не розрізняє, звідки взявся `take`.
- **Типові значення не відхиляються ніколи:** коли клієнт не задав розміру, береться `DefaultLimit` або `DefaultPageSize` Hot Chocolate, і якщо вони більші за `MaxLimit`, вони зменшуються навіть у режимі `Refuse` та в суворому запиті — клієнт про них не просив.
- **Зменшений `skip` повертає інші рядки**, ніж просив клієнт, і нічого про це не каже; `hasPreviousPage` лишається `true`. Тому типово `skip` відхиляється, а `Clamp` для нього — свідомий вибір сервера.
- **Суворий режим лише звужує:** `strict: false` не скасовує `Refuse` сервера. Сервер може прибрати аргумент зі схеми (`AddAthenaDirective(o => o.Strict = false)`) або сам зробити запит суворим через `IAthenaRequestLimitsProvider` (`new AthenaRequestLimits { Strict = true }`), наприклад для певних клієнтів чи за заголовком. Суворим вважається запит, який суворим назвала будь-яка зі сторін.
- **Запити з `IAthenaQueryFactory`** директиву не читають, тож для них діє лише налаштування сервера.
- Відмова стається до старту запиту: Athena його не бачить, у журналі аудиту лишається запис із кодом відмови ([OBS-13](OBS-13-audit-of-refusals.md)).
- Перевірка налаштувань під час старту ([HC-01](HC-01-settings-consistency-check.md)) у зауваженні про `MaxPageSize` понад `MaxLimit` каже, що станеться з більшою сторінкою: її зменшать або відхилять з `ATHENA_LIMIT_TOO_LARGE`.
- На користувача поведінку задає шар користувача ([TEN-04](TEN-04-user-settings.md)). Перевірено на підміненому виконавці запитів; SQL тут не змінюється, змінюється лише число в `LIMIT` / `OFFSET`.

## Пов'язані пункти

- [COST-01](COST-01-row-limit.md) — Ліміт рядків: `skip` і `take`
- [COST-03](COST-03-offset-limit.md) — Межа для `skip`
- [GQL-25](GQL-25-request-directive.md) — Директива операції `@athena`
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань
- [SRC-03](SRC-03-rows-per-parent.md) — `skip` і `take` на зв'язку рахують рядки кожного батька
- [BUG-17](BUG-17-truncated-results.md) — Повнота читання: `.RequireComplete()` відхиляє список, у якому рядків більше за ліміт
- [OBS-13](OBS-13-audit-of-refusals.md) — Аудит відмов до запиту

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
