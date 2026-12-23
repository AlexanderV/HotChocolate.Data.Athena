# SEC-11. Перевірка джерел у згенерованому SQL

| | |
| --- | --- |
| Область | Безпека й авторизація |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях; клієнт на це не впливає |

## Призначення

SQL складає бібліотека, але частини його пише сервер: вираз обчислюваної колонки `[AthenaExpression]` ([SRC-07](SRC-07-computed-and-pseudo-columns.md)), маска `AthenaColumnMask.Sql(...)` ([SEC-10](SEC-10-column-masking.md)), власний `PrestoFilterVisitor`. ANTLR-guard ([SEC-01](SEC-01-sql-injection-protection.md)) перевіряв лише, що це рівно один `SELECT`. Підзапит до чужої таблиці всередині виразу — теж один `SELECT`, і він проходив.

Тепер guard дивиться, **що запит читає і що викликає**: таблиці у `FROM` на будь-якій глибині й назви функцій. Запит, який звертається не лише до таблиці свого резолвера, не надсилається.

## Використання

Типово перевірка таблиць увімкнена й нічого не потребує:

```csharp
public class Item
{
    public string Id { get; set; } = "";

    [AthenaExpression("(SELECT max(\"name\") FROM \"other_db\".\"species\")")]
    public string? Foreign { get; set; }
}
```

```graphql
{ items { id foreign } }
```

```json
{ "errors": [{ "message": "The generated SQL was refused before it reached Athena.", "extensions": { "code": "ATHENA_INVALID_SQL" } }] }
```

Причину клієнт не бачить ([SEC-14](SEC-14-client-error-policy.md)): вона називає таблиці сервера. З `IncludeErrorDetails = true` повідомлення каже, що саме не так:

```text
The generated Presto SQL is not allowed: it reads the table `other_db.species`, which is neither the table of the query nor one of SqlSources.AllowedTables.
```

Дозволити довідкову таблицю, обмежити чи заборонити функції:

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.SqlSources.AllowedTables.Add("other_db.species");      // ще одна таблиця, яку можна читати
    o.SqlSources.DeniedFunctions.Add("current_user");        // цю функцію — ніколи
    o.SqlSources.AllowedFunctions = ["upper", "date_trunc"]; // лише ці й ті, що пише сама бібліотека
});
```

```json
{
  "Athena": {
    "SqlSources": {
      "RestrictTables": true,
      "AllowedTables": [ "other_db.species" ],
      "AllowedFunctions": [ "upper", "date_trunc" ],
      "DeniedFunctions": [ "current_user" ]
    }
  }
}
```

| Налаштування | Типово | Що робить |
| --- | --- | --- |
| `RestrictTables` | `true` | запит читає лише таблицю свого резолвера й `AllowedTables` |
| `AllowedTables` | порожній | додаткові таблиці, записані як таблиця запиту: `база.таблиця` |
| `AllowedFunctions` | `null` — будь-які | якщо задано — лише ці функції й вбудовані (`AthenaSqlSources.BuiltInFunctions`) |
| `DeniedFunctions` | порожній | функції, які не можна викликати за жодних умов |

Те саме дерево розбору можна прочитати самому — наприклад, у тесті, що звіряє запити з очікуваними джерелами:

```csharp
var sources = AthenaSqlSources.Read(query.Print());
// sources.Tables: zoo_db.items        sources.Functions: upper, count, cast
```

## Особливості й обмеження

- **Що вважається таблицею.** Кожне ім'я у `FROM` і `JOIN`, у підзапитах, `EXISTS`, `IN (SELECT …)`, `LATERAL` на будь-якій глибині. Імена, які визначає `WITH`, таблицями не є. Підзапит до таблиці самого запиту дозволено — так бібліотека сама рахує рядки (`SELECT count(*) FROM (SELECT DISTINCT …)`).
- **Імена порівнюються, як записані**, без лапок і без урахування регістру: `other_db.species`, `"other_db"."species"` і `OTHER_DB.Species` — одна таблиця, а `species` без бази — інша. Пишіть у виразі й у `AllowedTables` те саме повне ім'я. Типову базу й каталог перевірка не підставляє.
- **Табличні функції** (`FROM TABLE(f(...))`) з увімкненим `RestrictTables` відхиляються завжди: це джерело рядків поза таблицею запиту. `UNNEST` таблицею не є й дозволений.
- **Функції.** Назва порівнюється без урахування регістру. Спеціальні форми рахуються за своїм ключовим словом: `cast`, `try_cast`, `extract`, `substring`, `trim`, `position`, `normalize`, `listagg`, `grouping`, `current_user`, `current_date`, `current_timestamp`, `json_value` тощо. Оператори (`=`, `LIKE`, `||`, `CASE`, `AT TIME ZONE`) функціями не є.
- **Вбудовані функції** — ті, які бібліотека сама пише в запити (фільтри, читання вкладених значень, агрегати, маски): вони дозволені завжди, інакше `AllowedFunctions` зламав би звичайні запити. `DeniedFunctions` сильніший і за них. Перелік перевіряє кожен запуск тестів бібліотеки: тестовий виконавець відхиляє запит із функцією, якої в переліку немає.
- **Перевірка діє на все, що йде в Athena:** списки, сторінки, лічильники, агрегації, зв'язки, запити фабрики, а також `Print()`. Вона не діє на запити, які застосунок надсилає повз бібліотеку власним `IAthenaQueryRunner`.
- **Одна політика на шлюз.** `SqlSources` не ділиться на шари сутності й поля ([API-20](API-20-settings-layers.md)): дозволена таблиця дозволена всім запитам.
- **Зміна поведінки.** Вираз `[AthenaExpression]`, який читає іншу таблицю, після оновлення перестане виконуватися, доки таблицю не додано в `AllowedTables` (або не вимкнено `RestrictTables`).
- **Таблиці, які бібліотека додає сама.** Запит може читати ще таблиці, які сам оголосив через вбудовані можливості, і це не потребує `AllowedTables`: пов'язані таблиці умов за зв'язком ([SRC-08](SRC-08-filter-by-related-rows.md)) і з'єднань ([SRC-09](SRC-09-join-for-to-one-relations.md)), таблиці `SELECT` розробника як джерела ([SRC-11](SRC-11-select-as-source.md)). Чужі таблиці у виразах, масках і фільтрах відхиляються, як і раніше.
- Перевірка розбирає текст граматикою Trino, а не каталогом: вона не знає, чи існує таблиця і чи є ім'я поданням (view), яке саме читає інші таблиці. Права на дані, як і раніше, задають IAM і Lake Formation.

## Пов'язані пункти

- [SEC-01](SEC-01-sql-injection-protection.md) — Захист від ін'єкцій і ANTLR-guard
- [SRC-07](SRC-07-computed-and-pseudo-columns.md) — Обчислювані колонки і псевдоколонки
- [SEC-10](SEC-10-column-masking.md) — Маскування колонок
- [FLT-05](FLT-05-json-field-filters.md) — Фільтри за JSON у рядковій колонці
- [SRC-11](SRC-11-select-as-source.md) — Довільний `SELECT` розробника як джерело
- [API-27](API-27-named-queries.md) — таблиці в тексті named query перевіряє оголошення (`Tables`, `Sha256`), а не `AllowedTables`; функції — як для SRC-11

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
