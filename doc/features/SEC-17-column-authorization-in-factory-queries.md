# SEC-17. Авторизація колонок у запитах фабрики

| | |
| --- | --- |
| Область | Безпека й авторизація |
| Стан | реалізовано |
| Хто керує | сервер — у коді |

## Призначення

Запит можна створити двома шляхами: у резолвері (`context.AthenaQuery<T>`) і поза ним — через `IAthenaQueryFactory` (DataLoader, фонова задача, сервіс). Перший перевіряв колонки через `IAthenaColumnAuthorizer` ([SEC-04](SEC-04-column-authorization.md)), другий — ні: фабрика вибирала всі колонки сутності, і значення колонки, забороненої користувачеві, потрапляло в об'єкт, який потім віддавав резолвер. Тепер фабрика діє за тим самим правилом, що й поле, резолверу якого потрібна вся сутність: колонки, які користувачеві не можна читати, лишаються поза `SELECT`.

## Використання

Авторизатор реєструється один раз і діє на обидва шляхи:

```csharp
public sealed class SalaryAuthorizer(IHttpContextAccessor http) : IAthenaColumnAuthorizer
{
    public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
        => property.Name != nameof(Employee.Salary) || http.HttpContext!.User.IsInRole("hr");
}

builder.Services.AddScoped<IAthenaColumnAuthorizer, SalaryAuthorizer>();
```

```csharp
public class EmployeesByTeamDataLoader(IAthenaQueryFactory athena, IBatchScheduler scheduler, DataLoaderOptions options)
    : GroupedDataLoader<string, Employee>(scheduler, options)
{
    protected override async Task<ILookup<string, Employee>> LoadGroupedBatchAsync(
        IReadOnlyList<string> keys, CancellationToken cancellationToken)
        => (await athena.Query<Employee>("hr.employees")
                .WhereIn(e => e.Team, keys)
                .ToListAsync(cancellationToken))
            .ToLookup(e => e.Team);
}
```

Користувач без ролі `hr`:

```sql
SELECT "id", "name", "team" FROM "hr"."employees" WHERE "team" IN ('core', 'data') LIMIT 100
```

Властивість `Salary` у прочитаних об'єктах лишається зі значенням за замовчуванням (`null`).

Якщо колонка потрібна самому серверу — наприклад, це ключ, за яким завантажувач групує рядки, а користувачеві він не показується, — її додає `.Include(...)`, не питаючи авторизатора:

```csharp
athena.Query<Employee>("hr.employees")
    .Include(e => e.ManagerId)
    .WhereIn(e => e.ManagerId, keys)
```

## Особливості й обмеження

- Авторизатор запитується з видом використання `Select` для кожної колонки сутності. Без зареєстрованого авторизатора вибираються всі колонки, як і раніше.
- Авторизатор береться з області (scope), у якій створено фабрику, тож може залежати від користувача.
- Серверні предикати `.Where(...)` / `.WhereIn(...)` ([SEC-02](SEC-02-server-predicates.md)) і фільтри рядків ([SEC-03](SEC-03-row-filters.md)) авторизатора не питають — свідомо: ними сервер якраз і обмежує користувача, часто за колонкою, якої той не бачить (`tenant`). Значення в такий предикат підставляє код сервера; якщо воно приходить від клієнта, за наслідки відповідає цей код.
- Те саме стосується `.Include(...)` і ключа курсорної пагінації (`ToConnectionAsync(e => e.Id, …)`): колонку обрав сервер, і вона читається. Чи віддавати її клієнтові, вирішує поле GraphQL (`[Authorize]`, [SEC-07](SEC-07-authorization.md)).
- Якщо користувачеві не можна читати жодної колонки сутності, `Query<T>` кидає помилку `ATHENA_COLUMN_FORBIDDEN` і запит не створюється.
- Властивість, що не приймає `null` (`decimal Salary`), для пропущеної колонки має `0` — резолвер не відрізнить це від справжнього нуля. Для колонок, які бувають заборонені, беріть nullable-тип.
- Два шляхи створення запиту лишаються окремим кодом; звести їх до одного — ARCH-03.

## Пов'язані пункти

- [SEC-04](SEC-04-column-authorization.md) — Авторизація колонок у фільтрах, сортуванні й групуванні
- [SEC-02](SEC-02-server-predicates.md) — Серверні предикати
- [SEC-03](SEC-03-row-filters.md) — Глобальні фільтри рядків
- [SRC-01](SRC-01-relations-with-dataloader.md) — Зв'язки через DataLoader
- [HC-10](HC-10-untyped-rows.md) — Запит рядків без класу сутності проходить ті самі права на колонки
- [HC-11](HC-11-dynamic-schema.md) — Поля динамічної схеми проходять ті самі права на колонки
- [OBS-13](OBS-13-audit-of-refusals.md) — Аудит відмов до запиту: відмова запиту фабрики має запис аудиту

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
