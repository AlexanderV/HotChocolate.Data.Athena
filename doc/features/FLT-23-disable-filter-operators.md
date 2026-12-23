# FLT-23. Вимкнення окремих операторів фільтра

| | |
| --- | --- |
| Область | SQL: фільтри, сортування, оператори |
| Стан | реалізовано; на живій Athena не стосується (рішення шлюзу) |
| Хто керує | лише сервер: `AddAthenaFiltering(disabledOperators: …)` — для схеми; `FilterOperators` у налаштуваннях і `[AthenaSettings(DisabledFilterOperators = …)]` — для сутності, поля, операції, користувача |

## Призначення

`AddAthenaFiltering()` додає всі оператори одразу, зокрема дорогі: `matches` (`regexp_like`) читає кожен рядок колонки, `icontains` не використовує жодного індексу, а вкладені `some` над великими масивами важкі. Не кожен сервер хоче давати їх усім клієнтам, усім таблицям чи всім користувачам. Тепер оператор можна прибрати зі схеми або заборонити там, де він не потрібен.

## Використання

**Прибрати зі схеми** — оператор зникає з усіх типів фільтра, клієнт його не бачить, а запит із ним не проходить валідацію:

```csharp
.AddAthenaFiltering(disabledOperators: ["matches", "icontains"])
```

**Заборонити політикою** — оператор лишається в схемі, але фільтр із ним відхиляється помилкою `ATHENA_FILTER_OPERATOR_DISABLED` (повідомлення «The operator `matches` is not available here.»). Налаштування за [API-20](API-20-settings-layers.md): глобально, на сутність, поле, операцію ([COST-18](COST-18-operation-settings.md)), користувача ([TEN-04](TEN-04-user-settings.md)); вужчий шар перекриває ширший.

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.FilterOperators["matches"] = false;                                                   // скрізь
    o.Entities["AccessLog"] = new AthenaSettings { FilterOperators = { ["matches"] = true } };   // але не на журналі
});

[UseFiltering]
[AthenaSettings(DisabledFilterOperators = ["matches", "some"])]                              // на цьому полі
public IExecutable<Order> GetOrders(IResolverContext context) => context.AthenaQuery<Order>("orders");

builder.Services.AddAthenaUserSettings(c => c.Principal == "free"
    ? new AthenaUserSettings { Query = { FilterOperators = { ["matches"] = false } } }      // для безкоштовних користувачів
    : null);
```

Конфігурація (`appsettings.json`) прив'язується так само: `"FilterOperators": { "matches": false }`.

## Особливості й обмеження

- **Ім'я оператора — те, що в схемі:** `eq`, `neq`, `in`, `nin`, `gt`, `contains`, `startsWith`, `some`, `all`, `none`, `any`, `and`, `or`, `matches`, `ieq`, `icontains`, `hasKey`, `inLast`, `year`, `sameMonthAs`, власні оператори ([FLT-06](FLT-06-custom-filter-operators.md)). Ім'я працює у всіх типах фільтра: `contains` вимикається і для рядків, і для елементів масивів.
- **Дві різні речі.** Прибрання зі схеми — глобальне, бо типи фільтрів (наприклад, `StringOperationFilterInput`) спільні для всіх сутностей: окремий тип під кожну сутність чи поле схема не дозволяє. Тож «лише на цьому полі» чи «лише для цього користувача» — це політика: оператор у схемі лишається, а запит з ним відхиляється, і схема показує те, чого використати не вдасться.
- **Політика діє скрізь, де оператор вживається:** у `where` поля, у `and` / `or`, усередині `some` / `all` / `none`, у зрізі масиву у відповіді ([FLT-10](FLT-10-array-arguments.md)), у фільтрах мап ([FLT-04](FLT-04-map-filters.md)), полів JSON ([FLT-05](FLT-05-json-field-filters.md)), відносного часу й частин дати ([FLT-08](FLT-08-relative-time-bounds.md), [FLT-09](FLT-09-date-part-filters.md)). Перевірка іде до побудови SQL: в Athena нічого не відправляється.
- **Лише додавання й перекриття, без «усі, крім».** Невказаний оператор увімкнений. `true` на вужчому шарі вмикає його знову.
- **Помилка в імені нічого не вимикає.** Ім'я з одруківкою (`mathces`) не збігається ні з чим. Це знаходить `AddAthenaSettingsCheck()` ([HC-01](HC-01-settings-consistency-check.md)): ім'я, якого немає в жодному типі фільтра схеми, потрапляє у знахідки. Порожнє ім'я зупиняє запуск вузла ([DX-01](DX-01-options-validation.md)). Ім'я, прибране зі схеми через `disabledOperators`, такою знахідкою теж стане, якщо його ще й вказано в `FilterOperators`: достатньо одного місця.
- **Помилка для клієнта.** Він бачить код `ATHENA_FILTER_OPERATOR_DISABLED` і ім'я оператора; що саме заборонив сервер для інших полів чи користувачів, не видно.
- Перевірено модульними тестами (схема, політика на кожному шарі, користувач, усі місця, де оператор вживається, перевірка імен). Рушія вони не торкаються: на Trino окремо не запускали.

## Пов'язані пункти

- [FLT-03](FLT-03-string-operators.md) — Розширені оператори рядків
- [FLT-06](FLT-06-custom-filter-operators.md) — Власні оператори фільтра
- [API-20](API-20-settings-layers.md) — Шари серверних налаштувань
- [TEN-04](TEN-04-user-settings.md) — Шар користувача в налаштуваннях
- [SEC-05](SEC-05-filter-complexity-limits.md) — Обмеження складності фільтра
- [FLT-13](FLT-13-like-operator.md) — Чотири оператори `like` вимикаються окремо

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
