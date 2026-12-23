# API-21. Дати й час як параметри виконання

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — `AthenaOptions.ParameterizeTypedLiterals`, на сутність і поле `AthenaSettings.ParameterizeTypedLiterals` |

## Призначення

З `UseExecutionParameters` ([API-03](API-03-execution-parameters.md)) рядкові й числові значення йдуть окремо від тексту запиту, а `DATE '2024-01-15'` і `TIMESTAMP '...'` лишалися в тексті. З `ParameterizeTypedLiterals` вони теж стають параметрами: літерал заміняється на `CAST(? AS тип)`, а значення йде в `ExecutionParameters`. Текст запиту тоді не залежить від дат у фільтрах: однакова форма запиту з різними датами — один і той самий текст.

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.UseExecutionParameters = true;
    o.ParameterizeTypedLiterals = true;
});

// або лише для поля
[UseFiltering]
[AthenaSettings(ParameterizeTypedLiterals = true)]
public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");
```

```sql
-- було:  WHERE "day" >= DATE '2024-01-16' AND "created" < TIMESTAMP '2024-02-01 00:00:00.123 UTC'
WHERE "day" >= CAST(? AS DATE) AND "created" < CAST(? AS TIMESTAMP WITH TIME ZONE)
-- ExecutionParameters: '2024-01-16', '2024-02-01 00:00:00.123 UTC'
```

## Особливості й обмеження

- **Лише сервер, вимкнено за замовчуванням.** Клієнт бачить ті самі відповіді, тож ручки в запиті GraphQL немає. Без `UseExecutionParameters` опція нічого не робить.
- **Які літерали:** `DATE 'рррр-мм-дд'`; `TIMESTAMP 'рррр-мм-дд гг:хх:сс[.дроби]'` з необов'язковою зоною ` UTC` або ` ±гг:хх`; `TIME 'гг:хх:сс[.дроби]'` без зони. Це форми, які пише генератор. Інші форми (`TIMESTAMP '2024-01-15'` без часу, назва зони `Europe/Kyiv`, `TIME` із зоною, `UUID '...'`, `DECIMAL '...'`) лишаються в тексті.
- **Точність зберігається.** Кількість цифр дробової частини задає тип, як у літералі: до трьох цифр — `TIMESTAMP`, чотири й більше — `TIMESTAMP(n)`; те саме для `TIME`. Зона дає `WITH TIME ZONE`.
- Не параметризуються значення в умовах історичного читання таблиці (`FOR TIMESTAMP AS OF ...`) і в `TABLESAMPLE`: вони описують таблицю, а не фільтр. Так само, як для решти літералів ([API-03](API-03-execution-parameters.md)).
- Довжина запиту ([API-08](API-08-query-length-limit.md)) після заміни зазвичай менша: `DATE '2024-01-16'` (17 знаків) стає `CAST(? AS DATE)` (15).
- **Перевірено на Trino 435:** фільтри за `DATE` і `TIMESTAMP` (запит GraphQL) дають ті самі відповіді, що й із вбудованими значеннями, а текст запиту має `CAST(? AS DATE)` і `CAST(? AS TIMESTAMP ...)`. `TIME` і `TIMESTAMP(n)` перевірено лише на рівні тексту запиту й параметрів, на Trino вони не запускалися.
- **Не перевірено на живій Athena:**
  - чи так само приймає Athena `CAST(? AS DATE)` з параметром у вигляді `'2024-01-16'`;
  - чи відсікає вона партиції за умовою `CAST(? AS DATE)`, як за `DATE '...'` (у Trino параметри підставляються до планування й умова згортається в константу, але для Athena це не підтверджено); тому опція вимкнена;
  - ліміти на кількість параметрів.

## Пов'язані пункти

- [API-03](API-03-execution-parameters.md) — Параметризоване виконання
- [API-08](API-08-query-length-limit.md) — Межа довжини SQL
- [COST-02](COST-02-partition-filter-guard.md) — Обов'язкові фільтри за партиціями
- [TYPE-12](TYPE-12-interval-timespan.md) — Літерал інтервалу параметром не стає
- [TYPE-13](TYPE-13-ipaddress.md) — літерал `IPADDRESS '…'` лишається в тексті запиту

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
