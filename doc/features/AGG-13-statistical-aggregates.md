# AGG-13. Статистичні агрегати: відхилення, дисперсія, кореляція, регресія

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано частково: усе, що має Trino 435, крім `regr_r2` та інших `regr_*`, яких там немає; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | клієнт — полями `stddevSamp`, `stddevPop`, `varSamp`, `varPop`, `skewness`, `kurtosis`, `geometricMean` і `corr`, `covarPop`, `covarSamp`, `regrSlope`, `regrIntercept` у групі ([AGG-02](AGG-02-client-shaped-aggregations.md)) та значеннями їх enum у `having` і `order`; сервер — методами опису агрегата в C# і прапорцями `Functions` ([AGG-21](AGG-21-aggregation-settings.md)) |

## Призначення

«Наскільки датчик розкидає показання», «чи росте виручка разом з кількістю», «нахил тренду за групою». До цього пункту були `avg`, `min`, `max` і перцентилі, а розкид і зв'язок двох колонок доводилося рахувати в застосунку з усіх рядків. Тепер рахує Athena, у тому самому запиті з групуванням, `having` і `order`.

## Використання

**З GraphQL.** Кожна з семи функцій однієї колонки — поле групи, в якому є всі числові колонки; кожна з п'яти функцій двох колонок — теж поле групи, де колонка поля є залежним значенням `y`, а обов'язковий аргумент `x` називає другу числову колонку:

```graphql
{
  ordersAggregate(groupBy: [CUSTOMER], having: [{ function: STDDEV_SAMP, field: AMOUNT, gt: 10 }], order: [{ function: VAR_POP, field: AMOUNT, direction: DESC }]) {
    keys { customer }
    stddevSamp { amount qty }
    skewness { amount }
    geometricMean { amount }
    corr { amount(x: QTY) }
    regrSlope { amount(x: QTY) }
    regrIntercept { amount(x: QTY) }
  }
}
```

```sql
SELECT "customer" AS "k_customer", stddev_samp("amount") AS "stddevsamp_amount", stddev_samp("qty") AS "stddevsamp_qty",
  skewness("amount") AS "skewness_amount", geometric_mean(CAST("amount" AS double)) AS "geometricmean_amount",
  corr(CAST("amount" AS double), CAST("qty" AS double)) AS "corr_amount_qty",
  regr_slope(CAST("amount" AS double), CAST("qty" AS double)) AS "regrslope_amount_qty",
  regr_intercept(CAST("amount" AS double), CAST("qty" AS double)) AS "regrintercept_amount_qty"
FROM "orders" GROUP BY "customer" HAVING stddev_samp("amount") > 10 ORDER BY var_pop("amount") DESC LIMIT 100
```

Те саме поле з різними `x` — різні значення (`corr { amount(x: QTY) byDiscount: amount(x: DISCOUNT) }`), `x` може бути змінною (`$x: OrderNumericField!`). Аргумент `where` на полі ([AGG-23](AGG-23-conditions-on-aggregate-fields.md)) діє й тут: `stddevSamp { amount(where: { kind: { eq: "sale" } }) }` дає `stddev_samp("amount") FILTER (WHERE ...)`.

| Поле | SQL | Що рахує |
| --- | --- | --- |
| `stddevSamp`, `stddevPop` | `stddev_samp`, `stddev_pop` | вибіркове й генеральне стандартне відхилення |
| `varSamp`, `varPop` | `var_samp`, `var_pop` | вибіркова й генеральна дисперсія |
| `skewness` | `skewness` | асиметрія (коефіцієнт моменту Фішера) |
| `kurtosis` | `kurtosis` | ексцес (`excess kurtosis`, незміщена оцінка) |
| `geometricMean` | `geometric_mean` | середнє геометричне |
| `corr` | `corr(y, x)` | коефіцієнт кореляції |
| `covarPop`, `covarSamp` | `covar_pop(y, x)`, `covar_samp(y, x)` | генеральна й вибіркова коваріація |
| `regrSlope`, `regrIntercept` | `regr_slope(y, x)`, `regr_intercept(y, x)` | нахил і зсув лінії `y` за `x` |

`stddev` і `variance` у Trino — псевдоніми `stddev_samp` і `var_samp` (так сказано в документації Trino 435); бібліотека пише канонічні назви й дає одне поле на функцію, тому окремих полів `stddev` і `variance` немає.

**У C#-описі агрегата:**

```csharp
context.AthenaAggregate<Reading, SensorStats>("readings", g => g
    .Key(s => s.Sensor, r => r.Sensor)
    .StddevSamp(s => s.Spread, r => r.Pressure)
    .GeometricMean(s => s.Typical, r => r.Pressure)
    .Corr(s => s.PressureToHits, r => r.Pressure, r => r.Hits)
    .RegrSlope(s => s.Trend, r => r.Pressure, r => r.Hits)
    .Having(s => s.Spread, AthenaComparison.GreaterThan, 2));
```

Методи: `StddevSamp`, `StddevPop`, `VarSamp`, `VarPop`, `Skewness`, `Kurtosis`, `GeometricMean` (ціль, колонка) і `Corr`, `CovarPop`, `CovarSamp`, `RegrSlope`, `RegrIntercept` (ціль, `y`, `x`). Вони повертають `double?`; `Having`, `Compute` і вікна працюють з ними як з іншими агрегатами.

**Керування сервера.** У `Functions` ([AGG-21](AGG-21-aggregation-settings.md)) з'явилися прапорці `StddevSamp`, `StddevPop`, `VarSamp`, `VarPop`, `Skewness`, `Kurtosis`, `GeometricMean`, `Corr`, `CovarPop`, `CovarSamp`, `RegrSlope`, `RegrIntercept` і два набори: `Statistics` (сім функцій однієї колонки) та `Correlations` (п'ять функцій двох колонок). `Functions = AthenaAggregateFunctions.Count | AthenaAggregateFunctions.Sum | AthenaAggregateFunctions.Statistics` лишає в полі лише ці функції; `AggregateFields` називає колонки і для `y`, і для `x`.

## Особливості й обмеження

- **Результат — завжди `Float` (`double`)**, хоч би яким був тип колонки: ціле й десяткове теж. Колонка мусить бути числовою (`byte`, `short`, `int`, `long`, `float`, `double`, `decimal`, `AthenaDecimal`, також з `?`): інші колонки не потрапляють ні в поля функцій, ні в `x`. Enum `x` — `{Сутність}NumericField` (або `{Сутність}ValueField` чи `{Сутність}Field`, коли всі колонки, до яких дозволені функції, числові). У C#-описі нечислова колонка — `ArgumentException` при побудові опису.
- **`having` і `order` називають лише функції однієї колонки.** Сім функцій однієї колонки — нові значення enum `AthenaAggregateFunction` (`STDDEV_SAMP`, `STDDEV_POP`, `VAR_SAMP`, `VAR_POP`, `SKEWNESS`, `KURTOSIS`, `GEOMETRIC_MEAN`); enum зберіг назву, у нього лише додалися значення. Функції двох колонок у `having` і `order` не називаються, як `min_by` ([AGG-07](AGG-07-min-by-max-by.md)): там задається одне `field`. Умова за кореляцією — окремий випадок, не зроблений цим пунктом.
- **`NULL` не рахуються.** Рядок, де колонка порожня, не бере участі; для двох колонок не бере участі рядок, де порожня будь-яка з них (перевірено на Trino 435: у групі з п'яти рядків один без ціни, і лишаються чотири пари — і коли порожня колонка `y` (`price(x: QTY)`), і коли порожня колонка `x` (`qty(x: PRICE)`); група, де порожня ціна в усіх рядках, не має жодної пари).
- **Мало значень.** Перевірено на Trino 435. Група без значень дає `null` в усіх функціях. Одне значення: вибіркові `stddevSamp`, `varSamp` і `skewness`, `kurtosis` — `null`, генеральні `stddevPop`, `varPop` — `0`. Менш як три значення — `skewness` `null`, менш як чотири — `kurtosis` `null`. Одна пара: `corr`, `covarSamp`, `regrSlope`, `regrIntercept` — `null`, `covarPop` — `0`. Немає жодної пари — усе `null`.
- **Не число (`NaN`).** Усі значення рівні — `skewness` і `kurtosis` дають `NaN`; від'ємне значення в `geometricMean` теж `NaN`; нуль у `geometricMean` дає `0`. Тип `Float` GraphQL не вміє `NaN`, тож поле поводиться, як будь-яке `double` з не-числом: `AthenaOptions.NonFiniteNumberHandling` (типово `Error` — поле падає з `ATHENA_INVALID_VALUE`, а з ним і запит; `UseNull` дає `null`). Сервер, який не хоче помилки на групах з однаковими значеннями, ставить `UseNull` в `AthenaOptions.NonFiniteNumberHandling` ([BUG-07](BUG-07-nan-and-infinity.md)); обидва режими перевірено на Trino 435.
- **Стала колонка.** Коли `x` стале, `corr`, `regrSlope`, `regrIntercept` дають `null`, а `covarSamp` — `0`; коли стале `y` (а `x` змінюється), `corr` — `null`, `regrSlope` — `0`, `regrIntercept` — це стале значення.
- **Точність: приведення до `double`.** Для `corr`, `covar_*`, `regr_*` і `geometric_mean` Trino має форми для `real` і `double`, і для цілого або десяткового аргументу бере `real` (перевірено: `typeof(corr(price, qty))` для десяткової колонки — `real`, результат тримає близько семи цифр). Тому бібліотека пише `CAST(колонка AS double)` для обох аргументів; `stddev_*`, `var_*`, `skewness`, `kurtosis` форми для `real` не мають, і приведення їм не потрібне. Це перевірено тестом: `corr` і середнє геометричне збігаються з визначенням до `1e-12`.
- **Похибки подвійної точності лишаються:** середнє геометричне одного значення 50 дає `49.99999999999999`, а зсув лінії через точку може вийти `4.4e-16` замість `0`. Порівнюйте з допуском.
- **Права й маски.** Колонка поля і колонка `x` проходять `IAthenaColumnAuthorizer` як `Aggregate` ([SEC-04](SEC-04-column-authorization.md)); заборонена колонка — `ATHENA_COLUMN_FORBIDDEN` до звернення до Athena, так само в `having` і `order`. Маска користувача ([SEC-10](SEC-10-column-masking.md)) діє на обидві колонки: рахується те, що користувач бачить.
- **`regr_*`: лише два.** У Trino 435 є `regr_slope` і `regr_intercept`; `regr_r2`, `regr_count`, `regr_avgx` та інших `regr_*` там немає (перевірено: `Function 'regr_r2' not registered`), тому їх не додано.
- **Athena.** Документація Athena engine version 3 каже, що функції рушія «засновані на Trino», і відсилає до розділу Aggregate документації Trino без номера версії; наявність кожної з цих дванадцяти функцій у версії Trino живої Athena тут не перевірялась. Не перевірено на живій Athena.
- **Нове в схемі.** Кожна сутність із числовими колонками отримує в типі групи сім полів функцій однієї колонки й п'ять полів функцій двох колонок (і по типу `{Сутність}{Функція}Fields`), а enum `AthenaAggregateFunction` — сім нових значень; прибрати їх можна прапорцями `Functions`. Агрегати зв'язаних рядків ([MIX-03](MIX-03-relation-aggregates.md)) мають ті самі поля. Числове значення `AthenaAggregateFunctions.All` змінилося з 65535 на 268435455: код, що зберіг це число, а не ім'я, треба оновити. Enum функцій сутності з булевою колонкою тепер закінчується новими значеннями після `BOOL_OR`.
- **Перелік власних функцій бібліотеки.** Дванадцять нових назв додано до `AthenaSqlSources.BuiltInFunctions`: це функції, які бібліотека пише в запити сама й які дозволені завжди; тестовий виконавець відхиляє запит із функцією, якої в переліку немає.
- Перевірено 18 модульними тестами (`StatisticalAggregateTests`: SQL опису й GraphQL, схема й enum, прапорці й набори, права, маски, `where` поля, агрегат зв'язаних рядків, нечислові колонки; ще два тести про перелік значень enum функцій оновлено в `AggregationSettingsTests` і `ConditionalAggregateTests`) і 11 тестами на Trino 435 (`StatisticalAggregateTrinoTests`: значення за визначеннями, `NULL`, одне значення, порожня й стала група, `NaN`, нуль і від'ємне в середньому геометричному, `real` без приведення, `having`, `order`, `where` поля, сторінки груп, опис у C#). Тести впіймали всі 34 навмисні поломки ключових правил (назви SQL функцій, приведення до `double`, порядок `y` і `x`, межі `IsStatistic`/`IsPair`, числові колонки, тип результату, значення enum, псевдоніми й `where` поля, перевірка прав на `x`, прапорці й набори, перевірка числової колонки в C#, перелік функцій бібліотеки).

## Пов'язані пункти

- [AGG-01](AGG-01-aggregations.md) — Агрегації
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-21](AGG-21-aggregation-settings.md) — Що сервер дозволяє в агрегації з GraphQL
- [AGG-07](AGG-07-min-by-max-by.md) — `min_by` / `max_by`: так само поле значення має аргумент з другою колонкою
- [AGG-23](AGG-23-conditions-on-aggregate-fields.md) — Умова клієнта на полі функції агрегації
- [AGG-03](AGG-03-percentiles-time-buckets-null-order.md) — Перцентилі: `approx_percentile` так само рахує `double` для десяткової колонки
- [AGG-14](AGG-14-histograms.md) — `numeric_histogram` так само приводить аргумент до `double`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
