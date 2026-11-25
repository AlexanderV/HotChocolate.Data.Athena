# TYPE-09. Політика іменування колонок

| | |
| --- | --- |
| Область | Типи даних і мапінг |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | сервер — `[AthenaColumnNaming]` на збірці чи типі; клієнт імен колонок не бачить |

## Призначення

Колонка властивості називалася її іменем малими літерами (`UserName` — `username`); інше ім'я — `[AthenaColumn("user_name")]` на кожній властивості. Таблиці зазвичай у `snake_case`, тож атрибут довелося б писати на кожній властивості кожного типу. Політика каже це раз: на збірці — для всіх її типів, на типі — для нього й похідних.

## Використання

```csharp
[assembly: AthenaColumnNaming(AthenaColumnNaming.SnakeCase)]      // для всіх типів збірки

[AthenaColumnNaming(AthenaColumnNaming.Lowercase)]                 // а цей тип — ім'я малими літерами
public class Legacy { public string UserName { get; set; } = ""; }

public class OrderLine
{
    public string UserName { get; set; } = "";                    // user_name
    public int LineNo { get; set; }                                // line_no
    [AthenaColumn("legacy")] public string? Old { get; set; }      // legacy: ім'я атрибута сильніше
}
```

```graphql
{ lines(where: { userName: { eq: "Olena" } }, order: [{ lineNo: DESC }]) { userName lineNo } }
```

```sql
SELECT "user_name", "line_no" FROM "order_lines" WHERE "user_name" = 'Olena' ORDER BY "line_no" DESC LIMIT 100
```

Своя політика — клас з `IAthenaColumnNamingPolicy` і конструктором без параметрів: `[AthenaColumnNaming(typeof(MyPolicy))]`.

| Політика | `UserName` | `HTTPStatus` | `Line2Name` |
| --- | --- | --- | --- |
| `Lowercase` (типово) | `username` | `httpstatus` | `line2name` |
| `SnakeCase` | `user_name` | `http_status` | `line2_name` |

## Особливості й обмеження

- **Порядок вибору імені:** `[AthenaColumn("…")]` на властивості; політика на типі (чи на його базовому типі); політика на збірці, де оголошено тип; ім'я малими літерами. Збірка — та, у якій оголошено сам тип сутності чи рядка: політику збірки застосунку не діє на типи бібліотеки.
- **Усе, що залежить від імені колонки, іде за політикою:** вибір, фільтр, сортування, курсори, групування, колонка, що читається через `TRY_CAST` ([SRC-15](SRC-15-try-cast-columns.md)), перевірка таблиці при запуску ([API-07](API-07-table-check-at-startup.md)), поля вкладеного `row` (`price { unitPrice }` читається за `unit_price`, якщо клас рядка має політику).
- **Текст SQL розробника не переписується:** вирази `[AthenaExpression]`, колонка `[AthenaUnnest]` і предикат зв'язку ([SRC-29](SRC-29-relation-settings.md)) називають колонки так, як вони в таблиці.
- **Імена в GraphQL не змінюються:** поле `userName` лишається `userName`, змінюється лише колонка.
- **Помилка політики:** тип, який не реалізує `IAthenaColumnNamingPolicy` чи не має конструктора без параметрів, не збирається при першому зверненні до сутності.
- **Політика береться один раз для типу,** коли бібліотека вперше будує його відображення, і далі не змінюється.
- Перевірено модульними тестами (перелік імен, збірка й тип, успадкування, власна політика, `TRY_CAST`, поля рядка, SQL запиту) і на Trino 435 (читання, фільтри, поле рядка, сторінки за курсором).

## Пов'язані пункти

- [TYPE-01](TYPE-01-scalar-types.md) — Скалярні типи
- [BUG-14](BUG-14-nested-row-fields.md) — Імена полів у вкладених `row`
- [SRC-15](SRC-15-try-cast-columns.md) — `TRY_CAST` для брудних даних
- [API-07](API-07-table-check-at-startup.md) — Перевірка таблиць при запуску

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
