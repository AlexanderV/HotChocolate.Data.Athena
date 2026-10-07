# BUG-33. Перцентиль колонки `decimal`

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | бібліотека — застосунок нічого не налаштовує |

## Призначення

`approx_percentile` має форми лише для `bigint`, `real` і `double`. Серверний `.ApproxPercentile(...)` ([AGG-04](AGG-04-having-approximate-rollup.md)) передавав колонку `decimal` як є, рушій приводив її до `real`, і результат мав сім значущих цифр: значення на кшталт `123456789.12` поверталося як `123456792`. Помилки при цьому не було.

Тепер колонка `decimal` (властивість `decimal` або `AthenaDecimal`) рахується як `double` — шістнадцять значущих цифр.

## Використання

Від застосунку нічого не потрібно.

```csharp
context.AthenaAggregate<Order, Median>("orders", g => g
    .Key(m => m.Customer, o => o.Customer)
    .ApproxPercentile(m => m.Amount, o => o.Amount, 0.5));
```

```sql
SELECT "customer" AS "customer", approx_percentile(CAST("amount" AS double), 0.5) AS "amount"
FROM "orders" GROUP BY "customer" LIMIT 100
```

## Особливості й обмеження

- Результат — `double`: властивість результату типу `decimal` отримає значення, перетворене з `double`, тобто не точніше за шістнадцять цифр. Точного перцентиля для `decimal` рушій не має.
- Цілих колонок і колонок `double` / `real` зміна не зачіпає.
- Тип результату (`real` для `decimal`) перевірено на Trino 435; на живій Athena не перевірено.

## Пов'язані пункти

- [AGG-03](AGG-03-percentiles-time-buckets-null-order.md) — Перцентилі, групування за часом, порядок `NULL`
- [AGG-04](AGG-04-having-approximate-rollup.md) — `HAVING`, наближені агрегати, `ROLLUP`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
