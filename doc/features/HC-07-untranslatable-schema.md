# HC-07. Схема без того, що бібліотека не транслює

| | |
| --- | --- |
| Область | Hot Chocolate |
| Стан | реалізовано; перевірено модульними тестами (схема, запити, перемикач) і на Trino 435 (що рушій відмовляє там, де схема більше не пропонує); на живій Athena не запускалося |
| Хто керує | лише сервер: за замовчуванням увімкнено; `AddAthenaFiltering(removeUntranslatable: false)` і `AddAthenaSorting(removeUntranslatable: false)` повертають схему такою, як її будує Hot Chocolate. Клієнт нічого не вмикає: він бачить схему, якою вона є |

## Призначення

Hot Chocolate кладе в `where` і `order` кожну властивість сутності. Дещо з цього бібліотека не вміє перекласти в SQL: клієнт бачив поле в схемі, питав його й отримував помилку під час виконання, а автору сутності доводилося вручну виключати такі властивості (`[GraphQLIgnore]`, власний тип фільтра). Тепер `AddAthenaFiltering()` і `AddAthenaSorting()` самі не пускають у схему те, що бібліотека не транслює. Відповідь не змінюється: властивість лишається в типі сутності й читається як раніше, зникає лише можливість фільтрувати чи сортувати за нею.

## Використання

Нічого робити не треба: вилучення входить у `AddAthenaFiltering()` (для `where`) і `AddAthenaSorting()` (для `order`).

```csharp
builder.Services
    .AddGraphQLServer()
    .AddQueryType<Query>()
    .AddAthenaFiltering()      // where: без того, що не транслюється
    .AddAthenaSorting();       // order: так само

public class Device
{
    public string Id { get; set; } = "";
    public JsonElement? Raw { get; set; }                  // є у відповіді; немає в where й order
    public byte[]? Payload { get; set; }                   // є у відповіді; немає в where
    public Dictionary<int, string>? ByNumber { get; set; } // є у відповіді; немає в where
    public Address? Address { get; set; }                  // where: є; order: немає
    public DateOnly Day { get; set; }                      // where: без hour і sameHourAs; inLast без годин
}
```

Повернути схему, яку будує Hot Chocolate, — для обох викликів окремо:

```csharp
.AddAthenaFiltering(removeUntranslatable: false)
.AddAthenaSorting(removeUntranslatable: false)
```

Запит до того, чого в схемі немає, не проходить валідацію GraphQL і в Athena не потрапляє:

```graphql
{ devices(order: [{ raw: ASC }]) { id } }
```

Відповідь: помилка валідації про те, що в типі `DeviceSortInput` немає поля `raw`.

### Що вилучається з `where`

| Що | Чому |
| --- | --- |
| властивість, якої немає серед колонок: з `[AthenaIgnore]` або без `set` (і не з конструктора, [TYPE-08](TYPE-08-records-and-constructors.md)) | візитор відповів би «The field … is not mapped to an Athena column» |
| `JsonElement` | Hot Chocolate пропонує `valueKind`, а це не колонка |
| `byte[]` (`varbinary`) | `some` / `all` / `none` / `any` над ним бібліотека не транслює; Trino не розгортає `varbinary` у елементи |
| словник, що не є мапою з фільтром бібліотеки: ключі не рядки, або значення `decimal`, `DateTime`, `Guid` (без `BindAthenaMap<Guid>()`), клас, список, `byte[]` | Hot Chocolate робить із нього список пар `key` / `value`, який бібліотека не транслює; мапи з фільтром — [FLT-04](FLT-04-map-filters.md) |
| властивість типу з бібліотеки класів, що не є ні скаляром таблиці, ні рядком: `Uri`, `Version`, `BigInteger`, `KeyValuePair`, `sbyte`, `uint`, `ulong` | бібліотека читає такий тип як JSON, тобто як `row`, а його властивості не колонки: умова на нього відхилялася б як «is not supported for Athena» |
| властивість класу-рядка, у якого після цього не лишилося б жодного поля фільтра | порожній тип фільтра схема не збирає |

Залишається: скалярні колонки (разом із колонками з конвертером [TYPE-05](TYPE-05-value-converters.md): їхній тип визначає те, що лежить у колонці), `enum`, `Guid`, дати й час, рядки (`row`), масиви скалярів і рядків, мапи з фільтром, зв'язки, поля JSON у тексті ([FLT-05](FLT-05-json-field-filters.md)).

Усередині масиву `some`, `all` і `none` лишаються лише там, де елемент має переклад: масив масивів, масив мап, масив `JsonElement` і масив того, що не є рядком, питаються тільки розміром, `any`.

### Що вилучається з `order`

| Що | Чому |
| --- | --- |
| властивість, якої немає серед колонок | як і в `where` |
| `JsonElement` | Trino 435 не впорядковує `json`: «Type json is not orderable» (перевірено) |
| рядок (`row`), у якого немає жодного поля, яке рушій упорядковує | нема за чим сортувати: рядок із такими полями лишається, і `order` називає їх ([MIX-01](MIX-01-nested-row-sorting.md)); за колонкою пов'язаного рядка — [SRC-13](SRC-13-sort-by-related-column.md) |

Мапи (теж «not orderable» на Trino) і масиви в `order` Hot Chocolate не кладе й сам. Зв'язок із `Join = true` і `Sortable` лишається.

### Оператори, непридатні для типу

Дата без часу (`DateOnly`) не має години й часу доби, тож у її фільтрі немає `hour` і `sameHourAs`, а `inLast` і `inNext` беруть проміжок `RelativeDateSpanInput`, у якому лише `years`, `months` і `days`. Фільтр моменту (`DateTime`, `DateTimeOffset`, [TYPE-07](TYPE-07-local-date-time.md)) лишається з `hour`, `sameHourAs` і `RelativeTimeSpanInput`.

```graphql
{ events(where: { day: { inLast: { days: 7 } } }) { id } }
```

## Особливості й обмеження

- **Лише `where` і `order`.** Тип сутності у відповіді, поля вибору, `[GraphQLIgnore]` і `[AthenaIgnore]` працюють як і раніше; `[GraphQLIgnore]` лишається способом прибрати поле й з відповіді.
- **Рішення за типом колонки, не за полем.** Типи фільтрів спільні для всіх сутностей схеми, тому оператор, який не пасує одній колонці типу (`contains` на колонці з конвертером, `inLast` на партиції, що зберігає дату текстом), лишається в схемі й відхиляється під час виконання зрозумілою помилкою, як і раніше. Вилучається лише те, що не годиться жодній колонці такого типу.
- **Дія на всю схему.** `AddAthenaFiltering()` задає угоди про фільтри для всіх полів схеми, і вилучення діє так само: на типи сутностей, яких бібліотека не читає з Athena, воно теж налягає. Схема, у якій поруч є інше джерело, викликає `removeUntranslatable: false`.
- **Не лагодиться.** Властивість типу, для якого Hot Chocolate не має скаляра (`char`, `Half`, `Int128`, `Memory<byte>`), не дає зібрати схему й без цього пункту: тип треба виключити з відповіді (`[GraphQLIgnore]`).
- **Захист лишається.** Помилки візитора («not mapped to an Athena column», «is not supported for Athena», «A date has no hour», «Sorting by the nested object …») нікуди не зникли: вони спрацьовують, коли схему зібрано з `removeUntranslatable: false` або фільтр побудовано вручну.
- **Клієнти, що вже питали вилучене,** отримували помилку й тепер отримують помилку валідації. Зміниться лише змінна запиту, що мала тип `RelativeTimeSpanInput` для дати: тепер це `RelativeDateSpanInput`.
- Перевірено модульними тестами (33: що є й чого немає у `where` та `order`, вкладені рядки, масиви масивів, мапи, колонка з конвертером, дата й момент, запити до вилученого, перемикач) і на Trino 435 (чотири: `json` і `map` не впорядковуються, `varbinary` не розгортається в елементи, до дати не додати години; повний запит до таблиці з мапами, де одну мапу прочитано як JSON). Athena engine v3 — це Trino, але на живій Athena не запускалося.

## Пов'язані пункти

- [FLT-02](FLT-02-array-and-nested-filters.md) — Фільтри за масивами і вкладеними структурами
- [FLT-04](FLT-04-map-filters.md) — Фільтри за `map`
- [FLT-08](FLT-08-relative-time-bounds.md) — Відносні межі часу: `inLast`, `inNext`
- [FLT-09](FLT-09-date-part-filters.md) — Частини дати: `year`, `month`, `hour` та інші
- [FLT-23](FLT-23-disable-filter-operators.md) — Вимкнення окремих операторів фільтра
- [GQL-02](GQL-02-sorting.md) — Сортування
- [SRC-13](SRC-13-sort-by-related-column.md) — Сортування за колонкою зв'язаного рядка
- [TYPE-02](TYPE-02-complex-types.md) — Складні типи
- [TYPE-12](TYPE-12-interval-timespan.md) — `TimeSpan` більше не вилучається зі схеми
- [TYPE-13](TYPE-13-ipaddress.md) — `IPAddress` лишається в `where` і `order` (скаляр), а поля класу в схемі не з'являються

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
