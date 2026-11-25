# SRC-04. Проєкція, фільтр і сортування в запитах зв'язків

| | |
| --- | --- |
| Область | SQL: джерела, зв'язки, формати таблиць |
| Стан | реалізовано |
| Хто керує | клієнт — у GraphQL-запиті |

## Призначення

Дочірнім запитом зв'язку (`[AthenaRelation]`, [SRC-02](SRC-02-declarative-relations.md)) клієнт керує так само, як звичайним: сам вибирає поля, фільтрує й сортує.

## Використання

```csharp
[AthenaRelation("logs", nameof(Id), nameof(AnimalLog.Zone))]
[UseFiltering]
[UseSorting]
public List<AnimalLog> Logs { get; set; } = [];
```

```graphql
{ zones { name logs(where: { species: { neq: "x" } }, order: [{ id: ASC }]) { id species } } }
```

```sql
SELECT "id", "species", "zone" FROM "logs" WHERE "species" <> 'x' AND "zone" IN ('A', 'B') ORDER BY "id" ASC LIMIT 1001
```

## Особливості й обмеження

- Вибираються лише запитані колонки плюс ключ зв'язку (`"zone"`).
- Аргументи `where` та `order` з'являються на полі зв'язку, якщо на властивості стоять `[UseFiltering]` і `[UseSorting]`.
- Умова клієнта об'єднується з умовою на ключі через `AND` і діє на весь пакет батьківських рядків.
- Обмеження «не більше N дочірніх рядків на кожного батька» — [SRC-03](SRC-03-rows-per-parent.md): рядки рахуються в порядку `order` поля зв'язку.

## Пов'язані пункти

- [SRC-02](SRC-02-declarative-relations.md) — Декларативні зв'язки
- [SRC-03](SRC-03-rows-per-parent.md) — Не більше N дочірніх рядків на кожного батька
- [SRC-08](SRC-08-filter-by-related-rows.md) — Фільтр батьківських рядків за пов'язаною таблицею

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
