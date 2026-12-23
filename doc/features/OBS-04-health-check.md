# OBS-04. Health check

| | |
| --- | --- |
| Область | Спостережуваність і аудит |
| Стан | реалізовано |
| Хто керує | сервер — у коді або налаштуваннях |

## Призначення

Health check і метрики (кількість запитів, черга, просканований обсяг).

## Використання

```csharp
builder.Services.AddHealthChecks().AddAthena();
app.MapHealthChecks("/health");
```

## Особливості й обмеження

Перевірка викликає `GetWorkGroup` для налаштованого workgroup (або `primary`): це підтверджує облікові дані, регіон і доступ до Athena й нічого не сканує. Вимкнений workgroup дає `Degraded`, помилка виклику — `Unhealthy`.

Версію рушія, межу сканування й місце результатів того самого workgroup перевіряє старт застосунку — [API-06](API-06-workgroup-check-at-startup.md).
- [OBS-11](OBS-11-deep-readiness-check.md) — Глибока перевірка готовності: liveness і readiness окремо

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
