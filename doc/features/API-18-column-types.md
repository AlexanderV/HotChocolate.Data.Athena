# API-18. Типи колонок результату

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано частково (типи читаються й описують помилки, мапінг ними не керується); на живій Athena не перевірено |
| Хто керує | бібліотека — автоматично |

## Призначення

Athena в `ResultSetMetadata.ColumnInfo` каже, якого типу кожна колонка результату, але шлюз брав звідти лише імена. Тепер `AthenaResultSet.ColumnInfo` зберігає для кожної колонки `AthenaColumnInfo`: тип Athena, точність, масштаб і чи може вона бути `NULL`. Це дає двом місцям знати, що прийшло: коду застосунку, який читає `IAthenaQueryRunner` напряму, і повідомленню про значення, яке не вдалося прочитати.

## Використання

```csharp
var result = await runner.ExecuteAsync("SELECT id, price FROM sales");

foreach (var column in result.ColumnInfo!)
{
    // id: bigint (19, 0), nullable: false; price: decimal (38, 10), nullable: true
    Console.WriteLine($"{column.Name}: {column.Describe()} nullable: {column.Nullable}");
}
```

Помилка значення, яке не читається у властивість, називає і тип колонки:

```
The value of `age` in row 2 cannot be read as Int32. The column is varchar in Athena.
The value of `price` in row 1 does not fit into Int32. The column is decimal(38,2) in Athena.
```

## Особливості й обмеження

- **Мапінг не змінено.** Значення, як і раніше, читається за типом властивості .NET; типи колонок його не підміняють і заздалегідь не відхиляють розбіжність. Причина: залежність від типу колонки зламала б відображення, які працюють, наприклад рядок `varchar` з JSON у складну властивість, а перевірити, що Athena повертає для кожного типу, без живої Athena неможливо. Те, що пункт обіцяв понад це («мапінг за фактичним типом»), не зроблено.
- **Є не завжди.** `ColumnInfo` дає `GetQueryResults`: звичайне читання, сторінки збереженого результату ([API-04](API-04-stored-result-paging.md)), запит у фоні ([API-10](API-10-long-running-queries.md)), потокове читання ([API-11](API-11-streaming-results.md)). CSV-файл із S3 ([API-13](API-13-result-from-s3.md)) типів не має: там `ColumnInfo` — `null`, а повідомлення про помилку без другого речення. Результат, відданий із кешу шлюзу, зберігає те, що мав.
- Для `decimal` `Describe()` повертає `decimal(точність,масштаб)`, для решти — назву типу. Точність інших типів Athena заповнює максимумом (наприклад, 2147483647 для `varchar`), тому в повідомлення вона не потрапляє.
- `Nullable`: `false` для `NOT_NULL`, `true` для `NULLABLE`, `null` для `UNKNOWN`. Athena часто присилає `UNKNOWN` або `NULLABLE`; на цьому нічого не вирішується.
- Значення самого рядка в повідомлення не потрапляє, як і раніше: воно може бути персональними даними.
- **Не перевірено на живій Athena:** які саме `Type`, `Precision`, `Scale` і `Nullable` Athena присилає для кожного типу, зокрема для `array`, `map`, `row`, `timestamp with time zone`. Перевірено на підставному клієнті AWS.

## Пов'язані пункти

- [API-13](API-13-result-from-s3.md) — Читання результату з S3
- [API-19](API-19-full-statistics.md) — Повна статистика запиту
- [TYPE-01](TYPE-01-scalar-types.md) — Скалярні типи

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
