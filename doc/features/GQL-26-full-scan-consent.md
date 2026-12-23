# GQL-26. Згода клієнта на повне сканування

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | клієнт у межах сервера: сервер дає полю аргумент, клієнт ним погоджується |

## Призначення

Перевірка партицій ([COST-02](COST-02-partition-filter-guard.md)) не дає прочитати всю таблицю випадково. Інколи прочитати її треба навмисно: звіт за всю історію, пошук рядка, чий день невідомий. Досі це міг дозволити лише сервер — `.AllowFullScan()`, тобто всім і завжди.

Тепер клієнт погоджується на повне сканування явно, у самому запиті, і лише там, де сервер це дав.

## Використання

```csharp
[UseFiltering]
[UseAthenaArguments(AthenaArguments.FullScan | AthenaArguments.Paging)]
public IExecutable<Event> GetEvents(IResolverContext context) => context.AthenaQuery<Event>("events");

[UseAthenaAggregation<Event>(FullScan = true)]                        // агрегація
public Task<IReadOnlyList<AthenaAggregateRow>> GetEventStats(...)

// згенеровані поля (HC-02)
builder.AddAthenaEntity<Event>("events", "events", o => o.Arguments |= AthenaArguments.FullScan);
```

```graphql
{ events(fullScan: true) { id } }
{ events { id } }
```

```sql
SELECT "id" FROM "events" LIMIT 100
```

Другий запит відхиляється, як і раніше, з `ATHENA_PARTITION_FILTER_REQUIRED`, а повідомлення каже, що можна передати `fullScan: true`.

Сервер забирає згоду в політиці аргументів ([SRC-26](SRC-26-client-argument-policy.md)) — глобально, для сутності чи поля:

```csharp
builder.Services.AddAthenaGateway(o => o.Arguments.AllowFullScan = false);

[AthenaSettings(AllowFullScan = false)]
public IExecutable<Event> GetForbidden(IResolverContext context) => ...
```

`fullScan: true` тоді відхиляється з `ATHENA_ARGUMENT_NOT_ALLOWED`.

## Особливості й обмеження

- **Що знімає згода:** всю перевірку партицій цього поля — «хоч одна колонка», обов'язкові колонки, вимогу `eq` / `in` і ширину діапазону ([COST-06](COST-06-partition-column-policy.md), [COST-07](COST-07-partition-range-width.md)). За документацією AWS таблицю з partition projection типу `injected` Athena без рівності однаково не прочитає: тоді запит упаде вже там.
- **Решта меж лишається:** бюджет сканування, кількість запитів, `MaxLimit`, таймаути, квота. Обмежуйте саме ними, скільки може коштувати повне сканування.
- **Умови лишаються.** `where` клієнта, фільтри рядків, серверні предикати й типові умови на колонки, що не є партиціями ([GQL-13](GQL-13-default-filter.md)), діють і з `fullScan: true`: згода дозволяє читати без фільтра по партиції, а не прибирає фільтри. Типові умови, що читають колонку партиції, згода прибирає ([MIX-12](MIX-12-full-scan-defaults.md)): клієнт, який погодився читати все, не мусить сам називати колонку у `where`.
- **Поле з обов'язковим фільтром** ([GQL-12](GQL-12-partition-contract-in-the-schema.md)) вимагає `where` схемою і з цим аргументом: не поєднуйте їх на одному полі.
- **`fullScan: false`, `null` чи без аргументу** — звичайна перевірка. Там, де сервер сам викликав `.AllowFullScan()`, перевірки й так немає; політика `AllowFullScan` цього виклику не стосується, а `fullScan: true` клієнта за забороненої політики відхиляється й там.
- **Зв'язки** мають власну згоду: аргумент на властивості зв'язку (`[UseAthenaArguments(AthenaArguments.FullScan)]`). Згода батьківського поля на пов'язану таблицю не поширюється.
- **Сторінки** треба читати з `fullScan: true` кожну: згода не запам'ятовується в курсорі.
- **Опт-ін Hot Chocolate** (`[RequiresOptIn]`) на аргументі — відкритий пункт HC-16.
- Перевірено юніт-тестами (точний SQL). SQL — той самий запит без умов по партиції, тому окремого прогону на Trino немає.

## Пов'язані пункти

- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [SRC-26](SRC-26-client-argument-policy.md) — Політика аргументів клієнта
- [GQL-07](GQL-07-query-options-as-arguments.md) — Параметри запиту як аргументи поля
- HC-16 — відкритий пункт [чекліста](../checklist.md): opt-in для дорогих полів
- [MIX-12](MIX-12-full-scan-defaults.md) — Згода на повне сканування прибирає типові умови на партиції
- [DX-03](DX-03-roslyn-analyzers.md) — `ATHENA004`: `AllowFullScan()` без пояснення

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
