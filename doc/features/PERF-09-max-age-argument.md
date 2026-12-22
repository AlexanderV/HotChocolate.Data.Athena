# PERF-09. Вік результату: аргумент `maxAge` і `.WithMaxAge()`

| | |
| --- | --- |
| Область | Стійкість, кеш і продуктивність |
| Стан | реалізовано; агрегації й зв'язки аргументу не мають |
| Хто керує | клієнт — аргументом `maxAge` поля, лише звужуючи; сервер — прапорцем аргументу, політикою `AthenaArgumentPolicy`, шарами строків і `.WithMaxAge()` |

## Призначення

Шлюз тримає результат у кеші `CacheDuration` ([PERF-02](PERF-02-single-flight-and-cache.md)), а Athena повторно використовує результат до `ResultReuseMaxAge` ([API-02](API-02-idempotent-start-and-result-reuse.md)). Раніше клієнт не міг сказати, що йому для цього поля потрібні свіжіші дані, окрім директиви на всю операцію ([GQL-25](GQL-25-request-directive.md)). Тепер він каже це аргументом поля, а сервер — у коді.

## Використання

```csharp
[UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.MaxAge)]
[AthenaSettings(MinMaxAgeSeconds = 30, DefaultMaxAgeSeconds = 120)]
public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");
```

```graphql
{ orders(maxAge: 0) { id } }      # свіжі дані: повз кеш шлюзу й повторне використання Athena (якщо сервер це дозволив)
{ orders(maxAge: 60) { id } }     # результат не старший за хвилину
{ orders { id } }                 # типове значення сервера
```

`maxAge` — секунди. Він лише **звужує** налаштовані строки: кеш шлюзу й повторне використання в Athena діють коротше з тих двох, `CacheDuration` (чи `ResultReuseMaxAge`) і `maxAge`. Кеш чи повторне використання, яких сервер не вмикав, `maxAge` не вмикає; більший за серверний `maxAge` нічого не змінює. Athena рахує вік повторного використання цілими хвилинами, тож `maxAge` менший за хвилину вимикає його.

Сервер у коді:

```csharp
public IExecutable<Order> GetOrders(IResolverContext context)
    => context.AthenaQuery<Order>("orders").WithMaxAge(TimeSpan.FromSeconds(45));
```

`.WithMaxAge(...)` звужує так само й не питає політики клієнта; коли є і він, і `maxAge` клієнта (і `@athena(maxAge:)` операції), діє найкоротший вік. `WithMaxAge(TimeSpan.Zero)` — завжди свіжі дані. Той самий метод є в запитів фабрики `IAthenaQueryFactory`.

## Керування

| Що | Де |
| --- | --- |
| є аргумент чи ні | прапорець `AthenaArguments.MaxAge` у `[UseAthenaArguments]` і в `Arguments` налаштувань сутності `AddAthenaEntity` (список і сторінка зареєстрованої сутності) |
| дозвіл | `AllowMaxAge = false` у політиці: аргумент лишається в схемі, але запит із ним відхиляється (`ATHENA_ARGUMENT_NOT_ALLOWED`) |
| межа знизу | `MinMaxAge` (в `[AthenaSettings]` — `MinMaxAgeSeconds`): клієнт не може просити свіжіших даних, ніж це; менше відхиляється (`ATHENA_ARGUMENT_OUT_OF_RANGE`). Свіжі дані не беруться з кешу й коштують сканування, тож межа захищає від клієнта, що кожним запитом обходить кеш |
| типове значення | `DefaultMaxAge` (`DefaultMaxAgeSeconds`): вік, поки клієнт не надішле свій; `Timeout.InfiniteTimeSpan` (від'ємне число в атрибуті) знімає його вужчим шаром |
| шари | ті самі, що в [SRC-26](SRC-26-client-argument-policy.md) й [API-20](API-20-settings-layers.md): глобально, сутність, поле, конфігурація, код |

## Особливості й обмеження

- **`maxAge: 0` — кожен виклик іде до Athena:** кеш шлюзу ([PERF-02](PERF-02-single-flight-and-cache.md)) такого запиту не віддає, а повторне використання результату в Athena вимкнено.
- **Типове значення — не межа:** клієнт може попросити більший вік, ніж `DefaultMaxAge`, аж до серверного строку. Типове значення діє лише на полях, які мають аргумент.
- Від'ємний `maxAge` клієнта відхиляється (`ATHENA_ARGUMENT_OUT_OF_RANGE`); від'ємні `MinMaxAge`, `DefaultMaxAge` — помилка сервера на старті, як і решта хибних політик ([DX-01](DX-01-options-validation.md)).
- Не зроблено: аргумент на полях агрегації й на полях зв'язків; окремий вік для кешу шлюзу й для повторного використання в Athena.

- Перевірено юнит-тестами з підміненим виконавцем запитів і справжнім кешем шлюзу над ним; на справжній Athena не запускалося. `maxAge` не змінює SQL, лише строки, з якими запит іде до кешу й до Athena.

## Пов'язані пункти

- [PERF-12](PERF-12-stale-while-revalidate.md) — `maxAge` скорочує і вікно протермінованого результату
- [SRC-26](SRC-26-client-argument-policy.md) — Політика аргументів: `AllowMaxAge`, `MinMaxAge`, `DefaultMaxAge`
- [GQL-25](GQL-25-request-directive.md) — Директива операції `@athena(maxAge:)` діє на всю операцію, аргумент — на поле
- [PERF-02](PERF-02-single-flight-and-cache.md) — Кеш шлюзу, строк якого звужується
- [API-02](API-02-idempotent-start-and-result-reuse.md) — Повторне використання результатів в Athena, вік якого звужується
- [API-20](API-20-settings-layers.md) — Шари налаштувань
- [GQL-07](GQL-07-query-options-as-arguments.md) — Параметри запиту як аргументи поля

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
