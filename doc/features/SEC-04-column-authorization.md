# SEC-04. Авторизація колонок у фільтрах, сортуванні й групуванні

| | |
| --- | --- |
| Область | Безпека й авторизація |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

`[Authorize]` на властивості захищає лише її читання. Через `where`, `order` чи `groupBy`
значення забороненої колонки можна вгадати перебором умов. `IAthenaColumnAuthorizer` перевіряє
кожне використання колонки:

## Використання

```csharp
public sealed class SalaryAuthorizer(IHttpContextAccessor http) : IAthenaColumnAuthorizer
{
    public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
        => property.Name != nameof(Employee.Salary) || http.HttpContext!.User.IsInRole("hr");
}

builder.Services.AddScoped<IAthenaColumnAuthorizer, SalaryAuthorizer>();
```

## Особливості й обмеження

`usage` — `Select`, `Filter`, `Sort`, `Group` або `Aggregate`. Відмова повертає
`ATHENA_COLUMN_FORBIDDEN`, запит до Athena не надсилається.

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
