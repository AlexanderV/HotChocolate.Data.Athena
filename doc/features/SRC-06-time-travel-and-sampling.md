# SRC-06. Iceberg time travel і вибірка

| | |
| --- | --- |
| Область | SQL: джерела, зв'язки, формати таблиць |
| Стан | реалізовано |
| Хто керує | клієнт — у межах, які задає сервер |

## Призначення

Iceberg time travel, `TABLESAMPLE`.

## Використання

```csharp
context.AthenaQuery<Event>("events").AsOf(DateTimeOffset.Parse("2024-01-15T10:30:00Z"));
// FROM "events" FOR TIMESTAMP AS OF TIMESTAMP '2024-01-15 10:30:00.000 UTC'

context.AthenaQuery<Event>("events").AsOfVersion(4218657654876543210);
// FROM "events" FOR VERSION AS OF 4218657654876543210

context.AthenaQuery<Event>("events").Sample(10);
// FROM "events" TABLESAMPLE BERNOULLI (10)

context.AthenaQuery<Event>("events").Sample(10, AthenaSampleMethod.System);
// FROM "events" TABLESAMPLE SYSTEM (10)
```

## Особливості й обмеження

- Time travel працює лише для таблиць Iceberg; для інших Athena поверне помилку запиту.
- `BERNOULLI` відбирає рядки, але читає всю таблицю; `SYSTEM` відбирає цілі фрагменти даних, зате вибірка грубіша: на малій таблиці Trino повертає всі рядки або жодного (документація Athena називає `SYSTEM` залежним від конектора; чи зменшує він просканований обсяг, не перевірено). Метод клієнт обирає аргументом `sampleMethod` ([SRC-28](SRC-28-sample-method-argument.md)).
- Time travel і вибірку можна поєднати; `asOf` разом з `asOfVersion` — ні: [BUG-22](BUG-22-time-travel-with-sampling.md).
- Клієнт задає їх аргументами `asOf`, `asOfVersion`, `sample`, якщо сервер їх увімкнув ([GQL-07](GQL-07-query-options-as-arguments.md)).
- Перевірено на Trino 435 з каталогом Iceberg.
- Ці значення не стають параметрами виконання ([API-03](API-03-execution-parameters.md)).

## Пов'язані пункти

- [API-03](API-03-execution-parameters.md) — Параметризоване виконання
- [BUG-22](BUG-22-time-travel-with-sampling.md) — Time travel разом із вибіркою
- [SRC-16](SRC-16-iceberg-metadata-tables.md) — Таблиці метаданих Iceberg як поля: знімки, з яких вибирають версію
- [SRC-17](SRC-17-consistent-read.md) — Єдиний момент часу для запитів одного GraphQL-запиту
- [MIX-06](MIX-06-snapshot-cursors.md) — Знімок Iceberg у курсорі: `FOR VERSION AS OF` для всіх сторінок обходу
- [MIX-07](MIX-07-snapshot-cache.md) — Кеш, прив'язаний до знімка Iceberg: `asOfVersion` зберігається без строку
- [SRC-28](SRC-28-sample-method-argument.md) — Метод вибірки з GraphQL: аргумент `sampleMethod`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
