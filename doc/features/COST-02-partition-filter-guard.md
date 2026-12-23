# COST-02. Обов'язковий фільтр по партиціях

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

Athena бере гроші за просканований обсяг, тому запит без умови на партицію читає всю таблицю. Позначте колонки партицій атрибутом — і бібліотека відхилятиме запити, які їх не обмежують:

## Використання

```csharp
public class Event
{
    public string Id { get; set; } = "";

    [AthenaPartition]
    public string Day { get; set; } = "";
}
```

Запит приймається, якщо хоча б одна колонка партиції обмежена оператором, що звужує сканування (`eq` з не-null значенням, `in`, `gt`, `gte`, `lt`, `lte`, `startsWith`, `like` з шаблоном, що починається з символу, який має бути в тексті, [FLT-13](FLT-13-like-operator.md)), і ця умова обов'язкова для всього запиту: стоїть на верхньому рівні `where` або всередині `and`. Умова всередині `or` зараховується лише тоді, коли її має кожна гілка ([COST-19](COST-19-partition-filter-in-or-branches.md)); заперечення (`neq`, `nin`, …) партицію не обмежує, тому не зараховується.

```graphql
{ events(where: { day: { eq: "2024-01-15" } }) { id } }          # приймається
{ events(where: { or: [{ day: { eq: "2024-01-15" } }, { kind: { eq: "a" } }] }) { id } } # ATHENA_PARTITION_FILTER_REQUIRED: друга гілка партицію не обмежує
{ events { id } }                                                 # ATHENA_PARTITION_FILTER_REQUIRED
```

## Особливості й обмеження

Відхилений запит до Athena не надсилається. Перевірку можна вимкнути:

- для одного поля — `context.AthenaQuery<Event>("events").AllowFullScan()`;
- глобально — `AthenaOptions.RequirePartitionFilter = false`.

Серверний предикат ([SEC-02](SEC-02-server-predicates.md)) на колонку партиції теж зараховується.

«Хоча б одна колонка» — типова вимога. Обов'язкову колонку, вимогу рівності й вимогу всіх колонок задає [COST-06](COST-06-partition-column-policy.md), обидві межі й найбільшу ширину діапазону — [COST-07](COST-07-partition-range-width.md).

## Пов'язані пункти

- [COST-09](COST-09-iceberg-hidden-partitioning.md) — Приховане партиціювання Iceberg: атрибут на вихідній колонці
- [COST-08](COST-08-partition-date-formats.md) — Дата в партиції: текст у форматі або рік, місяць і день в окремих колонках
- [COST-06](COST-06-partition-column-policy.md) — Політика партицій на колонку: обов'язкові колонки, рівність, усі колонки
- [SEC-02](SEC-02-server-predicates.md) — Серверні предикати
- [OBS-13](OBS-13-audit-of-refusals.md) — Аудит відмов до запиту: запит без фільтра за партицією має запис аудиту
- [COST-12](COST-12-partition-metadata.md) — Метадані партицій як дані
- [AGG-10](AGG-10-latest-row-per-key.md) — Останній рядок на ключ
- [GQL-12](GQL-12-partition-contract-in-the-schema.md) — Вимоги партицій у схемі
- [GQL-13](GQL-13-default-filter.md) — Типовий `where` від сервера
- [GQL-26](GQL-26-full-scan-consent.md) — Згода клієнта на повне сканування
- [MIX-11](MIX-11-hierarchy-column-filters.md) — Партиція підтипу — поле `where` базового типу
- [MIX-12](MIX-12-full-scan-defaults.md) — Згода на повне сканування прибирає типові умови на партиції
- [DX-03](DX-03-roslyn-analyzers.md) — Аналізатори Roslyn: `ATHENA001` (сутність без `[AthenaPartition]`) і `ATHENA004` (`AllowFullScan()` без пояснення)
- [COST-19](COST-19-partition-filter-in-or-branches.md) — `or`, у кожній гілці якого є колонка партиції, звужує сканування
- [SEC-16](SEC-16-sql-manifest.md) — Відмову цієї перевірки видно в маніфесті до випуску

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
