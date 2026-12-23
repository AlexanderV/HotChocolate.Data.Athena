# API-19. Повна статистика запиту

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — `IncludeStatisticsInExtensions` і журнал аудиту |

## Призначення

Раніше шлюз читав із відповіді Athena лише просканований обсяг і три часи. Тепер `AthenaQueryStatistics` має й решту того, що Athena каже про запит: час планування, час до й після рушія, версію рушія, тип оператора, DPU, розташування результату й маніфесту. Це допомагає шукати, чому запит повільний (довге планування — забагато партицій) і на якій версії рушія він ішов.

## Використання

```csharp
// Раннер і сервіс IAthenaJobs (API-10) повертають статистику з усіма полями
var statistics = (await runner.ExecuteAsync(statement)).Statistics!;
statistics.QueryPlanningTime;      // TimeSpan?
statistics.ServiceProcessingTime;  // TimeSpan?
statistics.EngineVersion;          // "Athena engine version 3"
statistics.StatementType;          // "DML"
statistics.DpuCount;               // int?

// Журнал аудиту: AthenaAuditEntry.Statistics — усе, зокрема OutputLocation
```

У відповіді GraphQL (`IncludeStatisticsInExtensions = true` і `AddAthenaStatistics()`) до наявного блоку `extensions.athena` додано суми `queryPlanningTimeMs`, `serviceProcessingTimeMs` і список `engineVersions` (різні версії, що були в запитах операції).

## Особливості й обмеження

- Поля `TimeSpan?`, `int?` і `string?` порожні (`null`), коли Athena їх не прислала; нуль і «немає» не плутаються.
- **Шляхи S3 до клієнта не йдуть.** `OutputLocation` і `DataManifestLocation` називають бакети й ключі: вони є в `AthenaQueryStatistics` і в записі аудиту (сервер), але не в `extensions` відповіді.
- `DpuCount`, `DataManifestLocation` і `StatementType` у відповідь не потрапляють: вони потрібні серверові, а не клієнтові.
- Запис аудиту має `Statistics`, окрім запиту, відданого з кешу в пам'яті (Athena не викликалася) і запиту, що не виконувався.
- Рядки зі збереженого результату ([API-04](API-04-stored-result-paging.md)) і запит у фоні ([API-10](API-10-long-running-queries.md)) мають ті самі поля: їх бере одна функція.
- **Не перевірено на живій Athena:** які саме поля Athena присилає для яких запитів (наприклад, коли заповнено `DpuCount`, чи завжди є `EngineVersion`); перевірено на підставному клієнті AWS. Trino цих даних не має.

## Пов'язані пункти

- [OBS-01](OBS-01-statistics-and-logging.md) — Статистика запиту й журналювання
- [API-10](API-10-long-running-queries.md) — Тривалі запити
- [API-16](API-16-query-history.md) — Історія запитів і статистика етапів
- [COST-17](COST-17-cost-estimate.md) — Оцінка вартості в грошах
- [OBS-12](OBS-12-statistics-on-demand.md) — Кому показувати суми й список версій рушія вирішує правило

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
