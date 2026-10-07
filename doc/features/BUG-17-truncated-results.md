# BUG-17. Повнота пакетних читань

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

`RequireComplete()` перетворює мовчазне обрізання на помилку `ATHENA_RESULT_TRUNCATED`: запит бере
на один рядок більше за ліміт і відмовляє, якщо той рядок існує. Обов'язково для DataLoader ([SRC-01](SRC-01-relations-with-dataloader.md)):

## Використання

```csharp
await athena.Query<AnimalLog>("logs").WhereIn(l => l.Zone, keys).Take(1000).RequireComplete().ToListAsync(ct);
```

## Особливості й обмеження

- Без `RequireComplete()` запит, якому не вистачило ліміту, повертає перші рядки без жодної ознаки, що їх було більше.
- Запити декларативних зв'язків ([SRC-02](SRC-02-declarative-relations.md)) викликають `RequireComplete()` самі.
- Ліміт задається `Take(...)` і не перевищує `MaxLimit` ([COST-01](COST-01-row-limit.md)).

## Пов'язані пункти

- [SRC-01](SRC-01-relations-with-dataloader.md) — Зв'язки між таблицями без N+1

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
