# API-10. Тривалі запити: старт, стан і скасування за ідентифікатором

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — у коді; клієнт отримує дескриптор і питає за ним |

## Призначення

Звичайний запит тримає GraphQL-запит відкритим, поки Athena не закінчить, а це обмежено `QueryTimeout` і `TotalTimeout`. Звіт на кілька хвилин так не віддати. `StartJobAsync` запускає запит і одразу повертає дескриптор; стан, скасування й рядки результату беруться за ним пізніше, можливо з іншого запиту GraphQL.

Транспорт (підписка на стан, події EventBridge) — окремі пункти [GQL-20](../checklist.md) і [API-28](../checklist.md); тут лише основа, на якій вони стоятимуть.

## Використання

```csharp
builder.Services.AddAthenaGateway(o => o.CursorSigningKey = key);   // дескриптор підписується тим самим ключем, що й курсори

public class Mutation
{
    // запуск: повертає дескриптор, нічого не чекає
    public Task<string> StartReport(IResolverContext context, CancellationToken cancellationToken)
        => context.AthenaQuery<Event>("events").Take(5000).StartJobAsync(cancellationToken);
}

public class Query
{
    public async Task<string> ReportState(string handle, [Service] IAthenaJobs jobs, CancellationToken cancellationToken)
        => (await jobs.GetStateAsync(handle, cancellationToken)).Status.ToString();   // Queued, Running, Succeeded, Failed, Cancelled

    public Task<AthenaJobState> CancelReport(string handle, [Service] IAthenaJobs jobs, CancellationToken cancellationToken)
        => jobs.CancelAsync(handle, cancellationToken);

    public async Task<List<Event>> ReportRows(string handle, string? token, [Service] IAthenaJobs jobs, CancellationToken cancellationToken)
    {
        var page = await jobs.ReadAsync(handle, token, maxRows: 500, cancellationToken);   // page.NextToken — для наступної сторінки
        return AthenaRowMapper.Map<Event>(page.Result);
    }
}
```

```sql
SELECT "id" FROM "events" LIMIT 5000   -- StartQueryExecution, відповідь не чекають
```

Нижчий рівень без дескрипторів — `IAthenaJobRunner` (`BeginAsync`, `GetStateAsync`, `CancelAsync` за `QueryExecutionId`); його реалізують `AthenaQueryRunner` і обгортка кешу.

## Особливості й обмеження

- **Усі перевірки звичайного читання діють під час старту:** обов'язкові партиції, права на колонки, серверні предикати й фільтри рядків, `MaxLimit` (рядків не більше, ніж у `ToListAsync`), `MaxQueryLength`, політика джерел SQL. Запит, який не пройшов, не стартує. Довгий список `WhereIn` не розбивається на частини: запит завеликий для одного дескриптора, `ATHENA_QUERY_TOO_LARGE`.
- **Дескриптор підписаний і належить принципалу** ([TEN-01](TEN-01-client-per-principal.md)). Клієнт не може назвати чужий `QueryExecutionId`, змінити дескриптор чи віддати його іншому принципалу: усе це дає `ATHENA_INVALID_JOB`. Курсор сторінок ([API-04](API-04-stored-result-paging.md)) за дескриптор не береться, і навпаки. Без `CursorSigningKey` метод кидає `InvalidOperationException`. `IAthenaJobs` бере принципала із запиту, окремого параметра немає, тож забути його неможливо.
- **Дескриптор не діє вічно сам по собі, але й не має власного терміну:** він доти придатний, доки Athena тримає запит і його результат (залежить від workgroup). Коли Athena запиту вже не знає, `GetStateAsync` дає `ATHENA_REQUEST_FAILED`, а `ReadAsync` — `ATHENA_INVALID_CURSOR` (текст такий самий, як при втраті результату сторінок API-04).
- **Шлюз за запитом не стежить:**
  - він не тримає місця з `MaxConcurrentQueries` і не стоїть у черзі;
  - бюджет сканування запиту ([COST-04](COST-04-scan-budget.md)), `MaxScannedBytesPerQuery` і квота принципала його не обмежують, бо ніхто не питає про стан, поки він працює; перед стартом шлюз лише перевіряє, що бюджет запиту GraphQL ще не вичерпано, а сам запит лічиться у `MaxQueriesPerRequest`. Обмежуйте сканування лімітом самого workgroup;
  - `QueryTimeout` і `TotalTimeout` не діють: зупинити запит можна лише `CancelAsync`;
  - зупинка хоста ([API-05](API-05-stop-queries-on-shutdown.md)) такі запити не зупиняє;
  - кеш у пам'яті, об'єднання однакових запитів і повторний запуск при `Retryable` не діють; повторне використання результатів самою Athena (`ResultReuseMaxAge`) діє.
- **Аудит:** старт — один запис із `QueryExecutionId` і нульовим скануванням (скільки сканує запит, невідомо); читання рядків через `IAthenaJobs` і зупинка в аудит не потрапляють, бо виконуються поза резолвером запиту.
- **Стан:** `Failed` і `Cancelled` мають `ErrorCode` (`ATHENA_QUERY_FAILED`, `ATHENA_SERVICE_ERROR`, `ATHENA_QUERY_CANCELLED`) і загальний `Message`; текст Athena (імена таблиць, шляхи S3) є лише з `IncludeErrorDetails` ([SEC-14](SEC-14-client-error-policy.md)). `Statistics.DataScannedInBytes` поки запит працює — те, що Athena вже знає.
- `CancelAsync` просить Athena зупинити запит і повертає стан одразу після цього: він ще може бути `Running`.
- `ReadAsync` першої сторінки спершу питає стан і відмовляє з `ATHENA_JOB_NOT_FINISHED`, поки запит не `Succeeded`; наступні сторінки (з `pageToken`) читаються без цієї перевірки.
- Рядки приходять сирими; у сутність їх перетворює `AthenaRowMapper.Map<T>` (приклад вище): колонки мають збігатися з вибіркою запиту.
- Рівня GraphQL у бібліотеки немає: мутації, поля стану й підписки пише застосунок.
- **Не перевірено на живій Athena** (доступу немає; логіку перевірено на підставному клієнті AWS і на підставному раннері): що саме Athena відповідає на `GetQueryExecution` / `GetQueryResults` для запиту, який давно видалено. Trino таких викликів не має, інтеграційних тестів пункт не має.

## Пов'язані пункти

- [API-01](API-01-query-lifecycle.md) — Життєвий цикл запиту (з очікуванням)
- [API-04](API-04-stored-result-paging.md) — Сторінки зі збереженого результату
- [TEN-01](TEN-01-client-per-principal.md) — Клієнти принципалів
- [SEC-14](SEC-14-client-error-policy.md) — Помилки для клієнта
- [API-16](API-16-query-history.md) — Історія запитів і статистика етапів
- [API-22](API-22-idempotency-key.md) — Ключ ідемпотентності запиту клієнта
- [SEC-18](SEC-18-cursor-key-rotation.md) — Ротація ключа підпису курсорів
- [DX-04](DX-04-testing-package.md) — Підстава відтворює запити у фоні

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
