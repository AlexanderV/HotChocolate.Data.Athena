# AGG-06. Умовні агрегати

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | клієнт — функціями `countIf`, `boolAnd`, `boolOr` над булевими колонками в запиті ([AGG-02](AGG-02-client-shaped-aggregations.md)); сервер — `CountIf`, `BoolAnd`, `BoolOr`, `Filter` у C#-описі агрегата і прапорцями `Functions` ([AGG-21](AGG-21-aggregation-settings.md)) |

## Призначення

Одним проходом по таблиці порахувати кілька різних зрізів: скільки рядків групи повернення, суму лише продажів, чи всі рядки сплачені. Без умовних агрегатів для цього треба кілька запитів або `CASE` у тексті SQL.

## Використання

**У C#-описі агрегата** умова — звичайний вираз над рядком таблиці, той самий, що в серверних предикатах ([SEC-09](SEC-09-server-predicate-expressions.md)):

```csharp
context.AthenaAggregate<Ledger, AccountStats>("ledger", g => g
    .Key(r => r.Account, l => l.Account)
    .Count(r => r.Count)
    .CountIf(r => r.Refunds, l => l.Kind == "refund")          // count_if("kind" = 'refund')
    .CountIf(r => r.Paid, l => l.Ok)                           // count_if("ok")
    .BoolAnd(r => r.AllPaid, l => l.Ok)                        // bool_and("ok")
    .BoolOr(r => r.AnyRefund, l => l.Kind == "refund")         // bool_or("kind" = 'refund')
    .Sum(r => r.SaleTotal, l => l.Amount).Filter(l => l.Kind == "sale")
    .Count(r => r.Big).Filter(l => l.Amount >= 30));
```

```sql
SELECT "account" AS "account", count(*) AS "count", count_if("kind" = 'refund') AS "refunds", count_if("ok") AS "paid",
  bool_and("ok") AS "allpaid", bool_or("kind" = 'refund') AS "anyrefund",
  sum("amount") FILTER (WHERE "kind" = 'sale') AS "saletotal", count(*) FILTER (WHERE "amount" >= 30) AS "big"
FROM "ledger" GROUP BY "account" LIMIT 100
```

`Filter(умова)` стосується агрегата, оголошеного безпосередньо перед ним, і дає `FILTER (WHERE …)`: решта агрегатів групи бачить усі рядки. Підходить до будь-якої функції: `Count`, `Sum`, `Avg`, `ApproxPercentile`, `CountIf`. `Having` над такою властивістю порівнює вже відфільтроване значення.

**З GraphQL** булеві колонки отримують функції `countIf` (скільки рядків має `true`), `boolAnd` і `boolOr` (булеве значення групи):

```graphql
{
  ordersAggregate(groupBy: [ACCOUNT], having: [{ function: COUNT_IF, field: OK, gte: 2 }]) {
    keys { account }
    countIf { ok }
    boolAnd { ok }
    boolOr { ok }
  }
}
```

```sql
SELECT "account" AS "k_account", count_if("ok") AS "countif_ok", bool_and("ok") AS "booland_ok", bool_or("ok") AS "boolor_ok"
FROM "ledger" GROUP BY "account" HAVING count_if("ok") >= 2 LIMIT 100
```

## Особливості й обмеження

- **Умова з GraphQL: булева колонка тут, довільна — в AGG-23.** Довільну умову клієнта («суму рядків, де `kind = 'sale'`») задає `where` на самому полі функції — [AGG-23](AGG-23-conditions-on-aggregate-fields.md). Умову довільного вигляду оголошує сервер у C#.
- **`COUNT_IF` годиться для `having` і `order`, `BOOL_AND` і `BOOL_OR` — лише для `order`.** Булеве значення не порівнюється з числом: `having` із ними відхиляється помилкою до запиту в Athena.
- **Нові поля в схемі.** Сутність, у якої є булева колонка, отримує поля `countIf`, `boolAnd`, `boolOr` у типі групи. Enum функцій `AthenaAggregateFunction` лишається спільним лише для набору з восьми попередніх функцій, який мають сутності без булевих колонок; сутність з булевою колонкою має enum з ім'ям `{Сутність}AggregateFunction` (як і сутність зі звуженим набором раніше). Прибрати нові поля можна прапорцями `Functions`: перелічити потрібні, без `All`.
- **Результат.** `countIf` повертає `Long`, `boolAnd` і `boolOr` — `Boolean` (`null` для групи, де в колонки немає значень); `Filter` не змінює тип властивості.
- **Умови C# порівнюють справжні значення колонок**, як і інші серверні предикати: маска користувача ([SEC-10](SEC-10-column-masking.md)) їх не змінює. Функції GraphQL читають колонку через ті самі перевірки доступу, що й решта агрегатів ([SEC-04](SEC-04-column-authorization.md)).
- `Filter` перед будь-яким ключем, після ключа або віконної функції, а також другий `Filter` поспіль кидають `InvalidOperationException`: умови об'єднуються через `&&` в одному `Filter`. Умова, яку не вдається перекласти в SQL, кидає `NotSupportedException` до запиту.
- Перевірено модульними тестами (SQL, схема, помилки) і на Trino 435: підрахунок за умовою, `FILTER`, булеві функції, `having` за `COUNT_IF`, сортування за `BOOL_OR`.

## Пов'язані пункти

- [AGG-01](AGG-01-aggregations.md) — Агрегації
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-21](AGG-21-aggregation-settings.md) — Що сервер дозволяє в агрегації з GraphQL
- [AGG-05](AGG-05-window-functions.md) — Віконні функції над групами агрегації
- [AGG-07](AGG-07-min-by-max-by.md) — `min_by` / `max_by`
- [AGG-08](AGG-08-collecting-aggregates.md) — Збиральні агрегати
- [AGG-09](AGG-09-computed-aggregate-fields.md) — Вирази над агрегатами
- [AGG-23](AGG-23-conditions-on-aggregate-fields.md) — Умова клієнта на полі функції агрегації

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
