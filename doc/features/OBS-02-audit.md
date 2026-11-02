# OBS-02. Аудит запитів

| | |
| --- | --- |
| Область | Спостережуваність і аудит |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | лише сервер: клієнт аудит не бачить, не вмикає і не вимикає |

## Призначення

Журнал і метрики ([OBS-01](OBS-01-statistics-and-logging.md), [OBS-03](OBS-03-response-statistics-and-opentelemetry.md)) кажуть, що шлюз робив. Аудит відповідає на інше питання: **хто** що прочитав. На кожен SQL-запит, що дійшов до виконання, шлюз складає запис `AthenaAuditEntry` і віддає його приймачам `IAthenaAuditSink`: орендар і користувач, ім'я операції, поле й шлях у запиті GraphQL, `QueryExecutionId`, скільки просканував, скільки рядків і яких колонок повернув, чим закінчилось.

Ручки в GraphQL немає навмисно: запис про доступ не може залежати від того, хто до даних звертається. Клієнт лише впливає на запис тим, що пише в запиті (ім'я операції, поле, аргументи).

## Використання

### Приймач

```csharp
public sealed class AuditTrail(Channel<AthenaAuditEntry> queue) : IAthenaAuditSink
{
    public ValueTask WriteAsync(AthenaAuditEntry entry, CancellationToken cancellationToken)
        => queue.Writer.WriteAsync(entry, cancellationToken);
}

builder.Services.AddAthenaAudit<AuditTrail>();
```

Те саме делегатом, а коли записи треба лише в журнал — готовим приймачем:

```csharp
builder.Services.AddAthenaAudit((entry, ct) => store.AppendAsync(entry, ct));

builder.Services.AddAthenaAuditLog();   // ILogger, категорія HotChocolate.Data.Athena.Audit
```

Приймачів може бути кілька, усі отримують кожен запис. `AddAthenaAudit<T>` реєструє приймач як `Scoped`, тож він може залежати від сервісів запиту; делегат і `AddAthenaAuditLog` — одноразові (`Singleton`). Без жодного приймача шлюз записів не складає й нічого на них не витрачає. Журнальний приймач бере `ILoggerFactory` із застосунку: без журналювання писати йому нікуди.

### Запис

| Поле | Зміст |
| --- | --- |
| `Timestamp`, `Elapsed` | коли шлюз узяв запит у роботу (UTC) і скільки він тривав у шлюзі: черга, повтори, читання результату |
| `Outcome` | `Succeeded`, `Failed`, `Refused` (шлюз не почав запит: бюджет запиту, квота), `Cancelled` (клієнт обірвав запит) |
| `ErrorCode` | код помилки (`ATHENA_QUERY_FAILED`, `ATHENA_QUOTA_EXCEEDED`…) для `Failed` і `Refused` |
| `Principal` | орендар чи користувач із `AddAthenaPrincipal` ([TEN-01](TEN-01-client-per-principal.md)) |
| `User` | `ClaimsPrincipal` запиту, якщо він є. Береться з глобального стану запиту GraphQL під ключем `ClaimsPrincipal` — звідти ж Hot Chocolate заповнює параметр резолвера типу `ClaimsPrincipal` (перевірено тестом); що конвеєр ASP.NET Core кладе туди користувача, на живому HTTP-запиті не перевірено |
| `Operation`, `OperationType` | ім'я операції (`null` в анонімної) і її вид: `query`, `mutation` |
| `Field`, `Path` | координати поля (`Query.orders`) і шлях до нього у відповіді без індексів (`orders.items`) |
| `TraceId` | ідентифікатор трасування, що поточна `Activity` має, — зв'язок з OpenTelemetry ([OBS-03](OBS-03-response-statistics-and-opentelemetry.md)) |
| `Table`, `WorkGroup` | таблиця, яку читає запит, у тому вигляді, в якому вона стоїть в SQL (`"events"`, `"analytics"."events"`), і workgroup, у якому запит виконано |
| `QueryExecutionId`, `DataScannedInBytes`, `ReusedPreviousResult`, `FromCache` | ідентифікатор в Athena, просканований обсяг (нуль для результату з кешу шлюзу чи повторно використаного в Athena), чи результат узято без запиту |
| `Rows`, `Columns` | скільки рядків і яких колонок повернуто; `null` / порожньо, коли результату немає |
| `Sql`, `Parameters` | текст запиту, залежно від рівня деталізації |

### Що потрапляє в запис

Рівень деталізації `AuditDetail` задають, як усі налаштування, на чотирьох рівнях ([API-20](API-20-settings-layers.md)): глобально, на сутність, на поле, на запит.

| Рівень | Запис |
| --- | --- |
| `Off` | запису немає |
| `Basic` | усе, крім `Sql` і `Parameters` |
| `Redacted` (типово) | плюс `Sql` зі значеннями, замінені на `?` |
| `Full` | плюс `Sql` як є і `Parameters` — значення фільтрів можуть бути персональними даними |

```csharp
builder.Services.AddAthenaGateway(o => o.AuditDetail = AthenaAuditDetail.Basic);

builder.Services.ConfigureAthenaEntity<Payment>(s => s.AuditDetail = AthenaAuditDetail.Full);
builder.Services.ConfigureAthenaField("Query.countries", s => s.AuditDetail = AthenaAuditDetail.Off);
```

```csharp
[AthenaSettings(AuditDetail = AthenaAuditDetail.Basic)]
public class Patient { … }
```

### Коли приймач не спрацював

Помилка приймача, як і його повільність, не повинна ламати відповідь, але в аудиті, що вимагається, запит без запису недопустимий. Обирає сервер:

| Опція | Дія |
| --- | --- |
| `AuditFailureMode = Ignore` (типово) | помилка іде в журнал (`Warning`), решта приймачів запис отримують, відповідь клієнтові не змінюється |
| `AuditFailureMode = Fail` | клієнт отримує помилку `ATHENA_AUDIT_FAILED` і не отримує даних |
| `AuditTimeout` (типово 5 с) | скільки шлюз чекає приймача; приймач, що не вклався, вважається таким, що не спрацював |

### GraphQL і SQL

У GraphQL аудиту немає ні аргументу, ні директиви, і в `data` та `extensions` відповіді він нічого не додає. SQL запиту аудит не змінює.

## Особливості й обмеження

- **Один запис на SQL-запит.** Запис складається на кожен запит, що дійшов до перевірки бюджету запиту: на одне поле їх може бути кілька (лічильник сторінки, частини розділеного запиту, зв'язок, агрегація). Запит, відхилений раніше — перевіркою партицій, джерел SQL, правами на колонки, — запису не має: Athena не викликалась і `QueryExecutionId` немає, а причина потрапила клієнтові як помилка.
- **`Refused` і `Failed`.** `Refused` — шлюз не передав запит виконавцю: вичерпано бюджет запиту ([COST-04](COST-04-scan-budget.md)) чи кількість запитів, закінчилась квота ([TEN-02](TEN-02-scan-quota.md)); `QueryExecutionId` порожній. Усе, що сталося після передачі, — `Failed`, зокрема повна черга шлюзу (`ATHENA_BUSY`) і запит, зупинений за межею сканування (`QueryExecutionId` і просканований обсяг беруться з помилки).
- **Об'єднані запити** ([PERF-02](PERF-02-single-flight-and-cache.md)): кожен запит GraphQL, що приєднався до спільного виконання, має власний запис з тим самим `QueryExecutionId` і тими самими байтами. Суму байтів рахують за різними `QueryExecutionId`, інакше вийде більше, ніж Athena виставила.
- **Результат із кешу шлюзу** має запис з `FromCache = true`, нулем байтів і `QueryExecutionId` виконання, яке його створило.
- **Запит `IAthenaQueryFactory`** (з DataLoader) теж має запис, але без `Operation`, `Field`, `Path` і `User`: поза резолвером їх невідомо. `Principal` у нього є.
- **Зв'язок.** Один запит обслуговує всіх батьків, тому запис називає поле зв'язку (`Zone.logs`), а шлях — це шлях поля без індексів (`zones.logs`).
- **Збережений результат** ([API-04](API-04-stored-result-paging.md)): запис складається, коли запит запущено, з `Rows = null`; сторінки, які читаються пізніше, записів не мають. Хто прочитав яку сторінку, аудит не показує.
- **`Operation` вибирає клієнт.** Приймач не повинен покладатися на нього як на ключ чи на довжину.
- **Приймач працює в потоці відповіді:** повільний приймач гальмує запит. Приймач, що пише в сховище, має ставити запис у чергу.
- **Вимога запису не скасовує запит.** У режимі `Fail` запит уже виконано й оплачено, клієнт лише не отримує даних; байти лишаються в бюджеті запиту й у квоті.
- **Не перевірено.** Запуск на Trino і на живій Athena: записи зібрано на підставному виконавці, тож `QueryExecutionId`, обсяг і коди помилок тут ті, що їх віддає бігун у тестах, а не справжня Athena. Користувача з реального HTTP-запиту ASP.NET Core в тесті замінено значенням глобального стану з тим самим ключем.

## Пов'язані пункти

- [OBS-01](OBS-01-statistics-and-logging.md) — статистика й журнал, звідки беруться числа запису
- [OBS-03](OBS-03-response-statistics-and-opentelemetry.md) — `TraceId` зв'язує запис із трасуванням
- [TEN-01](TEN-01-client-per-principal.md) — суб'єкт запиту (`Principal`)
- [TEN-02](TEN-02-scan-quota.md) — квота; відмова квоти — запис `Refused`
- [API-20](API-20-settings-layers.md) — шари налаштувань, до яких належить `AuditDetail`
- [COST-04](COST-04-scan-budget.md) — бюджет сканування запиту; відмова — запис `Refused`
- Відкриті пункти [чекліста](../checklist.md): OBS-09 (області журналювання), OBS-08 (журнал повільних запитів)

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
