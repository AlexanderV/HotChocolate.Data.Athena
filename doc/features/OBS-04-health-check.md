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

Перевірка викликає `GetWorkGroup` для налаштованого workgroup (або `primary`): це підтверджує
облікові дані, регіон і доступ до Athena й нічого не сканує. Вимкнений workgroup дає `Degraded`,
помилка виклику — `Unhealthy`.

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
