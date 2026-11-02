# HC-17. Останнє слово сервера: другий етап перехоплювача

| | |
| --- | --- |
| Область | Hot Chocolate |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — у коді |

## Призначення

`IAthenaQueryInterceptor` працював лише до аргументів клієнта: він додавав фільтр рядків, а що клієнт потім вибрав (`take`, `distinct`, `asOf`, групування, колонки), побачити й змінити не міг. Правило «цьому користувачеві не більше ста рядків», «без історії для цієї ролі» або «агрегат лише за такими ключами» не було куди покласти. Другий етап, `ApplyFinal`, виконується одразу після аргументів клієнта: він отримує сутність, поле, користувача й запит у тому вигляді, в якому той піде в Athena, і повертає його як є, змінений або відхиляє.

Ручки в GraphQL немає, бо етап належить серверові: клієнт просто бачить наслідки як звичайні помилки або обмежений результат.

## Використання

Найпростіше — делегат:

```csharp
builder.Services.AddAthenaFinalQuery(final =>
{
    // Не більше ста рядків тому, хто не адміністратор.
    if (final.EntityType == typeof(Order) && final.Principal != "admin")
    {
        return final.Query with { Take = Math.Min(final.Query.Take ?? 100, 100) };
    }

    // Без історії для всіх.
    if (final.Query.TimeTravel is not null)
    {
        throw final.Refuse("Time travel is not available.");
    }

    return final.Query;
});
```

Для складнішого — інтерфейс. Другий етап — метод `ApplyFinal` того самого `IAthenaQueryInterceptor`, що й перший (`Apply`); у нього є реалізація за замовчуванням, тож наявні перехоплювачі працюють, як працювали:

```csharp
public sealed class OrderPolicy(IHttpContextAccessor http) : IAthenaQueryInterceptor
{
    public AthenaQueryDefinition Apply(Type entityType, AthenaQueryDefinition query, IServiceProvider services) => query;

    public AthenaQueryDefinition ApplyFinal(AthenaFinalQuery final)
        => final.EntityType == typeof(Order) && !http.HttpContext!.User.IsInRole("analyst")
            ? final.Query.Where<Order>(o => o.Visibility == "public")
            : final.Query;
}

builder.Services.AddSingleton<IAthenaQueryInterceptor, OrderPolicy>();
```

`AthenaFinalQuery`:

| Член | Що це |
| --- | --- |
| `EntityType` | сутність; для агрегації — сутність, з якої читаються рядки; для зв'язку — дочірня |
| `Field` | координати поля: `Query.orders`, для зв'язку `Zone.logs` |
| `Context` | `IResolverContext` поля: аргументи, вибірка, змінні. Діє, лише поки працює перехоплювач |
| `Services` | сервіси поля |
| `Principal` | орендар або користувач запиту ([TEN-01](TEN-01-client-per-principal.md)), `null`, якщо його не названо |
| `Query` | запит: `Columns`, `Predicates`, `OrderBy`, `Skip`, `Take`, `IsDistinct`, `TimeTravel`, `Sample`, `GroupBy`, `Having`, `IsAggregate`… |
| `Refuse(message)` | помилка з кодом `ATHENA_QUERY_REFUSED`: `throw final.Refuse("…")` |

Змінити запит — повернути його копію (`Query with { Take = 50 }`) або додати умову (`Query.WhereEquals(колонка, значення)`, `Query.Where<T>(e => …)`, `Query.WhereIn(…)`). Кілька перехоплювачів виконуються в порядку реєстрації, кожен бачить результат попереднього.

## Де діє

| Запит | Другий етап |
| --- | --- |
| список, сторінка зі зсувом, курсорна пагінація, `totalCount` | так: поле створює запит один раз через `AthenaQuery<T>`, лічильник бере той самий запит |
| агрегація `AthenaAggregation<T>` | так, над запитом із групуванням, після `.Where()` резолвера |
| агрегація `AthenaAggregate<TSource, TResult>` | так, той самий виклик; окремими тестами не покрито |
| зв'язок | так, запит до дочірньої таблиці з полем зв'язку |
| запит `IAthenaQueryFactory` | ні: клієнта й аргументів у нього немає, діє лише перший етап |

## Особливості й обмеження

- **Етап виконується один раз на запит поля**, а не на кожен SQL-запит: лічильник сторінки й сама сторінка йдуть від одного результату етапу. Те, що резолвер додає після `AthenaQuery<T>` (`.Where()`, `.AllowFullScan()`), стоїть за етапом.
- **Розмір сторінки.** На сторінці зі зсувом клієнтові `skip` і `take` уже в запиті, тож етап бачить їх і може зменшити (`Take`); значення, яке він поставив, має перевагу над аргументами поля. Для курсорної пагінації `first` / `last` читає сторінкувач уже після етапу, тому `Take` там порожній і розмір сторінки не змінюється; обмежувати її слід через `MaxLimit` ([API-20](API-20-settings-layers.md)) або відмовляти за аргументами в `Context`. `Take` понад `MaxLimit` усе одно обрізається.
- **Запит — це текст SQL.** `Columns`, `Predicates`, `GroupBy` — рядки, тож перевіряти, що вибрав клієнт, доводиться за ними або за аргументами в `Context`. Типізована модель запиту — [ARCH-01](../checklist.md).
- **Серверу довірено.** Етап не перевіряє те, що додає перехоплювач (як і фільтр рядків, [SEC-04](SEC-04-column-authorization.md)): умова не проходить авторизатор колонок. Умова на колонку партиції, записана через `WhereEquals`, зараховується перевірці партицій: етап може сам додати партицію, якої клієнт не назвав.
- **Помилка етапу** (будь-який виняток, не лише `Refuse`) зупиняє запит поля до звернення в Athena. `GraphQLException` доходить до клієнта як є; інший виняток стає загальною помилкою Hot Chocolate.
- **Не перевірено.** Запуск на Trino і живій Athena: SQL після етапу той самий, що в запитів без нього.

## Пов'язані пункти

- [SEC-03](SEC-03-row-filters.md) — фільтр рядків, перший етап того ж перехоплювача
- [API-20](API-20-settings-layers.md) — налаштування, що задають межі до етапу; етап діє поверх них
- [SRC-26](SRC-26-client-argument-policy.md) — політика аргументів клієнта; етап вирішує те, що вона не може (за користувачем)
- [AGG-21](AGG-21-aggregation-settings.md) — дозволене в агрегації; рішення на користувача — тут
- [OBS-13](OBS-13-audit-of-refusals.md) — Аудит відмов до запиту: відмова етапу має запис аудиту
- Відкриті пункти [чекліста](../checklist.md): TEN-04 (шар користувача для налаштувань), ARCH-01 (типізована модель запиту), ARCH-03 (один спосіб створення запиту)
