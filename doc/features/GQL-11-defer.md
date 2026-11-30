# GQL-11. `@defer`: дорогі частини відповіді приходять потім

| | |
| --- | --- |
| Область | GraphQL |
| Стан | реалізовано |
| Хто керує | клієнт у межах сервера: сервер вмикає `@defer` у схемі, клієнт відкладає частини відповіді |

## Призначення

Кожна частина відповіді — окремий запит до Athena, і вони коштують різного часу. Сторінка рядків за ключем готова швидко, а `totalCount`, агрегація чи пов'язана таблиця можуть рахуватися в рази довше, і досі клієнт чекав на все разом. З `@defer` решта приходить першою, а відкладене — наступними частинами тієї самої відповіді.

## Використання

```csharp
builder.Services.AddGraphQLServer()
    .AddQueryType<Query>()
    .AddAthenaFiltering()
    .AddSorting()
    .AddAthenaDefer();          // @defer у схемі і підрахунок після сторінки
```

```graphql
query {
  orders(first: 20) {
    nodes { id amount }
    ... @defer { totalCount }
  }
  ... @defer(label: "stats") {
    orderStats { count }
  }
}
```

Запити сторінки не змінюються: `SELECT ... FROM "orders" ORDER BY "id" ASC LIMIT 21`, а `SELECT count(*) FROM "orders"` стартує вже після того, як сторінка готова. Перша частина відповіді має `data` з `nodes` і список `pending`, наступні — `incremental` з `totalCount` та `orderStats`.

Відкладати можна:

- **`totalCount` і `totalCountCapped`** сторінок `[UsePaging]`, `[UseOffsetPaging]` і збережених результатів ([API-04](API-04-stored-result-paging.md)) — підрахунок виконується окремо, після сторінки;
- **агрегації** та будь-які інші кореневі поля — звичайна поведінка Hot Chocolate;
- **зв'язки** (`... @defer { customer { name } }`) — як і без `@defer`, одним пакетним запитом на всіх батьків.

Сервер може лишити `totalCount` частиною сторінки — для сутності, поля чи всюди ([API-20](API-20-settings-layers.md)):

```csharp
builder.Services.AddAthenaGateway(o => o.DeferTotalCount = false);          // глобально
builder.Services.ConfigureAthenaField("Query.orders", s => s.DeferTotalCount = false);

[UsePaging(IncludeTotalCount = true)]
[AthenaSettings(DeferTotalCount = false)]                                    // поле
public Task<Connection<Order>> GetOrders(...)
```

Відповідь тоді так само приходить частинами, але перша чекає на підрахунок.

## Особливості й обмеження

- **Типово `@defer` вимкнено**: без `AddAthenaDefer()` (чи `EnableDefer` у Hot Chocolate) директиви в схемі немає. З самим `EnableDefer`, без виклику бібліотеки, агрегації й зв'язки відкладаються, а `totalCount` рахується разом зі сторінкою.
- **Коли `totalCount` відкладений:** кожен його вибір на полі (разом з аліасами й `totalCountCapped`) стоїть у відкладеному фрагменті відносно самої сторінки. `@defer(if: false)` чи той самий `totalCount` ще й без `@defer` — підрахунок разом зі сторінкою. `TotalCountWithPage` ([COST-15](COST-15-count-with-page.md)) для відкладеного підрахунку не діє: сторінка його не чекає.
- **Не завжди дві частини.** Якщо відкладене встигло раніше за відправлення першої частини, Hot Chocolate кладе все в неї.
- **Вартість та сама:** ті самі запити, ті самі межі й квоти на весь GraphQL-запит — кількість запитів ([COST-05](COST-05-query-count-limit.md)), бюджет сканування ([COST-04](COST-04-scan-budget.md)), спільний дедлайн.
- **Помилки** відкладеної частини приходять у ній самій, з тими самими кодами `ATHENA_*`; уже відправлене лишається.
- **Статистика** ([OBS-03](OBS-03-response-statistics-and-opentelemetry.md)) у `extensions.athena` стоїть в **останній** частині: лише там відомі всі запити. До цього пункту у відповіді частинами статистики не було зовсім.
- **Аудит**: записи про запити пишуться, як і завжди. Чи чекає відповідь з `@defer` на повільний приймач записів про відмови, як без нього, не перевірено.
- **Транспорт** обирає Hot Chocolate за заголовком `Accept`; по HTTP перевірено `multipart/mixed`.
- **Дефект Hot Chocolate 16.6.7, який довелося обійти:** асинхронний резолвер, не позначений як паралельний, у відкладеному фрагменті не викликається, і відповідь не завершується. Бібліотека позначає так свої поля `totalCount` і `totalCountCapped`. Ваші поля з `[Serial]` чи з `IsParallelExecutable = false` мають ту саму проблему — це не перевірялося окремо.
- Перевірено юніт-тестами, зокрема з виконавцем, що тримає підрахунок, поки не прийде перша частина, і по HTTP через Kestrel. SQL той самий, що без `@defer`, тому окремого прогону на Trino немає; на живій Athena не перевірено.

## Пов'язані пункти

- [COST-14](COST-14-capped-total-count.md) — Стеля для `totalCount`
- [COST-15](COST-15-count-with-page.md) — Підрахунок разом зі сторінкою
- [GQL-04](GQL-04-offset-paging.md) — Offset-пагінація
- [GQL-05](GQL-05-cursor-paging.md) — Курсорна пагінація
- [API-12](../checklist.md) — `@stream`: відкритий пункт, чекає на Hot Chocolate

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
