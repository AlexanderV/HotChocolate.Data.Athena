# TYPE-12. Тип `interval day to second` як `TimeSpan`

| | |
| --- | --- |
| Область | Типи даних і мапінг |
| Стан | реалізовано для `interval day to second`; `interval year to month` не підтримується й дає зрозумілу помилку; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | бібліотека — автоматично за типом властивості `TimeSpan` / `TimeSpan?`; клієнт бачить скаляр `Duration` і його фільтр; сервер — `InvalidValueHandling` для значень, які не читаються ([BUG-05](BUG-05-invalid-values.md)) |

## Призначення

Інтервал «дні, години, хвилини, секунди» — це `interval day to second` у Trino й Athena. Раніше властивість `TimeSpan` читалася як складний тип, тобто запитом `CAST("колонка" AS JSON)`, а на Trino 435 такого перетворення для інтервалу немає (`Cannot cast interval day to second to json`); умову на таку властивість схема не пропускала. Тепер `TimeSpan` — звичайний скаляр: читається з тексту рушія, пишеться в умовах літералом `INTERVAL '…' DAY TO SECOND`, сортується, гортається курсором, групується й дає `min` / `max`.

Документація Athena називає `INTERVAL DAY TO SECOND` лише серед типів запитів DML, а в стовпці DDL стоїть «Not available»: колонкою таблиці Glue такий тип бути не може. На Athena інтервал з'являється як результат виразу: `parse_duration('1.5d')`, віднімання, `INTERVAL`-літерал у `[AthenaExpression]`, `AthenaSql`. Цю можливість перевірено саме так (`[AthenaExpression]` над `parse_duration`); інтервали в колонках таблиць пам'яті Trino потрібні лише для тестів.

## Використання

```csharp
public class Timing
{
    public string Id { get; set; } = "";
    public string? Text { get; set; }

    [AthenaExpression("parse_duration(\"text\")")]   // '90s', '1.5d', '250ms' → interval day to second
    public TimeSpan? Elapsed { get; set; }
}

context.AthenaQuery<Timing>("timings").Where(t => t.Elapsed > TimeSpan.FromMinutes(10));
```

```graphql
{ timings(where: { elapsed: { gt: "PT1H" } }, order: [{ elapsed: DESC_NULLS_LAST }]) { id elapsed } }
```

```json
{ "data": { "timings": [{ "id": "t-2", "elapsed": "P1DT12H" }] } }
```

```sql
SELECT "id", parse_duration("text") AS "elapsed" FROM "timings" WHERE (parse_duration("text")) > INTERVAL '0 01:00:00.000' DAY TO SECOND ORDER BY (parse_duration("text")) DESC LIMIT 100
```

## Особливості й обмеження

- **Що читається.** `interval day to second` у `TimeSpan` і `TimeSpan?`, а також у `List<TimeSpan?>`, `Dictionary<string, TimeSpan?>` і в полях `row`: вкладене значення перед `JSON` перетворюється на текст (`CAST(transform("splits", x0 -> CAST(x0 AS varchar)) AS JSON)`), бо сам інтервал у `JSON` не перетворюється.
- **Текст рушія.** `[-]d hh:mm:ss.fff` (Trino 435: `1 02:03:04.567`, `-0 00:00:00.001`, `0 00:00:00.000`). Читання приймає й до семи цифр дробу, і текст `TimeSpan` у форматі .NET (`1.02:03:04.5670000`), щоб властивість `TimeSpan` над текстовою колонкою лишалася читабельною.
- **Межі.** `TimeSpan` тримає від `-10675199 днів 02:48:05.4775808` до `10675199 днів 02:48:05.4775807`, рушій — цілі мілісекунди; найдовше значення, яке є в обох, — `10675199 02:48:05.477` (і від'ємне). Довший інтервал (рушій приймає й `10675199 02:48:05.478`) читається помилкою `ATHENA_VALUE_OUT_OF_RANGE` з іменем колонки й номером рядка, а значення в повідомленні немає.
- **`interval year to month`** рахує місяці, а в `TimeSpan` довжини місяця немає: колонка (текст рушія `1-2`) читається помилкою `ATHENA_INVALID_VALUE` з назвою типу колонки; у каталозі рядків без класу така колонка лишається серед `Unsupported` (за іменем), а `AthenaDataType.Parse("interval year to month")` пояснює, що читається лише `interval day to second`. Окремий тип для місяців не робився.
- **Менше за мілісекунду.** Рушій мовчки відкидає зайві цифри літерала (Trino 435: `INTERVAL '1 02:03:04.5678' DAY TO SECOND` дає `1 02:03:04.567`), тож порівняння з обрізаним значенням було б іншим порівнянням. `TimeSpan` має тіки по 100 нс, тому бібліотека відмовляє: `NotSupportedException` у C# і помилка GraphQL («smaller than a millisecond») без запиту до Athena. Отже, `TimeSpan.MaxValue` і `TimeSpan.MinValue` в умові теж відхиляються; округліть значення самі.
- **Скаляр GraphQL** — `Duration` Hot Chocolate (ISO 8601: `P1DT2H3M4.567S`, `PT30M`, `PT0S`, `-PT0.001S`). Він сам рахує `P1Y` як 365 днів, `P1M` як 30, `P1W` як 7; для довжин рушія краще писати дні й менше. Вхід не за ISO (`1 day`, `00:05:00`, `pt1h`) і довший за `TimeSpan.MaxValue` скаляр відхиляє, запит до Athena не йде.
- **Фільтр** — стандартний `DurationOperationFilterInput` ([FLT-01](FLT-01-scalar-filters.md)): `eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `ngt`, `in`, `nin`, `eq: null` і нуль-безпечні `neqOrNull` / `ninOrNull` ([FLT-07](FLT-07-null-safe-negation.md)). Порівняння йде за довжиною: від'ємні значення й межі `10675199 02:48:05.477` перевірено на Trino.
- **Літерал** — `INTERVAL '1 02:03:04.567' DAY TO SECOND`, від'ємний — `INTERVAL '-0 00:00:00.001' DAY TO SECOND`; збирається з `TimeSpan`, а не з тексту клієнта ([SEC-01](SEC-01-sql-injection-protection.md)).
- **Параметри виконання.** З `ParameterizeTypedLiterals` ([API-21](API-21-typed-literal-parameters.md)) літерал інтервалу параметром не стає: Trino 435 не вміє `CAST(? AS INTERVAL DAY TO SECOND)` з тексту, тож він лишається в тексті запиту, а решта значень іде параметрами (перевірено на Trino).
- **Сортування й курсори.** Рядки сортуються за довжиною, а не за текстом; місце `NULL` — як у [GQL-15](GQL-15-null-placement.md). Курсорні сторінки вперед і назад за `interval` (з `NULL`-ом і без) перевірено на Trino.
- **Агрегація** ([AGG-01](AGG-01-aggregations.md), [AGG-08](AGG-08-collecting-aggregates.md)): ключ `groupBy`, `count`, `min`, `max`, `arrayAgg` (список `Duration`) і `listAgg` (текст інтервалів у формі рушія: `0 00:00:00.000 | -0 00:00:00.001`). Немає `sum`, `avg` і `approxPercentile`: Trino вміє `sum` і `avg` над інтервалами, але результат лишається інтервалом, а `having` порівнює числа; не робилося, у схемі цих полів для `TimeSpan` немає. Групування за елементами масиву інтервалів ([AGG-11](AGG-11-group-by-array-elements.md)) не перевірялося.
- **Значення, які не читаються** ([BUG-05](BUG-05-invalid-values.md)): із `InvalidValueHandling.UseNull` понад-довгий інтервал і текст не за формою стають `null`, кожна заміна додає одиницю до лічильника `athena.values.replaced`.
- **Рядки без класу й каталог** ([HC-10](HC-10-untyped-rows.md), [HC-11](HC-11-dynamic-schema.md), [HC-12](HC-12-entity-generation.md)): `AthenaDataType.Parse("interval day to second")` дає `AthenaTypeKind.IntervalDayToSecond`, значення — `TimeSpan`, генератор сутностей пише `TimeSpan` / `TimeSpan?`, умови `AthenaRowQuery` приймають `TimeSpan` і текст рушія. Тест каталогу, що називав `interval day to second` серед непідтримуваних, замінено на `interval year to month`.
- **Звірка таблиці** ([API-07](API-07-table-check-at-startup.md)): колонка `interval day to second` підходить властивості `TimeSpan` і текстовій; `interval year to month`, числа й `time` звіряння називає невідповідністю.
- **Що змінилося для наявних схем.** Схема властивості `TimeSpan` без конвертера тепер має `elapsed: DurationOperationFilterInput` у `where` і поле в `order` (раніше її там не було, [HC-07](HC-07-untranslatable-schema.md)); читання йде з тексту, а не з `JSON`. Умова на `TimeSpan` над колонкою `varchar` тепер порівнює текст з інтервалом, і рушій таке порівняння відхилить. Властивість з `[AthenaConverter]` лишається за конвертером.
- **Не перевірено на живій Athena:** форма тексту інтервалу, ім'я типу в `ColumnInfo` і поведінка `parse_duration` узяті з Trino 435. Документація Athena називає типи DML іменами Trino, але запусків на AWS не було.
- Перевірено модульними тестами (читання, межі, літерали, схема, фільтри, сортування, курсори, агрегація, каталог, генератор, звірка таблиці) і на Trino 435 (читання, фільтри, сортування, курсори, групи, вкладені значення, повернення літерала назад, відсікання зайвих цифр рушієм, параметри виконання, вираз `parse_duration`, рядки без класу).

## Пов'язані пункти

- [TYPE-01](TYPE-01-scalar-types.md) — Скалярні типи
- [TYPE-02](TYPE-02-complex-types.md) — Складні типи: `array`, `map`, `row`
- [TYPE-05](TYPE-05-value-converters.md) — Конвертери значень
- [BUG-05](BUG-05-invalid-values.md) — Значення, які не вдається прочитати
- [API-21](API-21-typed-literal-parameters.md) — Дати й час як параметри виконання
- [SRC-07](SRC-07-computed-and-pseudo-columns.md) — Обчислювані колонки
- [HC-10](HC-10-untyped-rows.md), [HC-11](HC-11-dynamic-schema.md), [HC-12](HC-12-entity-generation.md) — Рядки без класу, схема й сутності з каталогу
- [TYPE-13](TYPE-13-ipaddress.md) — `ipaddress` — третій типізований літерал поруч з `UUID '…'` та `INTERVAL`; параметром виконання не стає

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
