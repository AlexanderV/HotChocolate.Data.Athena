# TYPE-02. Складні типи

| | |
| --- | --- |
| Область | Типи даних і мапінг |
| Стан | реалізовано |
| Хто керує | бібліотека — автоматично |

## Призначення

Складні типи: `array`, `map`, `row`, `json`, `varbinary`.

## Використання

| Тип Athena | Властивість .NET | Як читається |
| --- | --- | --- |
| `array<T>` | `List<T>`, `T[]` | `CAST(col AS JSON)` → `System.Text.Json` |
| `map<varchar, T>` | `Dictionary<string, T>` | те саме |
| `row(...)` / `struct<...>` | клас із властивостями | те саме, імена полів без урахування регістру |
| `json` | `JsonElement` або клас | те саме |
| `varbinary` | `byte[]` | шістнадцятковий рядок Athena → байти |

```csharp
public class Order
{
    public string Id { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public Address? Address { get; set; }          // row(city varchar, zip integer)
    public Dictionary<string, string>? Attributes { get; set; }
    public byte[]? Payload { get; set; }

    [AthenaIgnore]
    public string? Computed { get; set; }          // не колонка
}
```

```graphql
{ orders { id tags address { city } } }
```

```sql
SELECT "id", CAST("tags" AS JSON) AS "tags", CAST("address" AS JSON) AS "address" FROM "orders" LIMIT 100
```

## Особливості й обмеження

- Кожна записувана властивість вважається колонкою. Властивість, якої в таблиці немає, позначайте `[AthenaIgnore]`.
- Вкладений об'єкт читається лише вибраними полями ([TYPE-03](TYPE-03-row-subfield-projection.md)); `map`, `json` і масиви скалярів читаються цілком.
- `row` перетворюється на JSON-об'єкт з іменами полів лише в Athena engine v3: це зафіксовано в [переліку змін engine v3](https://docs.aws.amazon.com/athena/latest/ug/engine-versions-reference-0003.html) («Casting a struct to JSON now returns field names») і перевірено на Trino 435 (інтеграційні тести).
- Значення типів `time`, `timestamp with time zone`, `varbinary` та `uuid` рушій на JSON не перетворює, тому всередині `row` / `array` / `map` бібліотека спершу робить із них текст — див. «[BUG-20](BUG-20-nested-dates-times-binaries.md). Вкладені дати, час і двійкові значення».
- Фільтрація за складними колонками — пункт [FLT-02](FLT-02-array-and-nested-filters.md). Сортування за ними не підтримується, і в `order` їх немає ([HC-07](HC-07-untranslatable-schema.md)); `JsonElement` і `byte[]` немає й у `where`.

## Пов'язані пункти

- [BUG-20](BUG-20-nested-dates-times-binaries.md) — Вкладені дати, час і двійкові значення
- [FLT-02](FLT-02-array-and-nested-filters.md) — Фільтри за масивами і вкладеними структурами
- [FLT-04](FLT-04-map-filters.md) — Фільтри за `map`
- [FLT-05](FLT-05-json-field-filters.md) — Фільтри за JSON у рядковій колонці
- [FLT-10](FLT-10-array-arguments.md) — Елементи масиву у відповіді
- [SRC-10](SRC-10-unnest-as-rows.md) — `UNNEST`: розгортання масиву в рядки як окреме поле
- [TYPE-03](TYPE-03-row-subfield-projection.md) — Проєкція підполів `row`
- [TYPE-12](TYPE-12-interval-timespan.md) — Інтервал у масиві, мапі й `row`
- [TYPE-13](TYPE-13-ipaddress.md) — адреса в `array`, `map` і `row` перед `JSON` перетворюється на текст, бо `ipaddress` у `JSON` не перетворюється

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
