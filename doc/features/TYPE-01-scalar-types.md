# TYPE-01. Скалярні типи

| | |
| --- | --- |
| Область | Типи даних і мапінг |
| Стан | реалізовано |
| Хто керує | бібліотека — автоматично |

## Призначення

Athena повертає всі значення текстом. Бібліотека перетворює їх на тип властивості сутності.

## Використання

| Тип Athena | Властивість .NET |
| --- | --- |
| `varchar` | `string` |
| `char(n)` | `string` з `[AthenaColumn(FixedLength = true)]` — [BUG-13](BUG-13-char-padding.md) |
| `boolean` | `bool` |
| `tinyint`, `smallint`, `integer`, `bigint` | `byte`, `short`, `int`, `long` (скаляр `Long`; рядком — `BigInt`, [TYPE-04](TYPE-04-bigint-as-string.md)) |
| `real`, `double` | `float`, `double` |
| `decimal` до 28 цифр | `decimal` |
| `decimal` до 38 цифр | `AthenaDecimal` (скаляр `BigDecimal`) |
| `date` | `DateOnly` |
| `time` | `TimeOnly` |
| `timestamp` | `DateTime` (UTC); з `AddAthenaLocalDateTime()` — настінний годинник, `Unspecified`, скаляр `LocalDateTime` ([TYPE-07](TYPE-07-local-date-time.md)) |
| `timestamp with time zone` | `DateTimeOffset` або `DateTime` |
| `varchar` зі значеннями з переліку | `enum` (за іменем або `[EnumMember]`, без урахування регістру) |
| ціле число зі значеннями з переліку | `enum` з `[AthenaEnum(AthenaEnumStorage.Number)]` |
| `varchar` з UUID | `Guid` |
| `interval day to second` | `TimeSpan` (скаляр `Duration`, [TYPE-12](TYPE-12-interval-timespan.md)) |
| `uuid` | `Guid` з `[AthenaColumn(Uuid = true)]` ([TYPE-06](TYPE-06-uuid-literal.md)): умови пишуться літералом `UUID '…'` |
| `varbinary` | `byte[]` |

```csharp
public class AnimalLog
{
    public string Id { get; set; } = "";       // колонка "id"

    [AthenaColumn("animal_age")]
    public int Age { get; set; }               // колонка "animal_age"

    [AthenaIgnore]
    public string? Label { get; set; }         // не колонка
}
```

## Особливості й обмеження

- Ім'я колонки — значення `[AthenaColumn]`, інакше за політикою типу чи збірки (`[AthenaColumnNaming]`, [TYPE-09](TYPE-09-column-naming-policy.md)), інакше ім'я властивості малими літерами.
- Колонкою вважається кожна публічна властивість, яку можна записати; зайві позначайте `[AthenaIgnore]`.
- Для колонок, де можливий `NULL`, оголошуйте тип як nullable. `NULL` у властивості, яка його не приймає, дає помилку `ATHENA_NULL_VALUE` — [BUG-04](BUG-04-null-in-non-null-fields.md).
- Значення, яке не перетворюється на тип властивості, дає помилку `ATHENA_INVALID_VALUE` — [BUG-05](BUG-05-invalid-values.md).
- `NaN` та `±Infinity` у `double` і `real` — [BUG-07](BUG-07-nan-and-infinity.md).
- Enum числом або з власними текстовими значеннями — [BUG-08](BUG-08-enum-storage.md).
- `[AthenaColumn]` без імені лишає типове ім'я колонки й задає лише спосіб читання: `[AthenaColumn(NullHandling = AthenaNullHandling.UseDefault)]`.
- Значення `decimal(38, s)`, довші за 28–29 цифр, не вміщаються в `System.Decimal`; для таких колонок є `AthenaDecimal` — [BUG-02](BUG-02-large-decimals.md).
- Часові пояси — [BUG-19](BUG-19-time-zones.md), складні типи — [TYPE-02](TYPE-02-complex-types.md).

## Пов'язані пункти

- [BUG-02](BUG-02-large-decimals.md) — Числа `decimal` понад 28 цифр
- [BUG-19](BUG-19-time-zones.md) — Час із часовим поясом
- [TYPE-02](TYPE-02-complex-types.md) — Складні типи
- [API-18](API-18-column-types.md) — Типи колонок результату (тип Athena в повідомленні про помилку)
- [TYPE-05](TYPE-05-value-converters.md) — Конвертери значень
- [TYPE-06](TYPE-06-uuid-literal.md) — Колонка `uuid` і літерал `UUID '…'`
- [TYPE-07](TYPE-07-local-date-time.md) — Місцевий час
- [TYPE-08](TYPE-08-records-and-constructors.md) — Records і типи без конструктора за замовчуванням
- [TYPE-09](TYPE-09-column-naming-policy.md) — Політика іменування колонок
- [TYPE-12](TYPE-12-interval-timespan.md) — `interval day to second` як `TimeSpan`
- [GQL-21](GQL-21-scalar-specifications.md) — Описи й `@specifiedBy` власних скалярів
- [TYPE-13](TYPE-13-ipaddress.md) — `IPAddress` ↔ `ipaddress` читається як скаляр

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
