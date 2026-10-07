# BUG-13. Доповнення пробілами в `char(n)`

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | сервер — атрибутом на властивості |

## Призначення

Колонка `char(n)` зберігає рядок фіксованої довжини: коротше значення доповнюється пробілами
(`'ab'` у `char(5)` — це `'ab   '`). Через це бібліотека поводилася хибно в трьох місцях:

- клієнт діставав значення разом із пробілами;
- `endsWith: "b"`, `contains` з кінцем рядка й `matches` не знаходили рядок, бо порівнювали з
  доповненим значенням, а `matches` узагалі падав з помилкою типів;
- `char` усередині `array` або `row` обривав увесь запит: рушій не перетворює такий тип на JSON.

Бібліотека не знає типу колонки, тому `char(n)` треба позначити.

## Використання

```csharp
public class Place
{
    public string Id { get; set; } = "";

    [AthenaColumn(FixedLength = true)]
    public string? Code { get; set; }              // char(5)

    [AthenaColumn(FixedLength = true)]
    public List<string>? Codes { get; set; }       // array(char(5))

    public Origin? Origin { get; set; }            // row(country char(3), city varchar)
}

public class Origin
{
    [AthenaColumn(FixedLength = true)]
    public string? Country { get; set; }

    public string? City { get; set; }
}
```

```graphql
{ places(where: { code: { endsWith: "b" } }) { code codes } }
```

```sql
SELECT rtrim("code") AS "code", CAST(transform("codes", x0 -> rtrim(x0)) AS JSON) AS "codes"
FROM "places" WHERE rtrim("code") LIKE '%b' ESCAPE '\' LIMIT 100
```

| Де | Що робиться |
| --- | --- |
| Вибірка, ключі групування, `min` / `max` | `rtrim(col)` — значення без доповнення |
| `contains`, `startsWith`, `endsWith`, `matches`, `ieq`, `icontains`… та їх заперечення | зіставлення з `rtrim(col)` |
| `eq`, `neq`, `in`, `nin`, сортування | сама колонка: рушій порівнює `char` без урахування доповнення |
| `array(char)`, `row(… char …)`, `map(…, char)` | `rtrim` кожного значення перед перетворенням на JSON |

## Особливості й обмеження

- Атрибут на колекції означає, що `char(n)` — її елементи; у вкладеному типі він ставиться на
  властивість цього типу.
- Рівність і `in` лишаються порівнянням із самою колонкою, тож відсікання партицій і статистика файлів
  працюють як для звичайної колонки.
- Знімаються лише кінцеві пробіли. Значення, яке справді закінчується пробілом, у `char(n)` від
  доповнення не відрізнити — це властивість типу.
- Без атрибута колонка `char(n)` читається як раніше — з доповненням.
- Перевірено на Trino 435: читання, вкладені значення, усі оператори з таблиці, групування.

## Пов'язані пункти

- [TYPE-01](TYPE-01-scalar-types.md) — Скалярні типи
- [FLT-03](FLT-03-string-operators.md) — Розширені оператори рядків
- [BUG-20](BUG-20-nested-dates-times-binaries.md) — Вкладені дати, час і двійкові значення

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
