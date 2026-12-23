# AGG-08. Збиральні агрегати: `array_agg`, `listagg`, `map_agg`

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | клієнт — полями `arrayAgg` і `listAgg` ([AGG-02](AGG-02-client-shaped-aggregations.md)); сервер — `ArrayAgg`, `ListAgg`, `MapAgg` у C#-описі агрегата, прапорцями `ArrayAgg`, `ListAgg` у `Functions` і межею `MaxCollected` ([AGG-21](AGG-21-aggregation-settings.md)) |

## Призначення

Зібрати значення групи в одне: список тегів власника, id трьох найновіших записів, перелік імен через кому, словник «id → сума». Без цього доводилося читати всі рядки й збирати в клієнті.

## Використання

**У C#-описі агрегата** — властивість результату має тип `List<T>`, `string` або `Dictionary<K, V>`:

```csharp
public class OwnerValues
{
    public string? Owner { get; set; }
    public List<string>? TopIds { get; set; }
    public string? Notes { get; set; }
    public Dictionary<string, decimal>? Amounts { get; set; }
}

context.AthenaAggregate<Ledger, OwnerValues>("ledger", g => g
    .Key(r => r.Owner, l => l.Account)
    .ArrayAgg(r => r.TopIds, l => l.Id, l => l.Amount, descending: true, limit: 2)   // slice(array_agg("id" ORDER BY "amount" DESC), 1, 2)
    .ListAgg(r => r.Notes, l => l.Note, l => l.Amount, " | ")                        // listagg("note", ' | ') WITHIN GROUP (ORDER BY "amount" ASC)
    .MapAgg(r => r.Amounts, l => l.Id, l => l.Amount));                              // map_agg("id", "amount")
```

Результат списку й словника читається як JSON: у запит для таких властивостей автоматично додається `CAST(... AS JSON)`.

**З GraphQL:**

```graphql
{
  ledgerAggregate(groupBy: [ACCOUNT]) {
    keys { account }
    arrayAgg { top: id(orderBy: AMOUNT, direction: DESC, limit: 2)  day(orderBy: AMOUNT) }
    listAgg { note(orderBy: AMOUNT, separator: " | ")  qty(separator: "+") }
  }
}
```

```sql
SELECT "account" AS "k_account",
  CAST(slice(array_agg("id" ORDER BY "amount" DESC) FILTER (WHERE "id" IS NOT NULL), 1, 2) AS JSON) AS "arrayagg_id_amount_desc_2",
  listagg ("note", ' | ' ON OVERFLOW TRUNCATE '...' WITH COUNT) WITHIN GROUP (ORDER BY "amount" ASC) AS "listagg_note_amount_asc_207C20"
FROM "ledger" GROUP BY "account" LIMIT 100
```

Поле кожної колонки має необов'язкові аргументи: `orderBy` (колонка порядку), `direction` (`ASC` типово), для `arrayAgg` — `limit`, для `listAgg` — `separator` (типово `", "`). Елементи списку мають тип колонки: `[String]`, `[Int!]`, `[DateTime!]`.

## Особливості й обмеження

- **Розмір списку обмежує сервер.** `limit` типово дорівнює `MaxCollected` (100) і не може його перевищити: більший або менший за 1 дає помилку до запиту. Межу задає `[UseAthenaAggregation<T>(MaxCollected = …)]`, вона ж стає значенням за замовчуванням у схемі (`limit: Int! = 100`).
- **`limit` скорочує відповідь, а не роботу рушія.** `array_agg` спершу збирає всі значення групи і лише потім береться `slice`: дуже велика група все одно читається й складається в пам'яті Athena. Обмежувати треба фільтром і партиціями ([COST-02](COST-02-partition-filter-guard.md)).
- **З GraphQL `NULL` пропускаються:** і в списку (`FILTER (WHERE x IS NOT NULL)`), і в тексті. Група без значень повертає `null`, а не порожній список (перевірено на Trino). У C# `ArrayAgg` залишає `NULL` у списку, якщо не вказати `skipNulls: true`.
- **Текст довжиною понад 1 МіБ.** Рушій без застережень повернув би помилку («Concatenated string has the length in bytes larger than the maximum output length 1048576», перевірено на Trino). Тому `listAgg` з GraphQL завжди пише `ON OVERFLOW TRUNCATE '...' WITH COUNT`: текст обрізається, а в кінці стоїть `,...(17004)` — скільки значень не влізло. У C# `ListAgg` без `truncation` лишає помилку рушія, з ним — те саме обрізання з вказаним закінченням.
- **Порядок без `orderBy`.** `arrayAgg` бере значення в довільному порядку (рушій його не гарантує); `listAgg` впорядковує за самими значеннями (як текст). Рівні значення колонки порядку теж дають довільний порядок між собою.
- **Не текстова колонка в `listAgg`** перетворюється на `varchar` (для порядку теж — тобто числа сортуються як текст: `10` перед `9`). Роздільник — до 16 символів, у SQL він записується як рядковий літерал з екрануванням.
- **У `having` і `order` ці функції не називаються** (enum `AthenaAggregateFunction` їх не має): список чи текст не порівнюється з числом.
- **`map_agg` з GraphQL — поле `mapAgg`** з ключем-текстом і типом запису на колонку значення, див. [AGG-24](AGG-24-map-aggregate.md). У C# він працює з будь-якими типами ключа: ключ із `NULL` пропускається, а коли ключ повторюється, рушій лишає одне із значень (перевірено на Trino).
- **Нове в схемі.** Кожна сутність отримує в типі групи поля `arrayAgg` і `listAgg`; прибрати їх можна прапорцями `Functions`.
- **Доступ.** Колонка значення й колонка `orderBy` проходять `IAthenaColumnAuthorizer` як `Aggregate`, обидві читаються з маскою користувача ([SEC-04](SEC-04-column-authorization.md), [SEC-10](SEC-10-column-masking.md)).
- Перевірено модульними тестами (SQL, схема, межі, змінні, доступ) і на Trino 435 (списки рядків, дат, зі зрізом і порядком; текст з роздільниками; словник; порожня група; обрізання довгого тексту).

## Пов'язані пункти

- [AGG-01](AGG-01-aggregations.md) — Агрегації
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-21](AGG-21-aggregation-settings.md) — Що сервер дозволяє в агрегації з GraphQL
- [AGG-06](AGG-06-conditional-aggregates.md) — Умовні агрегати
- [AGG-07](AGG-07-min-by-max-by.md) — `min_by` / `max_by`
- [AGG-23](AGG-23-conditions-on-aggregate-fields.md) — Умова клієнта на полі функції агрегації
- [AGG-24](AGG-24-map-aggregate.md) — `map_agg` з GraphQL
- [TYPE-12](TYPE-12-interval-timespan.md) — `arrayAgg` і `listAgg` над інтервалами
- [TYPE-13](TYPE-13-ipaddress.md) — `arrayAgg` і `listAgg` для адрес
- [AGG-14](AGG-14-histograms.md) — `histogram`: кількість рядків на значення, так само будується з `MaxCollected`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
