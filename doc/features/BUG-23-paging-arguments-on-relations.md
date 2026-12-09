# BUG-23. `skip` і `take` на полі зв'язку

| | |
| --- | --- |
| Область | Виправлені дефекти |
| Стан | реалізовано |
| Хто керує | сервер — під час побудови схеми |

## Призначення

Пов'язані рядки всіх батьків сторінки читаються одним пакетним запитом ([SRC-02](SRC-02-declarative-relations.md)). Якщо полю зв'язку додати аргументи `skip` / `take`, вони застосовуються до цього спільного запиту, а не до рядків кожного батька: `skip: 5` пропускав п'ять рядків усього пакета — тобто діти одних батьків зникали повністю, а інших лишалися всі, — а `take` не діяв узагалі. Клієнт діставав правдоподібну, але хибну відповідь.

Спершу такі аргументи на зв'язку заборонили. Відтоді, як є ліміт на кожного батька ([SRC-03](SRC-03-rows-per-parent.md)), `skip` і `take` на зв'язку «до багатьох» рахують рядки кожного батька окремо, а заборона лишилася лише для зв'язку «до одного».

## Використання

```csharp
public class Zone
{
    public string Id { get; set; } = "";

    // так не можна: схема не збереться
    [AthenaRelation("logs", nameof(Id), nameof(AnimalLog.Zone))]
    [UseAthenaArguments]                                   // типово Paging | Distinct
    public List<AnimalLog> Logs { get; set; } = [];

    // так можна: аргументи без skip і take
    [AthenaRelation("logs", nameof(Id), nameof(AnimalLog.Zone))]
    [UseAthenaArguments(AthenaArguments.Distinct | AthenaArguments.Sample | AthenaArguments.TimeTravel)]
    public List<AnimalLog> RecentLogs { get; set; } = [];
}
```

Помилка під час старту застосунку:

```text
The relation `Zone.Logs` cannot have the arguments `skip` and `take`: they would apply to the rows of
all parents together. Remove AthenaArguments.Paging from the relation.
```

## Особливості й обмеження

- Перевірка спрацьовує під час побудови схеми, тож помилку бачить розробник, а не клієнт.
- `[UseAthenaArguments]` без параметрів містить `Paging`, тому на зв'язку набір аргументів треба вказати явно.
- `distinct`, `sample`, `asOf`, `asOfVersion`, `where` та `order` на зв'язку працюють: вони стосуються дочірньої таблиці в цілому, і пакетний запит їх виконує правильно.
- Розмір пакета й далі обмежує `MaxLimit`: якщо дочірніх рядків більше, поле повертає `ATHENA_RESULT_TRUNCATED` ([BUG-17](BUG-17-truncated-results.md)), а не обрізаний список.
- «Не більше N рядків на кожного батька» — [SRC-03](SRC-03-rows-per-parent.md); курсорна пагінація всередині зв'язку — [HC-06](HC-06-nested-connections.md).

## Пов'язані пункти

- [SRC-02](SRC-02-declarative-relations.md) — Декларативні зв'язки
- [GQL-07](GQL-07-query-options-as-arguments.md) — Параметри запиту як аргументи поля
- [BUG-17](BUG-17-truncated-results.md) — Повнота пакетних читань
- [SRC-03](SRC-03-rows-per-parent.md) — Не більше N дочірніх рядків на кожного батька
- [HC-06](HC-06-nested-connections.md) — `Connection<T>` на кожного батька

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
