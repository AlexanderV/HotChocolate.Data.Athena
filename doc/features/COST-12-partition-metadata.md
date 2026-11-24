# COST-12. Метадані партицій як дані

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано; на живій Athena не перевірено |
| Хто керує | сервер — сервіс `IAthenaPartitions`; поля GraphQL і права на них оголошує застосунок |

## Призначення

Перевірка партицій ([COST-02](COST-02-partition-filter-guard.md), [COST-06](COST-06-partition-column-policy.md)) вимагає від клієнта фільтра за колонкою партиції, але не каже, які значення в ній узагалі є. Клієнт, який не знає, чи `region` називається `eu` чи `europe`, мусить вгадувати або питати в розробника. `IAthenaPartitions` дає це як дані:

- `GetTableAsync` — колонки партицій таблиці (ім'я, тип) і, якщо таблиця використовує partition projection, як саме будуються значення кожної колонки: `enum` зі списком значень, `integer` і `date` з діапазоном, форматом і кроком, `injected`. Це метадані каталогу (`GetTableMetadata`), нічого не сканують.
- `ListAsync` — які партиції є: значення колонок кожної, найновіші першими. Читає приховану таблицю `"таблиця$partitions"`, тобто метадані, а не дані.

## Використання

```csharp
public class AdminQueries
{
    [Authorize(Roles = ["analyst"])]
    public Task<AthenaPartitionTable> GetSalesPartitionTable(IAthenaPartitions partitions, CancellationToken ct)
        => partitions.GetTableAsync("shop.sales", ct);

    [Authorize(Roles = ["analyst"])]
    public Task<IReadOnlyList<AthenaPartition>> GetSalesPartitions(IAthenaPartitions partitions, int? first, CancellationToken ct)
        => partitions.ListAsync("shop.sales", first, ct);
}
```

```graphql
{ salesPartitions(first: 3) { values { column value } } }
# [{ values: [{ column: "year", value: "2024" }, { column: "month", value: "02" }] }, ...]
```

```sql
SELECT "year", "month" FROM "shop"."sales$partitions" ORDER BY "year" DESC, "month" DESC LIMIT 100
```

## Особливості й обмеження

- **Поля оголошує застосунок.** Значення партицій показують, як розкладено дані (орендарі, регіони, дні), тому бібліотека поля сама не додає: застосунок вирішує, хто їх бачить, і авторизує поле, як будь-яке інше. Для принципала з власним клієнтом Athena ([TEN-01](TEN-01-client-per-principal.md)) метадані читає його клієнт, і IAM вирішує, що він бачить.
- **Список партицій — звичайний запит.** Він іде тим самим конвеєром, що й читання даних: бюджет сканування, квота принципала, журнал аудиту, `QueryTimeout`. Кількість партицій — `maxResults`: типово `DefaultLimit`, не більше `MaxLimit`; менше за 1 не можна. Сторінок немає: потрібні старіші значення — просіть більше або фільтруйте самі.
- **Порядок.** За значеннями колонок за спаданням, у порядку колонок таблиці. Це «найновіші першими» для типових розкладок `рік/місяць/день`, а для колонки на кшталт `region` — просто зворотний алфавітний порядок.
- **Iceberg.** Його партиції приховані (`day(ts)`, `bucket(...)`) і таблиці `$partitions` мають інший вигляд: `ListAsync` для такої таблиці відповідає `ATHENA_PARTITIONS_UNSUPPORTED`. `GetTableAsync` працює: `IsIceberg` каже про тип таблиці.
- **Partition projection.** Athena не реєструє спроєктовані партиції в каталозі, тож `ListAsync` показує лише ті, що зареєстровано (зазвичай жодної). Справжні допустимі значення дає `Projection` кожної колонки: список `enum`, діапазон `integer` чи `date`. Налаштування `projection.*` читаються лише коли `projection.enabled = true`.
- Таблиця без партицій: `ListAsync` повертає порожній список, не запускаючи запит. Назва таблиці й колонки лише квотуються в тексті запиту, як усюди.
- **Не перевірено на живій Athena:** що `GetTableMetadata` повертає ті самі `projection.*` і `table_type`, які записано в таблиці; що `SELECT ... FROM "t$partitions"` працює в Athena engine v3 для таблиць Hive із партиціями в Glue; порядок і кількість партицій на великих таблицях. На Trino 435 перевірити нічим: у тестовому середовищі немає Hive-конектора, тож це перевірено лише на підставному клієнті AWS.

## Пов'язані пункти

- [COST-02](COST-02-partition-filter-guard.md) — Обов'язкові фільтри за партиціями
- [COST-06](COST-06-partition-column-policy.md) — Політика партицій на колонку
- [API-07](API-07-table-check-at-startup.md) — Звірка сутностей із таблицями

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
