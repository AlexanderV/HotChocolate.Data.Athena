# SEC-10. Маскування колонок

| | |
| --- | --- |
| Область | Безпека й авторизація |
| Стан | реалізовано |
| Хто керує | сервер — у коді; клієнт працює з маскованим значенням як зі звичайним полем |

## Призначення

Авторизація колонок ([SEC-04](SEC-04-column-authorization.md)) відповідає лише «так» або «ні»: запит, що називає заборонену колонку, відхиляється цілком. Часто потрібно інше — показати поле, але не його справжнє значення: хеш замість адреси пошти, останні чотири цифри телефону, зарплату, округлену до тисяч.

Маска замінює колонку виразом, який обчислює сама Athena. Справжнє значення не потрапляє ні у відповідь, ні в шлюз. Усе, що клієнт робить із маскованою колонкою, — читає, фільтрує, сортує, групує, агрегує — відбувається з маскованим значенням, тож перебором умов справжнє значення не вгадати.

## Використання

Маска на колонку з умовою для поточного запиту:

```csharp
builder.Services
    .AddAthenaColumnMask<Employee, string?>(
        e => e.Email,
        AthenaColumnMask.Sha256(),
        when: services => !services.GetRequiredService<IHttpContextAccessor>().HttpContext!.User.IsInRole("hr"))
    .AddAthenaColumnMask<Employee, string?>(e => e.Phone, AthenaColumnMask.KeepLast(4))   // без умови — для всіх
    .AddAthenaColumnMask<Employee, decimal?>(e => e.Salary, AthenaColumnMask.Null, when: services => …);
```

```graphql
{ employees(where: { email: { eq: "5d41…" } }, order: [{ email: ASC }]) { id email phone } }
```

```sql
SELECT "id",
       lower(to_hex(sha256(to_utf8("email")))) AS "email",
       regexp_replace("phone", '.(?=.{4})', '*') AS "phone"
FROM "employees"
WHERE (lower(to_hex(sha256(to_utf8("email"))))) = '5d41…'
ORDER BY "email" ASC
LIMIT 100
```

Власна логіка — сервіс `IAthenaColumnMasker` (маски для багатьох сутностей, правила з бази, ролі):

```csharp
public sealed class PiiMasker(IHttpContextAccessor http) : IAthenaColumnMasker
{
    public AthenaColumnMask? GetMask(Type entityType, PropertyInfo property)
        => property.IsDefined(typeof(PiiAttribute)) && !http.HttpContext!.User.IsInRole("privacy")
            ? AthenaColumnMask.Null
            : null;   // null — колонку видно як є
}

builder.Services.AddScoped<IAthenaColumnMasker, PiiMasker>();
```

### Маски

| Маска | SQL | Для яких властивостей |
| --- | --- | --- |
| `AthenaColumnMask.Null` | `IF(false, "salary")` — `NULL` типу колонки | будь-які, що приймають `null`; також масиви й `row` |
| `AthenaColumnMask.Sha256()` | `lower(to_hex(sha256(to_utf8("email"))))` | текст |
| `AthenaColumnMask.Sha256("сіль")` | `…to_utf8(concat('сіль', "email"))…` | текст |
| `AthenaColumnMask.KeepLast(4)` | `regexp_replace("phone", '.(?=.{4})', '*')` | текст |
| `AthenaColumnMask.KeepFirst(1, '#')` | `regexp_replace("name", '(?<=.{1}).', '#')` | текст |
| `AthenaColumnMask.Replace("^[^@]+", "***")` | `regexp_replace("email", '^[^@]+', '***')` | текст |
| `AthenaColumnMask.Sql("round({0}, -3)")` | `round("salary", -3)`; `{0}` — колонка | будь-які: результат має пасувати до типу властивості |

## Особливості й обмеження

- **Маска діє на все, що просить клієнт:** вибірку, `where`, `order`, ключі й агрегати `[UseAthenaAggregation<T>]`, сторінки, поля з власним резолвером (вони дістають масковане значення в об'єкті сутності), запити `IAthenaQueryFactory`. Фільтр `email: { eq: "a@b.c" }` порівнює хеш із текстом і нічого не знаходить — це навмисно.
- **Сервер бачить справжні значення.** Серверні предикати `.Where(...)` / `.WhereIn(...)`, фільтри рядків і агрегації, описані в коді (`AthenaAggregate<TSource, TResult>`), порівнюють і обчислюють справжню колонку. `.Include(...)` теж читає справжнє значення — для себе; не додавайте так колонку, яку клієнт може вибрати.
- **Маскований ключ.** Зв'язок `[AthenaRelation]`, ключ якого (з боку батька чи дитини) масковано, і курсорна пагінація з маскованим ключем відхиляються з `ATHENA_COLUMN_FORBIDDEN`: для них потрібне справжнє значення, а воно опинилося б в об'єкті, який бачить клієнт. Сортувати сторінки за маскованою колонкою можна.
- **Обчислювані колонки маскуються слідом.** `[AthenaExpression("lower(\"email\")")]` читає масковане значення `email`, коли її масковано: маска підставляється у вираз. Виняток задає сервер властивістю `InheritAccess = false` — [SEC-15](SEC-15-computed-column-access.md).
- **Перевірка партицій.** Фільтр за маскованою колонкою партиції фільтром по партиції не вважається: порівняння з обчисленим значенням партицій не відсікає.
- **`Sha256` без солі** не захищає значення, які можна перебрати: телефон чи адресу пошти знаходять, хешуючи кандидатів. Сіль, якої клієнт не знає, це унеможливлює; однакові значення при цьому лишаються однаковими, тож за хешем можна групувати й рахувати унікальні.
- **`Null` і тип властивості.** Властивість має приймати `null` (`string?`, `decimal?`) або мати `[AthenaColumn(NullHandling = AthenaNullHandling.UseDefault)]`; інакше запит завершується помилкою ще до звернення до Athena, а виняток у журналі сервера називає властивість і маску. Так само — текстова маска на нетекстовій властивості. Це помилка налаштування сервера, тому клієнт її подробиць не бачить.
- **Заборона сильніша за маску.** Колонку, яку `IAthenaColumnAuthorizer` заборонив, запит не читає зовсім — маска цього не пом'якшує.
- **Кілька масок на колонку:** діє перша з тих, чия умова виконалась, у порядку реєстрації.
- **Кеш шлюзу й повторне використання результатів** розрізняють масковані й немасковані запити: їхній SQL різний.
- **`Sql(...)` — текст SQL сервера.** Ніколи не складайте його з того, що надіслав клієнт. Підсумковий запит проходить ту саму перевірку «рівно один `SELECT`» ([SEC-01](SEC-01-sql-injection-protection.md)).
- Маски перевірено на Trino 435 (значення хешу, шаблони, `NULL` у вибірці, фільтрі, сортуванні й групуванні); на живій Athena — ні.

## Пов'язані пункти

- [SEC-04](SEC-04-column-authorization.md) — Авторизація колонок: відмова замість маски
- [SEC-15](SEC-15-computed-column-access.md) — Обчислювані колонки успадковують захист колонок, які читають
- [SEC-17](SEC-17-column-authorization-in-factory-queries.md) — Авторизація колонок у запитах фабрики
- [SEC-09](SEC-09-server-predicate-expressions.md) — Серверні предикати: порівнюють справжні значення
- [SEC-03](SEC-03-row-filters.md) — Глобальні фільтри рядків
- [MIX-09](MIX-09-aggregate-relations.md) — Зв'язок у типі результату агрегації: агрегат сервера групує за справжнім ключем
- [MIX-10](MIX-10-aggregation-key-relations.md) — Зв'язок у `keys` клієнтської агрегації: маскований ключ групи відхиляє зв'язок

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
