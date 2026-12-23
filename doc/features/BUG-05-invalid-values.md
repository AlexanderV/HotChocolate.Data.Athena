# BUG-05. Значення, які не вдається прочитати

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | сервер — у налаштуваннях і на колонці |

## Призначення

У таблиці трапляється значення, яке не перетворюється на тип властивості: зіпсований UUID, невідомий член enum, текст у числовій колонці, число, більше за тип. Раніше такий рядок обривав запит винятком .NET без назви колонки, а текст винятку міг містити саме значення.

Тепер це помилка GraphQL з кодом, назвою колонки й номером рядка — або, якщо сервер дозволив, `null`.

## Використання

```csharp
builder.Services.AddAthenaGateway(o => o.InvalidValueHandling = AthenaInvalidValueHandling.UseNull); // для всіх колонок

public class AnimalLog
{
    public string Id { get; set; } = "";

    public AnimalKind? Kind { get; set; }                           // за глобальним налаштуванням

    [AthenaColumn(InvalidValueHandling = AthenaInvalidValueHandling.UseNull)]
    public Guid? Token { get; set; }                                // зіпсований UUID стає null

    [AthenaColumn("animal_age", InvalidValueHandling = AthenaInvalidValueHandling.Error)]
    public int? Age { get; set; }                                   // суворо, навіть якщо глобально дозволено
}
```

| Значення | Що відбувається зі значенням, яке не перетворюється |
| --- | --- |
| `Error` (типове) | поле повертає помилку з кодом `ATHENA_INVALID_VALUE` або `ATHENA_VALUE_OUT_OF_RANGE` |
| `UseNull` | значення читається як `NULL` |

```json
{
  "message": "The value of `kind` in row 2 cannot be read as AnimalKind.",
  "extensions": { "code": "ATHENA_INVALID_VALUE" }
}
```

| Код | Коли |
| --- | --- |
| `ATHENA_INVALID_VALUE` | значення не є значенням цього типу |
| `ATHENA_VALUE_OUT_OF_RANGE` | число не вміщується в тип (для `decimal` — див. [BUG-02](BUG-02-large-decimals.md)) |

## Особливості й обмеження

- Саме значення в повідомлення не потрапляє: воно може бути персональними даними. Номер рядка рахується в межах результату запиту, з одиниці.
- Для складних колонок (`array`, `row`, `map`) повідомлення містить шлях до місця в JSON: ``The value of `lines` in row 2 at `$[1].qty` cannot be read as List`1.``
- `UseNull` для властивості, яка `null` не приймає, передає рішення політиці [BUG-04](BUG-04-null-in-non-null-fields.md): помилка `ATHENA_NULL_VALUE` або значення за замовчуванням.
- У складній колонці `UseNull` замінює на `null` усю колонку рядка, а не одне вкладене значення.
- Кожна заміна рахується в метриці `athena.values.replaced`.
- В агрегаціях, якими керує клієнт ([AGG-02](AGG-02-client-shaped-aggregations.md)), помилка стосується лише того поля відповіді, значення якого не прочиталося; решта полів рядка повертається.
- Клієнт цим не керує. На сутність і поле політику задають шари налаштувань ([API-20](API-20-settings-layers.md)); налаштування на колонці сильніше за них. Рівень користувача — TEN-04.

## Пов'язані пункти

- [BUG-04](BUG-04-null-in-non-null-fields.md) — `NULL` у полі, що його не приймає
- [BUG-02](BUG-02-large-decimals.md) — Числа `decimal` понад 28 цифр
- [BUG-19](BUG-19-time-zones.md) — Час із часовим поясом
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань
- SEC-14 — відкритий пункт [чекліста](../checklist.md): політика помилок для клієнта
- [SRC-15](SRC-15-try-cast-columns.md) — Безпечне приведення брудних даних на боці рушія
- [TYPE-05](TYPE-05-value-converters.md) — Конвертери значень: значення, яке конвертер не прочитав
- [TYPE-13](TYPE-13-ipaddress.md) — текст, що не є адресою, дає `ATHENA_INVALID_VALUE`; з `UseNull` — `null`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
