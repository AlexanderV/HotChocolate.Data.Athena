# BUG-02. Числа `decimal` понад 28 цифр

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | сервер — типом властивості |

## Призначення

`decimal(38, s)` в Athena вміщує 38 цифр, а `System.Decimal` — лише 28–29. Раніше довше значення обривало весь запит незрозумілим винятком переповнення, і прочитати таку колонку було нічим.

Тепер є тип `AthenaDecimal`: точне число довільної довжини. У GraphQL це скаляр `BigDecimal`.

## Використання

```csharp
builder.Services.AddGraphQLServer().AddQueryType<Query>().AddAthenaFiltering(); // підключає й скаляр

public class Account
{
    public string Id { get; set; } = "";

    public AthenaDecimal? Balance { get; set; }        // decimal(38, 2)

    public List<AthenaDecimal>? History { get; set; }  // array(decimal(38, 2))
}
```

```graphql
{
  accounts(where: { balance: { gt: "100000000000000000000000000000.00" } }, order: [{ balance: DESC }]) {
    id
    balance
  }
}
```

```sql
SELECT "id", "balance" FROM "accounts" WHERE "balance" > DECIMAL '100000000000000000000000000000.00' ORDER BY "balance" DESC LIMIT 100
```

```json
{ "id": "a-1", "balance": "123456789012345678901234567890123456.78" }
```

| Де | Як виглядає значення |
| --- | --- |
| Відповідь | рядок з усіма цифрами: `"123.45"` |
| Аргумент або змінна | рядок `"123.45"` або число `123.45`, `7`, `1.5E3` |
| SQL | типізований літерал `DECIMAL '123.45'` |
| C# | `AthenaDecimal.Parse("123.45")`, неявне перетворення з `decimal`, `long`, `BigInteger`; назад — `(decimal)value` |

Якщо фільтрів немає і `AddAthenaFiltering()` не викликається, скаляр підключає `AddAthenaTypes()`.

## Особливості й обмеження

- У відповіді значення — рядок, а не число: більшість клієнтів (JavaScript зокрема) читає числа JSON як `double` і втрачає цифри після п'ятнадцятої.
- Властивість типу `decimal` працює як раніше. Якщо значення в неї не вміщується, поле повертає помилку з кодом `ATHENA_VALUE_OUT_OF_RANGE`, назвою колонки, номером рядка і порадою оголосити властивість як `AthenaDecimal`.
- Працюють порівняння, `in` / `nin`, сортування, ключі групування й агрегати `sum`, `min`, `max` (результат — теж `BigDecimal`); `avg` повертає `Float`.
- `sum` за властивістю типу `decimal` рушій рахує як `decimal(38, s)`, тож сума може не вміститися в `System.Decimal` — тоді буде та сама помилка `ATHENA_VALUE_OUT_OF_RANGE`.
- Літерал `DECIMAL '…'` не стає параметром виконання ([API-03](API-03-execution-parameters.md)), як і інші типізовані літерали. Текст значення перевіряється розбором числа, тому ін'єкція неможлива.
- `AthenaDecimal` — тип для перенесення значень: арифметики він не має. Для обчислень перетворюйте на `decimal` або `BigInteger` (`UnscaledValue`, `Scale`).
- Перевірено на Trino 435, зокрема всередині `array` і в агрегатах.

## Пов'язані пункти

- [TYPE-01](TYPE-01-scalar-types.md) — Скалярні типи
- [TYPE-02](TYPE-02-complex-types.md) — Складні типи
- [BUG-05](BUG-05-invalid-values.md) — Значення, які не вдається прочитати
- TYPE-16 — відкритий пункт [чекліста](../checklist.md): `BigInteger` та інші типи .NET
- [GQL-21](GQL-21-scalar-specifications.md) — Опис і `@specifiedBy` скаляра `BigDecimal`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
