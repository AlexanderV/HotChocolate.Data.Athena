# BUG-12. Загальний дедлайн запиту

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | сервер — у налаштуваннях і на полі |

## Призначення

`QueryTimeout` обмежує лише один запуск запиту в Athena. Але до відповіді запит проходить більше: чекає вільного місця в черзі шлюзу, повторює виклики при тротлінгу, перезапускається після збою, який Athena позначила як тимчасовий, і читає сторінки результату. Кожен перезапуск починав відлік заново, тож із трьома повторами клієнт міг чекати вчетверо довше за `QueryTimeout`, а час у черзі не рахувався взагалі.

`TotalTimeout` — один дедлайн на весь цей шлях.

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.QueryTimeout = TimeSpan.FromMinutes(2);   // один запуск в Athena
    o.TotalTimeout = TimeSpan.FromMinutes(3);   // усе разом: черга, повтори, перезапуски, читання
});

// коротший дедлайн для окремого поля
public IExecutable<Event> GetLatest(IResolverContext context)
    => context.AthenaQuery<Event>("events").WithTimeout(TimeSpan.FromSeconds(20));
```

```json
{
  "message": "The Athena query did not complete within 00:00:20, waiting and retries included.",
  "extensions": { "code": "ATHENA_QUERY_TIMEOUT" }
}
```

| Налаштування | Що обмежує |
| --- | --- |
| `QueryTimeout` | один запуск запиту в Athena, від старту до завершення |
| `TotalTimeout` | усе від виклику до готового результату |
| `.WithTimeout(…)` на полі | те саме, що `TotalTimeout`, для одного поля |
| `QueueTimeout` | лише очікування вільного місця ([PERF-03](PERF-03-bounded-queue.md)) |

## Особливості й обмеження

- `.WithTimeout(…)` лише скорочує: діє коротший із нього й `TotalTimeout`. Подовжити дедлайн для сутності чи поля понад глобальний можна шаром налаштувань — [API-20](API-20-settings-layers.md).
- Типово `TotalTimeout` не заданий, і поведінка лишається попередньою.
- Коли дедлайн минає, запит, що саме виконується в Athena, зупиняється (`StopQueryExecution`) і далі нічого не сканує.
- Якщо дедлайн минув ще в черзі, запит до Athena не стартує; помилка — `ATHENA_QUERY_TIMEOUT`, а не `ATHENA_BUSY`.
- Скасування з боку клієнта лишається скасуванням: воно не перетворюється на помилку тайм-ауту.
- Запити з різними дедлайнами не об'єднуються в один спільний запуск ([PERF-02](PERF-02-single-flight-and-cache.md)): коротший дедлайн обірвав би його для обох.
- `.WithTimeout(…)` є і в агрегацій (`AthenaAggregation<T>`).
- Клієнт може скоротити час усієї операції директивою `@athena(timeout: …)` ([GQL-25](GQL-25-request-directive.md)). Дедлайн для користувача — TEN-04.

## Пов'язані пункти

- [API-01](API-01-query-lifecycle.md) — Життєвий цикл запиту
- [PERF-01](PERF-01-throttling-and-retries.md) — Тротлінг і повтори
- [PERF-03](PERF-03-bounded-queue.md) — Обмежена черга шлюзу
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань
- [GQL-25](GQL-25-request-directive.md) — Директива операції `@athena`
- [TEN-04](TEN-04-user-settings.md) — Шар користувача в налаштуваннях

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
