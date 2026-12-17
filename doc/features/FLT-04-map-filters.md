# FLT-04. Фільтри за `map`

| | |
| --- | --- |
| Область | SQL: фільтри, сортування, оператори |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | клієнт — у `where`; сервер — типи значень, для яких є фільтр (`BindAthenaMap`) |

## Призначення

Колонка `map(varchar, V)` читається як `Dictionary<string, V>` ([TYPE-02](TYPE-02-complex-types.md)), а у відповіді виглядає списком записів `{ key value }`. Фільтрувати за нею Hot Chocolate не вміє: для `Dictionary` він не будує типу фільтра, і властивість доводилося виключати з фільтра. Тепер мапа фільтрується так, як відповідь її показує: як список записів, плюс окремий оператор для наявності ключа.

## Використання

Потрібен `AddAthenaFiltering()`.

| GraphQL | SQL |
| --- | --- |
| `attributes: { some: { key: { eq: "color" }, value: { eq: "red" } } }` | `any_match(map_entries("attributes"), x -> x[1] = 'color' AND x[2] = 'red')` |
| `attributes: { all: { value: { startsWith: "a" } } }` | `all_match(map_entries("attributes"), x -> x[2] LIKE 'a%' ESCAPE '\')` |
| `attributes: { none: { key: { in: ["a", "b"] } } }` | `none_match(map_entries("attributes"), x -> x[1] IN ('a', 'b'))` |
| `attributes: { hasKey: "color" }` | `contains(map_keys("attributes"), 'color')` |
| `attributes: { any: true }` / `any: false` | `cardinality("attributes") > 0` / `= 0` |
| `counters: { some: { key: { eq: "hits" }, value: { gt: 10 } } }` | `any_match(map_entries("counters"), x -> x[1] = 'hits' AND x[2] > 10)` |

`key` і `value` приймають усі оператори своїх типів, зокрема `matches`, `icontains`, `neqOrNull` ([FLT-03](FLT-03-string-operators.md), [FLT-07](FLT-07-null-safe-negation.md)). Умови всередині одного `some` / `all` / `none` стосуються **одного запису**: `some: { key: { eq: "color" }, value: { eq: "red" } }` — запис «color = red», а не будь-який ключ `color` і будь-яке значення `red`.

Схема має по одному типу фільтра на тип значення: `StringMapFilterInput`, `Int32MapFilterInput`, `Int64MapFilterInput`, `DoubleMapFilterInput`, `BooleanMapFilterInput` і типи записів до них (`StringMapEntryFilterInput`…). Для інших типів значень сервер вмикає фільтр сам:

```csharp
.AddAthenaFiltering(convention => convention.BindAthenaMap<Guid>())
```

## Особливості й обмеження

- **Лише мапи з рядковими ключами** (`Dictionary<string, V>`, `IDictionary<string, V>`, `IReadOnlyDictionary<string, V>`). Мапи з іншими ключами — [TYPE-17](../checklist.md); їх, як і словники зі значеннями без фільтра, у `where` немає ([HC-07](HC-07-untranslatable-schema.md)).
- **Фільтр — це перебір записів.** `some` / `all` / `none` перебирають `map_entries(колонка)`. Окремого пошуку за ключем через `element_at` фільтр не робить: запис за ключем виражається умовою `some` з `key: { eq: … }`, а значення `NULL` при наявному ключі відрізняється від відсутнього ключа так само, як у відповіді.
- **Порожня мапа й `all`.** `all` над порожньою мапою істинне (як у `all_match` для порожнього масиву); рядок, де мапа `NULL`, не підходить жодному з `some` / `all` / `none` / `hasKey`: умова невідома. `any: false` знаходить порожні мапи, але не `NULL`.
- **Фільтр не рахується фільтром по партиції** ([COST-02](COST-02-partition-filter-guard.md)), як і інші умови всередині значень. Умови входять у межі складності ([SEC-05](SEC-05-filter-complexity-limits.md)): кожна умова — у `MaxPredicates`, `some` / `all` / `none` — у `MaxDepth`, `hasKey` — одна умова.
- Колонка перевіряється авторизацією й масками так само, як інші ([SEC-04](SEC-04-column-authorization.md), [SEC-10](SEC-10-column-masking.md)).
- Значення `Guid` порівнюється як рядок, без `UUID '…'`: `[AthenaColumn(Uuid = true)]` ([TYPE-06](TYPE-06-uuid-literal.md)) на мапу не діє; для мап `uuid` це не перевірено на рушії.
- Функції `map_keys` і `map_entries` додано до переліку функцій, дозволених у згенерованому SQL ([SEC-11](SEC-11-sql-source-check.md)).
- `hasKey: null` — помилка, а не «усі рядки».
- Перевірено модульними тестами (текст SQL, межі фільтра, схема) і на Trino 435 (15 запитів до таблиці з мапами: наявність ключа, значення, `all` на порожній мапі, `NULL`). Athena engine v3 — це Trino, але на живій Athena це не запускали.

## Пов'язані пункти

- [FLT-02](FLT-02-array-and-nested-filters.md) — Фільтри за масивами і вкладеними структурами
- [FLT-03](FLT-03-string-operators.md) — Розширені оператори рядків
- [TYPE-02](TYPE-02-complex-types.md) — Складні типи
- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [SEC-05](SEC-05-filter-complexity-limits.md) — Обмеження складності фільтра
- [SEC-11](SEC-11-sql-source-check.md) — Перевірка джерел у згенерованому SQL
- [FLT-05](FLT-05-json-field-filters.md) — Фільтри за JSON у рядковій колонці
- [TYPE-06](TYPE-06-uuid-literal.md) — Колонка `uuid` і літерал `UUID '…'`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
