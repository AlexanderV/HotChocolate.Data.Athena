# SRC-16. Таблиці метаданих Iceberg як поля

| | |
| --- | --- |
| Область | SQL: джерела, зв'язки, формати таблиць |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | сервер — `AthenaEntityOptions.IcebergMetadata` у `AddAthenaEntity<T>`; клієнт — `where`, `order`, `skip`, `take` над рядками метаданих |

## Призначення

Iceberg-таблиця веде власну історію: знімки (snapshots), коли кожен став поточним, маніфести, файли даних. Клієнтові, який хоче прочитати таблицю на момент «до вчорашнього завантаження» ([SRC-06](SRC-06-time-travel-and-sampling.md)), потрібен ідентифікатор знімка; адміністраторові — розмір і кількість файлів. Athena віддає це службовими таблицями `"таблиця$snapshots"`, `"таблиця$history"` та іншими; тут вони стають полями запиту.

## Використання

```csharp
builder.Services
    .AddGraphQLServer()
    .AddAthenaEntity<Event>("events", "lake.events", o =>
    {
        o.Arguments = AthenaArguments.Paging | AthenaArguments.AsOfVersion;
        o.IcebergMetadata = AthenaIcebergMetadata.Snapshots | AthenaIcebergMetadata.History;
    });
```

```graphql
{
  eventsSnapshots(order: [{ committedAt: DESC }], take: 5) { snapshotId committedAt operation summary { key value } }
  events(asOfVersion: 123456789) { id }
}
```

```sql
SELECT "snapshot_id", "committed_at", "operation", "summary" FROM "lake"."events$snapshots" ORDER BY "committed_at" DESC LIMIT 5
```

| Поле | Таблиця | Рядок | Що в рядку |
| --- | --- | --- | --- |
| `…Snapshots` | `"т$snapshots"` | `AthenaIcebergSnapshot` | `snapshotId`, `parentId`, `committedAt`, `operation` (`append`, `overwrite`, …), `manifestList`, `summary` (лічильники записувача) |
| `…History` | `"т$history"` | `AthenaIcebergHistory` | `snapshotId`, `parentId`, `madeCurrentAt`, `isCurrentAncestor` (`false` для відкоченого знімка) |
| `…Manifests` | `"т$manifests"` | `AthenaIcebergManifest` | `path`, `length`, `partitionSpecId`, `addedSnapshotId`, кількості доданих, наявних і видалених файлів |
| `…Files` | `"т$files"` | `AthenaIcebergFile` | `content`, `filePath`, `fileFormat`, `recordCount`, `fileSizeInBytes` |
| `…Refs` | `"т$refs"` | `AthenaIcebergRef` | `name`, `type` (`BRANCH` чи `TAG`), `snapshotId`, терміни зберігання |

Для коду сервера назву службової таблиці дає `AthenaTable.Metadata("snapshots")`: `context.AthenaQuery<AthenaIcebergSnapshot>(table.Metadata("snapshots"))`.

| Що | Хто | Як |
| --- | --- | --- |
| які службові таблиці є полями | сервер | `IcebergMetadata` — прапорці `Snapshots`, `History`, `Manifests`, `Files`, `Refs`, `All`; типово жодної |
| хто що бачить у них | сервер | `IAthenaColumnAuthorizer`, маски, фільтри рядків і налаштування для типів `AthenaIcebergFile`, `AthenaIcebergSnapshot` та інших — як для будь-якої сутності |
| скільки рядків | сервер | `DefaultLimit` і `MaxLimit` цих типів (`ConfigureAthenaEntity<AthenaIcebergSnapshot>`) |
| вибір, фільтр, порядок, сторінки | клієнт | аргументи списку: `where`, `order`, `skip`, `take` |

## Особливості й обмеження

- **За замовчуванням їх немає.** Метадані показують, як улаштована таблиця і де лежать її файли (`filePath` — шлях у S3), тож сервер вмикає лише ті, що потрібні клієнтам, і за потреби закриває колонки правом читання.
- **Це запит, як і решта.** Він проходить бюджет, ліміти, аудит і перевірку джерел SQL; читає метадані, а не дані таблиці. Фільтри рядків ([SEC-03](SEC-03-row-filters.md)) і маски самої сутності на ці таблиці не діють: вони описують колонки даних. Службові таблиці закриваються їхніми власними типами.
- **Лише Iceberg.** Для таблиці з полями метаданих сервер вимагає, щоб вона була Iceberg: перевірка таблиць при запуску ([API-07](API-07-table-check-at-startup.md)) відмовляє для іншої. `$partitions` Hive-таблиці — окрема можливість `IAthenaPartitions`; `$partitions` Iceberg-таблиці тут не додано.
- **Версія для time travel.** `snapshotId` зі знімка читається полем з `asOfVersion` ([SRC-06](SRC-06-time-travel-and-sampling.md)); перевірено на Trino 435: знімок із трьома рядками повертає три рядки. Гілки й теги (`Refs`) читаються як дані, а читати таблицю за ними ([SRC-25](../checklist.md)) поки не можна.
- **`Refs` в Athena не документовано**: Trino 435 його має, чи має Athena — не перевірено; тоді поле дасть помилку запиту при зверненні. Решта таблиць названі в документації Athena.
- **Колонки статистики** (`column_sizes`, `lower_bounds`, `partitions` маніфесту та інші структури по колонках) не читаються: тип `AthenaIcebergFile` і сусідні мають лише прості поля.
- **Одне поле може не вмістити все.** Ліміт рядків діє так само, як для списку: типово `DefaultLimit`, не більше `MaxLimit`; великі таблиці файлів сторінкуються за `skip` / `take`.
- Перевірено модульними тестами (SQL полів, аргументи списку, перелік полів у схемі, поля без решти полів сутності, заборона колонки, вимога Iceberg, ім'я службової таблиці) і на Trino 435 (знімки з підсумком і вибір версії, історія, файли й маніфести, гілки).

## Пов'язані пункти

- [SRC-06](SRC-06-time-travel-and-sampling.md) — Iceberg time travel і вибірка
- [API-07](API-07-table-check-at-startup.md) — Перевірка таблиць при запуску
- [SEC-04](SEC-04-column-authorization.md) — Авторизація колонок у фільтрах, сортуванні й групуванні
- [GQL-16](GQL-16-server-sort-order.md) — Порядок сортування від сервера
- [SRC-17](SRC-17-consistent-read.md) — Єдиний момент часу для запитів одного GraphQL-запиту
- [MIX-06](MIX-06-snapshot-cursors.md) — Знімок Iceberg у курсорі: поточний знімок із `$history`
- [MIX-07](MIX-07-snapshot-cache.md) — Кеш, прив'язаний до знімка Iceberg: поточний знімок із `$history`

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
