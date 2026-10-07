# BUG-04. `NULL` у полі, що його не приймає

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | сервер — у налаштуваннях і на колонці |

## Призначення

Колонка повернула `NULL`, а властивість сутності оголошена як обов'язкова (`int`, `string` без `?`).
Раніше це закінчувалося одним із двох хибних способів:

- для `int`, `bool`, `decimal`, enum клієнт мовчки діставав `0`, `false` або перший член enum — дані,
  яких у таблиці немає;
- для рядка чи об'єкта без початкового значення Hot Chocolate обнуляв увесь список з помилкою про
  порушення non-null, без назви колонки.

Тепер типова поведінка — зрозуміла помилка поля, а підстановку треба дозволити явно.

## Використання

```csharp
builder.Services.AddAthenaGateway(o => o.NullHandling = AthenaNullHandling.UseDefault); // для всіх колонок

public class AnimalLog
{
    public string Id { get; set; } = "";

    public int? Age { get; set; }                                   // NULL дозволено: null у відповіді

    [AthenaColumn(NullHandling = AthenaNullHandling.UseDefault)]
    public List<string> Tags { get; set; } = [];                    // NULL стає порожнім списком

    [AthenaColumn("zone_code", NullHandling = AthenaNullHandling.Error)]
    public string Zone { get; set; } = "";                          // суворо, навіть якщо глобально дозволено
}
```

| Значення | Що відбувається з `NULL` у властивості, яка його не приймає |
| --- | --- |
| `Error` (типове) | поле повертає помилку з кодом `ATHENA_NULL_VALUE` |
| `UseDefault` | властивість лишає значення, яке має після створення об'єкта: `0`, `false` або ініціалізатор |

```json
{
  "message": "The column `age` is NULL in row 2, but the property `AnimalLog.Age` does not accept null. Declare the property as nullable or allow AthenaNullHandling.UseDefault.",
  "extensions": { "code": "ATHENA_NULL_VALUE" }
}
```

## Особливості й обмеження

- Найкраще виправлення — оголосити властивість як nullable: тоді клієнт бачить `null` і схема каже правду.
- Обов'язковою вважається властивість значущого типу без `?` і властивість посилального типу, оголошена
  без `?` у коді з увімкненими nullable-анотаціями. Без анотацій посилальні типи приймають `NULL`.
- Налаштування на колонці сильніше за глобальне й за шари сутності та поля
  ([API-20](API-20-settings-layers.md)). Рівень користувача — TEN-04.
- Клієнт цим не керує: це відповідність даних схемі, а не форма запиту.
- Кожна підстановка рахується в метриці `athena.values.replaced`.
- Перевірка стосується колонок верхнього рівня. Поля всередині `row` / `array` читаються як JSON:
  `null` для обов'язкового вкладеного поля дає помилку перетворення — [BUG-05](BUG-05-invalid-values.md).
- Перевірити обов'язковість заздалегідь за метаданими не вдається: каталог Glue не зберігає ознаки
  `NOT NULL`, а Athena для колонок результату зазвичай повідомляє `UNKNOWN`.

## Пов'язані пункти

- [BUG-05](BUG-05-invalid-values.md) — Значення, які не вдається прочитати
- [TYPE-01](TYPE-01-scalar-types.md) — Скалярні типи
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
