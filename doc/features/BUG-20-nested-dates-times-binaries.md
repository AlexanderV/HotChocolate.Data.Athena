# BUG-20. Вкладені дати, час і двійкові значення

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | бібліотека — автоматично |

## Призначення

Складні колонки читаються через `CAST(... AS JSON)`. Частину типів рушій на JSON не перетворює
(`Cannot cast row(...) to json`), тому для них бібліотека сама перетворює значення на текст — на
будь-якій глибині вкладення. Тип визначається за властивістю класу:

## Використання

| Тип властивості | Тип Athena | Що робить бібліотека |
| --- | --- | --- |
| `DateOnly`, `DateTime` | `date`, `timestamp` | нічого, рушій перетворює сам; текст із JSON читає конвертер |
| `DateTimeOffset` | `timestamp with time zone` | `CAST(x AS varchar)` |
| `TimeOnly` | `time` | `CAST(x AS varchar)` |
| `Guid` | `uuid` (або рядок) | `CAST(x AS varchar)` |
| `byte[]` | `varbinary` | `to_hex(x)` |

```csharp
public class Visit
{
    public List<TimeOnly>? Times { get; set; }            // array(time)
    public Dictionary<string, Guid>? Badges { get; set; } // map(varchar, uuid)
    public Slot? Slot { get; set; }                       // row(opens time, token varbinary, note varchar)
}
```

```sql
SELECT CAST(transform("times", x0 -> CAST(x0 AS varchar)) AS JSON) AS "times",
       CAST(transform_values("badges", (k0, v0) -> CAST(v0 AS varchar)) AS JSON) AS "badges",
       CAST(IF("slot" IS NULL, NULL, map_from_entries(ARRAY[
              ROW('opens', CAST(CAST("slot"."opens" AS varchar) AS JSON)),
              ROW('token', CAST(to_hex("slot"."token") AS JSON)),
              ROW('note', CAST("slot"."note" AS JSON))])) AS JSON) AS "slot"
FROM "visits"
```

## Особливості й обмеження

- Колонки, де таких типів немає, читаються як раніше: `CAST("tags" AS JSON)`.
- `row` з таким полем перебудовується з полів, оголошених у класі: поля, якого в класі немає, у
  результаті не буде. Ім'я поля — ім'я властивості в нижньому регістрі або `[AthenaColumn]`.
- Якщо поле `timestamp with time zone` оголошено як `DateTime`, рушій відхилить запит: оголошуйте
  такі поля як `DateTimeOffset`.
- Перевірено на Trino 435; на живій Athena не перевірено.

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
