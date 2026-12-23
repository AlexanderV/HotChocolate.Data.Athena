# COST-17. Оцінка вартості в грошах і джерело результату

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано; на живому рахунку Athena не звірено |
| Хто керує | сервер — `PricePerTerabyte`, `PriceCurrency`, `MinBilledBytesPerQuery` у `AthenaOptions`; клієнт бачить результат у `extensions` |

## Призначення

`extensions.athena` показував байти й час, але не гроші, і не казав, який із запитів запиту GraphQL скільки коштував та чи взагалі ходив до Athena. З ціною за терабайт відповідь називає орієнтовну вартість запиту й кожного поля, а для кожного запиту — звідки взято результат: з Athena, з повторного використання результату чи з пам'яті шлюзу.

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.IncludeStatisticsInExtensions = true;
    o.PricePerTerabyte = 5m;       // ціна вашого регіону й угоди; шлюз своєї не має
    o.PriceCurrency = "USD";
});
builder.Services.AddGraphQL().AddAthenaStatistics();
```

```json
"extensions": { "athena": {
  "queries": 2, "dataScannedInBytes": 1099511627776,
  "queryDetails": [
    { "path": "orders",   "source": "athena", "queryExecutionId": "q-1", "scannedBytes": 1099511627776, "billedBytes": 1099511627776, "cost": 5 },
    { "path": "products", "source": "cache",  "scannedBytes": 0, "ageSeconds": 42, "billedBytes": 0, "cost": 0 }
  ],
  "cost": { "currency": "USD", "billedBytes": 1099511627776, "estimated": 5 }
} }
```

Без `PricePerTerabyte` блок `cost` і ключі `billedBytes` та `cost` у `queryDetails` відсутні; `queryDetails` лишається.

## Особливості й обмеження

- **Вимкнено, доки не задано ціну.** `PricePerTerabyte` порожній за замовчуванням: ціна залежить від регіону й угоди акаунта, тому шлюз не вгадує її. Сама відповідь іде в `extensions` лише з `IncludeStatisticsInExtensions` і `AddAthenaStatistics()`.
- **Правило оцінки.** Байти, що просканував запит, округлено вгору до цілого мегабайта (1 048 576 байтів), але не менше `MinBilledBytesPerQuery` (за замовчуванням 10 МБ, як мінімум Athena за запит); ціна — це байти ÷ терабайт (1 099 511 627 776 байтів) × ціна. `MinBilledBytesPerQuery = 0` знімає мінімум.
- **Джерело (`source`):**
  - `athena` — запит ішов в Athena, платний;
  - `reused` — Athena віддала результат попереднього запиту ([API-02](API-02-idempotent-start-and-result-reuse.md)): сканування й вартість нульові;
  - `cache` — результат із пам'яті шлюзу ([PERF-02](PERF-02-single-flight-and-cache.md)): запит до Athena не ходив, `ageSeconds` — скільки результат лежить у кеші; `stale: true` — результат старший за `CacheDuration` і віддано його у вікні протермінованого результату ([PERF-12](PERF-12-stale-while-revalidate.md)).
  Вік результату, який повторно використала сама Athena, API не повідомляє, тож для `reused` його немає.
- **Розбивка за полями.** `path` — шлях поля у відповіді (псевдонім, якщо він є: `small`, `orders`), у вкладених полях через крапку. Поле, що запустило кілька запитів (розбитий довгий `WhereIn`, сторінка й лічильник), має запис на кожен. `queryExecutionId` збігається з `queryExecutionIds` блока.
- **Це оцінка, не рахунок.** Не враховано знижки, зарезервовану ємність (DPU), вартість S3, Glue й міжрегіонального трафіку, а також запити, що не пройшли до статистики. Рахунок акаунта — єдине джерело істини.
- Шляхи полів і ідентифікатори запитів не секретні, але показують, які поля які запити запускали: ті самі міркування, що для решти `extensions` ([SEC-14](SEC-14-client-error-policy.md)); вмикає це сервер.
- **Не перевірено на живій Athena:** що правило округлення й мінімум збігаються з рахунком акаунта (зокрема визначення терабайта: у тесті 2^40 байтів) і що Athena не рахує мінімум для запитів, які сканували 0 байтів.

## Пов'язані пункти

- [OBS-01](OBS-01-statistics-and-logging.md) — Статистика запиту й журналювання
- [API-19](API-19-full-statistics.md) — Повна статистика запиту
- [COST-13](COST-13-scan-budget-reservation.md) — Резервування бюджету для паралельних запитів
- [OBS-12](OBS-12-statistics-on-demand.md) — Оцінка вартості показується за тим самим правилом
- [OBS-08](OBS-08-slow-query-log.md) — `ExpensiveThresholdPrice` рахується за тією самою формулою ціни

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
