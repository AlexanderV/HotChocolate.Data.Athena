# GQL-21. `@specifiedBy` і описи власних скалярів

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано; значення скалярів перевірено модульними тестами, на живій Athena не перевірено |
| Хто керує | бібліотека — автоматично; клієнт читає опис і `specifiedByURL` в інтроспекції; серверної ручки немає: це документація схеми |

## Призначення

Бібліотека має три власні скаляри: `BigInt`, `BigDecimal` і `LocalDateTime`. Клієнт, який бачив у схемі лише `scalar BigInt`, не знав, як значення записане, що приймається на вході і що відхиляється. Опис кожного з них тепер називає формат: як значення пишеться у відповіді, як читається на вході і що відхиляється. Де є документ, що описує цей формат, скаляр має `@specifiedBy(url: …)` з посиланням на нього. Значення скалярів, типи полів і перевірки не змінилися: змінилися лише описи в схемі й посилання `specifiedByURL`.

## Використання

Окремої настройки немає: скаляр потрапляє в схему так само, як і раніше — `BigDecimal` там, де є властивість `AthenaDecimal` ([BUG-02](BUG-02-large-decimals.md)), `BigInt` після `AddAthenaLongAsString()` або з `[GraphQLType<AthenaBigIntType>]` ([TYPE-04](TYPE-04-bigint-as-string.md)), `LocalDateTime` після `AddAthenaLocalDateTime()` ([TYPE-07](TYPE-07-local-date-time.md)). Схема друкує їх так:

```graphql
"A signed 64-bit integer (`bigint` of Athena: from -9223372036854775808 to 9223372036854775807), written as a decimal string, for example `\"9007199254740993\"`, so that a client that reads JSON numbers as doubles (JavaScript) does not lose digits above 2^53. As input a string of digits with an optional sign (`-5`, `+5`) or an integer number is accepted; a fraction, an exponent, spaces, a hexadecimal number and a value outside the 64-bit range are refused."
scalar BigInt

"An exact decimal number of any length, for example `12345678901234567890.12` or `-0.50`, written as a plain decimal string without an exponent and with its scale kept (`1.50` stays `1.50`), so that no digit is lost: `decimal(38, s)` of Athena has more digits than a double or a .NET `decimal`; the scalar itself does not limit the number of digits. As input a string or a number is accepted, in the numeric string syntax of the General Decimal Arithmetic Specification: an optional sign, digits with an optional point and an optional exponent (`1.5E3` is `1500`; the exponent is at most 1000 in absolute value). `NaN`, `Infinity`, spaces, group separators, a hexadecimal number and a text that is not a number are refused."
scalar BigDecimal @specifiedBy(url: "https://speleotrove.com/decimal/daconvs.html#refnumsyn")

"A date and a time of day on the wall clock, without a time zone and without an offset: `2024-01-15T10:30:00.123`. The form is `full-date`, `T` and `partial-time` of RFC 3339 (section 5.6), that is the `date-time` of that RFC without its `time-offset`. The value is not converted and is not UTC. As output the seconds are always written and the fraction only when it is not zero (up to 7 digits); as input the seconds may be left out (`2024-01-15T10:30`), which RFC 3339 does not allow, and the fraction has up to 7 digits. A value with `Z` or an offset, a date alone, a time alone, a space or a lower-case `t` instead of `T`, a leap second (`:60`) and a fraction of more than 7 digits are refused."
scalar LocalDateTime @specifiedBy(url: "https://www.rfc-editor.org/rfc/rfc3339#section-5.6")
```

Клієнт читає те саме запитом інтроспекції:

```graphql
{ __type(name: "BigDecimal") { description specifiedByURL } }
```

```json
{ "data": { "__type": { "description": "An exact decimal number of any length, …", "specifiedByURL": "https://speleotrove.com/decimal/daconvs.html#refnumsyn" } } }
```

| Скаляр | Тип .NET | Як пишеться у відповіді | Документ у `@specifiedBy` |
| --- | --- | --- | --- |
| `BigInt` | `long` | десятковий рядок: `"9007199254740993"` | немає |
| `BigDecimal` | `AthenaDecimal` | десятковий рядок без експоненти, зі збереженим масштабом: `"1.50"` | «Numeric string syntax» зі специфікації General Decimal Arithmetic (без `Infinity` і `NaN`) |
| `LocalDateTime` | `DateTime` | `yyyy-MM-ddTHH:mm:ss[.дроби]` без `Z` | RFC 3339, розділ 5.6 (`full-date`, `partial-time`) |

## Особливості й обмеження

- **Скалярів Hot Chocolate бібліотека не чіпає.** `DateTime`, `LocalDate`, `LocalTime`, `Long`, `Decimal`, `Duration`, `UUID`, `URI`, `UnsignedByte`, `Any` мають власні описи й `@specifiedBy` на `scalars.graphql.org/chillicream`, і в схемі з сутностями Athena вони лишаються такими, якими були. Тест перевіряє це для всіх скалярів схеми, що не належать бібліотеці.
- **`BigInt` без `@specifiedBy`.** Жоден документ не описує саме цей формат (рядок цифр зі знаком у межах 64 біт, що приймає ще й ціле число), тож посилання не було б правдивим; специфікація скаляра — його опис. Тест вимагає, щоб без посилання лишався саме він.
- **`BigDecimal` — підмножина синтаксису числових рядків** General Decimal Arithmetic Specification: знак, цифри з необов'язковою крапкою, необов'язкова експонента. Скаляр не приймає `Infinity` і `NaN`, які той синтаксис дозволяє, і відхиляє експоненту за модулем понад 1000 — це власне обмеження бібліотеки, у документа його немає. Опис раніше казав «до 38 цифр»: це межа `decimal(38, s)` в Athena, а сам скаляр кількості цифр не перевіряє (50 цифр він читає й пише без втрат); тепер опис каже саме так.
- **`LocalDateTime` — RFC 3339 з двома відхиленнями, обидва названі в описі.** На вході секунди можна пропустити (`2024-01-15T10:30`), чого RFC не дозволяє, а дробова частина має до 7 цифр (RFC допускає будь-яку кількість, а тик .NET — це 100 нс). Мала літера `t`, яку RFC допускає, відхиляється. У RFC 3339 немає `date-time` без зсуву, тож скаляр — його `date-time` без `time-offset`, а посилання веде на розділ 5.6, де записано граматику `full-date` і `partial-time`. Посилання на ISO 8601 не дано: розділ RFC відкритий і містить граматику, а офіційну сторінку ISO автоматично відкрити не вдалося.
- **Поблажка розбору, не обіцянка.** `LocalDateTime` читає й `2024-01-15T10:30:00.` (крапка без цифр) як час без дробів. Опис цього не стверджує, і покладатися на це не слід.
- **Посилання.** Сторінки `speleotrove.com/decimal/daconvs.html` (якір `refnumsyn`) і `rfc-editor.org/rfc/rfc3339` (розділ 5.6) відкриваються; перевірено запитом сторінок, а не за пам'яттю.
- **Для клієнтів це зміна лише в описах схеми.** Типи, значення й помилки не змінилися. Інструменти, що порівнюють SDL (реєстр схем, composition федерації), побачать змінені описи й нові директиви `@specifiedBy` — не несумісну зміну.
- **Серверної ручки немає навмисно.** Опис і посилання — частина визначення скаляра, а не настройка: вони не впливають ні на запити до Athena, ні на безпеку, ні на вартість. Клієнтської ручки теж немає: клієнт лише читає їх.
- **Новий власний скаляр** має дістати опис із форматом і, де є документ, посилання; тест перелічує скаляри збірки й падає, поки новий не додано до перевірок.
- Перевірено модульними тестами (клас `ScalarSpecificationTests`): друк схеми з точним текстом описів і `@specifiedBy`, інтроспекція `specifiedByURL`, незмінність скалярів Hot Chocolate, перелік скалярів збірки та кожне перевірюване твердження опису — що приймається і що відхиляється (у літералі GraphQL і в значенні JSON змінної) і як значення пишеться на виході.

## Пов'язані пункти

- [TYPE-01](TYPE-01-scalar-types.md) — Скалярні типи
- [TYPE-04](TYPE-04-bigint-as-string.md) — `bigint` рядком: скаляр `BigInt`
- [BUG-02](BUG-02-large-decimals.md) — Числа `decimal` понад 28 цифр: скаляр `BigDecimal`
- [TYPE-07](TYPE-07-local-date-time.md) — Місцевий час: скаляр `LocalDateTime`
- [GQL-12](GQL-12-partition-contract-in-the-schema.md) — Вимоги партицій у схемі: так само описи в схемі
- [TYPE-13](TYPE-13-ipaddress.md) — скаляр `IpAddress` теж має опис (форма запису й що відхиляється) і, як `BigInt`, не має `@specifiedBy`: документа, що описує форму, яку приймає рушій, немає; тест схеми й перелік скалярів збірки його знають

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
