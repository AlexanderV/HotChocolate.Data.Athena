# GQL-01. Проєкція: лише запитані поля

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | клієнт — у GraphQL-запиті |

## Призначення

У `SELECT` потрапляють тільки ті колонки, поля яких клієнт назвав у запиті. Athena бере гроші за прочитані колонки, тому це прямо зменшує вартість.

## Використання

```graphql
{ zooLogs { id species } }
```

```sql
SELECT "id", "species" FROM "zoo_db"."analytics_logs" LIMIT 100
```

## Особливості й обмеження

- Нічого вмикати не потрібно: `context.AthenaQuery<T>(table)` читає набір полів із запиту сам.
- Вкладений об'єкт (`row`) читається лише вибраними полями ([TYPE-03](TYPE-03-row-subfield-projection.md)).
- Для зв'язків до вибірки додається колонка-ключ, навіть якщо клієнт її не просив ([SRC-02](SRC-02-declarative-relations.md)).
- Поле з власним резолвером оголошує потрібні колонки атрибутом `[AthenaRequires]` — [SRC-05](SRC-05-resolver-field-columns.md); без оголошення вибираються всі колонки.

## Пов'язані пункти

- [SRC-02](SRC-02-declarative-relations.md) — Декларативні зв'язки
- [SRC-05](SRC-05-resolver-field-columns.md) — Колонки для полів-резолверів
- [TYPE-03](TYPE-03-row-subfield-projection.md) — Проєкція підполів `row`
- [GQL-10](GQL-10-interfaces-and-unions.md) — Інтерфейси та union над таблицею з дискримінатором

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
