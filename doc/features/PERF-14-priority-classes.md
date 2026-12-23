# PERF-14. Класи пріоритету запитів у черзі шлюзу

| | |
| --- | --- |
| Область | Стійкість, кеш і продуктивність |
| Стан | реалізовано; без оголошених класів нічого не змінюється |
| Хто керує | сервер — класи (`PriorityClasses`: workgroup, місце в черзі, межа місць), їх призначення сутності, полю, операції чи користувачу (`Priority` у шарах [API-20](API-20-settings-layers.md)) і `WithPriority` у коді; клієнт — лише `@athena(priority: REPORT)`, і лише клас, який сервер дозволив обирати та який не терміновіший за призначений |

## Призначення

Черга шлюзу ([PERF-03](PERF-03-bounded-queue.md), [TEN-06](TEN-06-fair-concurrency.md)) однакова для всіх запитів: звіт на півгодини і запит, на який чекає людина, стоять у ній за одним правилом, і коли всі місця зайняті звітами, інтерактивний запит чекає. Workgroup теж був один на шлюз або `WithWorkGroup` у коді сервера: ні шар налаштувань, ні клієнт не могли сказати «цей запит — звіт, його місце в workgroup `reports`».

Клас — це ім'я, за яким сервер зв'язує три речі: workgroup, у якому біжать запити класу, їхнє місце в черзі (ранг) і межу місць, які клас може тримати одночасно. Сервер призначає клас, як і будь-яке інше налаштування шару. Клієнт може лише опустити свій запит на менш терміновий клас із тих, що сервер дозволив обирати. Це єдиний спосіб, яким клієнт впливає на workgroup: він називає клас, а workgroup у класу вказав сервер.

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.MaxConcurrentQueries = 20;
    o.WorkGroup = "main";

    o.PriorityClasses["INTERACTIVE"] = new AthenaPriorityClass { Rank = 0, WorkGroup = "interactive" };
    o.PriorityClasses["REPORT"] = new AthenaPriorityClass
    {
        Rank = 10,                    // вільне місце спершу дістається запиту з меншим рангом
        WorkGroup = "reports",        // свій workgroup: ліміти, бюджет і метрики Athena окремо
        MaxConcurrentQueries = 15,    // звіти не тримають більше 15 з 20 місць
        ClientSelectable = true       // клієнт може обрати цей клас
    };

    o.Priority = "INTERACTIVE";       // клас запитів, яким жоден шар не призначив інший
    o.Fields["Query.salesReport"] = new AthenaSettings { Priority = "REPORT" };
});

builder.Services.AddGraphQLServer().AddAthenaDirective();
```

Клас можна призначити і атрибутом, і для користувача, і для відомої операції, і в коді запиту:

```csharp
[AthenaSettings(Priority = "REPORT")]
public IExecutable<Order> GetOrderReport(IResolverContext context) => context.AthenaQuery<Order>("orders");

public IExecutable<Order> GetExport(IResolverContext context) => context.AthenaQuery<Order>("orders").WithPriority("REPORT");

services.AddAthenaUserSettings(c => c.Principal == "batch-user" ? new AthenaUserSettings { Query = { Priority = "REPORT" } } : null);
```

Клієнт опускає свій запит:

```graphql
query @athena(priority: REPORT) {
  orders(take: 1000) { id }
}
```

Класи читаються й з конфігурації (`Athena:PriorityClasses:REPORT:Rank`, `…:WorkGroup`, `…:MaxConcurrentQueries`, `…:ClientSelectable`, `Athena:Priority`).

## Черга

- **Ранг.** Вільне місце отримує той, хто чекає, з найменшим рангом класу; запит без класу має ранг 0. Серед запитів одного рангу суб'єкти беруть місця по колу, як у [TEN-06](TEN-06-fair-concurrency.md). У межах одного суб'єкта запити стоять за рангом, а за однакового рангу — за надходженням: звіт, що прийшов раніше, пропускає вперед інтерактивний запит цього ж суб'єкта.
- **Межа місць класу.** `MaxConcurrentQueries` класу — скільки його запитів може бігти одночасно. Запит понад межу чекає, хоча місця вільні, і не затримує інші класи: місце, яке він узяти не може, отримує наступний. Так `MaxConcurrentQueries = 15` у класу звітів лишає інтерактивним запитам 5 місць із 20. Загальна межа шлюзу `MaxConcurrentQueries` і межа суб'єкта діють як і раніше.
- **Без старіння.** Менш терміновий запит чекає стільки, скільки більш термінові тримають усі місця, його захищає лише межа місць класу та `QueueTimeout` (`ATHENA_BUSY`). Хто хоче гарантувати звітам місця, обмежує більш терміновий клас.
- **Ліміт черги.** `MaxQueuedQueries` рахує тих, хто чекає, з усіх класів разом; переповнення й очікування понад межу — `ATHENA_BUSY`, як і раніше.
- Черга живе в одному процесі шлюзу, між екземплярами вона не узгоджується.

## Workgroup

- Запит бігає у workgroup, названому для нього в коді (`WithWorkGroup`); якщо такого немає — у workgroup його класу; якщо немає й цього — у `WorkGroup` параметрів. Клас без `WorkGroup` лишає workgroup параметрів.
- Результати різних workgroup кеш не змішує, як і раніше ([PERF-02](PERF-02-single-flight-and-cache.md)). Сам клас у ключ кешу не входить: той самий SQL у тому самому workgroup ділить результат між класами. Тому запит, що приєднується до виконання, яке вже почав інший ([PERF-02](PERF-02-single-flight-and-cache.md)), не стає в чергу сам, а чекає на те виконання — у класі того, хто почав першим.
- Workgroup класів перевіряє [API-06](API-06-workgroup-check-at-startup.md) під час старту разом із `WorkGroup` параметрів.

## Що вирішує клас запиту

Сервер призначає клас, як і інші налаштування шарів [API-20](API-20-settings-layers.md): `Priority` у параметрах шлюзу, для сутності (`Entities`), для поля (`Fields` чи `[AthenaSettings(Priority = …)]`), для відомої операції (`Operations`) і для користувача ([TEN-04](TEN-04-user-settings.md)); вужчий шар має останнє слово. `WithPriority` у коді запиту стоїть перед класом з усіх шарів.

Вибір клієнта діє на всі запити операції і не терміновіший за призначений. Клієнт може обрати той самий клас або менш терміновий (ранг не менший); запит без призначеного класу вважається рангу 0.

- Клас, якого сервер не дозволив обирати (`ClientSelectable = false`), не входить до переліку `AthenaPriority` у схемі: запит із ним не пройде перевірку документа.
- Клас терміновіший за призначений — `ATHENA_ARGUMENT_NOT_ALLOWED` із поясненням, жоден запит до Athena не йде.
- Аргумент `priority` є в директиві лише тоді, коли є хоча б один клас, який клієнт може обрати. `AddAthenaDirective(d => d.Priority = false)` прибирає його зі схеми. Значення клієнта читає лише директива: `IAthenaRequestLimitsProvider` класу не призначає.
- Змінна підходить: `query($p: AthenaPriority) @athena(priority: $p)`.

## Помилки налаштування

Перевіряє [DX-01](DX-01-options-validation.md) під час старту: ім'я класу має бути ім'ям схеми (літери, цифри, `_`, не з цифри), межа місць не менша за 1, `WorkGroup` не порожній, клас не `null`, а `Priority` у параметрах, сутності, полі чи операції називає оголошений клас (регістр не важливий). Клас, якого немає, у відповіді користувача (`AddAthenaUserSettings`) зупиняє запит помилкою налаштувань, як і інша хибна відповідь цієї функції; так само `WithPriority` з іменем, якого не оголошено. У схемі клас пишеться великими літерами (`report` → `REPORT`), а в записі аудиту й у `AthenaStatement.Priority` лишається таким, як оголошено.

Аудит ([OBS-02](OBS-02-audit.md)): запис має `Priority` — клас, у якому йшов запит, `null` без класу.

## Чого немає

- Старіння запитів і гарантованих місць для менш термінового класу: лише межа місць більш термінового.
- Узгодження черги між екземплярами шлюзу.
- Метрики за класами: вимір `Priority` і вимір `WorkGroup` (workgroup класу) вмикає сервер у [OBS-05](OBS-05-metric-dimensions.md); окремих метрик класів нема.
- Перевірки на справжній Athena (workgroup `interactive` і `reports` там мають існувати; їх перевіряє лише API-06 і лише під час старту).

## Пов'язані пункти

- [TEN-06](TEN-06-fair-concurrency.md) — Справедливий розподіл паралелізму: класи доповнюють чергу суб'єктів
- [PERF-03](PERF-03-bounded-queue.md) — Обмежена черга шлюзу
- [PERF-02](PERF-02-single-flight-and-cache.md) — Кеш не розрізняє класи, лише workgroup
- [PERF-09](PERF-09-max-age-argument.md) — Інший вибір клієнта в директиві `@athena`
- [GQL-25](GQL-25-request-directive.md) — Директива `@athena`
- [API-20](API-20-settings-layers.md) — Клас призначається шарами
- [TEN-04](TEN-04-user-settings.md) — Клас для користувача
- [API-06](API-06-workgroup-check-at-startup.md) — Workgroup класів перевіряються під час старту
- [DX-01](DX-01-options-validation.md) — Перевірка класів
- [OBS-02](OBS-02-audit.md) — `Priority` у записі аудиту
- [OBS-05](OBS-05-metric-dimensions.md) — Клас пріоритету як вимір метрик
- [OBS-11](OBS-11-deep-readiness-check.md) — Workgroup класів перевіряє готовність

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
