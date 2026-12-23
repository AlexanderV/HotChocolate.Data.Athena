# BUG-22. Time travel разом із вибіркою

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | клієнт — аргументами; сервер вмикає їх і може задати свої значення |

## Призначення

Аргументи `asOf`, `asOfVersion` і `sample` записувалися в одне й те саме місце запиту, тому діяв лише останній з них — без жодної помилки. Клієнт, який просив «вибірку 10 % з учорашнього стану таблиці», мовчки діставав вибірку з поточного стану.

Тепер версія таблиці й вибірка — окремі частини запиту і працюють разом.

## Використання

```csharp
[UseAthenaArguments(AthenaArguments.TimeTravel | AthenaArguments.Sample)]
public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("lake.events");
```

```graphql
{ events(asOf: "2024-01-15T12:30:00Z", sample: 10) { id } }
```

```sql
SELECT "id" FROM "lake"."events" FOR TIMESTAMP AS OF TIMESTAMP '2024-01-15 12:30:00.000 UTC' TABLESAMPLE BERNOULLI (10) LIMIT 100
```

| Аргументи | Результат |
| --- | --- |
| `asOf` або `asOfVersion` | версія таблиці |
| `sample` | вибірка з поточної версії |
| `asOf` + `sample`, `asOfVersion` + `sample` | вибірка з указаної версії |
| `asOf` + `asOfVersion` | помилка `Use either asOf or asOfVersion, not both.`; запит до Athena не стартує |

Те саме в коді сервера: `.AsOf(…)` / `.AsOfVersion(…)` і `.Sample(…)` поєднуються в будь-якому порядку викликів.

## Особливості й обмеження

- Значення, задане сервером у резолвері, заміняє те саме налаштування клієнта й не чіпає інше: `.AsOfVersion(9)` у резолвері фіксує версію, а `sample` клієнта далі працює.
- У коді `.AsOf(…)` і `.AsOfVersion(…)` заміняють одне одного — діє останній виклик.
- У SQL спершу йде версія, потім вибірка: у зворотному порядку рушій запит не приймає.
- Перевірено на Trino 435 з каталогом Iceberg: читання за номером знімка, за часом і вибірка з указаної версії. На живій Athena не перевірено.
- Межі й типові значення для цих аргументів (найбільша й найменша вибірка, найраніший момент, типова вибірка) задає сервер — [SRC-26](SRC-26-client-argument-policy.md); метод вибірки з GraphQL — [SRC-28](SRC-28-sample-method-argument.md).

## Пов'язані пункти

- [SRC-06](SRC-06-time-travel-and-sampling.md) — Iceberg time travel і вибірка
- [GQL-07](GQL-07-query-options-as-arguments.md) — Параметри запиту як аргументи поля
- [SRC-26](SRC-26-client-argument-policy.md) — Політика аргументів клієнта
- [SRC-28](SRC-28-sample-method-argument.md) — Метод вибірки з GraphQL

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
