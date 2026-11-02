# HC-01. Узгодження налаштувань Hot Chocolate і шлюзу

| | |
| --- | --- |
| Область | Hot Chocolate |
| Стан | реалізовано |
| Хто керує | сервер — у налаштуваннях |

## Призначення

Шлюз і Hot Chocolate мають по своєму набору меж, і вони не знають одна про одну. Дві розбіжності помітні лише клієнтові, а розробник дізнається про них із чужої скарги:

- Hot Chocolate скасовує запит через `ExecutionTimeout` (типово 30 с), а шлюз дозволяє запиту до Athena йти `QueryTimeout` (типово 2 хв). Запит завершується раніше за межу шлюзу: клієнт бачить помилку таймауту Hot Chocolate, а не `ATHENA_QUERY_TIMEOUT`, і жодна межа шлюзу не спрацьовує. Запит до Athena при цьому зупиняється (скасування доходить до виконавця), але уже сплачений за те, що встиг просканувати.
- Поле зі сторінками дозволяє `first` / `take` до `MaxPageSize` (типово 50), а шлюз віддає не більше `MaxLimit` рядків (типово 1000). Якщо `MaxPageSize` більший, клієнт просить сторінку, якої шлюз не дасть: він мовчки відрізає її до `MaxLimit`, і сторінка виходить коротшою за запитану, із `hasNextPage: true`.
- Шлюз не читає `DefaultPageSize` Hot Chocolate: коли клієнт не надіслав `first`, сторінка має `DefaultLimit` рядків. Розробник, що задав `[UsePaging(DefaultPageSize = 20)]`, чекає двадцяти, а отримує сто.

Перевірка порівнює ці налаштування, коли Hot Chocolate створює виконавець запитів схеми, і або попереджає в журналі, або не дає схемі запуститися. Athena вона не викликає.

## Використання

```csharp
builder.Services.AddAthenaGateway(o => o.SettingsCheck.Mode = AthenaStartupCheckMode.Fail);   // Off | Warn (типово) | Fail

builder.Services
    .AddGraphQLServer()
    .AddQueryType<Query>()
    .ModifyRequestOptions(o => o.ExecutionTimeout = TimeSpan.FromMinutes(3))
    .AddAthenaSettingsCheck();
```

Без `AddAthenaSettingsCheck()` перевірки немає. Режим типово `Warn`: кожна знахідка — попередження в журналі (категорія `HotChocolate.Data.Athena.AthenaSettingsChecker`), схема запускається. У режимі `Fail` виконавець не створюється, а хост не стартує:

```text
InvalidOperationException: The Athena settings check failed:
Hot Chocolate cancels a request after 00:00:30 (ExecutionTimeout), but AthenaOptions lets an Athena statement run for QueryTimeout (00:02:00): …
The field `Query.events` accepts pages of up to 5000 rows (MaxPageSize of Hot Chocolate), but the gateway returns at most 1000 rows per query (MaxLimit): a client that asks for more gets 1000 rows and `hasNextPage: true`. Lower MaxPageSize or raise MaxLimit.
```

Ту саму перевірку можна викликати самому, наприклад у тесті розгортання:

```csharp
var findings = new AthenaSettingsChecker(Options.Create(athenaOptions)).Check(executor.Schema);
```

### Що порівнюється

| Hot Chocolate | Шлюз | Знахідка |
| --- | --- | --- |
| `ExecutionTimeout` схеми | `QueryTimeout` і `TotalTimeout` (якщо задано) | таймаут шлюзу більший за `ExecutionTimeout`: він ніколи не спрацює |
| `MaxPageSize` поля зі сторінками | `MaxLimit` цього поля | сторінка, яку дозволяє Hot Chocolate, довша за ту, що віддасть шлюз |
| `DefaultPageSize` поля зі сторінками | `DefaultLimit` цього поля | розробник задав розмір сторінки за замовчуванням, а шлюз його не читає і дає `DefaultLimit` рядків |

Таймаути порівнюються для кожного рівня окремо: глобальні `AthenaOptions`, кожен рівень з `AthenaOptions.Entities` і `AthenaOptions.Fields` (`ConfigureAthenaEntity`, `ConfigureAthenaField`), `[AthenaSettings]` на резолвері поля й на класі сутності. Рівень судять лише за тими таймаутами, які він задає сам: рівень без `QueryTimeout` і `TotalTimeout` знахідки не дає, а той, що задає лише один, не відповідає за другий (його перевіряє рівень, де він заданий).

`MaxLimit` і `DefaultLimit` поля — остаточні значення після всіх рівнів ([API-20](API-20-settings-layers.md)). Тип у ключах `Fields` — це ім'я типу в схемі: `Query`, якщо тип названо так (`AddQueryType(d => d.Name("Query"))`), інакше ім'я класу.

## Особливості й обмеження

- **Нічого для клієнта.** Це перевірка конфігурації сервера; ручки в GraphQL немає.
- **Коли виконується.** Hot Chocolate створює виконавець схеми, і саме тоді працює перевірка. У 16.6.7 це робить служба розігріву (`RequestExecutorWarmupService`) під час старту хоста, тож у режимі `Fail` хост не запускається (перевірено тестом на `IHostedService`). Якщо розігрів вимкнено (`UseSkipWarmupExecution()`), виконавця створює перший запит і виняток дістанеться першому клієнтові; цей випадок не перевірено.
- **`ExecutionTimeout` не можна вимкнути.** Hot Chocolate підставляє мінімум 100 мс замість нуля й `Timeout.InfiniteTimeSpan`; щоб прибрати розбіжність, його треба підняти.
- **Поле Athena визначається за типом, а не за вмістом резолвера.** Перевірка бачить поля, на яких Hot Chocolate зберіг налаштування сторінок (`[UsePaging]`, `[UseOffsetPaging]`), і бере сутність із типу, що повертає резолвер (`IExecutable<T>`, `Connection<T>`, `CollectionSegment<T>`, `Task<…>`, масив). Поле зі сторінками, що читає не з Athena, дасть помилкову знахідку, якщо його `MaxPageSize` більший за `MaxLimit`; вимкніть перевірку або піднімайте `MaxLimit`. Зв'язки без власних сторінок і агрегації (`take` без `MaxPageSize`) не перевіряються.
- **`DefaultPageSize`, який ніхто не міняв, знахідкою не є.** Hot Chocolate має свій (10), `DefaultLimit` шлюзу — 100, тож вони розходяться в кожному незайманому полі. Перевірка мовчить, коли `DefaultPageSize` дорівнює 10 або `DefaultLimit` поля. Розмір сторінки, рівний саме 10, розробник задати не відрізнить від типового: це відомий пропуск. Узгодити розміри можна й інакше — чи не читати шлюзові `DefaultLimit` на полях зі сторінками зовсім — але це зміна типової поведінки, окремий пункт.
- **Менший `MaxPageSize` за `MaxLimit` — не розбіжність.** Сторінки коротші за межу шлюзу, а списки (`take`) і далі доходять до `MaxLimit`.
- **Рівні `[AthenaSettings]` на класі сутності** перевіряються, лише коли сутність видно з типу резолвера. Сутність, що читається тільки через `IAthenaQueryFactory`, перевіряється, якщо її рівень задано в `AthenaOptions.Entities`.
- **Рівні не складаються.** Сутність із `QueryTimeout` 5 хв і поле з `TotalTimeout` 1 хв перевіряються кожне окремо поверх глобальних налаштувань; результат їхнього накладання перевірка не рахує.
- **Таймаут запиту клієнта** (`@athena(timeout: …)`, [GQL-25](GQL-25-request-directive.md)) лише звужує серверну межу, тому перевірки не потребує.

## Пов'язані пункти

- [API-20](API-20-settings-layers.md) — рівні налаштувань, з яких складається `MaxLimit` і таймаути поля
- [API-06](API-06-workgroup-check-at-startup.md), [API-07](API-07-table-check-at-startup.md) — перевірки під час старту, що звіряють шлюз з Athena; ця звіряє його з Hot Chocolate
- [GQL-04](GQL-04-offset-paging.md), [GQL-05](GQL-05-cursor-paging.md) — пагінація, розмір сторінки якої перевіряється
- [GQL-25](GQL-25-request-directive.md) — директива запиту, що звужує таймаут
