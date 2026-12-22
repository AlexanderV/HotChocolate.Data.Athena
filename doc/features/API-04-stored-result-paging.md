# API-04. Сторінки зі збереженого результату

| | |
| --- | --- |
| Область | API Athena і життєвий цикл запиту |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | клієнт — `first` / `after`; сервер — вмикає на полі й задає межі |

## Призначення

Курсорна пагінація за ключем ([GQL-05](GQL-05-cursor-paging.md)) і `skip` / `take` ([GQL-04](GQL-04-offset-paging.md)) для кожної сторінки запускають новий запит, і Athena щоразу сканує таблицю й бере за це гроші. Проте результат завершеного запиту Athena зберігає сама, і читати його частинами (`GetQueryResults` з `NextToken`) можна без нового запиту й без сканування.

`ToStoredResultConnectionAsync` робить саме так: перша сторінка запускає запит один раз, наступні читаються з його збереженого результату за `QueryExecutionId`. Усі сторінки бачать той самий знімок даних, тож рядки між сторінками не губляться й не повторюються, навіть без `order`.

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.CursorSigningKey = key;                           // обов'язково: курсор називає запит Athena
    o.StoredResultMaxRows = 10_000;                     // LIMIT запиту, що виконується один раз
    o.StoredResultLifetime = TimeSpan.FromMinutes(15);  // скільки діє курсор; null знімає межу
});

[UsePaging]
[UseFiltering]
[UseSorting]
public Task<Connection<Event>> GetEvents(IResolverContext context, CancellationToken cancellationToken)
    => context.AthenaQuery<Event>("events").ToStoredResultConnectionAsync(context, cancellationToken);
```

```graphql
{ events(first: 100, order: [{ day: DESC }]) { nodes { id } pageInfo { hasNextPage endCursor } } }
```

```sql
SELECT "id" FROM "events" ORDER BY "day" DESC LIMIT 10000   -- один раз
```

```graphql
{ events(first: 100, after: "<endCursor>", order: [{ day: DESC }]) { nodes { id } pageInfo { hasNextPage endCursor } } }
```

Другий запит GraphQL нічого в Athena не запускає: шлюз викликає `GetQueryResults` для запиту з курсора.

Поза резолвером — `athena.Query<Event>("events").ToStoredResultConnectionAsync(first, after)`.

## Особливості й обмеження

- **Курсор завжди підписаний.** Він містить `QueryExecutionId`; без підпису клієнт міг би підставити ідентифікатор чужого запиту й прочитати його результат. Без `CursorSigningKey` метод кидає `InvalidOperationException`. Курсор за ключем (GQL-05) тут не приймається, і навпаки.
- **Курсор дійсний лише для того самого запиту.** Підпис охоплює текст SQL, який шлюз згенерував би зараз: колонки з вибірки, `where`, `order`, фільтри рядків ([SEC-03](SEC-03-row-filters.md)), workgroup. Інша вибірка полів, інший фільтр чи інший орендар — помилка `ATHENA_INVALID_CURSOR`, і сторінки треба почати спочатку. Користувач, чий запит дає той самий SQL, чужим курсором прочитає ті самі рядки, які прочитав би й сам. Якщо доступ обмежує не SQL, а IAM чи Lake Formation, сервер називає суб'єкта запиту ([TEN-01](TEN-01-client-per-principal.md)): підпис охоплює і його, тож курсор іншого суб'єкта відхиляється, а сторінки читаються клієнтом того, хто питає.
- **Дані — знімок.** Рядки такі, якими були під час запуску запиту, і прочитані з тими правами, що діяли тоді. Тому курсор старший за `StoredResultLifetime` (типово 15 хвилин) відхиляється з `ATHENA_INVALID_CURSOR`.
- **Результат обмежений.** Запит виконується з `LIMIT StoredResultMaxRows` (типово 10 000) або з меншим `.Take(n)` з резолвера; сторінки закінчуються на цьому рядку, навіть якщо в таблиці є ще.
- Розмір сторінки — `first`, типово `DefaultLimit`, не більше `MaxLimit`. Один виклик `GetQueryResults` повертає до 1000 рядків разом із заголовком, тож більша сторінка читається кількома викликами.
- Лише вперед: `last` / `before` дають `ATHENA_INVALID_CURSOR`.
- Курсор рядка посеред сторінки (`edges { cursor }`) теж працює: виклик, з якого прийшов рядок, повторюється таким, яким був, і з нього відкидаються вже віддані рядки — це один зайвий виклик `GetQueryResults`. `endCursor` зайвого виклику не робить.
- `hasNextPage` каже «Athena дала токен продовження». Якщо результат закінчився рівно на межі виклику, остання сторінка може виявитися порожньою.
- `totalCount` — окремий `count(*)` при кожному запиті, де його вибрано; він рахує рядки таблиці, а не збереженого результату. Запит, що вибирає лише `totalCount`, результату не зберігає.
- Бюджет байтів і лічильник запитів ([COST-04](COST-04-scan-budget.md)) зачіпає тільки перша сторінка. Читання наступних у черзі шлюзу не стоїть і в `extensions` не потрапляє.
- Кеш у пам'яті й об'єднання однакових запитів ([PERF-02](PERF-02-single-flight-and-cache.md)) тут не діють: два клієнти, що одночасно просять першу сторінку, запустять два запити. Повторне використання результатів самою Athena (`ResultReuseMaxAge`, [API-02](API-02-idempotent-start-and-result-reuse.md)) діє.
- Якщо Athena результату вже не має (видалений із S3, невідомий запит, токен не прийнято), клієнт дістає `ATHENA_INVALID_CURSOR` з порадою почати спочатку; причина йде в журнал.
- Власний `IAthenaQueryRunner` має реалізувати ще й `IAthenaStoredResultRunner`, інакше метод кидає `NotSupportedException`.
- **Не перевірено на живій Athena** (доступу немає; логіку перевірено на підставному клієнті): скільки живе `NextToken`; чи приймає Athena той самий токен повторно. Шлюз повторює токен лише з тим самим `MaxResults`, з яким уже його використав. На Trino цього API немає, інтеграційних тестів пункт не має.

## Пов'язані пункти

- [GQL-05](GQL-05-cursor-paging.md) — Курсорна пагінація (Relay connections)
- [GQL-04](GQL-04-offset-paging.md) — Offset-пагінація з `totalCount`
- [SEC-08](SEC-08-signed-cursors.md) — Підписані курсори
- [API-02](API-02-idempotent-start-and-result-reuse.md) — Ідемпотентний старт і повторне використання результатів
- [API-10](API-10-long-running-queries.md) — Тривалі запити: той самий підпис, інший дескриптор
- [API-11](API-11-streaming-results.md) — Потокове читання результату
- [OBS-13](OBS-13-audit-of-refusals.md) — Аудит відмов до запиту: підроблений чи прострочений курсор має запис аудиту
- [API-13](API-13-result-from-s3.md) — Читання результату з S3 (сторінки збереженого результату завжди через `GetQueryResults`)
- [SEC-13](SEC-13-cursor-encryption.md) — Шифрування вмісту курсора
- [SEC-18](SEC-18-cursor-key-rotation.md) — Ротація ключа підпису курсорів
- [PERF-08](PERF-08-execution-index.md) — Збережений результат читає й екземпляр, який запиту не запускав

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
