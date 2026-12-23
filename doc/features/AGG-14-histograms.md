# AGG-14. Гістограми: `width_bucket`, `numeric_histogram`, `histogram`

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано: усі три функції з GraphQL і з C#-опису агрегата; `width_bucket` — лише в формі з рівними кошиками (`low`, `high`, `count`), форму з масивом меж не зроблено; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | клієнт — аргументом `valueBuckets` і полем групи `buckets` для `width_bucket`, полями `numericHistogram { колонка(buckets: N, weight: КОЛОНКА) { center weight } }` і `histogram { колонка(limit: N) { key count } }` ([AGG-02](AGG-02-client-shaped-aggregations.md)); сервер — прапорцями `Histogram`, `NumericHistogram` у `Functions`, межею `MaxBuckets` і перемикачем `ValueBuckets` ([AGG-21](AGG-21-aggregation-settings.md)), методами `KeyOfBuckets`, `Histogram`, `NumericHistogram` C#-опису |

## Призначення

«Як розподілені суми замовлень», «скільки показань потрапило в кожен діапазон температури», «які статуси і скільки їх у кожного клієнта». До цього пункту розподіл доводилося або тягнути в застосунок рядками, або будувати з `CASE` у власному SQL. Тепер це три різні речі, і кожна — одна функція Athena в тому самому запиті з групуванням:

- `width_bucket` дає номер кошика рівної ширини, куди потрапило число, і цей номер — ключ групування: рядки групуються за діапазонами, а інші агрегати (`count`, `sum`, ...) рахуються на кожен діапазон;
- `numeric_histogram` дає наближену гістограму чисел групи: кошики сама будує Athena, межі їх не задаються;
- `histogram` дає для групи словник «значення → скільки рядків його мають».

## Використання

**Кошики рівної ширини (`width_bucket`).** Аргумент `valueBuckets` на полі агрегації називає числову колонку, початок `low`, кінець `high` і кількість кошиків `count`; номер кошика читається з поля групи `buckets`:

```graphql
{
  ordersAggregate(valueBuckets: [{ field: AMOUNT, low: 0, high: 100, count: 4 }], order: [{ key: AMOUNT }]) {
    buckets { amount }
    count
  }
}
```

```sql
SELECT width_bucket(CAST("amount" AS double), 0, 100, 4) AS "kb_amount", count(*) AS "count" FROM "orders" GROUP BY width_bucket(CAST("amount" AS double), 0, 100, 4) ORDER BY width_bucket(CAST("amount" AS double), 0, 100, 4) ASC LIMIT 100
```

Номер кошика: 0 — менше за `low`, від 1 до `count` — між межами (кошик `k` — це `[low + (k-1)·w, low + k·w)`, `w = (high - low) / count`), `count + 1` — від `high` і вище (сама `high` вже там). Рядок без значення, а для `float` і `double` ще й зі значенням `NaN`, потрапляє в групу з `null` (див. нижче). `buckets { amount }` — це `Long`; `keys { amount }` для колонки в кошиках лишається `null`, бо ключ групи тут не значення колонки. `valueBuckets` складається з іншими ключами: у `GROUP BY` кошики стоять після `timeBuckets` ([AGG-03](AGG-03-percentiles-time-buckets-null-order.md)) і перед `groupBy`, у `order` кошик називається `{ key: AMOUNT }`, а `ROLLUP`, `CUBE` і `groupingSets` ([AGG-12](AGG-12-grouping-sets.md), [AGG-25](AGG-25-rolled-up-marks.md)) працюють з ним через похідну таблицю, як з будь-яким виразом у ключі.

**Гістограма чисел (`numeric_histogram`).** Поле `numericHistogram` має поле на кожну числову колонку, аргумент `buckets` (від 2 до `MaxBuckets`) обов'язковий, необов'язковий `weight` називає числову колонку ваг:

```graphql
{
  ordersAggregate(groupBy: [CUSTOMER]) {
    keys { customer }
    numericHistogram {
      amount(buckets: 5) { center weight }
      weighted: amount(buckets: 5, weight: QTY) { center weight }
    }
  }
}
```

```sql
SELECT "customer" AS "k_customer", CAST(numeric_histogram(5, CAST("amount" AS double)) AS JSON) AS "numerichistogram_amount_5", CAST(numeric_histogram(5, CAST("amount" AS double), CAST("qty" AS double)) AS JSON) AS "numerichistogram_amount_5_qty" FROM "orders" GROUP BY "customer" LIMIT 100
```

Відповідь — список `{ center weight }` від найменшого центру вгору: `center` — середнє значень кошика, `weight` — скільки значень у кошику (або сума їх ваг). Різні `buckets`, `weight` і `where` ([AGG-23](AGG-23-conditions-on-aggregate-fields.md)) на одній колонці — різні значення в одному запиті.

**Лічильник значень (`histogram`).** Поле `histogram` має поле на кожну колонку, до якої дозволені функції; `limit` (типово й щонайбільше `MaxCollected`) — скільки записів лишити:

```graphql
{
  ordersAggregate(groupBy: [CUSTOMER]) {
    keys { customer }
    histogram { status { key count } }
  }
}
```

```sql
SELECT "customer" AS "k_customer", CAST(map_from_entries(slice(array_sort(map_entries(histogram(CAST("status" AS varchar)))), 1, 100)) AS JSON) AS "histogram_status_100" FROM "orders" GROUP BY "customer" LIMIT 100
```

`key` — значення колонки як текст (`CAST(колонка AS varchar)`), `count` — скільки рядків групи його мають; записи йдуть за ключем як за текстом, побайтово.

**У C#-описі агрегата:**

```csharp
context.AthenaAggregate<Reading, SensorHistogram>("readings", g => g
    .KeyOfBuckets(s => s.Band, r => r.Pressure, 0, 100, 4)
    .Histogram(s => s.Statuses, r => r.Status)
    .NumericHistogram(s => s.Spread, 5, r => r.Pressure)
    .NumericHistogram(s => s.Weighted, 5, r => r.Pressure, r => r.Hits));
```

`KeyOfBuckets(ціль, колонка, low, high, count)` — ключ групування типу `long?`; `Histogram` — `Dictionary<string, long>` (ключ — значення колонки так, як Athena друкує його в JSON; перевірено на текстовій колонці); `NumericHistogram` — `Dictionary<double, double>` (`double?`, коли вага може бути не числом). Нечислова колонка в `KeyOfBuckets` і `NumericHistogram` — `ArgumentException` при побудові, `low >= high`, межа не число або менш як один кошик у `KeyOfBuckets` і менш як два кошики в `NumericHistogram` — `ArgumentOutOfRangeException`.

**Керування сервера.** У `Functions` ([AGG-21](AGG-21-aggregation-settings.md)) з'явилися прапорці `Histogram` і `NumericHistogram` та набір `Histograms` (обидва): `Functions = AthenaAggregateFunctions.Count | AthenaAggregateFunctions.Histogram` лишає в схемі лише лічильник значень. Нова межа `MaxBuckets` (типово 100, не менше 2, інакше `ArgumentException` при створенні схеми) обмежує і `count` у `valueBuckets`, і `buckets` у `numericHistogram`; перемикач `ValueBuckets = false` прибирає аргумент `valueBuckets`, поле `buckets` і типи до нього. Обидва — властивості `[UseAthenaAggregation<T>]` (`MaxBuckets = 20, ValueBuckets = false`) і `AthenaAggregationSettings`. `MaxCollected` обмежує `limit` у `histogram`, як і в `arrayAgg` та `mapAgg`.

## Особливості й обмеження

- **Що з трьох не дублює наявне.** `histogram` схожа на `mapAgg` ([AGG-24](AGG-24-map-aggregate.md)) і на групування за значенням з `count`, але не збігається ні з тим, ні з тим. `mapAgg` дає значення другої колонки для кожного ключа, а не кількість рядків; групування `groupBy: [CUSTOMER, STATUS]` з `count` дає ту саму кількість, та у вигляді рядка на пару, а не одного поля в рядку групи поруч з іншими агрегатами й без повторення ключів групи. Тому `histogram` зроблено, але не як заміну групуванню: словник будує Athena цілком, а `limit` лише обрізає відповідь, тож для колонки з багатьма значеннями, де потрібні найчастіші, правильніше групувати за значенням: `groupBy` по колонці, `order: [{ function: COUNT, direction: DESC }]` і `first` / `take` — це вже вміє AGG-02 і MIX-04. Найчастіших значень `histogram` не вибирає: вона дає перші за текстом.
- **`width_bucket`: що робить рушій.** Перевірено на Trino 435. Менше за `low` — 0; `high` і вище — `count + 1`; `null` — `null`; `-Infinity` — 0, `+Infinity` — `count + 1`; число з `NaN` рушій не приймає й валить увесь запит (`operand must not be NaN`), тому для `float` і `double` бібліотека пише `IF(is_nan(...), NULL, ...)`, і такий рядок потрапляє в групу без значення: це та сама група, що й рядки з `null`. Рівні межі рушій теж не приймає, а `low > high` нумерує кошики в зворотному порядку; бібліотека вимагає `low < high` (це правило бібліотеки, а не рушія), тому запит із рівними або перевернутими межами — помилка до звернення до Athena; скінченні межі в GraphQL гарантує сам `Float`, який не має ні `NaN`, ні нескінченності (число `1e999` схема відхиляє), а в C#-описі скінченність меж перевіряє `KeyOfBuckets`. `count` менше за 1 рушій відхиляє; більший за `MaxBuckets` (типово 100) бібліотека відхиляє сама, хоч рушій приймає і значення в мільярд.
- **`width_bucket`: похибка подвійної точності лишається.** Номер рахує рушій діленням дробових чисел: значення 0.29 на проміжку `[0, 1)` зі 100 кошиками потрапляє в кошик 29, а не 30 (перевірено на Trino 435). Бібліотека цього не виправляє; для точних меж беріть цілі межі й цілі значення.
- **Точність: приведення до `double`.** `width_bucket` має одну форму для `double`, тож цілі, десяткові й `bigint` колонки приводяться до `double` і дають точний кошик (`bigint` 16777217 потрапляє в кошик 2 проміжку `[16777216, 16777226)` на 10 кошиків, а не в кошик 1; перевірено на Trino 435). `numeric_histogram`, навпаки, для цілого або десяткового аргументу бере форму для `real`, яка тримає лише 7 цифр (`16777217` стає `1.6777216E7`, десяткове втрачає цифри; так само, як для `corr` у [AGG-13](AGG-13-statistical-aggregates.md)); тому бібліотека пише `CAST(колонка AS double)` для значення й ваги, і центр кошика для `bigint` 16777217 і десяткового 12345678.12 — точні (перевірено на Trino 435). Цілі більші за 2^53 у `double` не вміщаються точно.
- **`numeric_histogram`: що не потрапляє.** Рядок з `null` у значенні або у вазі пропускається (рядок без ваги не входить у гістограму з вагою, але входить у гістограму без неї). Значення `NaN` і `±Infinity` у колонці `float` і `double` бібліотека викидає сама: `IF(is_finite(...), ...)`, бо рушій друкує їх серед ключів, а ключем `Float` і JSON вони бути не можуть (перевірено на Trino 435). Група без жодного значення дає `null`, а не порожній список. Від'ємну або нульову вагу рушій приймає мовчки, бібліотека її теж не відхиляє. Вага `NaN` рушій друкує рядком `"NaN"`: поле поводиться, як будь-яке `double` з не-числом, за `AthenaOptions.NonFiniteNumberHandling` ([BUG-07](BUG-07-nan-and-infinity.md)): типово `Error` — поле падає з `ATHENA_INVALID_VALUE`, а з ним і запит; `UseNull` дає `weight: null` (обидва режими перевірено на Trino 435).
- **`numeric_histogram` наближена.** Коли кошиків не менше, ніж різних значень, центри — самі значення, а `weight` — їх кількість або сума ваг; коли значень більше, рушій зливає найближчі центри, і сума ваг лишається тією самою (перевірено на Trino 435). Точні межі кошиків і точний розподіл дає лише `width_bucket`.
- **Порядок записів.** JSON-текст карти в Athena впорядкований за ключами як за текстом (`"1.0E-7"`, `"10.5"`, `"100.0"`, `"2.5"`), тому бібліотека читає карту й сортує центри за числовим значенням (перевірено тестом з відповіддю, у якій ключі йдуть за текстом; ключі на кшталт `1.0E-7` читаються як числа). У C#-описі словник приходить так, як його зібрано, без сортування.
- **`histogram`: ключі — текст.** Колонка приводиться до `varchar`: дата дає `2024-01-01`, булева — `true` / `false`, `double` 1.5 — `1.5E0`, ціле — його запис (перевірено на Trino 435). Рядок з `null` у колонці не рахується (рядок без нотатки лишається в `count` групи, але не в `histogram { note }`, а своє значення в інших колонках лишає); група без жодного значення дає `null`. Записи: перші `limit` у порядку тексту ключа (`array_sort` над `map_entries` і `slice`, як у `mapAgg`).
- **Ключ-кошик у групі.** Колонка не може бути одночасно в `groupBy` і в `valueBuckets`, а `valueBuckets` не називає одну колонку двічі: це помилка до звернення до Athena. Кошики входять у `MaxGroupKeys` ([AGG-21](AGG-21-aggregation-settings.md)); запит з `valueBuckets` без `groupBy` не додає типових ключів `DefaultGroupBy`, як і запит з `timeBuckets`. Сторінки груп ([MIX-04](MIX-04-aggregate-cursor-paging.md)) впорядковані й за кошиком: курсор тримає номер кошика як число, група без значення йде останньою (перевірено на Trino 435: сім груп сторінками по три без повторів).
- **Типи й межі.** `valueBuckets` приймає лише числові колонки, які можуть бути ключами групи; їх enum — `{Сутність}BucketField` (або `{Сутність}Field`, коли ключами можуть бути всі колонки). `numericHistogram` бере числові колонки і числовий `weight`; для текстових полів його немає. `limit` поза `[1, MaxCollected]`, `buckets` поза `[2, MaxBuckets]` і `count` поза `[1, MaxBuckets]` — помилка до звернення до Athena.
- **Права й маски.** Колонка поля, колонка ваги й колонка в кошиках проходять `IAthenaColumnAuthorizer` ([SEC-04](SEC-04-column-authorization.md)): поле і вага — як `Aggregate`, кошик — як `Group`; заборонена колонка — `ATHENA_COLUMN_FORBIDDEN` до звернення до Athena. Маска користувача ([SEC-10](SEC-10-column-masking.md)) діє на всі: у кошики, гістограму й лічильник потрапляє те, що користувач бачить.
- **Нове в схемі.** Кожна сутність отримує в полі агрегації поле групи `histogram` (тип `{Сутність}HistogramFields` і запис `{Сутність}HistogramEntry`), поле `numericHistogram` (`{Сутність}NumericHistogramFields` і `{Сутність}NumericHistogramEntry`, якщо в неї є числові колонки), а якщо є числова колонка, яка може бути ключем, ще й аргумент `valueBuckets` (`{Сутність}ValueBucketInput`) і поле групи `buckets` (`{Сутність}AggregateBuckets`). Їх можна прибрати прапорцями `Functions` і перемикачем `ValueBuckets`. Агрегати зв'язаних рядків ([MIX-03](MIX-03-relation-aggregates.md)) мають ті самі поля. Enum `AthenaAggregateFunction` отримав значення `Histogram` і `NumericHistogram` (у C#), але в схемі GraphQL його значень `HISTOGRAM` і `NUMERIC_HISTOGRAM` немає: словник нічим порівнювати й сортувати, тож `having` і `order` їх не називають. Числове значення `AthenaAggregateFunctions.All` змінилося з 268435455 на 1073741823: код, що зберіг це число, а не ім'я, треба оновити. Нові назви функцій (`histogram`, `numeric_histogram`, `width_bucket`) додано до `AthenaSqlSources.BuiltInFunctions`: це функції, які бібліотека пише в запити сама й які дозволені завжди.
- **Однакова назва типу.** Два поля агрегації з однією `Name` мусять збігатися в `MaxBuckets` і в наборі колонок для кошиків, інакше схема не будується (`allow different things`, як для інших налаштувань AGG-21).
- **TYPE-17.** Словники `Dictionary<double, double>` і `Dictionary<string, long>` читаються як JSON, а не як колонки типу `map` сутності; пункт про `map` з нерядковими ключами в колонці сутності (TYPE-17) цим не закрито й не торкнуто.
- **Не зроблено.** Форму `width_bucket(x, bins)` з масивом довільних меж; розподіл за іменованими діапазонами; найчастіші значення в `histogram` (вибір за кількістю, а не за текстом ключа); умова за значенням гістограми в `having`; поле зв'язаного рядка (MIX-10) на групі, де ключ зв'язку взято в кошики, не перевірялось. Не перевірено на живій Athena: документація Athena engine version 3 каже, що функції рушія засновані на Trino, а наявність саме цих трьох функцій і їх поведінку на межах у версії Trino живої Athena тут не перевірено.
- Перевірено 41 модульним тестом (`HistogramAggregateTests`: точний SQL усіх трьох функцій і їх комбінацій з іншими ключами, `ROLLUP` через похідну таблицю, набори групування, перевірки меж і кількості, межі, які ще дозволені, схема і enum, прапорці, набори й значення `All`, перемикачі сервера, права, маски, сторінки груп, опис у C#, агрегат зв'язаних рядків, вага `NaN` за `NonFiniteNumberHandling`, перелік власних функцій, одна назва типу з різними налаштуваннями) і 20 тестами на Trino 435 (`HistogramAggregateTrinoTests`: кошики нижче, всередині й вище проміжку з точними межами, `null`, `NaN` і `±Infinity` для `double` і `real`, десяткова, `real` і `bigint` колонки, похибка 0.29, `ROLLUP`, сторінки по кошиках, гістограма з вагою, без неї й з умовою, `null` значення й ваги, точність `bigint` і десяткового, не скінченні значення, порожня група, вага `NaN` у двох режимах, лічильник для тексту, цілого, дати, булевого й `double`, `limit`, умова поля, опис у C#). Тести впіймали всі 62 навмисні поломки ключових правил (текст SQL трьох функцій, приведення до `double`, захист від `NaN` і не скінченних значень, порядок меж, `limit`, `buckets` і `count` та їх межі, прапорці й значення enum, ключі й їх порядок, псевдоніми, тип і порожність ключа-кошика в курсорі, сортування записів, права на вагу, перевірки в C#-описі, перелік власних функцій). Перший прогін із 63 поломок пропустив дві: перевірка скінченності меж у GraphQL виявилась недосяжною (`Float` не має нескінченності), тому її прибрано з коду, а порожність ключа-кошика при курсорі з явним `order` не мала тесту, і тест додано.

## Пов'язані пункти

- [AGG-01](AGG-01-aggregations.md) — Агрегації
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-03](AGG-03-percentiles-time-buckets-null-order.md) — Кошики часу (`timeBuckets`): так само ключ групування — вираз від колонки
- [AGG-08](AGG-08-collecting-aggregates.md) — Збираючі агрегати: `MaxCollected` і `limit`
- [AGG-12](AGG-12-grouping-sets.md) — Набори групування: кошик може бути членом набору
- [AGG-13](AGG-13-statistical-aggregates.md) — Статистичні агрегати: приведення до `double`, ті самі правила для не-числа
- [AGG-21](AGG-21-aggregation-settings.md) — Що сервер дозволяє в агрегації з GraphQL
- [AGG-23](AGG-23-conditions-on-aggregate-fields.md) — Умова клієнта на полі функції агрегації
- [AGG-24](AGG-24-map-aggregate.md) — `map_agg` з GraphQL: поле `histogram` будується так само
- [MIX-04](MIX-04-aggregate-cursor-paging.md) — Сторінки груп агрегації з курсорами

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
