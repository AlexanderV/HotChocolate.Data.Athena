# AGG-09. Вирази над агрегатами: обчислювані поля результату

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | сервер оголошує поле виразом у C#-описі агрегата; клієнт вибирає його в запиті як звичайне поле й може сортувати за ним |

## Призначення

Частка, середнє, відсоток, ознака за порогом — значення, які складаються з інших агрегатів: `sum(a) / count(*)`. Раніше їх доводилося рахувати в клієнті або писати текстом SQL. Тепер це вираз C# над властивостями результату.

## Використання

```csharp
public class ZoneRatio
{
    public string? Zone { get; set; }
    public decimal? Total { get; set; }
    public long Count { get; set; }
    public double? Average { get; set; }
    public decimal? Grand { get; set; }
    public double? Share { get; set; }
    public double? Percent { get; set; }
    public string? Level { get; set; }
}

context.AthenaAggregate<Sale, ZoneRatio>("sales", g => g
    .Key(r => r.Zone, s => s.Zone)
    .Sum(r => r.Total, s => s.Amount)
    .Count(r => r.Count)
    .Compute(r => r.Average, r => r.Total / r.Count)
    .WindowSum(r => r.Grand, r => r.Total)                       // сума по всіх групах, AGG-05
    .Compute(r => r.Share, r => r.Total / r.Grand)               // частка групи
    .Compute(r => r.Percent, r => Math.Round(r.Share!.Value * 100, 1))
    .Compute(r => r.Level, r => r.Count > 3 ? "high" : "low"));
```

```graphql
{ zoneRatios(order: [{ share: DESC }]) { zone total average share percent level } }
```

```sql
SELECT "zone" AS "zone", sum("amount") AS "total", count(*) AS "count",
  (CAST((sum("amount")) AS double) / NULLIF((count(*)), 0)) AS "average",
  (CAST((sum("amount")) AS double) / NULLIF((sum(sum("amount")) OVER ()), 0)) AS "share",
  round((((CAST((sum("amount")) AS double) / NULLIF((sum(sum("amount")) OVER ()), 0))) * 100), 1) AS "percent",
  IF(((count(*)) > 3), 'high', 'low') AS "level"
FROM "sales" GROUP BY "zone" LIMIT 100
```

Вираз може читати властивості результату, оголошені раніше (ключі, агрегати, вікна, інші обчислювані), числа, змінні C# (вони стають літералами), арифметику `+ - * / %`, порівняння, `&&`, `||`, `!`, `?:`, `??`, `== null`, `.Value`, `GetValueOrDefault()`, приведення типів і `Math.Abs`, `Round`, `Floor`, `Ceiling`, `Sqrt`, `Pow`, `Max`, `Min`.

## Особливості й обмеження

- **Ділення завжди дробове, а нульовий дільник дає `NULL`.** `a / b` пишеться як `CAST(a AS double) / NULLIF(b, 0)`. Без цього цілочисельне `sum(a) / count(*)` в Athena відкинуло б дріб, а порожня вибірка дала б помилку «Division by zero» (перевірено на Trino: пуста вибірка повертає `NULL`). Результат — `double`; властивість типу `decimal` одержує його з цього числа, а не з десяткового ділення.
- **Вираз бачить лише те, що оголошено до нього.** Звернення до властивості, яку не оголошено, кидає `InvalidOperationException`; частина виразу без перекладу (`ToUpper()`, `Math.Sin`) — `NotSupportedException`. Обидва — під час побудови опису, до запиту.
- **Вираз над вікном — вікно.** Якщо вираз читає віконну функцію ([AGG-05](AGG-05-window-functions.md)), його не можна дати вікну на вхід і не можна відфільтрувати через `Having`: SQL обчислює вікно після `HAVING`. Над звичайними агрегатами `Having` працює: умова повторює вираз (перевірено на Trino: лишилась лише група із середнім понад 20).
- **З `ROLLUP` і `CUBE`** вираз, що читає ключ-вираз (обчислювана колонка), бере його з похідної таблиці, як і саме групування ([BUG-32](BUG-32-rollup-by-expression.md)). Підсумковий рядок має `NULL` ключа, тож `ключ + "!"` для нього `NULL` (перевірено на Trino).
- **Не вибране поле не рахується**, як і інші агрегати: вираз потрапляє в запит, лише коли клієнт його вибрав або сортує за ним.
- **Клієнт не складає вирази.** Він вибирає поле, яке оголосив сервер. Частка чи відсоток у агрегації, якою керує клієнт ([AGG-02](AGG-02-client-shaped-aggregations.md)), цим пунктом не додається.
- Вираз не звертається до рядків таблиці. Умови над рядками — `Filter`, `CountIf` ([AGG-06](AGG-06-conditional-aggregates.md)).
- Перевірено модульними тестами (SQL, помилки, `Having`, `ROLLUP`) і на Trino 435 (середнє, частка від суми по вікну, округлений відсоток, умова, нульовий дільник, `Having` за обчисленим, ключ `ROLLUP`).

## Пов'язані пункти

- [AGG-01](AGG-01-aggregations.md) — Агрегації
- [AGG-04](AGG-04-having-approximate-rollup.md) — `HAVING`, наближені агрегати, `ROLLUP`
- [AGG-05](AGG-05-window-functions.md) — Віконні функції над групами агрегації
- [AGG-06](AGG-06-conditional-aggregates.md) — Умовні агрегати

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
