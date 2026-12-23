# HotChocolate.Data.Athena

GraphQL-шлюз до AWS Athena на Hot Chocolate 16: GraphQL-запит транслюється у Presto / Trino SQL, перевіряється граматикою ANTLR 4 і виконується в Athena.

```
GraphQL-запит ─► Hot Chocolate (схема, where / order / selection set)
             ─► PrestoFilterVisitor + AthenaQueryDefinition (SQL)
             ─► PrestoSqlAntlrProcessor (рівно один SELECT, нормалізація)
             ─► AthenaQueryRunner (start ─► polling ─► сторінки результату)
             ─► AthenaRowMapper ─► JSON
```

## Документація

| Документ | Про що |
| --- | --- |
| [doc/features](doc/features/README.md) | каталог можливостей: одна можливість — один файл з прикладами GraphQL і SQL |
| [doc/checklist.md](doc/checklist.md) | єдиний перелік: що реалізовано, що лишилося і що реалізувати неможливо |
| [doc/control.md](doc/control.md) | чим керує клієнт у GraphQL-запиті, а чим — сервер |
| [doc/analysis.md](doc/analysis.md) | аналіз можливостей Athena і GraphQL та їх реалізовності |
| [doc/testing.md](doc/testing.md) | рівні тестів, локальний Trino замість Athena |
| [doc/errors.md](doc/errors.md) | довідник кодів помилок `ATHENA_*` і усунення несправностей |
| [doc/graphql-athena-gateway.md](doc/graphql-athena-gateway.md) | вихідний опис, з якого почався проєкт |

## Структура

| Шлях | Що там |
| --- | --- |
| [src/HotChocolate.Data.Athena](src/HotChocolate.Data.Athena) | бібліотека |
| [samples/Athena.Gateway](samples/Athena.Gateway) | ASP.NET Core шлюз із прикладу (`zooLogs`) |
| [tests/HotChocolate.Data.Athena.Tests](tests/HotChocolate.Data.Athena.Tests) | модульні тести, Athena підмінена |
| [tests/HotChocolate.Data.Athena.IntegrationTests](tests/HotChocolate.Data.Athena.IntegrationTests) | той самий SQL на Trino в Docker |

## Використання

```csharp
builder.Services.AddAthenaGateway(o =>
{
    o.Database = "zoo_db";
    o.OutputLocation = "s3://your-athena-results/";
});

builder.Services.AddGraphQLServer().AddQueryType<Query>().AddAthenaFiltering().AddSorting();

public class Query
{
    [UseAthenaArguments]
    [UseFiltering]
    [UseSorting]
    public IExecutable<AnimalLog> GetZooLogs(IResolverContext context)
        => context.AthenaQuery<AnimalLog>("zoo_db.analytics_logs");

    [UseAthenaAggregation<AnimalLog>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetZooLogsAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<AnimalLog>("zoo_db.analytics_logs").ExecuteAsync(ct);
}
```

Резолвер лише називає таблицю. Усе інше вирішує клієнт у запиті:

```graphql
{
  zooLogs(
    where: { age: { gt: 3 }, or: [{ species: { ieq: "Lion" } }, { zone: { in: ["A", "B"] } }] }
    order: [{ age: DESC }]
    take: 10
  ) { id species }

  zooLogsAggregate(groupBy: [SPECIES], having: [{ function: COUNT, gte: 5 }], order: [{ function: AVG, field: AGE, direction: DESC }]) {
    keys { species }
    count
    avg { age }
  }
}
```

```sql
SELECT "id", "species" FROM "zoo_db"."analytics_logs"
WHERE "age" > 3 AND (lower("species") = lower('Lion') OR "zone" IN ('A', 'B'))
ORDER BY "age" DESC LIMIT 10

SELECT "species" AS "k_species", count(*) AS "count", avg("age") AS "avg_age" FROM "zoo_db"."analytics_logs"
GROUP BY "species" HAVING count(*) >= 5 ORDER BY avg("age") DESC LIMIT 100
```

## Можливості

**Керує клієнт через GraphQL**

- вибір полів (у `SELECT` лише запитане), фільтри за скалярами, масивами та вкладеними структурами, regex і порівняння без урахування регістру, власні оператори;
- сортування, `skip` / `take`, `distinct`, offset-сторінки з `totalCount`, курсорна пагінація в обидва боки;
- агрегації: ключі групування, `count` / `sum` / `avg` / `min` / `max` / `countDistinct` / `approxDistinct`, `having`, `ROLLUP` / `CUBE`;
- зв'язки між таблицями: один пакетний запит на зв'язок, зі своїми `where` та `order`;
- за дозволом розробника: Iceberg time travel і вибірка (`asOf`, `sample`).

**Контролює сервер**

- обов'язковий фільтр по партиціях, глобальні фільтри рядків (multi-tenancy), авторизація колонок у фільтрах, сортуванні й групуванні, підписані курсори;
- ліміт рядків, бюджет сканування й кількості запитів на GraphQL-запит, workgroup на поле;
- ANTLR-guard «рівно один `SELECT`», екранування значень або параметри виконання.

**Експлуатація**

- повтори при тротлінгу, обмеження паралелізму й черги, таймаут, зупинка запитів при скасуванні та при зупинці хоста, ідемпотентний старт;
- single-flight і кеш результатів у шлюзі, повторне використання результатів Athena;
- журнал, трасування й метрики OpenTelemetry, статистика у відповіді, health check.

**Типи:** скаляри, `array`, `map`, `row`, `json`, `varbinary`, обчислювані колонки, псевдоколонки.

Деталі й обмеження кожної можливості — у [каталозі можливостей](doc/features/README.md).

## Збірка та запуск

```bash
dotnet test tests/HotChocolate.Data.Athena.Tests             # модульні, без зовнішніх залежностей
dotnet test tests/HotChocolate.Data.Athena.IntegrationTests  # потрібен Docker
dotnet run --project samples/Athena.Gateway                  # http://localhost:5149/graphql
```

Потрібні .NET 8 SDK і Java (ANTLR генерує лексер і парсер під час збірки; jar завантажується пакетом Antlr4BuildTasks). Параметри шлюзу — секція `Athena` в [appsettings.json](samples/Athena.Gateway/appsettings.json), яку читає `AddAthenaGateway(configuration.GetSection("Athena"))` ([DX-06](doc/features/DX-06-configuration-binding.md)); облікові дані AWS беруться зі стандартного ланцюжка.

## Відмінності від вихідного опису

- Граматика — `TrinoLexer.g4` / `TrinoParser.g4` з antlr/grammars-v4 (`sql/trino`): окремих `Presto*.g4` там уже немає, а Athena engine v3 — це Trino.
- Замість `Antlr4.CodeGenerator` використано `Antlr4BuildTasks` — він сумісний з `Antlr4.Runtime.Standard`.
- Фільтр читається через `IFilterContext` (публічний API Hot Chocolate), а не через `FilterVisitor<T>`: код з опису під Hot Chocolate 16 не компілюється.
- Виконання запиту винесено в `IAthenaQueryRunner`, тому його можна підмінити в тестах.
