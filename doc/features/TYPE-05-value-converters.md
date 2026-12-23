# TYPE-05. Конвертери значень

| | |
| --- | --- |
| Область | Типи даних і мапінг |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | сервер — `[AthenaConverter(typeof(...))]` на властивості; клієнт працює зі значенням властивості (момент, `true`, дата), а не з тим, що лежить у колонці |

## Призначення

Колонка не завжди зберігає те, чим є властивість: момент часу буває числом у мілісекундах від епохи, прапорець — текстом `'Y'` / `'N'`, дата — рядком. Конвертер каже це раз: з колонки значення читається у властивість, а значення фільтра (момент, `true`, дата) перетворюється на те, що лежить у колонці, тож запит порівнює її з числом чи текстом, а не з типом, якого рушій не зрозуміє.

## Використання

```csharp
public class Tick
{
    public string Id { get; set; } = "";

    [AthenaConverter(typeof(AthenaEpochMillisecondsConverter))]   // bigint
    public DateTimeOffset? At { get; set; }

    [AthenaConverter(typeof(AthenaYesNoConverter))]               // varchar: 'Y' / 'N'
    public bool Active { get; set; }

    [AthenaConverter(typeof(AthenaDateTextConverter))]            // varchar: 'yyyy-MM-dd'
    public DateOnly? Day { get; set; }
}
```

```graphql
{ ticks(where: { active: { eq: true }, at: { gte: "2023-11-14T22:13:20Z" } }) { id at active day } }
```

```sql
SELECT "id", "at", "active", "day" FROM "ticks" WHERE "active" = 'Y' AND "at" >= 1700000000000 LIMIT 100
```

Свій конвертер — клас від `AthenaValueConverter<TModel, TStored>` з публічним конструктором без параметрів:

```csharp
public sealed class DotDate : AthenaDateTextConverter
{
    protected override string Format => "dd.MM.yyyy";
}

public sealed class Cents : AthenaValueConverter<decimal, long>
{
    public override decimal FromStored(long stored) => stored / 100m;
    public override long ToStored(decimal model) => (long)(model * 100);
}
```

| Конвертер | Колонка | Властивість |
| --- | --- | --- |
| `AthenaEpochMillisecondsConverter` | `bigint`, мілісекунди від епохи | `DateTimeOffset` |
| `AthenaEpochSecondsConverter` | `bigint`, секунди від епохи | `DateTimeOffset` |
| `AthenaYesNoConverter` | `varchar`, `'Y'` / `'N'` | `bool` |
| `AthenaDateTextConverter` | `varchar`, `yyyy-MM-dd` (інша форма — перевизначити `Format`) | `DateOnly` |

## Що працює

- **Читання.** Значення колонки розбирається як тип зберігання і проходить `FromStored`. `NULL` лишається `NULL` і до конвертера не доходить. Значення, яке конвертер не прочитав (`FormatException`, `ArgumentException` та подібні), — звичайна помилка непридатного значення ([BUG-05](BUG-05-invalid-values.md)): текст значення в повідомлення не потрапляє.
- **Фільтр GraphQL:** `eq`, `neq`, `in`, `nin`, `gt`, `gte`, `lt`, `lte` і нуль-безпечні `neq` / `nin`; значення стає значенням колонки (`ToStored`), `eq: null` лишається `IS NULL`.
- **Умови сервера в коді:** `Where(e => e.Active && e.At > moment)`, `Where(e => e.Day, value)`, `WhereIn(e => e.At, values)`; голе `e => e.Active` для `bool` з конвертером стає `"active" = 'Y'`.
- **Enum, який таблиця зберігає по-своєму.** Властивість лишається enum, а конвертер (`AthenaValueConverter<Grade, string>`) каже, що в колонці: читання дає імена enum у GraphQL, `eq: HIGH` і `in: [LOW, HIGH]` порівнюють колонку з текстом, який повертає `ToStored` (перевірено модульними тестами).
- **Сортування й курсорні сторінки** йдуть за значенням колонки: курсор несе значення властивості, а умова «після курсору» порівнює колонку зі значенням, що лежить у ній (перевірено на Trino 435).
- **Перевірка таблиці при запуску** ([API-07](API-07-table-check-at-startup.md)) звіряє тип колонки в Glue з типом зберігання, не з типом властивості; `TryCast` ([SRC-15](SRC-15-try-cast-columns.md)) читає колонку як тип зберігання.

## Що не вміє (і як це відмовляє)

- **Порядок — порядок колонки.** `gt` і сортування за текстовою датою збігаються з порядком дат лише тоді, коли текст впорядковується як дата (`yyyy-MM-dd` так; `dd.MM.yyyy` ні). Бібліотека цього не перевіряє.
- **Інші оператори відхиляються** помилкою «`contains` does not work on `code`…»: шаблони (`contains`, `startsWith`, `endsWith`, `matches`, `i*`), частини дати (`year`, `month`, `sameDayAs`…), `inLast` / `inNext`, `isNaN`. У C#-умові відмовляють `StartsWith`, `Contains`, `IsNullOrEmpty` над такою колонкою (`NotSupportedException`: «has a converter»).
- **Агрегати й групування.** Колонки з конвертером не потрапляють у типи агрегатів схеми, а `Key`, `Sum`, `Max` та інші в `AthenaAggregateBuilder` кидають `InvalidOperationException`: результат читався б як властивість, а не як колонка.
- **Не можна на:** колонці партиції (рушій відсікає партиції за тим, що вони зберігають, а межі діапазону рахуються в одиницях властивості), елементі `[AthenaUnnest]`, ключі зв'язку (`ParentKey`, `ChildKey`, `ParentPartition`, `ChildPartition`) і полі `row` усередині іншої колонки. Це помилка опису сутності чи зв'язку при першому зверненні.
- **Конвертер має бути без стану:** один екземпляр на всі запити. Тип властивості (без `Nullable`) має збігатися з `TModel`, тип зберігання — число, текст, `bool`, дата, момент чи enum: інакше сутність не збирається.
- **Не перевірено:** маски колонок ([SEC-10](SEC-10-column-masking.md)) на колонці з конвертером (маска перевіряється за типом зберігання, а її значення читається конвертером); дані на живій Athena.
- Перевірено модульними тестами (читання, усі оператори фільтра, відмови, умови в коді, курсор, помилки опису, перевірка таблиці, `TryCast`) і на Trino 435 (читання, фільтри, сортування, умова в коді, дві сторінки за курсором).

## Пов'язані пункти

- [TYPE-01](TYPE-01-scalar-types.md) — Скалярні типи
- [BUG-05](BUG-05-invalid-values.md) — Значення, які не читаються у властивість
- [SRC-15](SRC-15-try-cast-columns.md) — `TRY_CAST` для брудних даних
- [SRC-12](SRC-12-composite-relation-keys.md) — Ключі зв'язків
- [API-07](API-07-table-check-at-startup.md) — Перевірка таблиць при запуску
- [TYPE-06](TYPE-06-uuid-literal.md) — Колонка `uuid`: літерал, який пишеться без конвертера
- [TYPE-13](TYPE-13-ipaddress.md) — готовий конвертер `AthenaIpAddressTextConverter` для текстової колонки з адресами

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
