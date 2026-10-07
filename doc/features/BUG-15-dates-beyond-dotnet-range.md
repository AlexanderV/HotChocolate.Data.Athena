# BUG-15. Дати поза діапазоном .NET

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | сервер — у налаштуваннях і на колонці |

## Призначення

Athena зберігає дати ширшого діапазону, ніж типи .NET: рік понад 9999 і дати до нашої ери
(`+12345-06-07`, `-0044-03-15`). `DateOnly`, `DateTime` і `DateTimeOffset` вміщують лише роки 1–9999.
Найчастіше такі значення — сміття в даних («безстроково» як рік 99999), і раніше один такий рядок
обривав запит винятком розбору без назви колонки.

Тепер це звичайне «значення, яке не вдається прочитати», і сервер вирішує, що з ним робити.

## Використання

```csharp
builder.Services.AddAthenaGateway(o => o.InvalidValueHandling = AthenaInvalidValueHandling.UseNull); // для всіх колонок

public class Contract
{
    public string Id { get; set; } = "";

    [AthenaColumn("valid_until", InvalidValueHandling = AthenaInvalidValueHandling.UseNull)]
    public DateOnly? ValidUntil { get; set; }          // рік 99999 стає null
}
```

| Політика | Результат |
| --- | --- |
| `Error` (типове) | помилка поля з кодом `ATHENA_INVALID_VALUE`, назвою колонки й номером рядка |
| `UseNull` | `null` |

```json
{
  "message": "The value of `valid_until` in row 2 cannot be read as DateOnly.",
  "extensions": { "code": "ATHENA_INVALID_VALUE" }
}
```

## Особливості й обмеження

- Стосується `date`, `timestamp` і `timestamp with time zone`, зокрема всередині `array` / `row` / `map`.
- Межі діапазону читаються: від `0001-01-01` до `9999-12-31`.
- Вивести таку дату клієнтові як дату неможливо: скаляри `Date` і `DateTime` GraphQL мають той самий
  діапазон. Якщо значення потрібне як є, оголосіть властивість як `string` — Athena повертає текст.
- У фільтрі таку дату передати не вдасться з тієї ж причини.
- Формат (`+12345-06-07`, `-0044-03-15`) перевірено на Trino 435.
- Політика та сама, що для інших значень, — [BUG-05](BUG-05-invalid-values.md).

## Пов'язані пункти

- [BUG-05](BUG-05-invalid-values.md) — Значення, які не вдається прочитати
- [TYPE-01](TYPE-01-scalar-types.md) — Скалярні типи

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
