# TEN-04. Шар користувача в налаштуваннях

| | |
| --- | --- |
| Область | Багато орендарів |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | лише сервер: `AddAthenaUserSettings`; клієнт може тільки звузити запит директивою `@athena` ([GQL-25](GQL-25-request-directive.md)) |

## Призначення

Шари [API-20](API-20-settings-layers.md) (глобально, сутність, поле) і операція ([COST-18](COST-18-operation-settings.md)) однакові для всіх, хто питає. Але орендар із більшим тарифом має право на більший `MaxLimit`, внутрішній аналітик — на довший таймаут і окремий workgroup, анонімний відвідувач — на жорсткіший бюджет. Тепер сервер дає функцію, яка бачить, для кого виконується запит, і вже злиті значення всіх попередніх шарів, а повертає те, що для цього користувача змінюється. Її відповідь — останній шар перед `.WithSettings(...)` у коді резолвера.

## Використання

```csharp
builder.Services.AddAthenaPrincipal(sp => sp.GetRequiredService<ITenant>().Id);

builder.Services.AddAthenaUserSettings(context =>
{
    var plan = context.Services.GetRequiredService<IPlans>().Of(context.Principal);

    return plan.IsPremium
        ? new AthenaUserSettings
        {
            Query = { MaxLimit = context.Current.MaxLimit * 10, WorkGroup = "premium", TotalTimeout = TimeSpan.FromMinutes(10) },
            MaxScannedBytesPerRequest = 1L * 1024 * 1024 * 1024 * 1024,
            MaxQueriesPerRequest = 50
        }
        : null;     // нічого не змінювати
});
```

`Query` — будь-які `AthenaSettings`: межі, зсув, workgroup, місце результатів ([TEN-03](TEN-03-output-location-per-principal.md)), таймаути, кеш, політика аргументів клієнта ([SRC-26](SRC-26-client-argument-policy.md)), `AuditDetail` ([OBS-02](OBS-02-audit.md)). `MaxScannedBytesPerRequest` і `MaxQueriesPerRequest` — бюджет усього запиту GraphQL, як у [COST-18](COST-18-operation-settings.md).

Що функція отримує (`AthenaUserSettingsContext`):

| Поле | Значення |
| --- | --- |
| `Principal` | суб'єкт запиту ([TEN-01](TEN-01-client-per-principal.md)), `null` — ніхто конкретно |
| `Current` | значення, які склали попередні шари: глобальні, сутність, поле й операція. Копія: змінювати її можна, нічого не зміниться, — значення повертають із функції |
| `EntityType` | сутність запиту; `null`, коли питають про бюджет усього запиту |
| `FieldKey` | `Query.orders`; `null` поза резолвером (`IAthenaQueryFactory`) і для бюджету запиту |
| `OperationHash` | хеш документа операції ([COST-18](COST-18-operation-settings.md)) |
| `Services` | сервіси запиту |

Замість функції можна зареєструвати власну реалізацію `IAthenaUserSettingsProvider` (scoped).

## Порядок шарів

1. `AthenaOptions` — глобально;
2. сутність (атрибут, конфігурація);
3. поле (атрибут, конфігурація);
4. операція (`Operations[хеш]`);
5. **користувач** (`AddAthenaUserSettings`);
6. `.WithSettings(...)`, `.WithWorkGroup(...)`, `.WithTimeout(...)` та інші виклики в коді резолвера.

Користувач має останнє слово над шарами сервера: він може значення як зменшити, так і збільшити. Бюджет запиту: користувач, інакше операція, інакше глобальний; клієнт і далі може тільки звузити його директивою.

## Особливості й обмеження

- **Функцію викликають на кожен запит і ще раз на бюджет усього запиту GraphQL.** Вона має бути швидкою й для того самого користувача давати те саме: довідник тарифів у пам'яті чи кеш, а не звернення до бази на кожен виклик.
- **Значення, які не змогли б запустити вузол, зупиняють запит, а не вузол:** функція повертає `MaxLimit = 0` чи `MaxQueriesPerRequest = 0` — запит завершується помилкою, до Athena нічого не йде. Правила ті самі, що й під час старту ([DX-01](DX-01-options-validation.md)). Тексту помилки клієнт не бачить без `IncludeErrorDetails` ([SEC-14](SEC-14-client-error-policy.md)).
- **Код резолвера сильніший за користувача.** `.WithSettings(...)`, `.WithWorkGroup(...)` у резолвері перекривають те, що сказала функція: це рішення розробника, а не клієнта. Клієнт на шар користувача не впливає: директива `@athena` лише звужує запит.
- **Що не входить у шар:** паралелізм, черга, затримка повторів ([TEN-06](TEN-06-fair-concurrency.md) дає межу й частку суб'єкта), ключ підпису курсорів, база й каталог, вікно пакетування зв'язків ([SRC-29](../checklist.md)); квоти сканування на день і місяць ([TEN-02](TEN-02-scan-quota.md)) — окремий постачальник.
- **Запит поза резолвером** (`IAthenaQueryFactory`) питає функцію з сутністю, але без `FieldKey`. Агрегації, зв'язки й сторінки питають її так само, як звичайний запит поля.
- Перевірка `AddAthenaSettingsCheck()` ([HC-01](HC-01-settings-consistency-check.md)) шар користувача не обчислює: він залежить від запиту.
- Відповідь функції не потрапляє в запис аудиту як окрема величина; у ньому видно її наслідок (workgroup, суб'єкт, байти).
- Перевірено на підставних виконавцях запитів: порядок шарів, значення `Current`, бюджет запиту, відмову через недійсні значення, запити фабрики. З живою Athena шар не запускали.

## Пов'язані пункти

- [PERF-14](PERF-14-priority-classes.md) — Функція може призначити користувачу клас пріоритету (`Priority`)
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань
- [COST-18](COST-18-operation-settings.md) — Налаштування й бюджет відомої операції
- [TEN-01](TEN-01-client-per-principal.md) — Клієнт Athena на орендаря чи користувача
- [TEN-02](TEN-02-scan-quota.md) — Квота сканування на орендаря чи користувача
- [TEN-03](TEN-03-output-location-per-principal.md) — Місце результатів на орендаря чи користувача
- [TEN-06](TEN-06-fair-concurrency.md) — Справедливий розподіл паралелізму між суб'єктами
- [SRC-26](SRC-26-client-argument-policy.md) — Політика аргументів клієнта
- [GQL-25](GQL-25-request-directive.md) — Директива запиту `@athena`
- [DX-01](DX-01-options-validation.md) — Перевірка налаштувань під час старту
- [FLT-20](FLT-20-ignore-case-sorting.md) — `SortIgnoreCase` діє й на шарі користувача
- [OBS-08](OBS-08-slow-query-log.md) — пороги повільних запитів можна задати й на користувача (`AthenaSettings.SlowQueries`)

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
