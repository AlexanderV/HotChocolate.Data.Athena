# AGG-24. `map_agg` з GraphQL

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | клієнт — полем `mapAgg { колонка(key: КОЛОНКА, limit: N) { key value } }` ([AGG-02](AGG-02-client-shaped-aggregations.md)); сервер — прапорцем `MapAgg` у `Functions` і межею `MaxCollected` ([AGG-21](AGG-21-aggregation-settings.md)) |

## Призначення

Словник групи «значення колонки за значенням іншої колонки» — наприклад, суми за днями в одному рядку групи або статус кожного замовлення клієнта. У C# `MapAgg` ([AGG-08](AGG-08-collecting-aggregates.md)) давно приймає будь-які типи. З GraphQL тип пари залежить від колонки значення, тому для кожної колонки схема має власний тип запису, а ключі завжди текст.

## Використання

```graphql
{
  ordersAggregate(groupBy: [CUSTOMER]) {
    keys { customer }
    mapAgg {
      amount(key: DAY, limit: 31) { key value }
      status(key: ID) { key value }
    }
  }
}
```

```sql
SELECT "customer" AS "k_customer",
  CAST(map_from_entries(slice(array_sort(map_entries(map_agg(CAST("day" AS varchar), "amount"))), 1, 31)) AS JSON) AS "mapagg_amount_day_31",
  CAST(map_from_entries(slice(array_sort(map_entries(map_agg(CAST("id" AS varchar), "status"))), 1, 100)) AS JSON) AS "mapagg_status_id_100"
FROM "orders" GROUP BY "customer" LIMIT 100
```

Поле значення (`amount`, `status`, …) бере будь-яку колонку, до якої `AggregateFields` дозволяє функції; аргумент `key` обов'язковий і називає колонку ключів, `limit` (типово й щонайбільше `MaxCollected`) — скільки записів лишити. Відповідь — список `{ key value }`, де `key` завжди текст, а `value` має тип колонки значення (`Decimal` для суми, `String` для статусу…). Для колонки значення схема має тип запису `{Сутність}{Колонка}MapEntry`.

## Особливості й обмеження

- **Ключі — текст.** Колонка ключів перетворюється на `varchar`: дата дає `2024-01-01`, булева — `true` / `false`, число — його запис. Двійкових колонок у схемі агрегації немає взагалі, тож ключем вони бути не можуть.
- **Порядок і межа.** Записи йдуть за ключем як за текстом, побайтово (`10` стоїть перед `9`); `limit` залишає перші `limit` записів у цьому порядку. Словник цілком будує Athena, тож `limit` обмежує відповідь, а не роботу рушія.
- **`NULL` у ключі пропускається**, а якщо ключ повторюється в кількох рядках групи, рушій лишає одне із значень (так працює `map_agg`). `NULL` у значенні лишається записом із `value: null`.
- **Група без рядків дає `null`, а не порожній список** (перевірено на Trino): це стосується і групи, в якій жоден рядок не підійшов під `where` поля ([AGG-23](AGG-23-conditions-on-aggregate-fields.md)).
- **Умова на полі.** `where` приймають і поля `mapAgg`: словник бере лише рядки, що відповідають умові.
- **У `having` і `order` `mapAgg` не називається:** словник не порівнюється з числом (enum `AthenaAggregateFunction` його не має).
- **Права.** Колонка значення і колонка ключів проходять `IAthenaColumnAuthorizer` як `Aggregate`; заборонена колонка — помилка до запиту.
- **Нове в схемі.** Кожна сутність отримує в типі групи поле `mapAgg` і по типу запису на колонку; прапорець `MapAgg` у `Functions` (разом з `AthenaAggregateFunctions.All`) їх прибирає. Числове значення `AthenaAggregateFunctions.All` змінилося з 32767 на 65535: код, що зберіг це число, а не ім'я, треба оновити.
- **Функція `array_sort`** додана до переліку функцій, які бібліотека дозволяє в запитах.
- Перевірено модульними тестами (SQL, порядок записів, межа, схема, умова, права, двійкова колонка поза схемою) і на Trino 435 (числа, десяткові, текст з `NULL`, дати, ключі-дати й булеві, `limit`, умова, порожня група).

## Пов'язані пункти

- [AGG-08](AGG-08-collecting-aggregates.md) — Збиральні агрегати
- [AGG-23](AGG-23-conditions-on-aggregate-fields.md) — Умова клієнта на полі функції агрегації
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-21](AGG-21-aggregation-settings.md) — Що сервер дозволяє в агрегації з GraphQL
- [AGG-14](AGG-14-histograms.md) — `histogram`: кількість рядків на значення, так само будується з `MaxCollected`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
