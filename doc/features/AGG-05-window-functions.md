# AGG-05. Віконні функції над групами агрегації

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | сервер оголошує поле результату у C#-описі агрегата; клієнт вибирає його в запиті як звичайне поле |

## Призначення

Ранг групи, наростаючий підсумок, значення попередньої групи, ковзне середнє — це віконні функції над результатом групування. Раніше їх можна було написати лише текстом SQL в `[AthenaExpression]`. Тепер вони є методами опису агрегата ([AGG-01](AGG-01-aggregations.md)) і посилаються на ключі та агрегати результату за їхніми властивостями, без жодного тексту SQL.

## Використання

```csharp
public class AccountDay
{
    public string? Account { get; set; }
    public DateOnly Day { get; set; }
    public decimal? Total { get; set; }
    public long Position { get; set; }       // місце дня серед днів рахунку
    public decimal? Running { get; set; }    // наростаючий підсумок за днями
    public decimal? Previous { get; set; }   // сума попереднього дня
    public double? Moving { get; set; }      // середнє за поточний і попередній день
}

[UseSorting]
public IExecutable<AccountDay> GetAccountDays(IResolverContext context)
    => context.AthenaAggregate<Ledger, AccountDay>("ledger", g => g
        .Key(r => r.Account, l => l.Account)
        .Key(r => r.Day, l => l.Day)
        .Sum(r => r.Total, l => l.Amount)
        .Rank(r => r.Position, w => w.PartitionBy(r => r.Account).OrderByDescending(r => r.Total))
        .WindowSum(r => r.Running, r => r.Total, w => w.PartitionBy(r => r.Account).OrderBy(r => r.Day))
        .Lag(r => r.Previous, r => r.Total, w => w.PartitionBy(r => r.Account).OrderBy(r => r.Day))
        .WindowAvg(r => r.Moving, r => r.Total, w => w.PartitionBy(r => r.Account).OrderBy(r => r.Day).Rows(1)));
```

```graphql
{ accountDays(order: [{ position: ASC }]) { account day total position running previous moving } }
```

```sql
SELECT "account" AS "account", "day" AS "day", sum("amount") AS "total",
  rank() OVER (PARTITION BY "account" ORDER BY sum("amount") DESC) AS "position",
  sum(sum("amount")) OVER (PARTITION BY "account" ORDER BY "day" ASC ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS "running",
  lag(sum("amount"), 1) OVER (PARTITION BY "account" ORDER BY "day" ASC) AS "previous",
  avg(sum("amount")) OVER (PARTITION BY "account" ORDER BY "day" ASC ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) AS "moving"
FROM "ledger" GROUP BY "account", "day" ORDER BY "position" ASC LIMIT 100
```

Функції:

| Метод | SQL | Примітка |
| --- | --- | --- |
| `RowNumber`, `Rank`, `DenseRank`, `PercentRank`, `CumeDist` | `row_number()`, `rank()`, … | нумерують групи в порядку вікна |
| `Ntile(target, n)` | `ntile(n)` | ділить групи на `n` майже рівних частин |
| `WindowSum`, `WindowAvg`, `WindowMin`, `WindowMax`, `WindowCount` | `sum(x) OVER (…)` … | з `OrderBy` — від першої групи до поточної, без нього — по всьому вікну; `Rows(n, m)` — ковзне вікно |
| `Lag`, `Lead` | `lag(x, n)`, `lead(x, n)` | значення сусідньої групи; без неї `NULL`; вікно мусить мати `OrderBy` |

Вікно задається тим, що називає властивості результату: `PartitionBy` (для кожного значення вікно починається заново), `OrderBy` / `OrderByDescending` (з необов'язковим `AthenaNullOrder`), `Rows(preceding, following)`.

## Особливості й обмеження

- **Клієнт нічого не обирає в самій функції.** Вікно оголошує сервер, клієнт лише вибирає поле і може сортувати за ним в `order`. Вікно, яке не вибрано й за яким не сортують, у запит не потрапляє. Вікна над групами, якими керує клієнт ([AGG-02](AGG-02-client-shaped-aggregations.md)), не додано: там клієнт сам вибирає ключі, а вікно потребує відомого наперед розбиття й порядку.
- **Вікно читає вже оголошене.** Ключі й агрегати мають бути оголошені до вікна; на властивість, яку не оголошено, або на інше вікно метод кидає `InvalidOperationException`. Функція над агрегатом пишеться як `sum(sum(x))`: внутрішня агрегує рядки у групу, зовнішня — групи у вікні.
- **Накопичувальне вікно має явну рамку.** З `OrderBy` сума береться `ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW`. Без явної рамки рушій бере всі рядки з рівним ключем порядку разом (перевірено на Trino: рядки з ключем 1 і значеннями 10 та 20 дають підсумок 30 в обох), а з рамкою `ROWS` — 10 і 30. `Rows` без `OrderBy`, `Rows` для рангів і для `Lag` / `Lead`, а також `Lag` / `Lead` без `OrderBy` метод відхиляє винятком до запиту: рамка для цих функцій не має змісту, а `lag` без порядку рушій не приймає.
- **`Having` за вікном неможливий:** SQL обчислює вікно після `HAVING`. `Having` над вікном кидає виняток. Відібрати групи за результатом вікна (наприклад, «три найбільші дні кожного рахунку») можна через `WhereResult` — [AGG-22](AGG-22-filter-by-window.md).
- **З `ROLLUP` і `CUBE` вікно бачить і підсумкові рядки**, як вони є в результаті: підсумок без ключа входить до наростаючої суми й рангу. Ключ-вираз (обчислювана колонка, [BUG-32](BUG-32-rollup-by-expression.md)) вікно читає з тієї самої похідної таблиці, що й групування.
- `OFFSET` / `LIMIT` ([AGG-01](AGG-01-aggregations.md)) діють на результат після вікон.
- Віконні функції над рядками без групування, як і раніше, пишуться в `[AthenaExpression]` на властивості сутності ([SRC-07](SRC-07-computed-and-pseudo-columns.md)).
- Перевірено модульними тестами (SQL, помилки опису) і на Trino 435 (ранг, наростаючий підсумок, `lag`, ковзне середнє, сума по вікну, сортування за рангом, `ROLLUP` за обчислюваною колонкою). Функції `rank`, `dense_rank`, `percent_rank`, `cume_dist`, `ntile`, `lead` і `RowNumber` покриті лише модульними тестами SQL; на Trino їхні значення не звіряли.

## Пов'язані пункти

- [AGG-01](AGG-01-aggregations.md) — Агрегації
- [AGG-04](AGG-04-having-approximate-rollup.md) — `HAVING`, наближені агрегати, `ROLLUP`
- [BUG-32](BUG-32-rollup-by-expression.md) — `ROLLUP` / `CUBE` за виразом
- [SRC-07](SRC-07-computed-and-pseudo-columns.md) — Обчислювані й псевдоколонки
- [AGG-09](AGG-09-computed-aggregate-fields.md) — Вирази над агрегатами
- [AGG-10](AGG-10-latest-row-per-key.md) — Останній рядок на ключ
- [AGG-22](AGG-22-filter-by-window.md) — Відбір груп за результатом вікна

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
