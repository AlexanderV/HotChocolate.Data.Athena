# BUG-07. `NaN` та `Infinity`

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | клієнт — фільтром; сервер — політикою читання |

## Призначення

Колонки `double` і `real` можуть містити `NaN`, `Infinity` та `-Infinity`. Тип GraphQL `Float` таких
значень не передає, JSON — теж. Раніше бібліотека передавала таке значення далі як є, не кажучи, з якої
воно колонки, а відібрати чи відсіяти такі рядки клієнт не мав чим.

Тепер у клієнта є оператори фільтра, а сервер вирішує, що робити зі значенням при читанні.

## Використання

Клієнт:

```graphql
{ metrics(where: { score: { isFinite: true } }) { id score } }      # лише звичайні числа
{ metrics(where: { score: { isNan: true } }) { id } }               # знайти зіпсовані виміри
{ metrics(where: { history: { some: { isNan: true } } }) { id } }   # усередині масиву
```

```sql
SELECT "id", "score" FROM "metrics" WHERE is_finite("score") LIMIT 100
```

| GraphQL | SQL |
| --- | --- |
| `isNan: true` / `false` | `is_nan(col)` / `NOT is_nan(col)` |
| `isFinite: true` / `false` | `is_finite(col)` / `NOT is_finite(col)` |

Сервер:

```csharp
builder.Services.AddAthenaGateway(o => o.NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull); // для всіх колонок

public class Metric
{
    public string Id { get; set; } = "";

    public double? Score { get; set; }                                        // за глобальним налаштуванням

    [AthenaColumn(NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull)]
    public double? Ratio { get; set; }                                        // NaN стає null

    [AthenaColumn(NonFiniteNumberHandling = AthenaNonFiniteHandling.Keep)]
    [GraphQLIgnore]
    public double Raw { get; set; }                                           // значення як є, для коду сервера
}

// серверний предикат
context.AthenaQuery<Metric>("metrics").Where(m => m.Score, double.NaN);       // WHERE is_nan("score")
```

| Значення | Що відбувається з `NaN` / `±Infinity` |
| --- | --- |
| `Error` (типове) | поле повертає помилку з кодом `ATHENA_INVALID_VALUE`, назвою колонки й номером рядка |
| `UseNull` | значення читається як `NULL` |
| `Keep` | значення потрапляє у властивість без змін |

## Особливості й обмеження

- Оператори з'являються лише в полів типу `Float` (`double`, `float`); їх додає `AddAthenaFiltering()`.
  Прибрати їх можна звичайним налаштуванням типу фільтра Hot Chocolate.
- Літералом GraphQL `NaN` записати неможливо, тому `eq` / `in` для нього не працюють — лише `isNan`.
- У SQL `NaN` не дорівнює нічому, навіть собі. Тому серверні `.Where(…, double.NaN)` і `.WhereIn(…)` з
  `NaN` у списку перетворюються на `is_nan(…)`; `Infinity` порівнюється звичайно: `= infinity()`.
- `UseNull` для властивості, яка `null` не приймає, передає рішення політиці
  [BUG-04](BUG-04-null-in-non-null-fields.md).
- Усередині `array` / `row` / `map` діє та сама політика; помилка містить шлях (`` at `$[1]` ``).
  `UseNull` там потребує nullable-елемента (`List<double?>`), інакше замінити значення нічим.
- `Keep` має сенс для полів із власним скаляром або прихованих від схеми: стандартний `Float` таке
  значення все одно не серіалізує.
- Сортування: рушій ставить `NaN` після всіх чисел, вище за `Infinity`.
- Курсорна пагінація за колонкою, де трапляється `NaN`, не перевірялася: порівняння з `NaN` завжди
  хибне, тож сторінку після такого рядка отримати неможливо. Відсійте їх фільтром `isNan: false`.
- Агрегати ([AGG-02](AGG-02-client-shaped-aggregations.md)): якщо результат агрегату — `NaN` або
  `Infinity`, до нього застосовується глобальна політика; помилка стосується лише цього поля відповіді.
- Кожна заміна на `null` рахується в метриці `athena.values.replaced`.
- Перевірено на Trino 435: оператори, читання, вкладені значення, сортування.

## Пов'язані пункти

- [BUG-04](BUG-04-null-in-non-null-fields.md) — `NULL` у полі, що його не приймає
- [BUG-05](BUG-05-invalid-values.md) — Значення, які не вдається прочитати
- [FLT-01](FLT-01-scalar-filters.md) — Фільтрація за скалярними полями
- [FLT-06](FLT-06-custom-filter-operators.md) — Власні оператори фільтра

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
