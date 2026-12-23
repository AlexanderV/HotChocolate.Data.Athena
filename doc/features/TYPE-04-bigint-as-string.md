# TYPE-04. `bigint` рядком для клієнтів JavaScript

| | |
| --- | --- |
| Область | Типи даних і мапінг |
| Стан | реалізовано |
| Хто керує | сервер — для всієї схеми або для окремого поля; клієнт бачить тип поля в інтроспекції |

## Призначення

`bigint` з Athena приходить у властивість `long` і віддається скаляром `Long` — числом JSON. JavaScript зберігає числа як `double`, тож ціле понад 2^53 (ідентифікатори, знімки Iceberg, суми лічильників) клієнт читає з іншими останніми цифрами: `9007199254740993` стає `9007199254740992`, і про це ніде не видно. Скаляр `BigInt` віддає таке число рядком, а на вході приймає і рядок, і число.

## Використання

Для всієї схеми:

```csharp
builder.Services
    .AddGraphQLServer()
    .AddAthenaFiltering()
    .AddAthenaLongAsString();     // кожен long схеми — BigInt
```

Для одного поля — звичайний атрибут Hot Chocolate на властивості:

```csharp
public class Order
{
    [GraphQLType<NonNullType<AthenaBigIntType>>]
    public long ExternalId { get; set; }
}
```

```graphql
{ orders(where: { externalId: { eq: "9007199254740993" } }) { externalId } }
```

```json
{ "data": { "orders": [{ "externalId": "9007199254740993" }] } }
```

```sql
SELECT "externalid" FROM "orders" WHERE "externalid" = 9007199254740993 LIMIT 100
```

## Особливості й обмеження

- **`AddAthenaLongAsString()` міняє всі `long` схеми,** не лише поля сутностей Athena: поля, аргументи, фільтри (`BigIntOperationFilterInput` замість `LongOperationFilterInput`, разом із `neqOrNull` / `ninOrNull` з [FLT-07](FLT-07-null-safe-negation.md)), суми й мінімуми агрегацій, `count` агрегації та аргумент `asOfVersion` (номер знімка Iceberg теж буває понад 2^53). Порядок виклику відносно `AddAthenaFiltering()` не важить. Аргумент `maxScannedBytes` директиви `@athena` лишається `Long`.
- Для клієнтів це зміна схеми: тип `Long` стає `BigInt`, числа у відповіді стають рядками. Оголошення `scalar Long` у схемі лишається (його тримають фільтри Hot Chocolate), хоча жодне поле його вже не використовує.
- **Вхід** приймає рядок (`"9007199254740993"`, зі знаком теж) або ціле число JSON чи GraphQL; дробове число, текст не числа і значення поза `long` відхиляються помилкою валідації ще до запиту.
- **На одному полі** атрибут `[GraphQLType<…>]` змінює лише вихід: фільтр за цим полем лишається `LongOperationFilterInput` з числами. Число в тексті GraphQL-запиту точність не втрачає; клієнт JavaScript, що передає значення змінною, має обрати `AddAthenaLongAsString()`.
- **Клієнтської ручки немає:** тип поля в GraphQL задано в схемі й однаковий для всіх запитів, клієнт не може попросити інший тип для своєї відповіді.
- SQL не змінюється: значення фільтра пишеться в запит числом, як і раніше. Перевірено на підміненому виконавці запитів.

## Пов'язані пункти

- [TYPE-01](TYPE-01-scalar-types.md) — Скалярні типи
- [BUG-02](BUG-02-large-decimals.md) — Числа `decimal` понад 28 цифр: скаляр `BigDecimal`, теж рядком
- [FLT-07](FLT-07-null-safe-negation.md) — `neqOrNull` / `ninOrNull`
- [SRC-06](SRC-06-time-travel-and-sampling.md) — Time travel: `asOfVersion`
- [TYPE-07](TYPE-07-local-date-time.md) — Місцевий час: скаляр `LocalDateTime` замість `DateTime`
- [GQL-21](GQL-21-scalar-specifications.md) — Опис скаляра `BigInt` у схемі (посилання `@specifiedBy` немає)

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
