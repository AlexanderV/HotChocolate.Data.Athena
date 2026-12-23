# API-07. Звірка сутностей із таблицями під час старту

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — у налаштуваннях |

## Призначення

Клас сутності описує таблицю з пам'яті розробника: імена колонок, типи, які колонки є партиціями. Якщо таблицю змінили або клас написано з помилкою, про це каже лише запит клієнта — помилкою Athena, значенням, що не вмістилося в `int`, або повним скануванням, бо на ключі партиції немає `[AthenaPartition]`. Звірка читає означення таблиць із каталогу (`GetTableMetadata`, нічого не сканує) під час старту хоста й порівнює їх із сутностями.

| Що перевіряється | Знахідка |
| --- | --- |
| колонки | властивість відображено на колонку, якої в таблиці немає |
| типи | тип властивості не відповідає типу колонки; `int` над `bigint`, `float` над `double`, `decimal` над `decimal(29+)` |
| ключі партицій | ключ партиції відображено без `[AthenaPartition]`; жодного ключа не відображено; `[AthenaPartition]` стоїть на звичайній колонці |
| формат таблиці | таблицю читають з `asOf` / `asOfVersion`, а вона не Iceberg; колонка має `Transform` ([COST-09](COST-09-iceberg-hidden-partitioning.md)), а таблиця не Iceberg |

## Використання

Бібліотека не знає наперед, з якої таблиці читається сутність: ім'я таблиці передає резолвер. Тому пари «сутність — таблиця» реєструються окремо. Типово звірка вимкнена.

```csharp
builder.Services
    .AddAthenaGateway(o =>
    {
        o.Database = "zoo_db";
        o.TableCheck.Mode = AthenaStartupCheckMode.Fail;   // Off | Warn | Fail
    })
    .AddAthenaTableCheck<Event>("events")
    .AddAthenaTableCheck<Order>(new AthenaTable("orders", "sales"))
    .AddAthenaTableCheck<Snapshot>("lake.snapshots", timeTravel: true);
```

У режимі `Warn` кожна знахідка — попередження в журналі (категорія `HotChocolate.Data.Athena.AthenaStartupCheck`). У режимі `Fail` хост не стартує:

```text
InvalidOperationException: The Athena table check failed:
The table `zoo_db.events` has no column `user_name` that `Event.UserName` is mapped to.
`Event.Count` (Int32) does not fit the column `count` of `zoo_db.events` (bigint): values beyond 32 bits do not fit.
`day` is a partition key of `zoo_db.events`, but `Event.Day` has no [AthenaPartition]: a filter by it does not count as a partition filter.
```

Ту саму звірку можна викликати самому: `AthenaTableChecker.CheckAsync()` повертає перелік знахідок.

## Особливості й обмеження

- Потрібен дозвіл IAM `athena:GetTableMetadata` (і доступ до каталогу Glue). Таблиця, яку не вдалося прочитати, — теж знахідка.
- Каталог береться з таблиці, далі з `AthenaOptions.Catalog`, далі `AwsDataCatalog`; база — з таблиці або з `AthenaOptions.Database`. Таблиця без бази — знахідка.
- Типи порівнюються за групами: текст (`string`, `varchar`, `char`), цілі, дробові, `decimal`, `boolean`, `date`, `timestamp`, `time`, двійкові, складені (`array`, `map`, `struct`, `row`), `json`, `uuid`. Тип, якого звірка не знає, знахідкою не є. Допустимі відповідності:

  | Властивість | Колонка |
  | --- | --- |
  | `string` | текст, `json`, `uuid` |
  | `byte`, `short`, `int`, `long` | ціле не ширше за властивість |
  | `float`, `double` | дробове або ціле; `float` над `double` — знахідка |
  | `decimal`, `AthenaDecimal` | `decimal` або ціле; `decimal` над точністю понад 28 — знахідка |
  | `bool` | `boolean` |
  | `DateTime` | `timestamp`, `date` |
  | `DateTimeOffset` | `timestamp` |
  | `DateOnly` / `TimeOnly` | `date` / `time` |
  | `Guid` | `uuid`, текст |
  | enum | текст, а з `[AthenaEnum(AthenaEnumStorage.Number)]` — ціле |
  | `byte[]` | двійкове |
  | колекція, словник, клас | складене або `json` |

  Колонка з `[AthenaConverter]` ([TYPE-05](TYPE-05-value-converters.md)) звіряється за типом, який зберігає конвертер, а не за типом властивості. Якщо колонку читає щось, чого бібліотека не бачить, порівняння типів вимикає `TableCheck.CheckTypes = false`.
- Поля всередині `struct` / `row` і типи елементів масивів не звіряються — лише тип колонки верхнього рівня.
- Обчислювані властивості (`[AthenaExpression]`), дати партицій із форматом чи частинами ([COST-08](COST-08-partition-date-formats.md)) і `[AthenaIgnore]` не звіряються. Колонки таблиці, яких немає в сутності, знахідкою не є.
- Ознакою Iceberg вважається параметр таблиці `table_type = ICEBERG`. Для такої таблиці `[AthenaPartition]` не звіряється з ключами партицій: її партиції в каталозі ключами не значаться.
- Аргумент `timeTravel` каже лише, що таблицю читають у минулому; чи ввімкнено `asOf` на полі, звірка не знає.
- Звірка одноразова й працює як `IHostedService` — лише там, де є хост; старт чекає на її завершення.
- На живій Athena не перевірено: вигляд типів у відповіді `GetTableMetadata` і параметр `table_type` узято з документації AWS. Логіку перевірено на підставному клієнті.

## Пов'язані пункти

- [API-06](API-06-workgroup-check-at-startup.md) — Перевірка workgroup під час старту
- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиції
- [BUG-02](BUG-02-large-decimals.md) — Великі `decimal`
- [BUG-08](BUG-08-enum-storage.md) — Зберігання enum
- [HC-02](HC-02-schema-without-code.md) — `AddAthenaEntity<T>` реєструє пару «сутність — таблиця» для цієї перевірки сам
- [TEN-05](TEN-05-table-sets.md) — Безпечний вибір таблиці: набір таблиць із білим списком
- [SRC-15](SRC-15-try-cast-columns.md) — Безпечне приведення брудних даних: колонка `TryCast` не перевіряється
- [SRC-16](SRC-16-iceberg-metadata-tables.md) — Таблиці метаданих Iceberg як поля
- [TYPE-09](TYPE-09-column-naming-policy.md) — Політика іменування колонок: перевірка шукає колонки за нею
- [HC-10](HC-10-untyped-rows.md) — Опис таблиці з каталогу (`IAthenaTableCatalog`) для рядків без класу
- [TYPE-12](TYPE-12-interval-timespan.md) — Звірка колонки `interval day to second` з `TimeSpan`
- [TYPE-13](TYPE-13-ipaddress.md) — `IPAddress` очікує колонку `ipaddress`; для тексту підказка про `TryCast` і `AthenaIpAddressTextConverter`; властивість `string` над `ipaddress` проходить

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
