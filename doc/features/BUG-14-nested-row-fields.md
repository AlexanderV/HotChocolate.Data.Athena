# BUG-14. Імена полів у вкладених `row`

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | сервер — атрибутами на вкладеному типі |

## Призначення

Колонка типу `row` відображається на вкладений клас. Тут було два дефекти.

- **Поле названо інакше, ніж властивість.** `[AthenaColumn("unit_price")]` на властивості вкладеного класу враховувався у фільтрі, але не при читанні: значення шукалося за іменем властивості, не знаходилося, і клієнт мовчки діставав `0` або `null`.
- **Поля без імен.** `row(double, double)` рушій перетворює на JSON з порожніми ключами (`{"":1.5,"":7}`), і прочитати з нього бодай щось було неможливо; фільтр за таким полем падав.

Тепер вкладені поля читаються за тими самими іменами, що й колонки таблиці, а рядок без імен описується явно.

## Використання

```csharp
public class Shape
{
    public string Id { get; set; } = "";

    public Price? Price { get; set; }          // row(unit_price decimal(10, 2), currency varchar)

    public Point? Point { get; set; }          // row(double, double)

    public List<Point>? Track { get; set; }    // array(row(double, double))
}

public class Price
{
    [AthenaColumn("unit_price")]
    public decimal UnitPrice { get; set; }

    public string? Currency { get; set; }
}

[AthenaRow(Positional = true)]
public class Point
{
    public double X { get; set; }              // перше поле

    public double Y { get; set; }              // друге поле
}
```

```graphql
{ shapes(where: { point: { y: { gt: 5 } }, price: { unitPrice: { lt: 100 } } }) { point { x y } } }
```

```sql
SELECT CAST(IF("point" IS NULL, NULL, map_from_entries(ARRAY[ROW('x', CAST("point"[1] AS JSON)), ROW('y', CAST("point"[2] AS JSON))])) AS JSON) AS "point"
FROM "shapes" WHERE "point"[2] > 5 AND "price"."unit_price" < 100 LIMIT 100
```

## Особливості й обмеження

- Ім'я вкладеного поля — значення `[AthenaColumn]` або за політикою ([TYPE-09](TYPE-09-column-naming-policy.md)), інакше ім'я властивості малими літерами, як для колонок таблиці. `[AthenaIgnore]` виключає властивість і з читання.
- У позиційному рядку властивості зіставляються з полями за порядком оголошення в класі; кількість властивостей не має перевищувати кількість полів.
- Позиційний рядок перебудовується в SQL з іменами властивостей — зокрема всередині масивів і мап.
- Перевірено на Trino 435: читання, масив рядків без імен, фільтри за позицією й за перейменованим полем. Як саме Athena друкує рядок без імен, на живій Athena не перевірено; перебудова в SQL від цього не залежить.

## Пов'язані пункти

- [TYPE-02](TYPE-02-complex-types.md) — Складні типи
- [FLT-02](FLT-02-array-and-nested-filters.md) — Фільтри за масивами і вкладеними структурами
- [BUG-20](BUG-20-nested-dates-times-binaries.md) — Вкладені дати, час і двійкові значення
- [TYPE-03](TYPE-03-row-subfield-projection.md) — Проєкція підполів `row`
- [TYPE-09](TYPE-09-column-naming-policy.md) — Політика іменування колонок: вона діє й на поля рядка

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
