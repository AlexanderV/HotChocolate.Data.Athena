# AGG-22. Відбір груп за результатом вікна

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | сервер — `WhereResult` у C#-описі агрегата; клієнт умови не задає (вікна теж оголошує сервер, [AGG-05](AGG-05-window-functions.md)) |

## Призначення

Ранг із [AGG-05](AGG-05-window-functions.md) можна було лише показати й відсортувати за ним. «Три найбільші дні кожного рахунку» вимагають відібрати групи за результатом вікна, а `HAVING` вікна не бачить: рушій обчислює їх після нього. `WhereResult` перевіряє умову в зовнішньому запиті, коли вікна вже пораховані.

## Використання

```csharp
[UseOffsetPaging(IncludeTotalCount = true)]
[UseSorting]
public Task<CollectionSegment<AccountDay>> GetTopDays(IResolverContext context, CancellationToken ct)
    => context.AthenaAggregate<Ledger, AccountDay>("ledger", g => g
        .Key(r => r.Account, l => l.Account)
        .Key(r => r.Day, l => l.Day)
        .Sum(r => r.Total, l => l.Amount)
        .Rank(r => r.Position, w => w.PartitionBy(r => r.Account).OrderByDescending(r => r.Total))
        .WhereResult(r => r.Position <= 3)).ToCollectionSegmentAsync(context, ct);
```

```graphql
{ topDays(order: [{ account: ASC }, { position: ASC }]) { items { account day total position } totalCount } }
```

```sql
SELECT * FROM (
  SELECT "account" AS "account", "day" AS "day", sum("amount") AS "total",
    rank() OVER (PARTITION BY "account" ORDER BY sum("amount") DESC) AS "position"
  FROM "ledger" GROUP BY "account", "day"
) WHERE "position" <= 3 ORDER BY "account" ASC, "position" ASC LIMIT 21
```

Умова — вираз над властивостями результату: порівняння з числами, текстом і датами, `&&`, `||`; його перекладає той самий перекладач, що й умови `Where` та `Filter`. Вона може читати й ключ, і агрегат, але для них є `Having` і `Where` на рядках, які дешевші; `WhereResult` потрібен для вікон.

## Особливості й обмеження

- **Порядок обчислення.** Спочатку `WHERE` над рядками таблиці, потім групування, `HAVING`, вікна, і лише тоді умова `WhereResult`. Вікно «три найкращі дні» отже рахується серед груп, що пройшли `HAVING`.
- **Сортування, сторінки й `totalCount` бачать вже відібрані групи.** `OFFSET` і `LIMIT` стоять після умови. Кількість для `totalCount` бібліотека рахує тим самим запитом, обгорнутим у `count(*)`; для цього Athena обчислює вікна, тож рахунок дорожчий за звичайний підрахунок груп.
- **Вікно, яке читає умова, обчислюється, навіть коли клієнт його не вибрав.** Для інших вікон і агрегатів лишається правило AGG-05: не вибране й не використане в `order` не рахується.
- **Властивості мають бути оголошені до умови.** Інакше метод кидає `InvalidOperationException`; вираз, що не має перекладу в SQL, — `NotSupportedException`. Кілька викликів `WhereResult` з'єднуються через `AND`.
- **З `ROLLUP`, `CUBE`, `GROUPING SETS`** умова бачить і підсумкові рядки: у них ключі `NULL`. Ключі-вирази зовнішній запит читає за псевдонімами, тож похідна таблиця [BUG-32](BUG-32-rollup-by-expression.md) працює як раніше.
- **Лише в C#-описі.** В агрегації, якою керує клієнт ([AGG-02](AGG-02-client-shaped-aggregations.md)), вікон немає. Умови клієнта на результат (`having`) працюють лише над агрегатами.
- **Не нове в схемі:** аргументів і полів ця можливість не додає, суворішим за замовчуванням нічого не стає.
- Перевірено модульними тестами (SQL, лічильник, `ROLLUP`, помилки опису) і на Trino 435 (два найкращі дні кожного рахунку з додатковою умовою, сторінка та `totalCount` після відбору).

## Пов'язані пункти

- [AGG-05](AGG-05-window-functions.md) — Віконні функції над групами
- [AGG-04](AGG-04-having-approximate-rollup.md) — `HAVING`, наближені агрегати, `ROLLUP`
- [AGG-01](AGG-01-aggregations.md) — Агрегації
- [BUG-32](BUG-32-rollup-by-expression.md) — `ROLLUP` / `CUBE` за виразом

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
