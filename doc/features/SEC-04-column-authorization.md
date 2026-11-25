# SEC-04. Авторизація колонок у фільтрах, сортуванні й групуванні

| | |
| --- | --- |
| Область | Безпека й авторизація |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

`[Authorize]` на властивості захищає лише її читання. Через `where`, `order` чи `groupBy` значення забороненої колонки можна вгадати перебором умов. `IAthenaColumnAuthorizer` перевіряє кожне використання колонки:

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

`usage` — `Select`, `Filter`, `Sort`, `Group` або `Aggregate`. Відмова повертає `ATHENA_COLUMN_FORBIDDEN`, запит до Athena не надсилається.

- Поле, резолверу якого потрібна вся сутність, і запити `IAthenaQueryFactory` заборонені для читання колонки не відхиляють, а лишають поза `SELECT` — [SEC-17](SEC-17-column-authorization-in-factory-queries.md).
- Коли вибірка не називає жодної колонки (лише `__typename`), читається перша дозволена; якщо дозволеної немає, запит відхиляється — [BUG-31](BUG-31-fallback-column-authorization.md).
- Перевіряється те, що попросив клієнт. Серверні предикати `.Where(...)` / `.WhereIn(...)`, фільтри рядків і `.Include(...)` авторизатора не питають: це рішення коду сервера.
- Обчислювана колонка `[AthenaExpression]` вимагає того самого дозволу на кожну колонку, яку читає її вираз, — [SEC-15](SEC-15-computed-column-access.md).

## Пов'язані пункти

- [SEC-17](SEC-17-column-authorization-in-factory-queries.md) — Авторизація колонок у запитах фабрики
- [SEC-10](SEC-10-column-masking.md) — Маскування колонок: показати поле без справжнього значення замість відмови
- [SEC-15](SEC-15-computed-column-access.md) — Обчислювані колонки успадковують захист колонок, які читають
- [SEC-02](SEC-02-server-predicates.md) — Серверні предикати
- [OBS-13](OBS-13-audit-of-refusals.md) — Аудит відмов до запиту: відмова в праві на колонку має запис аудиту
- [SRC-13](SRC-13-sort-by-related-column.md) — Сортування батьківських рядків за колонкою пов'язаної таблиці

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
