# AGG-07. `min_by` / `max_by`: значення з рядка з найбільшим (найменшим) ключем

| | |
| --- | --- |
| Область | SQL: агрегації й аналітика |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | клієнт — полями `maxBy` і `minBy` з аргументом `by` ([AGG-02](AGG-02-client-shaped-aggregations.md)); сервер — `MaxBy`, `MinBy` у C#-описі агрегата і прапорцями `MaxBy`, `MinBy` у `Functions` ([AGG-21](AGG-21-aggregation-settings.md)) |

## Призначення

«Статус найновішого запису рахунку», «перша адреса клієнта», «id найбільшого платежу». `max(x)` і `min(x)` дають саме екстремум колонки, а не значення іншої колонки в тому рядку. Для цього були потрібні віконна функція або підзапит, тепер — один агрегат.

## Використання

**У C#-описі агрегата:**

```csharp
context.AthenaAggregate<Ledger, AccountExtremes>("ledger", g => g
    .Key(r => r.Account, l => l.Account)
    .MaxBy(r => r.Newest, l => l.Note, l => l.Day)         // max_by("note", "day")
    .MinBy(r => r.Oldest, l => l.Note, l => l.Day)         // min_by("note", "day")
    .MaxBy(r => r.Biggest, l => l.Id, l => l.Amount));
```

**З GraphQL** кожне поле значення в `maxBy` і `minBy` приймає обов'язковий аргумент `by` — колонку, за якою обирається рядок:

```graphql
{
  ledgerAggregate(groupBy: [ACCOUNT]) {
    keys { account }
    maxBy { latest: note(by: DAY)  biggest: id(by: AMOUNT) }
    minBy { first: note(by: DAY) }
  }
}
```

```sql
SELECT "account" AS "k_account", max_by("note", "day") AS "maxby_note_day", max_by("id", "amount") AS "maxby_id_amount",
  min_by("note", "day") AS "minby_note_day"
FROM "ledger" GROUP BY "account" LIMIT 100
```

Псевдоніми (`latest`, `biggest`) дають змогу взяти те саме поле за різними колонками в одному запиті. `by` може бути й змінною (`$by: LedgerField!`).

## Особливості й обмеження

- **Два значення.** Колонка значення береться з `AggregateFields`, колонка `by` — теж: обидві проходять перевірку `IAthenaColumnAuthorizer` як `Aggregate` ([SEC-04](SEC-04-column-authorization.md)), на обох діє маска користувача ([SEC-10](SEC-10-column-masking.md)). Заборонена колонка `by` дає `ATHENA_COLUMN_FORBIDDEN` до звернення до Athena.
- **У `having` і `order` ці функції не називаються:** там функція задається одним `field`, а їй потрібні два. Enum `AthenaAggregateFunction` їх не містить. Умова за значенням, яке дає `max_by`, — окремий випадок, не зроблений цим пунктом.
- **Рядки, де `by` має `NULL`, пропускаються** (перевірено на Trino: `max_by('b', 1)` проти `max_by('a', NULL)` дає `b`); коли всі `by` порожні, результат `NULL`. Якщо в обраному рядку порожнє саме значення, результат теж `NULL`.
- **Рівні `by` дають довільний із рівних рядків:** рушій не гарантує, який саме. Для детермінованого результату обирайте `by`, унікальний у групі, або склейте пріоритет у виразі `[AthenaExpression]`.
- **Тип результату** — тип колонки значення (як у `min` і `max`), завжди з можливим `null`.
- Форма `max_by(x, y, n)` — масив `n` значень — не додана: вона належить до [AGG-15](../checklist.md).
- **Нове в схемі.** Кожна сутність отримує в типі групи поля `maxBy` і `minBy` (зі всіма значеннями колонок як полями). Прибрати їх можна прапорцями `Functions` без `MinBy`, `MaxBy`. Enum `AthenaAggregateFunction` від цього не змінюється.
- Перевірено модульними тестами (SQL, схема, псевдоніми, змінна, доступ до колонок) і на Trino 435 (рядок з найбільшим і найменшим ключем-датою й сумою, значення типу `date`, вибір колонки з GraphQL).

## Пов'язані пункти

- [AGG-01](AGG-01-aggregations.md) — Агрегації
- [AGG-02](AGG-02-client-shaped-aggregations.md) — Агрегації, якими керує GraphQL-запит
- [AGG-21](AGG-21-aggregation-settings.md) — Що сервер дозволяє в агрегації з GraphQL
- [AGG-06](AGG-06-conditional-aggregates.md) — Умовні агрегати
- [AGG-08](AGG-08-collecting-aggregates.md) — Збиральні агрегати
- [AGG-23](AGG-23-conditions-on-aggregate-fields.md) — Умова клієнта на полі функції агрегації
- [AGG-13](AGG-13-statistical-aggregates.md) — Так само поле значення має аргумент з другою колонкою (`x`)

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
