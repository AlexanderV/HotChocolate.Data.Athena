# SRC-02. Декларативні зв'язки

| | |
| --- | --- |
| Область | SQL: джерела, зв'язки, формати таблиць |
| Стан | реалізовано |
| Хто керує | клієнт — у межах, які задає сервер |

## Призначення

Зв'язок оголошується атрибутом на властивості — без ручного DataLoader і резолвера ([SRC-01](SRC-01-relations-with-dataloader.md)):

## Використання

```csharp
public class Zone
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public string? KeeperId { get; set; }

    [AthenaRelation("logs", nameof(Id), nameof(AnimalLog.Zone))]     // один до багатьох
    [UseFiltering]
    [UseSorting]
    public List<AnimalLog> Logs { get; set; } = [];

    [AthenaRelation("keepers", nameof(KeeperId), nameof(Keeper.Id))] // багато до одного
    public Keeper? Keeper { get; set; }
}
```

Аргументи атрибута: таблиця дочірньої сутності, властивість-ключ батьківської сутності, властивість-ключ дочірньої; ключ із кількох колонок пишуть через кому — `"Region,Number"` ([SRC-12](SRC-12-composite-relation-keys.md)). Тип властивості визначає кратність: колекція — «до багатьох», одиничний тип — «до одного».

```graphql
{ zones { name logs(where: { species: { neq: "x" } }, order: [{ id: ASC }]) { id species } keeper { name } } }
```

```sql
SELECT "name", "id", "keeperid" FROM "zones" LIMIT 100
SELECT "id", "species", "zone" FROM "logs" WHERE "species" <> 'x' AND "zone" IN ('A', 'B') ORDER BY "id" ASC LIMIT 1001
SELECT "name", "id" FROM "keepers" WHERE "id" IN ('k-1') LIMIT 1001
```

## Особливості й обмеження

- На кожний зв'язок іде один запит на всю сторінку батьківських рядків, скільки б їх не було.
- Дочірній запит керується клієнтом так само, як звичайний: вибираються лише запитані колонки (плюс ключ зв'язку), діють `where` і `order` поля зв'язку.
- З батьківської таблиці для зв'язку читається лише його ключ, а не всі колонки.
- Діють глобальні фільтри рядків ([SEC-03](SEC-03-row-filters.md)), авторизація колонок ([SEC-04](SEC-04-column-authorization.md)), перевірка партицій ([COST-02](COST-02-partition-filter-guard.md)) і бюджети ([COST-04](COST-04-scan-budget.md), [COST-05](COST-05-query-count-limit.md)). Якщо дочірня таблиця партиціонована, а ключ зв'язку — не партиція, клієнт має додати фільтр по партиції в `where` зв'язку, або зв'язок оголошується з `AllowFullScan = true`.
- Пакетний запит читає не більше `MaxLimit` дочірніх рядків і повертає `ATHENA_RESULT_TRUNCATED`, якщо їх більше ([BUG-17](BUG-17-truncated-results.md)), — мовчазного обрізання немає. Обмеження «не більше N на кожного батька» — `take` на полі зв'язку й `MaxPerParent` ([SRC-03](SRC-03-rows-per-parent.md)).
- Зв'язок «до одного» з малої таблиці можна читати разом із батьками одним запитом: `Join = true` ([SRC-09](SRC-09-join-for-to-one-relations.md)).
- Лише кількість і підсумки пов'язаних рядків, а не самі рядки, читає агрегат зв'язку: той самий запит на всю сторінку, але з `GROUP BY` за ключем ([MIX-03](MIX-03-relation-aggregates.md)).
- Властивість зі зв'язком не є колонкою: вона не вибирається з батьківської таблиці. Фільтр батьківських рядків за дочірніми (`zones(where: { logs: { some: … } })`) — [SRC-08](SRC-08-filter-by-related-rows.md).

## Пов'язані пункти

- [SRC-03](SRC-03-rows-per-parent.md) — Не більше N дочірніх рядків на кожного батька
- [MIX-03](MIX-03-relation-aggregates.md) — Кількість і агрегати дочірніх рядків на кожного батька
- [COST-10](COST-10-relation-partition-pushdown.md) — Партиції батьків у запиті зв'язку: дочірня таблиця не сканується повністю
- [API-08](API-08-query-length-limit.md) — Межа довжини SQL: пакет ключів, що не вміщається в один запит, розбивається
- [BUG-17](BUG-17-truncated-results.md) — Повнота пакетних читань
- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [COST-04](COST-04-scan-budget.md) — Бюджет сканування на GraphQL-запит
- [COST-05](COST-05-query-count-limit.md) — Ліміт запитів на GraphQL-запит
- [SEC-03](SEC-03-row-filters.md) — Глобальні фільтри рядків
- [SEC-04](SEC-04-column-authorization.md) — Авторизація колонок у фільтрах, сортуванні й групуванні
- [SRC-01](SRC-01-relations-with-dataloader.md) — Зв'язки між таблицями без N+1
- [SRC-08](SRC-08-filter-by-related-rows.md) — Фільтр батьківських рядків за пов'язаною таблицею
- [SRC-09](SRC-09-join-for-to-one-relations.md) — `JOIN` для зв'язків «до одного»
- [SRC-12](SRC-12-composite-relation-keys.md) — Складені ключі зв'язків
- [SRC-29](SRC-29-relation-settings.md) — Налаштування зв'язку на сервері
- [MIX-09](MIX-09-aggregate-relations.md) — Зв'язок у типі результату агрегації
- [MIX-10](MIX-10-aggregation-key-relations.md) — Зв'язок у `keys` клієнтської агрегації

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
