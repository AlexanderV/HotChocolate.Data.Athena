# API-13. Читання результату з S3 замість `GetQueryResults`

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано; на живій Athena й S3 не перевірено |
| Хто керує | сервер — `AthenaOptions.ResultReader`, на рівні сутності й поля `AthenaSettings.ResultReader` |

## Призначення

`GetQueryResults` віддає до 1000 рядків за виклик, а кожен виклик Athena може обмежити за частотою. Результат на мільйон рядків — це тисяча послідовних викликів. Athena однак пише результат у S3 одним CSV-файлом: `ResultReader = S3` читає цей файл одним потоком і розбирає його сам. Те саме розрізнення `NULL` і порожнього рядка, яке дають сторінки, зберігається ([TYPE-10](../checklist.md)).

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.OutputLocation = "s3://my-athena-results/";
    o.ResultReader = AthenaResultReader.S3;   // для всіх полів
});

// або лише для великого поля
[AthenaSettings(ResultReader = AthenaResultReader.S3)]
public IExecutable<Event> GetEventExport(IResolverContext context) => context.AthenaQuery<Event>("events");
```

Клієнт S3 береться з DI (`IAmazonS3`); якщо його не зареєстровано, створюється `new AmazonS3Client()` з типовими обліковими даними й регіоном. Його створюють при першому читанні з S3, тож вузол, який з S3 не читає, ніякого налаштування S3 не потребує.

Для принципалів ([TEN-01](TEN-01-client-per-principal.md)) клієнт S3 дає окрема фабрика:

```csharp
builder.Services.AddAthenaS3ClientFactory((principal, sp) => CreateS3ClientFor(principal));
```

Потрібне право `s3:GetObject` на бакет результатів (і `kms:Decrypt` для `SSE_KMS`).

## Особливості й обмеження

- **Лише сервер.** Спосіб читання не міняє відповіді клієнтові, тому параметра в запиті GraphQL немає. Керують ним глобальні опції, сутність і поле (`[AthenaSettings(ResultReader = ...)]`, `AthenaSettings.ResultReader`), а один оператор може перевизначити `AthenaStatement.ResultReader`. За замовчуванням `Api`: поведінка, як була.
- **Коли файл не читається, рядки беруться зі сторінок, без помилки:**
  - оператор не є запитом (`StatementType` не `DML`: `SHOW`, `DESCRIBE`), бо їх результат не CSV;
  - у `OutputLocation` немає шляху до `.csv`;
  - `ResultEncryption = CseKms`: файл зашифровано на боці Athena, без ключа його не розібрати;
  - S3 відмовив (немає прав, файл видалено) або файл пошкоджено: у журнал іде попередження, запит не повторюється, бо вже виконаний і оплачений.
  
  Скасування (`OperationCanceledException`) на сторінки не переходить.
- **Принципал.** Якщо в принципала є свій клієнт Athena (`AddAthenaClientFactory`), а клієнта S3 немає (`AddAthenaS3ClientFactory`), його результат читається зі сторінок: клієнт S3 шлюзу обійшов би права принципала. Без фабрики клієнтів Athena принципали ділять клієнта S3 шлюзу, як і клієнта Athena.
- **Межі ті самі:** `MaxResultBytes` ([COST-16](COST-16-result-size-limit.md)) рахується за значеннями так само; читання зупиняється, щойно ліміт перейдено, решту файлу не завантажують. Назви колонок беруться з першого рядка файлу.
- Сторінки збереженого результату ([API-04](API-04-stored-result-paging.md)), запит у фоні ([API-10](API-10-long-running-queries.md)) і потокове читання ([API-11](API-11-streaming-results.md)) читають зі сторінок завжди: їхні курсори — токени `GetQueryResults`. Читання файла з потоком для `StreamAsync` — окрема робота.
- Файл читається в пам'ять повністю (в межах `MaxResultBytes`), а не по рядку: різниця з `GetQueryResults` лише в кількості викликів.
- `ExpectedBucketOwner` ([API-17](API-17-result-configuration.md)) передається і в `GetObject`.
- **Не перевірено на живій Athena й S3:**
  - що `NULL` справді записано порожнім полем без лапок, а порожній рядок як `""` (так сказано в описі [TYPE-10](../checklist.md), у тестах файли складено за цим правилом);
  - що текст значень у файлі збігається з тим, що віддає `GetQueryResults` (дати, десяткові, масиви, мапи);
  - що `OutputLocation` повторно використаного результату вказує на файл, який ще є;
  - що запити з відкритим кешем результатів і `.metadata` поруч файла не заважають.
  
  Trino цього не перевіряє: у ньому немає S3-файлів результату.

## Пов'язані пункти

- [API-04](API-04-stored-result-paging.md) — Сторінки збереженого результату
- [API-11](API-11-streaming-results.md) — Потокове читання результату
- [API-17](API-17-result-configuration.md) — Шифрування й власник бакета результатів
- [COST-16](COST-16-result-size-limit.md) — Межа обсягу результату
- [TYPE-10](../checklist.md) — `NULL` і порожній рядок у CSV
- [API-18](API-18-column-types.md) — Типи колонок результату (з файлу S3 їх немає)

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
