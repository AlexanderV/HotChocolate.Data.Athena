# DX-06. Прив'язка до конфігурації

| | |
| --- | --- |
| Область | Конфігурація, сумісність, DX |
| Стан | реалізовано; нічого не змінюється для тих, хто викликає `AddAthenaGateway(o => …)` |
| Хто керує | сервер — розробник і той, хто розгортає: `appsettings.json`, змінні середовища, користувацькі секрети чи будь-який інший провайдер конфігурації; клієнта не стосується |

## Призначення

Параметри шлюзу вже можна було читати з конфігурації окремим рядком (`services.Configure<AthenaOptions>(section)`), але це не було частиною API, і нікому не було відомо, що саме з `AthenaOptions` так читається. `AddAthenaGateway(configuration.GetSection("Athena"))` дає один виклик, який читає секцію, залишає чинними перевірку параметрів під час старту ([DX-01](DX-01-options-validation.md)) і дає змогу підправити прочитане кодом. Стандартне зв'язування .NET мовчить про те, що не вміє: ключ із помилкою (`Athena:MaxRetrys`) не діє, а значення, яке не перетворюється на потрібний тип, у словнику й списку просто зникає. Для шлюзу, чия мета — не пускати запити, що коштують гроші, мовчазна втрата межі гірша за помилку, тому нова перевірка типово зупиняє старт і називає всі знахідки одразу.

## Використання

```csharp
builder.Services.AddAthenaGateway(builder.Configuration.GetSection("Athena"));
```

З кодом після секції:

```csharp
builder.Services.AddAthenaGateway(
    builder.Configuration.GetSection("Athena"),
    o =>
    {
        o.MaxQueuedQueries = null;                       // межу, що в секції лише змінюється, з коду можна зняти
        o.NondeterministicFunctions.Remove("shuffle");   // зі списку-за-замовчуванням секція лише додає
    });
```

Секція береться з будь-якого провайдера: `appsettings.json`, `appsettings.Production.json`, змінні середовища, `dotnet user-secrets`, сховище секретів. Змінна середовища називається за правилами .NET: `:` замінюється на `__`, регістр байдужий, крапка в ключі лишається крапкою:

```
Athena__MaxRetries=5
Athena__Fields__Query.orders__MaxLimit=50
Athena__PreviousCursorSigningKeys__0=bm92aWogcGVyZXNoaXlub2sga2x5dWNo
```

### Порядок

Налаштування накладаються в порядку реєстрації, і останнє слово за останнім:

1. значення за замовчуванням у `AthenaOptions`;
2. усе, що зареєстровано до виклику: `services.Configure<AthenaOptions>(…)`, інший `AddAthenaGateway(o => …)`;
3. секція конфігурації;
4. параметр `configure` цього ж виклику;
5. усе, що зареєстровано після виклику: `services.Configure<AthenaOptions>(…)`, `ConfigureAthenaEntity<T>`, `ConfigureAthenaField`.

Словники шарів [API-20](API-20-settings-layers.md) (`Entities`, `Fields`, `Operations`) зливаються, а не замінюються: ключ із секції дописує властивості шару, який уже створено кодом, і лишає ті, яких секція не називає. Те саме з боку коду: `ConfigureAthenaField` і `ConfigureAthenaEntity<T>` після секції доповнюють шар секції. Присвоєння `o.Fields["Query.orders"] = new AthenaSettings { … }` після секції замінює шар цілком, і з секції в ньому нічого не лишається.

Не реєструйте секцію двічі (`Configure<AthenaOptions>(section)` разом з `AddAthenaGateway(section)`): кожне зв'язування дописує елементи списків і множин ще раз.

## Повний приклад `appsettings.json`

Це довідник форматів, а не рекомендація: значення підібрано, щоб вони відрізнялися від типових і щоб увесь набір проходив перевірку DX-01. Тест `ConfigurationFormatTests` завантажує саме цей блок, прив'язує його, звіряє значення й перевіряє, що в ньому названо кожну властивість кожного типу параметрів.

```json
{
  "Athena": {
    // Куди й як шлюз ходить в Athena
    "Database": "zoo_db",
    "Catalog": "AwsDataCatalog",
    "WorkGroup": "primary",
    "OutputLocation": "s3://my-athena-results/",
    "PrincipalOutputLocation": "s3://my-athena-results/{principal}/",
    "ResultEncryption": "SseKms",
    "ResultKmsKey": "alias/athena-results",
    "ResultExpectedBucketOwner": "123456789012",
    "ResultBucketOwnerFullControl": true,
    "ResultReader": "S3",
    "Priority": "INTERACTIVE",
    "PriorityClasses": {
      "INTERACTIVE": { "Rank": 1, "WorkGroup": "interactive" },
      "REPORT": { "Rank": 10, "WorkGroup": "reports", "MaxConcurrentQueries": 15, "ClientSelectable": true }
    },

    // Перевірки під час старту
    "WorkGroupCheck": {
      "Mode": "Warn",
      "RequiredEngineVersion": 3,
      "RequireBytesScannedCutoff": false,
      "MaxBytesScannedCutoff": 107374182400,
      "RequireEnforcedConfiguration": true,
      "AdditionalWorkGroups": [ "interactive", "reports" ]
    },
    "TableCheck": { "Mode": "Fail", "CheckTypes": false },
    "SettingsCheck": { "Mode": "Fail" },
    "SqlSources": {
      "RestrictTables": false,
      "AllowedTables": [ "zoo_db.species" ],
      "AllowedFunctions": [ "my_udf" ],
      "DeniedFunctions": [ "sleep" ]
    },

    // Рядки, сторінки й аргументи клієнта
    "DefaultLimit": 150,
    "MaxLimit": 2000,
    "TakeOverLimit": "Refuse",
    "MaxOffset": 5000,
    "SkipOverLimit": "Clamp",
    "SortIgnoreCase": false,
    "MaxTotalCount": 100000,
    "MaxQueryLength": 200000,
    "StoredResultMaxRows": 5000,
    "StoredResultLifetime": "00:30:00",
    "DefaultOrder": "Created DESC, Id",
    "ForcedOrder": "Id",
    "NegationMatchesNull": true,
    "JoinRelations": false,
    "BatchByKey": false,
    "ConsistentRead": true,
    "SnapshotCursors": true,
    "SnapshotCache": true,
    "TotalCountWithPage": true,
    "DeferTotalCount": false,
    "DefaultFilters": false,
    "RequirePartitionFilter": false,
    "RequireAllPartitionFilters": true,
    "RequireBoundedPartitionRanges": true,
    "Arguments": {
      "AllowSkip": true,
      "AllowTake": true,
      "AllowDistinct": false,
      "AllowAsOf": true,
      "AllowAsOfVersion": false,
      "AllowSample": true,
      "AllowSampleMethod": true,
      "AllowedSampleMethods": "Bernoulli",
      "AllowFullScan": false,
      "AllowMaxAge": true,
      "DefaultDistinct": false,
      "DefaultSample": 10.5,
      "DefaultSampleMethod": "System",
      "MinSample": 1,
      "MaxSample": 50,
      "MinAsOf": "2024-01-01T00:00:00Z",
      "MaxAsOfAge": "30.00:00:00",
      "MinMaxAge": "00:01:00",
      "DefaultMaxAge": "00:10:00"
    },
    "FilterOperators": { "matches": false, "icontains": false },
    "FilterLimits": {
      "MaxPredicates": 50,
      "MaxDepth": 4,
      "MaxListSize": 500,
      "MaxPatternLength": 128,
      "MaxRelationFilters": 2
    },

    // Вартість: межі, бюджет, квоти
    "MaxScannedBytesPerRequest": 53687091200,
    "MaxScannedBytesPerQuery": 10737418240,
    "MaxResultBytes": 52428800,
    "ScanEstimate": 1073741824,
    "PartitionScanEstimates": { "day": 104857600, "region": 1048576 },
    "NamedQueryCacheTime": "00:10:00",
    "NamedQueries": {
      "daily": {
        "Name": "daily report",
        "WorkGroup": "primary",
        "Tables": [ "sales" ],
        "Sha256": [ "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08" ],
        "CacheTime": "00:01:00"
      },
      "by-id": { "Id": "0cc175b9-c0f1-b6a8-31cb-a2ee9f2a3f10", "Tables": [ "sales" ] }
    },
    "DailyScanQuota": 1099511627776,
    "MonthlyScanQuota": 10995116277760,
    "AllowQueriesWithoutQuotaStore": true,
    "MaxQueriesPerRequest": 40,
    "PricePerTerabyte": 5.00,
    "PriceCurrency": "EUR",
    "MinBilledBytesPerQuery": 20971520,

    // Черга й повторні спроби
    "MaxConcurrentQueries": 20,
    "MaxQueuedQueries": 500,
    "QueueTimeout": "00:00:10",
    "MaxConcurrentQueriesPerPrincipal": 5,
    "PrincipalConcurrency": { "tenant-premium": 10, "tenant-trial": 1 },
    "MaxRetries": 5,
    "RetryDelay": "00:00:01",
    "Jitter": 0.5,
    "PollInterval": "00:00:00.500",
    "MaxPollInterval": "00:00:04",
    "BatchStatusPolling": true,
    "StatusPollBatchWindow": "00:00:00.100",
    "QueryTimeout": "00:05:00",
    "TotalTimeout": "00:10:00",
    "RelationBatchWindow": "00:00:00.020",
    "ApiRateLimits": {
      "Start": { "CallsPerSecond": 4.5, "Burst": 10 },
      "Status": { "CallsPerSecond": 20, "Burst": 40 },
      "Results": { "CallsPerSecond": 20, "Burst": 40 },
      "Other": { "CallsPerSecond": 2, "Burst": 2 }
    },
    "CircuitBreaker": { "FailureThreshold": 3, "BreakDuration": "00:01:00" },

    // Кеш
    "CacheDuration": "00:01:00",
    "StaleWhileRevalidate": "00:05:00",
    "RevalidationRetryAfter": "00:00:20",
    "CacheMaxEntries": 500,
    "CacheMaxBytes": 134217728,
    "ResultReuseMaxAge": "00:10:00",
    "ResultReuseForPrincipals": true,
    "CatalogCacheTime": "00:10:00",
    "NondeterministicFunctions": [ "my_random_udf" ],
    "DistributedCache": {
      "MaxBytes": 2097152,
      "Timeout": "00:00:01",
      "KeyPrefix": "myapp:athena:result:",
      "ImmutableLifetime": "2.00:00:00"
    },
    "ExecutionIndex": {
      "Timeout": "00:00:01",
      "KeyPrefix": "myapp:athena:execution:",
      "ImmutableLifetime": "2.00:00:00"
    },
    "Invalidation": {
      "Timeout": "00:00:01",
      "KeyPrefix": "myapp:athena:invalidated:",
      "MarkLifetime": "2.00:00:00"
    },

    // Клієнти принципалів
    "MaxPrincipalClients": 50,
    "PrincipalClientLifetime": "01:00:00",

    // Курсори. Ключі — base64; у справжньому файлі їх не тримають: змінна середовища чи сховище секретів
    "CursorSigningKey": "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
    "PreviousCursorSigningKeys": [ "ICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj8=" ],
    "EncryptCursors": true,

    // Журнал, діагностика, відповідь
    "AuditDetail": "Full",
    "AuditFailureMode": "Fail",
    "AuditTimeout": "00:00:02",
    "IncludeValuesInDiagnostics": true,
    "IncludeErrorDetails": true,
    "IncludeStatisticsInExtensions": true,
    "Attribution": "Application, Operation, Field",
    "AttributionApplication": "zoo-gateway",
    "MetricDimensions": "WorkGroup, Table, Field, Operation",
    "MetricDimensionLimit": 50,
    "LogScopes": false,
    "LogScopePrincipal": true,
    "SlowQueries": { "SlowThreshold": "00:00:30", "ExpensiveThresholdBytes": 10737418240, "ExpensiveThresholdPrice": 0.5, "Level": "Error" },
    "SdkRetries": {
      "MaxErrorRetry": 1,
      "Mode": "Adaptive",
      "Check": "Fail"
    },
    "Health": {
      "Depth": "WorkGroups",
      "CacheDuration": "00:01:00",
      "FailureCacheDuration": "00:00:10",
      "ProbeTimeout": "00:00:05"
    },

    // Значення: що робити з NULL, нечитаним і NaN; типи
    "NullHandling": "UseDefault",
    "InvalidValueHandling": "UseNull",
    "NonFiniteNumberHandling": "Keep",
    "LocalTimestamps": true,
    "UseExecutionParameters": true,
    "ParameterizeTypedLiterals": true,

    // Шари налаштувань (API-20, COST-18). Ключ — ім'я класу, повне ім'я класу або GraphQL-поле з крапкою
    "Entities": {
      "Order": { "MaxLimit": 500, "RequirePartitionFilter": true, "CacheDuration": "00:01:00" },
      "MyApp.Models.AccessLog": { "DefaultLimit": 50, "TotalTimeout": "-00:00:00.001" }
    },
    "Fields": {
      "Query.ordersForExport": {
        "DefaultLimit": 1000,
        "MaxLimit": 100000,
        "MaxOffset": 2147483647,
        "TakeOverLimit": "Refuse",
        "SkipOverLimit": "Clamp",
        "SortIgnoreCase": false,
        "SlowQueries": { "SlowThreshold": "00:00:05", "Level": "Information" },
        "NegationMatchesNull": false,
        "JoinRelations": true,
        "BatchByKey": true,
        "ConsistentRead": false,
        "SnapshotCursors": false,
        "SnapshotCache": false,
        "RelationBatchWindow": "00:00:00.200",
        "Arguments": { "AllowSample": false, "MaxSample": 100 },
        "DefaultOrder": "Id DESC",
        "ForcedOrder": "Id",
        "StoredResultMaxRows": 20000,
        "RequirePartitionFilter": false,
        "RequireAllPartitionFilters": false,
        "RequireBoundedPartitionRanges": false,
        "WorkGroup": "reports",
        "OutputLocation": "s3://my-athena-results/exports/",
        "PrincipalOutputLocation": "s3://my-athena-results/exports/{principal}/",
        "TotalTimeout": "00:10:00",
        "QueryTimeout": "00:08:00",
        "MaxRetries": 1,
        "CacheDuration": "00:00:00",
        "StaleWhileRevalidate": "00:00:30",
        "ResultReuseMaxAge": "01:00:00",
        "UseExecutionParameters": false,
        "ParameterizeTypedLiterals": false,
        "Attribution": "All",
        "TotalCountWithPage": false,
        "DeferTotalCount": true,
        "DefaultFilters": true,
        "MaxTotalCount": 2147483647,
        "ResultReader": "Api",
        "FilterOperators": { "matches": true },
        "MaxFilterPredicates": 200,
        "MaxFilterDepth": 6,
        "MaxFilterListSize": 5000,
        "MaxFilterPatternLength": 512,
        "MaxFilterRelations": 0,
        "MaxQueryLength": 250000,
        "MaxScannedBytesPerQuery": 9223372036854775807,
        "MaxResultBytes": 9223372036854775807,
        "ScanEstimate": 0,
        "PartitionScanEstimates": { "day": 52428800 },
        "NullHandling": "Error",
        "InvalidValueHandling": "Error",
        "NonFiniteNumberHandling": "UseNull",
        "AuditDetail": "Basic",
        "Priority": "REPORT"
      }
    },
    "Operations": {
      "3f2b9c1d5e8a": {
        "MaxScannedBytesPerRequest": 107374182400,
        "MaxQueriesPerRequest": 5,
        "Query": { "MaxLimit": 200, "CacheDuration": "00:05:00" }
      }
    }
  }
}
```

## Що прив'язується

Усе, що є в `AthenaOptions` і в типах, з яких він складається (`AthenaSettings`, `AthenaOperationSettings`, `AthenaArgumentPolicy`, `AthenaFilterLimits`, `AthenaApiRateLimits`, `AthenaApiRate`, `AthenaCircuitBreakerOptions`, `AthenaDistributedCacheOptions`, `AthenaExecutionIndexOptions`, `AthenaCacheInvalidationOptions`, `AthenaPriorityClass`, `AthenaSqlSourceOptions`, `AthenaWorkGroupCheckOptions`, `AthenaTableCheckOptions`, `AthenaSettingsCheckOptions`): кожна відкрита властивість, що має значення, об'єкт, словник чи список. Тест `Every_property_of_the_options_can_be_set_from_configuration` проходить типи рефлексією, задає кожну властивість через конфігурацію й перевіряє прочитане, тож нова властивість, яка не зв'язується, зламає його.

Формати значень:

| Тип | Як писати | Примітка |
| --- | --- | --- |
| текст | `"s3://bucket/"` | порожній рядок теж значення |
| `bool` | `true` / `false` (регістр байдужий) | `yes` і `1` — помилка |
| `int`, `long` | `1000`, `53687091200` | без роздільників і порядків: `1_000`, `1,000`, `1e3`, `5.0`, `50GB` — помилка; межа `Unlimited` шару — `2147483647`, `long.MaxValue` — `9223372036854775807` |
| `double`, `decimal` | `0.5`, `5.00` | крапка незалежно від мови системи; `0,5` — помилка |
| `TimeSpan` | `"00:00:30"`, `"00:00:00.050"`, `"1.00:00:00"` (доба) | завжди `год:хв:сек`. Просте число — це **доби**: `"30"` — тридцять діб, а `"24:00:00"` — теж 24 доби (годин у `год:хв:сек` не буває 24, тому текст читається як `доби:год:хв`); перевірка це відхиляє. `Timeout.InfiniteTimeSpan` — `"-00:00:00.001"` |
| `DateTimeOffset` | `"2024-01-01T00:00:00Z"` | без зміщення значення читається в поясі машини; перевірка це відхиляє |
| `enum` | за іменем, регістр байдужий: `"Refuse"` | .NET приймає й число (`"1"`, навіть `"99"`, якого в переліку немає), й список для звичайного `enum` (`"Refuse,Clamp"` читається як `Refuse`); перевірка їх відхиляє. `[Flags]` (`Attribution`) — імена через кому: `"Application, Operation"` |
| `byte[]` (ключі курсорів) | рядок base64 | некоректний base64 — помилка, значення в повідомленні не показується |
| список, множина | JSON-масив або індекси: `"AllowedTables": [ "a", "b" ]`, `AllowedTables:0`, `AllowedTables:1` | дописує до того, що вже є |
| словник | JSON-об'єкт: `"Fields": { "Query.orders": { … } }` | дописує й зливає з тим, що вже є |
| вкладений об'єкт | JSON-об'єкт | `"CircuitBreaker": { "FailureThreshold": 3 }` створює його; порожній `{}` не створює нічого, потрібен принаймні один ключ |

Ключі словників (`Entities`, `Fields`, `Operations`, `PrincipalConcurrency`, `PartitionScanEstimates`, `FilterOperators`, `PriorityClasses`) довільні, зокрема з крапками (`Query.orders`, `MyApp.Models.AccessLog`), дужками й зворотним апострофом (``Page`1``): розділювач ключів конфігурації — лише двокрапка. У змінній середовища двокрапка — це `__`, крапка лишається крапкою.

## Чого з конфігурації зробити не можна

- **Зняти межу, яка типово є.** Порожній рядок і JSON `null` у ключі для `int?`, `long?` чи `TimeSpan?` .NET ігнорує, і типове значення лишається: `"MaxQueuedQueries": null` лишає 100. Це стосується `MaxScannedBytesPerRequest`, `MaxQueriesPerRequest`, `MaxQueuedQueries`, `QueueTimeout`, `MaxResultBytes`, `CacheMaxBytes`, `MaxOffset`, `StoredResultLifetime`, `DistributedCache:MaxBytes`: їх у секції можна лише змінити. Зняти — `null` у `configure` після секції. Порожній рядок свідомо не тлумачиться як «без межі»: порожню змінну середовища часто залишає шаблон розгортання, і тоді секція тихо зняла б межу.
- **Прибрати елемент того, що типово не порожнє.** `NondeterministicFunctions` секція доповнює, але не скорочує; прибрати ім'я — у `configure`.
- **Замінити, а не дописати, список.** Елементи списку й множини дописуються до того, що задано раніше (`PreviousCursorSigningKeys` при двох зв'язуваннях, `NondeterministicFunctions` до типових); щоб замінити, очистіть список у `configure`.
- **Задати те, що не є параметрами.** Усе, що передається функцією чи сервісом, лишається кодом: `AddAthenaPrincipal`, `AddAthenaUserSettings`, `AddAthenaClientFactory`, `AddAthenaS3ClientFactory`, `AddAthenaAudit`, `AddAthenaScanQuota`, `AddAthenaExplain`, `AddAthenaIdempotencyKey`, `AddAthenaDefaultFilter`, `AddAthenaRowFilter`, `AddAthenaFinalQuery`, `AddAthenaColumnMask`, `AddAthenaTableCheck`, `AddAthenaTableSet`, шар користувача, атрибути `[AthenaSettings]` і `.WithSettings(...)`. У самих `AthenaOptions` нині немає жодної властивості, яку не можна задати (це перевіряє тест). Якщо така з'явиться, зв'язувач .NET поводиться так: значення для делегата (`Func<…>`), інтерфейсу, класу без публічного конструктора й властивості лише з `get` він мовчки ігнорує, а піддеревце ключів для делегата, інтерфейсу, класу без публічного конструктора чи з кількома конструкторами з параметрами — виняток; клас з одним конструктором з параметрами зв'язується за іменами параметрів і обмеженням не є. Перевірка називає такий ключ, коли його записано в конфігурації (класи з одним конструктором з параметрами вона не розбирає).
- **Секрети.** `CursorSigningKey` і `PreviousCursorSigningKeys` читаються з конфігурації як base64, але ключ не місце для `appsettings.json` у репозиторії: задавайте його змінною середовища, користувацькими секретами чи провайдером сховища секретів. Перевірка ніколи не друкує значення ключа, а лише його ім'я та шлях.
- **Побачити зміну файлу без перезапуску.** Секція читається один раз, коли параметри вперше потрібні. Гаряче оновлення — [DX-05](../checklist.md).

## Перевірка ключів і значень

Типово `AddAthenaGateway(section)` перед зв'язуванням порівнює секцію з типами параметрів так, як їх читає зв'язувач .NET, і зупиняє старт, якщо знаходить:

| Знахідка | Приклад | Чому це не лишають зв'язувачу |
| --- | --- | --- |
| ключ, якого немає в типі | `Athena:MaxRetrys` — «did you mean MaxRetries?»; те саме всередині шарів і вкладених об'єктів | зв'язувач мовчки ігнорує |
| значення там, де об'єкт, словник чи список; піддеревце там, де одне значення | `"FilterLimits": 3`, `"MaxLimit": { "x": 1 }`, `"AllowedTables": "a"` | зв'язувач ігнорує або створює порожній шар |
| значення, яке не перетворюється на тип | `"MaxLimit": "abc"`, `"Fields": { "Query.orders": { "TotalTimeout": "ten" } }` | у звичайній властивості зв'язувач кидає виняток, але лише про першу; у словнику й списку тихо викидає елемент, а для шару — увесь запис |
| порожнє значення (або JSON `null`) там, де тип не може бути не заданим: `int`, `TimeSpan`, `enum`, `bool` | `"MaxLimit": ""`, `"RetryDelay": null`, `"PrincipalConcurrency": { "a": "" }` | звичайна властивість — виняток, словник — елемент зникає. Для `int?`, `long?`, `TimeSpan?` порожнє значення не знахідка: .NET його ігнорує, типове лишається (див. вище, чому це не «без межі») |
| значення, яке читається інакше, ніж задумано | `"RetryDelay": "30"` і `"24:00:00"` (доби); `"SkipOverLimit": "99"` і `"1"`; `"MinAsOf": "2024-01-01"` (пояс машини) | .NET це приймає |
| ключ, який не можна задати з конфігурації | властивість без публічного сетера, делегат, інтерфейс, клас без публічного конструктора чи з кількома конструкторами з параметрами | зв'язувач ігнорує значення, а на піддеревці кидає виняток |

Повідомлення починається з шляху ключа й не містить значень секретів; усі знахідки йдуть у одному `OptionsValidationException` разом, до перевірки значень DX-01:

```
Microsoft.Extensions.Options.OptionsValidationException:
Configuration key Athena:Fields:Query.orders:MaxLimt is not a property of AthenaSettings; did you mean MaxLimit?;
Configuration key Athena:MaxRetrys is not a property of AthenaOptions; did you mean MaxRetries?;
Configuration key Athena:RetryDelay ("30") reads as 30 days: write hours, minutes and seconds as "hh:mm:ss" ("00:00:30"), and days with a dot, "d.hh:mm:ss" ("30.00:00:00").
```

Режим задається параметром `checkMode`:

```csharp
builder.Services.AddAthenaGateway(section, checkMode: AthenaConfigurationCheckMode.Warn);
```

| Режим | Що відбувається |
| --- | --- |
| `Fail` (типово) | параметри не створюються, старт зупиняється з усіма знахідками |
| `Warn` | кожна знахідка — попередження в журналі `HotChocolate.Data.Athena.Configuration`, секція зв'язується як є |
| `Ignore` | без перевірки: зв'язує так само, як `services.Configure<AthenaOptions>(section)`, але не реєструє джерело сповіщень про зміну файлу (див. «Особливості») |

`Warn` потрібен, коли конфігурація розгортається раніше за код (старий екземпляр бачить нові ключі) або секцію ділять із чимось ще. Секція, якої немає (`GetSection("Athna")`), не знахідка: типові значення можуть бути саме тим, чого хоче застосунок. Але в `Fail` і `Warn` шлюз пише про це попередження, бо найчастіше це друкарська помилка в імені секції. Якщо передати всю конфігурацію замість секції, перший же ключ верхнього рівня (`Logging`, `AllowedHosts`) назве помилку, а повідомлення про ключ `Athena` підкаже `GetSection("Athena")`.

## Особливості й обмеження

- **Типово суворо, але лише для нового виклику.** Раніше конфігурація шлюзу ніде не прив'язувалася самою бібліотекою, тому нікого, хто вже працює, нова перевірка не зачіпає: ні `AddAthenaGateway(o => …)`, ні `Configure<AthenaOptions>(section)` не змінюються. Хто переходить на `AddAthenaGateway(section)`, отримує суворість `Fail`; `Ignore` повертає стару поведінку.
- **Регістр ключів словників.** Конфігурація байдужа до регістру, а словники шарів — ні: `Entities["Order"]` і `Entities["order"]` для бібліотеки різні ключі. Коли той самий ключ задано в двох провайдерах різним регістром, у словнику лишається написання останнього провайдера (`appsettings.json`: `Order`, змінна середовища: `ORDER` — шар шукатиметься за `ORDER` і не знайдеться). Пишіть ключ однаково в усіх провайдерах. Ключ `Fields`, що не називає поле схеми, знаходить `AddAthenaSettingsCheck()` ([HC-01](HC-01-settings-consistency-check.md)); ключі `Entities` зі схемою не звіряються ([DX-01](DX-01-options-validation.md)).
- **Перевірка не всезнаюча.** Вона бачить лише типи, відомі з відображення. Значення рядків (`WorkGroup`, `OutputLocation`, `DefaultOrder`) вона не тлумачить, цим займаються [DX-01](DX-01-options-validation.md) і запит. Вузол, який вона не вміє класифікувати, залишає в спокої: помилково відхилити правильну конфігурацію гірше, ніж пропустити неправильну.
- **Приклад і тести тримають одне одного.** Тести завантажують приклад із цієї сторінки: `The_sample_names_every_property_of_every_type_the_options_are_made_of` падає, коли в `AthenaOptions` чи вкладеному типі з'явилася властивість, якої в прикладі немає; `No_value_of_the_sample_is_the_default_of_its_property` — коли значення в прикладі збіглося з типовим; `Every_property_of_the_options_can_be_set_from_configuration` — коли властивість не можна задати з конфігурації. Додаючи параметр, додайте його й до прикладу.
- **Два зв'язування — два створення параметрів.** `ValidateOnStart` і `IOptions<AthenaOptions>` створюють параметри окремо, тож секція читається двічі; попередження `Warn` пишеться один раз для одного й того самого набору знахідок.
- **Зміна файлу не діє: джерело сповіщень не реєструється.** `services.Configure<AthenaOptions>(section)` реєструє `IOptionsChangeTokenSource`, і `IOptionsMonitor` перечитує секцію після зміни файлу; `AddAthenaGateway(section)` цього свідомо не робить: перечитана секція з помилкою кидала б виняток на потоці спостерігача, а не зупиняла старт, а сам шлюз бере параметри один раз через `IOptions`. Тест `A_change_of_the_configuration_after_the_first_read_is_not_seen` показує обидві поведінки поруч. Гаряче оновлення — DX-05.
- **Залежність.** Бібліотека залежить від пакета `Microsoft.Extensions.Configuration.Binder` 8.0.2 (зв'язувач); `Microsoft.Extensions.Options.ConfigurationExtensions` не потрібен.
- Перевірено модульними тестами на `ConfigurationBuilder` у пам'яті, на JSON і на змінних середовища. Нічого з цього не потребує Athena: на живій Athena прив'язку не запускали, і тут нічого, що від неї залежало б.

## Пов'язані пункти

- [DX-01](DX-01-options-validation.md) — Перевірка параметрів під час старту: працює після зв'язування, на прочитаних значеннях
- [API-20](API-20-settings-layers.md) — Шари налаштувань: `Entities`, `Fields`, `Operations` у конфігурації
- [COST-23](COST-23-default-cost-limits.md) — Типові межі вартості: тут сказано, що з секції їх можна лише змінити
- [SEC-18](SEC-18-cursor-key-rotation.md) — Ротація ключів курсорів: список ключів у конфігурації
- [HC-01](HC-01-settings-consistency-check.md) — Перевірка ключів `Fields` проти схеми
- DX-05 (гаряче оновлення) — поки не реалізовано: секція читається один раз

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
