# COST-14. `totalCount` з верхньою межею

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — `AthenaOptions.MaxTotalCount`, на сутність і поле `AthenaSettings.MaxTotalCount`; клієнт просить `totalCount` і бачить, чи він повний |

## Призначення

`totalCount` у сторінці — це окремий `SELECT count(*)` по всій вибірці. На великій таблиці він сканує все, що лишає фільтр, і коштує більше за саму сторінку. Але клієнтові рідко потрібне точне число: для сторінкового списку досить «понад 10 000». З верхньою межею лічильник читає на один рядок більше за межу й зупиняється.

## Використання

```csharp
builder.Services.AddAthenaGateway(o => o.MaxTotalCount = 10_000);
builder.Services.AddGraphQL().AddAthenaTypes();    // поле totalCountCapped
```

```graphql
{ eventsPage(where: { kind: { eq: "click" } }) { items { id } totalCount totalCountCapped } }
# { "totalCount": 10000, "totalCountCapped": true }     -- рядків понад 10 000
# { "totalCount": 3412,  "totalCountCapped": false }    -- рівно 3 412
```

```sql
SELECT count(*) FROM (SELECT 1 FROM "events" WHERE "kind" = 'click' LIMIT 10001)
```

Межа для сутності чи поля: `[AthenaSettings(MaxTotalCount = 500)]`; `AthenaSettings.Unlimited` знімає межу для поля, де потрібне точне число.

## Особливості й обмеження

- **Межа не вмикається сама.** За замовчуванням `MaxTotalCount` порожній і лічильник точний, як було. Запит із `totalCount` без межі й далі сканує всю вибірку.
- **Що значить `totalCount` біля межі.** Коли рядків не більше за межу, число точне, `totalCountCapped: false`, навіть якщо їх рівно межа. Коли більше, `totalCount` дорівнює межі, а `totalCountCapped: true`: «понад `totalCount`». Клієнт не бачить точного числа, тільки що воно більше.
- **Поле `totalCountCapped: Boolean!`** додається до типів сторінок Hot Chocolate (`CollectionSegment` і `Connection`), у яких є `totalCount`, коли викликано `AddAthenaTypes()` (його викликає й `AddAthenaFiltering`). Без нього схема не міняється, а `totalCount` при межі повертає її без позначки, і клієнт прийняв би межу за точне число. Тому з межею поле варто підключити.
- **Скільки це коштує.** `LIMIT` зупиняє читання, коли знайдено межа + 1 рядків, тож сканується стільки, скільки для цього треба, а не вся таблиця. Для таблиці без вигідного порядку читання це все одно може бути немало; метаданих Parquet Athena тут не використовує. Ефект на реальних обсягах не перевірено.
- **Які запити.** Звичайна вибірка, `DISTINCT` і групування: усюди рахується `SELECT count(*) FROM (... LIMIT межа+1)`. Запит із `GroupLimit` (обмеження рядків на групу) лічильник межі не бачить у SQL, але результат, що перевищує межу, усе одно зводиться до неї й позначається. Довгий запит, розбитий на частини ([API-08](API-08-query-length-limit.md)), складає лічильники частин і потім порівнює суму з межею.
- `CountAsync()` на запиті та `IAthenaQueryFactory` рахують до тієї ж межі й повертають її, не повідомляючи, що вона досягнута; флаг мають лише сторінки GraphQL.
- Кількість понад `int.MaxValue` без межі, як і раніше, помилка `ATHENA_VALUE_OUT_OF_RANGE` ([BUG-25](../checklist.md)); з межею вона не виникає.
- Клієнт ручки не має: вибір `totalCount` у запиті вже є, а межу задає сервер.
- **Не перевірено на живій Athena:** скільки насправді сканує `LIMIT` усередині підзапиту на великих таблицях; Trino перевіряє лише текст і результат запиту.

## Пов'язані пункти

- [GQL-05](GQL-05-cursor-paging.md) — Курсорна пагінація
- [COST-15](../checklist.md) — Сторінка й `totalCount` одним запитом
- [API-08](API-08-query-length-limit.md) — Межа довжини SQL
- [COST-15](COST-15-count-with-page.md) — Сторінка й `totalCount` одним запитом
- [GQL-11](GQL-11-defer.md) — `@defer` для `totalCount`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
