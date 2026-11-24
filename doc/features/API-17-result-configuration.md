# API-17. Налаштування збереження результатів: шифрування, власник бакета, ACL

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — налаштування `AthenaOptions` |

## Призначення

Athena кладе результат кожного запиту в S3. Окрім місця (`OutputLocation`), запит може сказати, як результат шифрувати, який обліковий запис має володіти бакетом і чи отримує власник бакета повний доступ до об'єктів. Усе це шлюз додає до `ResultConfiguration` кожного запиту, тож його не доводиться нести в налаштуваннях workgroup.

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.OutputLocation = "s3://my-athena-results/";
    o.ResultEncryption = AthenaResultEncryption.SseKms;          // None (типово), SseS3, SseKms, CseKms
    o.ResultKmsKey = "arn:aws:kms:eu-west-1:111122223333:key/…";  // обов'язковий для SseKms і CseKms
    o.ResultExpectedBucketOwner = "111122223333";                 // Athena відмовить, якщо бакет іншого облікового запису
    o.ResultBucketOwnerFullControl = true;                        // BUCKET_OWNER_FULL_CONTROL
});
```

Рівня GraphQL немає: це налаштування розгортання, клієнт на нього не впливає.

## Особливості й обмеження

- Типово нічого не надсилається: поведінка та сама, що й була. Без `OutputLocation` налаштування все одно йдуть у запит (місце може задавати workgroup).
- Діє на кожен запит шлюзу, зокрема запущений у фоні ([API-10](API-10-long-running-queries.md)).
- **Перевірка під час старту хоста** ([DX-01](DX-01-options-validation.md)): `SseKms` і `CseKms` без `ResultKmsKey`, ключ при `None` чи `SseS3`, власник бакета не з 12 цифр — хост не стартує.
- Workgroup, що примусово задає свою конфігурацію результатів, перекриває ці значення; шлюз цього не перевіряє (`WorkGroupCheck` порівнює лише `OutputLocation`, [API-06](API-06-workgroup-check-at-startup.md)).
- **Requester pays у пункті не реалізовано:** це параметр workgroup (`RequesterPaysEnabled`), а не запиту, тож у `ResultConfiguration` його немає. Вмикається налаштуванням workgroup.
- Лише глобально: на сутність, поле чи принципала значення не міняється; одному workgroup відповідає один набір, різним полям із різними бакетами підходять різні workgroup ([API-14](API-14-workgroup-per-query.md)).
- **Не перевірено на живій Athena:** що саме відповідає Athena на невідповідний `ExpectedBucketOwner`; дозволи ролі на KMS-ключ. Перевірено лише, що запит `StartQueryExecution` містить очікувану `ResultConfiguration`. Trino таких параметрів не має.

## Пов'язані пункти

- [API-06](API-06-workgroup-check-at-startup.md) — Перевірка workgroup під час старту
- [API-14](API-14-workgroup-per-query.md) — Workgroup, каталог і база на рівні запиту
- [DX-01](DX-01-options-validation.md) — Перевірка налаштувань під час старту
- [API-13](API-13-result-from-s3.md) — Читання результату з S3 (`ExpectedBucketOwner` іде й у `GetObject`)
- [TEN-03](TEN-03-output-location-per-principal.md) — Місце результатів на орендаря чи користувача

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
