# COST-10. Партиції батьків у запиті зв'язку

| | |
| --- | --- |
| Область | Вартість і партиції |
| Стан | реалізовано |
| Хто керує | сервер — у `[AthenaRelation]` |

## Призначення

Пакетний запит зв'язку ([SRC-02](SRC-02-declarative-relations.md)) шукає дочірні рядки за ключами батьків: `WHERE "orderid" IN (...)`. Якщо дочірня таблиця партиціонована, такий запит сканує її всю — або відхиляється перевіркою партицій, і зв'язку доводиться дозволяти повне сканування (`AllowFullScan`). Проте партицію дочірніх рядків часто знає сам батько: позиції замовлення лежать у партиції того самого дня, що й замовлення.

`ParentPartition` і `ChildPartition` кажуть, яка властивість батька відповідає якій партиції дочірньої таблиці. Пакетний запит тоді читає лише партиції батьків поточної сторінки.

## Використання

```csharp
public class Order
{
    public string Id { get; set; } = "";

    public string Day { get; set; } = "";

    [AthenaRelation("order_items", nameof(Id), nameof(OrderItem.OrderId),
        ParentPartition = nameof(Day), ChildPartition = nameof(OrderItem.Day))]
    public List<OrderItem> Items { get; set; } = [];
}

public class OrderItem
{
    public string Sku { get; set; } = "";

    public string OrderId { get; set; } = "";

    [AthenaPartition]
    public string Day { get; set; } = "";
}
```

```graphql
{ orders(where: { day: { eq: "2024-01-15" } }) { id items { sku } } }
```

```sql
SELECT "id", "day" FROM "orders" WHERE "day" = '2024-01-15' LIMIT 100
SELECT "sku", "orderid", "day" FROM "order_items" WHERE "day" IN ('2024-01-15') AND "orderid" IN ('o-1', 'o-2') LIMIT 1001
```

## Особливості й обмеження

- Дочірній рядок належить батькові, коли збігаються **і ключ, і значення партиції**. Рядок із ключем батька, але в іншій партиції, йому не дістанеться.
- Колонка партиції батька й дочірня колонка партиції читаються завжди, навіть якщо клієнт їх не вибрав.
- Батько без значення партиції (`null`) дочірніх рядків не має, і його ключ у запит не потрапляє.
- Умова за партицією виконує вимогу перевірки партицій для дочірньої таблиці ([COST-02](COST-02-partition-filter-guard.md), [COST-06](COST-06-partition-column-policy.md)): `AllowFullScan` зв'язку більше не потрібен.
- Запит бере всі поєднання «партиція × ключ» сторінки, а не лише пари, що справді є: при батьках із різних партицій він може прочитати рядки, які нікому не належать. Вони відкидаються, але входять у межу пакета (`MaxLimit`): якщо таких рядків багато, пакет дасть `ATHENA_RESULT_TRUNCATED`.
- Типи властивостей мають бути порівнянні за тими самими правилами, що й ключі ([BUG-28](BUG-28-relation-key-types.md)); помилка оголошення не дає зібрати схему.
- Одна пара властивостей на зв'язок. Кілька колонок партиції (регіон і день) входять до складеного ключа ([SRC-12](SRC-12-composite-relation-keys.md)): кожна, названа в ключі, звужується умовою `IN` окремо.
- Дата партиції в іншому вигляді ([COST-08](COST-08-partition-date-formats.md)) працює: умова пишеться у збереженому вигляді.
- Запит із надто довгими списками й далі розбивається ([API-08](API-08-query-length-limit.md)).
- Для зв'язків через власний DataLoader ([SRC-01](SRC-01-relations-with-dataloader.md)) те саме робиться вручну: `.WhereIn(i => i.Day, days).WhereIn(i => i.OrderId, keys)`.

## Пов'язані пункти

- [SRC-02](SRC-02-declarative-relations.md) — Декларативні зв'язки
- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [API-08](API-08-query-length-limit.md) — Межа довжини SQL і розбиття великих списків
- [SRC-12](SRC-12-composite-relation-keys.md) — Складені ключі зв'язків

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
