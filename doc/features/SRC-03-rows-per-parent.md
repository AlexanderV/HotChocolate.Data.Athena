# SRC-03. Не більше N дочірніх рядків на кожного батька

| | |
| --- | --- |
| Область | SQL: джерела, зв'язки, формати таблиць |
| Стан | реалізовано |
| Хто керує | клієнт — `skip` і `take` на полі зв'язку, де сервер їх увімкнув; сервер — межа `MaxPerParent` |

## Призначення

Пов'язані рядки всіх батьків сторінки читаються одним пакетним запитом ([SRC-02](SRC-02-declarative-relations.md)). Звичайні `skip` / `take` обмежили б увесь пакет, тому раніше на зв'язку вони були заборонені ([BUG-23](BUG-23-paging-arguments-on-relations.md)). Тепер ці аргументи рахують рядки кожного батька окремо: «три останні записи журналу для кожної зони» — це й далі один запит до Athena на всю сторінку зон.

## Використання

```csharp
public class Zone
{
    public string Id { get; set; } = "";

    [AthenaRelation("logs", nameof(Id), nameof(AnimalLog.Zone))]
    [UseAthenaArguments(AthenaArguments.Paging)]        // skip і take на кожного батька
    [UseSorting]
    public List<AnimalLog> Logs { get; set; } = [];

    [AthenaRelation("logs", nameof(Id), nameof(AnimalLog.Zone), MaxPerParent = 5)]   // межа сервера
    [UseAthenaArguments(AthenaArguments.Paging)]
    [UseSorting]
    public List<AnimalLog> RecentLogs { get; set; } = [];
}
```

```graphql
{ zones { name logs(order: [{ id: DESC }], take: 3) { id } } }
```

```sql
SELECT * FROM (
  SELECT "id", "zone", row_number() OVER (PARTITION BY "zone" ORDER BY "id" DESC) AS "athena_rn"
  FROM "logs" WHERE "zone" IN ('A', 'B')
) WHERE "athena_rn" <= 3 ORDER BY "athena_rn" LIMIT 1001
```

| Що | Хто | Як |
| --- | --- | --- |
| `take` | клієнт | не більше стількох рядків на кожного батька |
| `skip` | клієнт | пропустити стільки перших рядків кожного батька: `"athena_rn" > 2 AND "athena_rn" <= 5` |
| чи є аргументи | сервер | `[UseAthenaArguments(AthenaArguments.Paging)]` на властивості зв'язку |
| `MaxPerParent` | сервер | межа на кожного батька, з аргументами чи без: клієнт може попросити менше, але не більше |
| межа пакета | сервер | `MaxLimit` (глобально або `[AthenaSettings]` на властивості) — як і раніше, для всіх батьків разом |

## Особливості й обмеження

- **Порядок.** Рядки кожного батька нумеруються в порядку `order` поля зв'язку, перед яким стоїть примусовий порядок сервера; без `order` — у типовому порядку сервера: `[AthenaSettings(DefaultOrder = …)]` на властивості зв'язку або на дочірній сутності ([GQL-16](GQL-16-server-sort-order.md)). Без жодного порядку — за ключем дочірньої сутності, тобто за властивістю з `[AthenaKey]`, а без неї за `Id` (масковану колонку — за маскою); якщо ключа немає, рушій сам вирішує, які рядки взяти ([GQL-09](GQL-09-entity-key.md)).
- **Межі.** `take` понад `MaxLimit` поводиться так само, як на полях верхнього рівня: типово зменшується до `MaxLimit`, а з `TakeOverLimit = Refuse` чи `@athena(strict: true)` відхиляється ([COST-22](COST-22-limit-overflow-policy.md)). Від'ємні `skip` і `take` відхиляються. `MaxOffset` до `skip` на кожного батька не застосовується: пропущені рядки рушій читає однаково, хоч скільки їх пропустити. Дозвіл на `skip` і `take` цього зв'язку (`[AthenaSettings(AllowTake = false)]` на властивості) — [SRC-26](SRC-26-client-argument-policy.md).
- **Пакет обмежений, як і раніше.** Якщо рядків усіх батьків разом більше за `MaxLimit`, поле повертає `ATHENA_RESULT_TRUNCATED` ([BUG-17](BUG-17-truncated-results.md)). `take` на батька робить це рідшим, але не скасовує.
- **`distinct`** нумерує рядки після того, як прибрано дублікати: однакові рядки рахуються один раз.
- **Зв'язок за партиціями** (`ParentPartition`, `ChildPartition`, [COST-10](COST-10-relation-partition-pushdown.md)) рахує рядки кожної пари «ключ, партиція».
- **Зв'язок «до одного»** аргументів `skip` / `take` і `MaxPerParent` не приймає: схема не збирається з поясненням.
- **Вартість.** Вікно `row_number()` рушій рахує над усіма рядками батьків сторінки, тож обсяг сканування такий самий, як без `take`; менше лише рядків у відповіді.
- **Розбиття довгого запиту** ([API-08](API-08-query-length-limit.md)) працює й тут: частини діляться за ключами батьків, і всі рядки одного батька опиняються в одній частині.
- Номер рядка `athena_rn` не відповідає жодній властивості й у відповідь не потрапляє.
- Перевірено на Trino 435 (порядок, `skip`, межа сервера, `distinct`); на живій Athena не перевірено.

## Пов'язані пункти

- [SRC-02](SRC-02-declarative-relations.md) — Декларативні зв'язки
- [SRC-04](SRC-04-relation-projection-filter-sort.md) — Проєкція, фільтр і сортування в запитах зв'язків
- [BUG-23](BUG-23-paging-arguments-on-relations.md) — `skip` і `take` на полі зв'язку
- [GQL-07](GQL-07-query-options-as-arguments.md) — Параметри запиту як аргументи поля
- [BUG-17](BUG-17-truncated-results.md) — Повнота пакетних читань
- [COST-10](COST-10-relation-partition-pushdown.md) — Партиції батьків у запиті зв'язку
- [SRC-26](SRC-26-client-argument-policy.md) — Політика аргументів клієнта
- [GQL-09](GQL-09-entity-key.md) — Ключ сутності
- [HC-06](HC-06-nested-connections.md) — `Connection<T>` на кожного батька: курсори, `pageInfo` і `totalCount` замість `skip` і `take`
- [SRC-08](SRC-08-filter-by-related-rows.md) — Фільтр батьківських рядків за пов'язаною таблицею
- [SRC-12](SRC-12-composite-relation-keys.md) — Складені ключі зв'язків
- [MIX-09](MIX-09-aggregate-relations.md) — Зв'язок у типі результату агрегації: рядки на групу
- [MIX-10](MIX-10-aggregation-key-relations.md) — Зв'язок у `keys` клієнтської агрегації: рядки на групу

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
