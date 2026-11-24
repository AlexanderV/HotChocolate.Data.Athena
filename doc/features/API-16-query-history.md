# API-16. Історія запитів і статистика етапів

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — сервіс `IAthenaHistory`, у GraphQL його виставляє застосунок |

## Призначення

Щоб зрозуміти, чому запит повільний чи дорогий, потрібні два види даних: які запити недавно виконувала workgroup і як саме виконувався один із них. `IAthenaHistory` дає обидва:

- `ListAsync` — недавні запити workgroup, найновіші першими, зі станом, обсягом сканування, часом подання й завершення. Один виклик `ListQueryExecutions` (до 50 ідентифікаторів) і один `BatchGetQueryExecution` для їх опису.
- `GetRuntimeStatisticsAsync` — статистика завершеного запиту від `GetQueryRuntimeStatistics`: черга, планування, виконання, рядки й байти на вході й виході та дерево етапів із планом кожного.

## Використання

```csharp
public class AdminQueries
{
    [Authorize(Roles = ["operator"])]
    public async Task<AthenaHistoryPage> GetAthenaHistory(IAthenaHistory history, string? after, CancellationToken ct)
        => await history.ListAsync(new AthenaHistoryQuery { MaxResults = 20, PageToken = after }, ct);

    [Authorize(Roles = ["operator"])]
    public Task<AthenaRuntimeStatistics> GetAthenaRuntime(IAthenaHistory history, string queryExecutionId, CancellationToken ct)
        => history.GetRuntimeStatisticsAsync(queryExecutionId, ct);
}
```

`AthenaHistoryQuery`: `WorkGroup` (за замовчуванням `AthenaOptions.WorkGroup`), `MaxResults` (1–50), `PageToken` (`NextToken` попередньої сторінки), `IncludeStatements`. Сервіс реєструє `AddAthenaGateway`; нижчий рівень — `IAthenaHistoryRunner` (його реалізує `AthenaQueryRunner`).

Права IAM: `athena:ListQueryExecutions`, `athena:BatchGetQueryExecution`, `athena:GetQueryRuntimeStatistics`.

## Особливості й обмеження

- **Лише сервер, у схему само не потрапляє.** Історія показує запити всіх користувачів workgroup, а з текстом SQL — що саме вони питали: назви таблиць і колонок, значення фільтрів. Це знання для тих, хто керує шлюзом, а не для клієнтів: поля й права доступу до них оголошує застосунок (приклад вище).
- **Текст SQL не повертається, поки його не попросили** (`IncludeStatements`). За замовчуванням запис має стан, час, обсяг сканування й причину невдачі (ті самі код і повідомлення, що бачить клієнт невдалого запиту; текст помилки Athena — лише з `IncludeErrorDetails`).
- **Хто чий запит, Athena не каже.** Список охоплює всю workgroup. Якщо в принципала свій клієнт Athena ([TEN-01](TEN-01-client-per-principal.md)), сервіс бере його, і IAM вирішує, що принципал бачить; без нього сервіс працює з правами шлюзу. Відрізнити запити користувачів можна лише за коментарем у тексті SQL, який дає [API-23](API-23-sql-attribution.md).
- **Порядок і повнота сторінки.** Athena віддає найновіші першими; запити, які вона перелічила, але не описала (`UnprocessedQueryExecutionIds`), названо в `AthenaHistoryPage.Unavailable`, решту сторінки повернуто.
- **Статистика етапів є не в кожного запиту.** Athena відповідає помилкою на запит, що ще виконується, на оператор без етапів (DDL) і на надто старий запит: шлюз повертає `ATHENA_RUNTIME_STATISTICS_UNAVAILABLE` з `queryExecutionId`. Скільки живе статистика й для яких операторів вона є, не перевірено на живій Athena.
- Дерево етапів не обмежене за глибиною, воно має розмір плану запиту; для відповіді GraphQL застосунок, імовірно, захоче віддати його вибірково.
- Опитування стану `IAthenaJobs` ([API-10](API-10-long-running-queries.md)) читає один запит за його дескриптором, цей сервіс — перелік. Дескриптор тут не потрібен: ідентифікатор запиту береться з переліку, а не від клієнта.
- **Не перевірено на живій Athena:** формат і повнота `GetQueryRuntimeStatistics`, час життя історії (Athena зберігає запити обмежений час), порядок списку. Trino цих викликів не має, перевірено на підставному клієнті AWS.

## Пов'язані пункти

- [API-10](API-10-long-running-queries.md) — Тривалі запити
- [API-19](API-19-full-statistics.md) — Повна статистика запиту
- [OBS-01](OBS-01-statistics-and-logging.md) — Статистика запиту й журналювання
- [API-23](API-23-sql-attribution.md) — Коментар-атрибуція на початку SQL

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
