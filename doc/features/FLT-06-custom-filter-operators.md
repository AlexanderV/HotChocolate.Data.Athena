# FLT-06. Власні оператори фільтра

| | |
| --- | --- |
| Область | SQL: фільтри, сортування, оператори |
| Стан | реалізовано |
| Хто керує | клієнт — у межах, які задає сервер |

## Призначення

Власний оператор додається у два кроки: зареєструвати його в конвенції фільтрів і навчити транслятор його SQL-формі.

## Використання

```csharp
public sealed class MyFilterVisitor : PrestoFilterVisitor
{
    public const int SoundsLike = 2001;

    protected override string VisitOperation(string column, IFilterOperationInfo operation)
        => operation.Field.Id == SoundsLike
            ? $"soundex({column}) = soundex({PrestoSqlFormatter.FormatValue(((IFilterValue)operation.Value!).Value)})"
            : base.VisitOperation(column, operation);
}

builder.Services.AddSingleton<PrestoFilterVisitor, MyFilterVisitor>();
builder.Services.AddGraphQLServer().AddAthenaFiltering(c =>
{
    c.Operation(MyFilterVisitor.SoundsLike).Name("soundsLike");
    c.Configure<StringOperationFilterInputType>(t => t.Operation(MyFilterVisitor.SoundsLike).Type<StringType>());
});
```

## Особливості й обмеження

Значення завжди форматуйте через `PrestoSqlFormatter` — так воно буде екрановане.

- Потрібен `AddAthenaFiltering()` ([FLT-03](FLT-03-string-operators.md)): власний оператор реєструється в тій самій конвенції.
- Власний `PrestoFilterVisitor` реєструється як singleton і замінює стандартний для всіх полів.

## Пов'язані пункти

- [FLT-03](FLT-03-string-operators.md) — Розширені оператори рядків
- [FLT-23](FLT-23-disable-filter-operators.md) — Вимкнення окремих операторів фільтра

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
