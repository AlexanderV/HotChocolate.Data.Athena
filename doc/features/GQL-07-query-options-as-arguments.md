# GQL-07. Параметри запиту як аргументи поля

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | клієнт — у межах, які задає сервер |

## Призначення

`[UseAthenaArguments]` додає полю аргументи, а `context.AthenaQuery<T>()` застосовує їх сам:

## Використання

```csharp
[UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.Distinct | AthenaArguments.TimeTravel | AthenaArguments.Sample)]
[UseFiltering]
[UseSorting]
public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");
```

```graphql
{ orders(distinct: true, take: 20, skip: 40) { customer day } }
{ orders(asOf: "2024-01-15T10:30:00Z") { id } }
{ orders(asOfVersion: "4218657654876543210") { id } }
{ orders(sample: 5) { id amount } }
```

| Прапорець | Аргументи | Дія |
| --- | --- | --- |
| `Paging` (`Skip`, `Take`) | `skip: Int`, `take: Int` | `OFFSET` / `LIMIT` |
| `Distinct` | `distinct: Boolean` | `SELECT DISTINCT` по запитаних колонках |
| `TimeTravel` (`AsOf`, `AsOfVersion`) | `asOf: DateTime`, `asOfVersion: Long` | знімок таблиці Iceberg |
| `Sample` | `sample: Float` | `TABLESAMPLE BERNOULLI (n)` |
| `SampleMethod` (`Sampling` = `Sample` + `SampleMethod`) | `sampleMethod: AthenaSampleMethod` | `TABLESAMPLE BERNOULLI` або `SYSTEM`, [SRC-28](SRC-28-sample-method-argument.md) |
| `MaxAge` | `maxAge: Int` (секунди) | SQL не змінює: звужує строк кешу шлюзу й повторного використання результату ([PERF-09](PERF-09-max-age-argument.md)) |

## Особливості й обмеження

На полі зв'язку `[AthenaRelation]` аргументи `skip` / `take` заборонені — [BUG-23](BUG-23-paging-arguments-on-relations.md); `asOf` разом із `sample` поєднуються — [BUG-22](BUG-22-time-travel-with-sampling.md).

Кожен аргумент вмикається окремо: прапорці `Skip`, `Take`, `Distinct`, `AsOf`, `AsOfVersion`, `Sample` (`Paging` і `TimeTravel` — зведення пар). Що клієнт може з ними робити, вирішує сервер ([SRC-26](SRC-26-client-argument-policy.md)): дозвіл, типове значення й межі. За замовчуванням увімкнено `Paging | Distinct`. Time travel і вибірку розробник вмикає явно: вони мають сенс не для кожної таблиці. Аргументи з такими самими іменами, оголошені в резолвері вручну, теж застосовуються автоматично.
- [FLT-10](FLT-10-array-arguments.md) — Елементи масиву у відповіді
- [TYPE-03](TYPE-03-row-subfield-projection.md) — Проєкція підполів `row`: рядки вікна масиву зрізаються так само

## Пов'язані пункти

- [SRC-26](SRC-26-client-argument-policy.md) — Політика аргументів клієнта
- [GQL-26](GQL-26-full-scan-consent.md) — Аргумент `fullScan`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
