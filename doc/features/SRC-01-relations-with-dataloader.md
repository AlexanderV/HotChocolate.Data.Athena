# SRC-01. Зв'язки між таблицями без N+1

| | |
| --- | --- |
| Область | SQL: джерела, зв'язки, формати таблиць |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

Зв'язок — це поле з власним резолвером, яке читає дочірні рядки через DataLoader. Скільки б батьківських рядків не повернув запит, до Athena йде один дочірній запит з `IN (...)`, а не по запиту на кожний рядок. Поза резолвером поля запит створює `IAthenaQueryFactory`:

## Використання

```csharp
public class Zone
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }

    public async Task<IEnumerable<AnimalLog>> GetLogsAsync(LogsByZoneDataLoader loader, CancellationToken ct)
        => await loader.LoadAsync(Id, ct) ?? [];
}

public class LogsByZoneDataLoader(IAthenaQueryFactory athena, IBatchScheduler scheduler, DataLoaderOptions options)
    : GroupedDataLoader<string, AnimalLog>(scheduler, options)
{
    protected override async Task<ILookup<string, AnimalLog>> LoadGroupedBatchAsync(
        IReadOnlyList<string> keys, CancellationToken ct)
    {
        var logs = await athena.Query<AnimalLog>("logs").WhereIn(l => l.Zone, keys).Take(1000).ToListAsync(ct);
        return logs.ToLookup(l => l.Zone);
    }
}
```

```graphql
{ zones { name logs { id } } }
```

```sql
SELECT "id", "name" FROM "zones" LIMIT 100
SELECT "id", "zone", "species" FROM "logs" WHERE "zone" IN ('A', 'B') LIMIT 1000
```

## Особливості й обмеження

- Якщо батьківський тип має поле з резолвером, для нього вибираються всі колонки: резолверу може знадобитися будь-яка з них (тут — `id`).
- `IAthenaQueryFactory.Query<T>` вибирає всі колонки, які користувачеві можна читати ([SEC-17](SEC-17-column-authorization-in-factory-queries.md)), і не бачить аргументів поля; фільтр і сортування клієнта до дочірнього запиту не застосовуються. Якщо ключ групування заборонений користувачеві, додайте його через `.Include(...)`.
- Пакетний запит теж обмежений `MaxLimit`. Якщо дочірніх рядків більше, решта мовчки не потрапить у відповідь, тому ставте `Take` і `MaxLimit` з запасом або обмежуйте батьківську сторінку.
- SQL-`JOIN` не генерується: кожна таблиця читається окремим запитом.
- Список ключів, з яким запит перевищив би межу довжини SQL в Athena, розбивається на кілька запитів — [API-08](API-08-query-length-limit.md).
- **Тип результату агрегації.** Властивість типу результату `AthenaAggregate<TSource, TResult>` теж може бути зв'язком: ключ групи веде до рядка довідника, а ключі всіх груп читаються одним запитом ([MIX-09](MIX-09-aggregate-relations.md)).

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
