# SRC-11. Довільний `SELECT` розробника як джерело

| | |
| --- | --- |
| Область | SQL: джерела, зв'язки, формати таблиць |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | сервер — текст запиту й значення в ньому (`context.AthenaSql<T>`, `IAthenaQueryFactory.Sql<T>`); клієнт — вибір полів, `where`, `order`, сторінки поверх нього, як над таблицею |

## Призначення

Не кожне джерело — таблиця: звіт з `JOIN` двох таблиць, агрегат, запит із `WITH`. Розробник пише такий `SELECT` сам, а колонки, які він повертає, стають колонками сутності. Усе, що робить клієнт — вибирає поля, фільтрує, сортує, гортає, — лягає зверху, як над таблицею: `SELECT … FROM (запит розробника) WHERE … ORDER BY … LIMIT`.

## Використання

```csharp
public class CustomerSpend
{
    public string? Customer { get; set; }
    public decimal Total { get; set; }
    public long Orders { get; set; }
}

[UseOffsetPaging(IncludeTotalCount = true)]
[UseFiltering]
[UseSorting]
public Task<CollectionSegment<CustomerSpend>> GetCustomerSpend(IResolverContext context, decimal minAmount, CancellationToken ct)
    => context.AthenaSql<CustomerSpend>(
        """
        SELECT c.name AS customer, sum(o.amount) AS total, count(*) AS orders
        FROM orders o JOIN customers c ON c.id = o.customer
        WHERE o.amount > {0}
        GROUP BY c.name
        """,
        minAmount).ToCollectionSegmentAsync(context, ct);
```

```graphql
{ customerSpend(minAmount: 5, where: { orders: { gte: 2 } }, order: [{ total: DESC }]) { totalCount items { customer total orders } } }
```

```sql
SELECT "customer", "total", "orders"
FROM (SELECT c.name AS customer, sum(o.amount) AS total, count(*) AS orders
      FROM orders o JOIN customers c ON c.id = o.customer WHERE o.amount > 5 GROUP BY c.name)
WHERE "orders" >= 2 ORDER BY "total" DESC LIMIT 100
```

Без контексту запиту, наприклад у DataLoader: `IAthenaQueryFactory.Sql<T>("SELECT …", значення)`.

| Що | Хто | Як |
| --- | --- | --- |
| текст запиту | сервер | рядок у `AthenaSql<T>` / `Sql<T>`; клієнт його не бачить і не змінює |
| значення в запиті | сервер | місця `{0}`, `{1}` і значення після тексту: вони стають літералами своїх типів і не частиною тексту |
| поля, умови, порядок, сторінки | клієнт | ті самі `where`, `order`, `skip`, `take`, що й над таблицею |

## Особливості й обмеження

- **Запит має бути один і мати сенс окремо.** Перш ніж стати частиною інструкції, текст розбирається сам по собі: це має бути рівно один запит (`SELECT`, `WITH … SELECT`). `DROP TABLE`, дві інструкції через `;`, текст, що намагається закрити дужку чи закоментувати хвіст (`SELECT 1) UNION ALL SELECT … --`), відхиляються з `ATHENA_INVALID_SQL` до звернення до Athena. Кінцева `;` відкидається.
- **Значення не стають частиною тексту.** Місця `{0}`, `{1}` замінюються літералами за типом значення (рядок з апострофом екранується, `DateOnly` стає `DATE '…'`, числа лишаються числами); далі діє параметризація виконання, якщо сервер її вмикає ([API-03](API-03-execution-parameters.md)). Текст від клієнта в запит ніколи не потрапляє. Якщо значень немає, текст береться як є, з дужками. Якщо вони є, `{{` і `}}` — самі дужки, а місце без значення чи значення без місця — `ArgumentException`.
- **Таблиці запиту дозволені.** Перевірка джерел ([SEC-11](SEC-11-sql-source-check.md)) пускає таблиці, які читає сам запит розробника (імена з `WITH` таблицями не вважаються). Інші чужі таблиці, наприклад з `[AthenaExpression]` сутності, як і раніше відхиляються. Табличні функції відхиляє `RestrictTables`, як завжди.
- **Правила сутності діють поверх.** Фільтри рядків ([SEC-03](SEC-03-row-filters.md)), права ([SEC-04](SEC-04-column-authorization.md)) й маски ([SEC-10](SEC-10-column-masking.md)) колонок сутності, межі фільтра, ліміти рядків діють над запитом. Вони читають колонки за назвами, які повертає запит: його `AS`-імена мають збігатися з колонками сутності.
- **Партиції.** Якщо сутність оголошує партиції (`[AthenaPartition]`), перевірка вимагає по них умову клієнта поверх запиту, і рушій штовхає її всередину. Тож колонка партиції має бути в списку вибірки запиту; інакше її умову не задовольнити, а сервер вимикає перевірку (`AllowFullScan()`) або не оголошує партицію.
- **Підрахунок** рахує рядки запиту: `SELECT count(*) FROM (запит…)`. Агрегація над таким запитом — окремий запит поверх нього.
- **Часова подорож і вибірка не діють.** `AsOf`, `AsOfVersion`, `Sample` читають таблицю; для запиту вони відхиляються з `InvalidOperationException`. Це ж стосується умови за пов'язаною таблицею ([SRC-08](SRC-08-filter-by-related-rows.md)), що називає таблицю батька: із запитом її немає. Зв'язки з `Join` ([SRC-09](SRC-09-join-for-to-one-relations.md)) працюють.
- **Вартість — на розробнику.** Скільки читає запит, шлюз не знає: оцінка сканування береться з налаштувань сутності (`ScanEstimate`), а сам запит розробник пише під вартість.
- Перевірено модульними тестами (SQL поверх запиту, вибрані колонки, підрахунок, літерали й параметри, `WITH`, відмови для зламаних і чужих запитів, невідповідність місць і значень, фільтри рядків, партиції, відмови для часової подорожі й зв'язків, фабрика, перевірка джерел для виразу) і на Trino 435 (запит з `JOIN` і `GROUP BY`, умова й порядок клієнта над обчисленим, сторінка з `totalCount`, значення як літерал і як параметр виконання).

## Пов'язані пункти

- [SEC-11](SEC-11-sql-source-check.md) — Що може читати й викликати згенерований SQL
- [SEC-03](SEC-03-row-filters.md) — Глобальні фільтри рядків
- [SRC-07](SRC-07-computed-and-pseudo-columns.md) — Обчислювані колонки
- [SRC-10](SRC-10-unnest-as-rows.md) — `UNNEST` як окреме поле
- [API-03](API-03-execution-parameters.md) — Параметризоване виконання
- [SRC-20](SRC-20-union-of-tables.md) — Одне поле над кількома таблицями одного типу (`UNION ALL`)
- [DX-03](DX-03-roslyn-analyzers.md) — `ATHENA002`: SQL-текст, зібраний з рядків
- [API-27](API-27-named-queries.md) — текст збереженого named query як джерело: затверджений хешем, таблиці з оголошення
- [SRC-23](SRC-23-unnest-ordinality.md) — `SELECT` розробника з `UNNEST ... WITH ORDINALITY` проходить захист і читається колонками сутності

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
