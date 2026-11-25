# AGG-23. Умова клієнта на полі функції агрегації

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | клієнт — аргументом `where` на полі функції й на `count` ([AGG-02](AGG-02-client-shaped-aggregations.md)); сервер — прапорцем `FieldFilters` і межею `MaxFieldFilters` ([AGG-21](AGG-21-aggregation-settings.md)) |

## Призначення

Одна агрегація часто потребує кількох підсумків за різними умовами: суму продажів і суму повернень, кількість рядків і кількість «великих» рядків. Аргумент `where` самого поля агрегації обмежує всі функції разом. `where` на полі функції обмежує лише її: SQL бачить `FILTER (WHERE ...)`, а Athena проходить таблицю один раз. З [AGG-06](AGG-06-conditional-aggregates.md) клієнт міг лише порахувати булеву колонку; тепер умова будь-яка, у тому вигляді, в якому вона пишеться у `where` сутності.

## Використання

```graphql
{
  ordersAggregate(groupBy: [CUSTOMER]) {
    keys { customer }
    count
    refunds: count(where: { kind: { eq: "refund" } })
    sum {
      all: amount
      sales: amount(where: { kind: { eq: "sale" } })
    }
    maxBy { status(by: UPDATED, where: { amount: { gt: 100 } }) }
  }
}
```

```sql
SELECT "customer" AS "k_customer", count(*) AS "count",
  count(*) FILTER (WHERE "kind" = 'refund') AS "count_f3a9c1d27b04",
  sum("amount") AS "sum_amount",
  sum("amount") FILTER (WHERE "kind" = 'sale') AS "sum_amount_f81e5b6c0a42",
  max_by("status", "updated") FILTER (WHERE "amount" > 100) AS "maxby_status_updated_f52d0b9e7c13"
FROM "orders" GROUP BY "customer" LIMIT 100
```

Аргумент `where` приймає той самий тип, що й `where` сутності: усі оператори, `and`, `or`, змінні (`where: $w`). Він є на `count` і на кожному полі функцій: `sum`, `avg`, `min`, `max`, `countDistinct`, `approxDistinct`, `approxPercentile`, `countIf`, `boolAnd`, `boolOr`, `maxBy`, `minBy`, `arrayAgg`, `listAgg`, `mapAgg`.

## Особливості й обмеження

- **Умова стосується одного поля.** Інші функції групи, `count` без `where`, `having` і `order` бачать усі рядки. `having: [{ function: SUM, field: AMOUNT }]` порівнює суму без умови: умову для нього задати не можна.
- **Те саме поле з різними умовами — різні значення.** Колонка результату в SQL отримує суфікс `_f` і 12 символів від умови, тож `amount` без умови, з `kind = sale` і з `kind = refund` — три колонки. Щоб вибрати одне поле двічі, клієнт дає йому псевдонім GraphQL.
- **Порожня умова нічого не фільтрує.** `where: {}` дає функцію без `FILTER`.
- **Умова не звужує запит.** Колонки умови не рахуються обмеженням партицій і не зменшують сканування: Athena читає ті самі партиції. Вимога партиційного предиката ([COST-02](COST-02-partition-filter-guard.md)) виконується лише `where` самого поля агрегації.
- **Колонки умови читають за правом `Filter`.** `IAthenaColumnAuthorizer` перевіряє їх, як у звичайному `where`. Заборонена колонка — помилка до запиту.
- **Межі.** Складність умови ([SEC-05](SEC-05-filter-complexity-limits.md)) обмежена так само, як і в `where` сутності, кожна умова окремо. Кількість полів з `where` в одному запиті обмежує `MaxFieldFilters` (типово 8, `0` — без межі): кожне поле — окремий агрегат для Athena. Перевищення — помилка до запиту.
- **Вимкнення.** `FieldFilters = false` прибирає аргумент з усіх полів поля агрегації; запит з `where` на полі тоді не проходить перевірку схеми.
- **Разом з іншими аргументами поля.** З `by` у `maxBy` / `minBy`, з `orderBy` і `limit` в `arrayAgg`, з `separator` в `listAgg`, з `percentile` в `approxPercentile`: умова додається до функції після них. Для `arrayAgg` вона з'єднується з пропуском `NULL` через `AND`.
- **Зв'язок в умові не приймається.** `FILTER (WHERE …)` у рушії не допускає підзапитів, тож `where` на полі функції не може називати зв'язок ([SRC-08](SRC-08-filter-by-related-rows.md)): відмова «фільтр за зв'язком недоступний тут». `where` самої агрегації зв'язок називати може.
- **Нове в схемі.** Кожне поле функції й `count` отримує аргумент `where`, тож SDL змінюється: тест чи клієнт, що порівнює схему текстом, побачить різницю. Прибрати аргумент можна `FieldFilters = false`.
- **У C#-описі агрегата** умову на агрегат задає `Filter` ([AGG-06](AGG-06-conditional-aggregates.md)); у нього той самий `FILTER (WHERE ...)`.
- Перевірено модульними тестами (SQL, суфікси, змінна умова, право `Filter`, межі й схема) і на Trino 435 (`sum`, `count`, `maxBy`, `arrayAgg`, `listAgg`, `approxPercentile`, `countDistinct` з умовою; інші поля не звужуються).

## Пов'язані пункти

- [AGG-06](AGG-06-conditional-aggregates.md) — Умовні агрегати
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-21](AGG-21-aggregation-settings.md) — Що сервер дозволяє в агрегації з GraphQL
- [SEC-05](SEC-05-filter-complexity-limits.md) — Межі складності фільтра
- [AGG-24](AGG-24-map-aggregate.md) — `map_agg` з GraphQL
- [SRC-08](SRC-08-filter-by-related-rows.md) — Фільтр батьківських рядків за пов'язаною таблицею

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
