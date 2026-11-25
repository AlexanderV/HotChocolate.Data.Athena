# SRC-15. Безпечне приведення брудних даних: `TryCast`

| | |
| --- | --- |
| Область | SQL: джерела, зв'язки, формати таблиць |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | сервер — `[AthenaColumn(TryCast = true)]`, `CastType`; клієнт нічого не вмикає |

## Призначення

Таблиця озера не завжди чиста: колонка `varchar` має числа, а де-не-де `'x'`; дата з місяцем 13. Рушій, який приводить такий рядок до числа чи дати, перериває весь запит. З `TryCast` колонка читається як `TRY_CAST("колонка" AS тип)`: значення, що не підходить, стає `NULL`, а решта рядків відповідає. Це робить рушій, а не шлюз, тому те саме приведення діє в `where`, `order` і агрегатах ([BUG-05](BUG-05-invalid-values.md) вирішує те саме на боці шлюзу, коли рушій уже віддав текст).

## Використання

```csharp
public class DirtyRow
{
    public string Id { get; set; } = "";

    [AthenaColumn(TryCast = true)]
    public int? Qty { get; set; }                                     // TRY_CAST("qty" AS integer)

    [AthenaColumn(TryCast = true, CastType = "decimal(10, 2)")]
    public decimal? Price { get; set; }                               // точність називає сервер

    [AthenaColumn(TryCast = true)]
    public DateOnly? Day { get; set; }                                // TRY_CAST("day" AS date)
}
```

```graphql
{ dirtyRows(where: { qty: { gt: 4 } }, order: [{ qty: DESC }]) { id qty price day } }
```

```sql
SELECT "id", TRY_CAST("qty" AS integer) AS "qty", TRY_CAST("price" AS decimal (10, 2)) AS "price", TRY_CAST("day" AS date) AS "day"
FROM "dirty_rows" WHERE (TRY_CAST("qty" AS integer)) > 4 ORDER BY (TRY_CAST("qty" AS integer)) DESC LIMIT 100
```

Тип береться з типу властивості: `string` — `varchar`, `int` — `integer`, `long` — `bigint`, `short` — `smallint`, `sbyte` — `tinyint`, `double` — `double`, `float` — `real`, `bool` — `boolean`, `DateOnly` — `date`, `DateTime` — `timestamp`, `DateTimeOffset` — `timestamp with time zone`, `Guid` — `uuid`. Для `decimal` тип з точністю називає `CastType`; `CastType` можна дати й для будь-якого іншого типу.

| Що | Хто | Як |
| --- | --- | --- |
| читати колонку через `TRY_CAST` | сервер | `[AthenaColumn(TryCast = true)]` |
| тип, якщо він не за замовчуванням | сервер | `CastType = "decimal(10, 2)"`: літери, цифри, пробіли, дужки й коми |

## Особливості й обмеження

- **Одне приведення скрізь.** Вибір, `where`, `order`, групування й агрегати бачать один вираз, тож `sum { qty }` додає лише значення, що підходять; на Trino 435 `'x'` не завалив ні вибір, ні фільтр, ні суму (5 + 7 = 12 з чотирьох рядків).
- **Зіпсоване значення — `NULL`.** Властивість має бути nullable, інакше шлюз відхилить `NULL` за правилом [BUG-04](BUG-04-null-in-non-null-fields.md), якщо для колонки не задано `NullHandling = UseDefault`.
- **Не для партицій.** З колонкою партиції `TryCast` відхиляється: умова над приведенням не дозволяє рушієві відсікати партиції.
- **Не поєднується з `[AthenaExpression]` і `[AthenaUnnest]`:** там тип визначає сам вираз.
- **Помилки оголошення** сутність повідомляє при першому зверненні: невідомий тип властивості без `CastType`, `CastType`, що не схожий на назву типу (його не можна використати, щоб дописати SQL), `CastType` без `TryCast`.
- **Перевірка таблиці при запуску** ([API-07](API-07-table-check-at-startup.md)) таку колонку не перевіряє: вона обчислена з тексту колонки, а не відповідає типу сама.
- **Не вміє:** `TRY(...)` довільного виразу, значення за замовчуванням замість `NULL` у SQL (для цього є `NullHandling` шлюзу), `enum` без `CastType`.
- Перевірено модульними тестами (SQL вибору, умови, порядку й агрегата, типи за замовчуванням, помилки оголошення) і на Trino 435 (чотири рядки, з яких один має зіпсовані значення, а один порожній: вибір, `where`, `order`, сума).

## Пов'язані пункти

- [BUG-05](BUG-05-invalid-values.md) — Значення, що не перетворюються, на боці шлюзу
- [BUG-04](BUG-04-null-in-non-null-fields.md) — `NULL` у властивостях, що його не приймають
- [SRC-07](SRC-07-computed-and-pseudo-columns.md) — Обчислювані колонки
- [API-07](API-07-table-check-at-startup.md) — Перевірка таблиць при запуску
- [TYPE-05](TYPE-05-value-converters.md) — Конвертери значень: `TryCast` читає колонку як тип зберігання
- [TYPE-09](TYPE-09-column-naming-policy.md) — Політика іменування колонок

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
