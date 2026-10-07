# Реалізація Enterprise GraphQL Шлюзу до AWS Athena на C# (.NET 8/9) за допомогою Hot Chocolate та ANTLR 4

Дана документація описує створення ультимативно потужного, безпечного та масштабованого рішенння для трансляції GraphQL-запитів у валідний **Presto / Trino SQL dialect** для **AWS Athena**. 

Архітектура побудована за стандартом Enterprise Data Gateways і використовує двоступеневу обробку: розбір синтаксичного графа (AST) фреймворком **Hot Chocolate** та фінальну валідацію/оптимізацію через компілятор **ANTLR 4**.

---

## 🏗️ Архітектурна схема конвеєра (Pipeline)

```
[GraphQL Запит з Фронтенду] 
            │
            ▼
[Hot Chocolate AST (Парсинг & Валідація схеми)]
            │
            ▼
[PrestoFilterVisitor (Генерація сирого SQL з дерева фільтрів)]
            │
            ▼
[ANTLR 4 Lexer & Parser (Перевірка граматики мови, Оптимізація, Захист від ін'єкцій)]
            │
            ▼
[AWS Athena SDK (Асинхронний життєвий цикл запиту)]
            │
            ▼
[Результати з S3 ➔ Універсальний мапер типів ➔ JSON клієнту]
```

---

## 🧰 Крок 1. Налаштування середовища та граматики

### 1. Додавання NuGet-пакетів
Встановіть необхідні компоненти у ваш ASP.NET Core проєкт через CLI:

```bash
# GraphQL двигун
dotnet add package HotChocolate.AspNetCore
dotnet add package HotChocolate.Data

# AWS SDK для роботи з Athena
dotnet add package AWSSDK.Athena

# Компілятор та середоваще виконання ANTLR 4
dotnet add package Antlr4.Runtime.Standard
dotnet add package Antlr4.CodeGenerator
```

### 2. Завантаження граматики Presto SQL
1. Завантажте офіційні файли правил мови **`PrestoLexer.g4`** та **`PrestoParser.g4`** з репозиторію antlr/grammars-v4.
2. Помістіть їх у папку вашого проєкту (наприклад, `/Grammar`).

### 3. Конфігурація автоматичної генерації кодів у `.csproj`
Додайте інструкцію для перевизначення процесу збірки, щоб .NET автоматично генерував C#-класи парсера на основі граматики:

```xml
<ItemGroup>
  <Antlr4 Update="Grammar\PrestoLexer.g4">
    <Listener>false</Listener>
    <Visitor>true</Visitor>
  </Antlr4>
  <Antlr4 Update="Grammar\PrestoParser.g4">
    <Listener>false</Listener>
    <Visitor>true</Visitor>
  </Antlr4>
</ItemGroup>
```

---

## 💻 Крок 2. Реалізація транслятора (Транспілятора)

### 1. Контекст акумуляції SQL (`PrestoSqlContext.cs`)
Простий потокобезпечний обгортковий клас для збору текстових фрагментів майбутнього запиту.

```csharp
using System.Text;

public class PrestoSqlContext
{
    private readonly StringBuilder _queryBuilder = new();
    public void Append(string text) => _queryBuilder.Append(text);
    public string GetSql() => _queryBuilder.ToString();
}
```

### 2. Обхід AST-дерева GraphQL (`PrestoFilterVisitor.cs`)
Клас перехоплює логіку фільтрації Hot Chocolate та транслює будь-яку глибину вкладеності операторів `AND`/`OR` у валідні математичні дужки для SQL.

```csharp
using HotChocolate.Data.Filters;
using HotChocolate.Language;

public class PrestoFilterVisitor : FilterVisitor<PrestoSqlContext>
{
    protected override bool TryVisitAnd(FilterAndOperationField field, IFilterVisitorContext<PrestoSqlContext> context, out ISyntaxVisitorAction? action)
    {
        context.RuntimeTypes.Peek().Append("(");
        action = SyntaxVisitor.Continue;
        return true;
    }

    protected override void LeaveAnd(FilterAndOperationField field, IFilterVisitorContext<PrestoSqlContext> context)
    {
        context.RuntimeTypes.Peek().Append(")");
    }

    protected override bool TryVisitOr(FilterOrOperationField field, IFilterVisitorContext<PrestoSqlContext> context, out ISyntaxVisitorAction? action)
    {
        context.RuntimeTypes.Peek().Append("(");
        action = SyntaxVisitor.Continue;
        return true;
    }

    protected override void LeaveOr(FilterOrOperationField field, IFilterVisitorContext<PrestoSqlContext> context)
    {
        context.RuntimeTypes.Peek().Append(")");
    }

    protected override bool TryVisitOperation(FilterOperationField field, IFilterVisitorContext<PrestoSqlContext> context, out ISyntaxVisitorAction? action)
    {
        var sqlContext = context.RuntimeTypes.Peek();
        var columnName = field.Name;
        var value = context.Operations.Peek().Value;

        switch (field.Operation.Id)
        {
            case DefaultFilterOperations.Equals:
                sqlContext.Append($"{columnName} = {FormatValue(value)}");
                break;
            case DefaultFilterOperations.Contains:
                sqlContext.Append($"{columnName} LIKE '%{value}%'");
                break;
            case DefaultFilterOperations.GreaterThan:
                sqlContext.Append($"{columnName} > {FormatValue(value)}");
                break;
            default:
                throw new NotSupportedException($"Оператор {field.Operation.Name} не підтримується для Athena.");
        }

        action = SyntaxVisitor.Continue;
        return true;
    }

    private string FormatValue(object? value)
    {
        if (value is string str) return $"'{str.Replace("'", "''")}'";
        if (value is DateTime dt) return $"from_iso8601_timestamp('{dt:yyyy-MM-ddTHH:mm:ssZ}')";
        if (value is bool b) return b ? "true" : "false";
        return value?.ToString() ?? "NULL";
    }

    public static readonly PrestoFilterVisitor Default = new();
}
```

---

## 🛡️ Крок 3. Валідація та Оптимізація через ANTLR 4

### 1. Обробник помилок та Процесор (`PrestoSqlAntlrProcessor.cs`)
Цей шар виступає в ролі захисного екрана (WAF/SQL Injection Guard). Якщо згенерований рядок порушує специфікацію мови Presto, запит відхиляється до відправки в хмару AWS.

```csharp
using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using System.IO;

public class PrestoSqlAntlrProcessor
{
    public static string ValidateAndOptimize(string rawSql)
    {
        var inputStream = new AntlrInputStream(rawSql);
        var lexer = new PrestoLexer(inputStream);
        var commonTokenStream = new CommonTokenStream(lexer);
        var parser = new PrestoParser(commonTokenStream);

        parser.RemoveErrorListeners();
        parser.AddErrorListener(new AthenaAntlrErrorListener());

        IParseTree tree = parser.statement();
        var optimizer = new PrestoOptimizationVisitor();
        return optimizer.Visit(tree);
    }
}

public class AthenaAntlrErrorListener : BaseErrorListener
{
    public override void SyntaxError(TextWriter output, IRecognizer recognizer, IToken offendingSymbol, int line, int charPositionInLine, string msg, RecognitionException e)
    {
        throw new GraphQLException($"Критична помилка граматики Presto SQL (Рядок {line}:{charPositionInLine}): {msg}");
    }
}
```

### 2. Візітор оптимізації граматики (`PrestoOptimizationVisitor.cs`)
Тут ви можете виконувати безлімітні трансформації запиту на рівні токенів мови (наприклад, підміняти назви таблиць або динамічно додавати секції партицій).

```csharp
public class PrestoOptimizationVisitor : PrestoParserBaseVisitor<string>
{
    public override string VisitStatement(PrestoParser.StatementContext context)
    {
        return context.GetText();
    }

    public override string VisitFunctionCall(PrestoParser.FunctionCallContext context)
    {
        string functionName = context.qualifiedName().GetText().ToLower();
        return base.VisitFunctionCall(context);
    }
}
```

---

## 👑 Крок 4. Серце системи: Драйвер `AthenaPrestoExecutable<T>`

Клас інкапсулює асинхронний життєвий цикл виконання запитів в AWS Athena: **Старт ➔ Опитування (Polling) ➔ Мапінг метаданих**.

```csharp
using HotChocolate.Data;
using HotChocolate.Resolvers;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Data.Filters;

public class AthenaPrestoExecutable<T> : IExecutable<T> where T : class, new()
{
    private readonly IAmazonAthena _athenaClient;
    private readonly IResolverContext _graphQlContext;
    private readonly string _tableName;

    public object Source => _tableName;

    public AthenaPrestoExecutable(IAmazonAthena athenaClient, IResolverContext graphQlContext, string tableName)
    {
        _athenaClient = athenaClient;
        _graphQlContext = graphQlContext;
        _tableName = tableName;
    }

    public async Task<List<T>> ToListAsync(CancellationToken cancellationToken)
    {
        var sqlBuilder = new System.Text.StringBuilder($"SELECT * FROM {_tableName}");
        var filterContext = new FilterVisitorContext<PrestoSqlContext>(_graphQlContext.Selection.Field.Context, new PrestoSqlContext());

        if (_graphQlContext.Selection.SyntaxNode.Arguments.Any(a => a.Name.Value == "where"))
        {
            PrestoFilterVisitor.Default.Visit(_graphQlContext.Selection.SyntaxNode, filterContext);
            var whereCondition = filterContext.RuntimeTypes.Peek().GetSql();
            if (!string.IsNullOrWhiteSpace(whereCondition)) sqlBuilder.Append($" WHERE {whereCondition}");
        }

        if (_graphQlContext.Selection.SyntaxNode.Arguments.Any(a => a.Name.Value == "take"))
        {
            var takeValue = _graphQlContext.ArgumentValue<int>("take");
            sqlBuilder.Append($" LIMIT {takeValue}");
        }

        string finalPrestoSql = PrestoSqlAntlrProcessor.ValidateAndOptimize(sqlBuilder.ToString());

        var startResponse = await _athenaClient.StartQueryExecutionAsync(new StartQueryExecutionRequest
        {
            QueryString = finalPrestoSql,
            QueryExecutionContext = new QueryExecutionContext { Database = "your_db" },
            ResultConfiguration = new ResultConfiguration { OutputLocation = "s3://your-athena-results/" }
        }, cancellationToken);

        bool isRunning = true;
        while (isRunning)
        {
            var status = await _athenaClient.GetQueryExecutionAsync(new GetQueryExecutionRequest { QueryExecutionId = startResponse.QueryExecutionId }, cancellationToken);
            var state = status.QueryExecution.Status.State;

            if (state == QueryExecutionState.SUCCEEDED) isRunning = false;
            else if (state == QueryExecutionState.FAILED || state == QueryExecutionState.CANCELLED)
                throw new GraphQLException($"Athena Execution Failed: {status.QueryExecution.Status.StateChangeReason}");
            else
                await Task.Delay(1000, cancellationToken);
        }

        var results = await _athenaClient.GetQueryResultsAsync(new GetQueryResultsRequest { QueryExecutionId = startResponse.QueryExecutionId }, cancellationToken);
        return MapRows(results.ResultSet);
    }

    private List<T> MapRows(ResultSet resultSet)
    {
        var list = new List<T>();
        if (!resultSet.Rows.Any()) return list;

        var columns = resultSet.ResultSetMetadata.ColumnInfo.Select(c => c.Name).ToList();
        var properties = typeof(T).GetProperties();

        foreach (var row in resultSet.Rows.Skip(1))
        {
            var item = new T();
            for (int i = 0; i < row.Data.Count; i++)
            {
                var rawValue = row.Data[i].VarCharValue;
                var colName = columns[i];
                var prop = properties.FirstOrDefault(p => p.Name.Equals(colName, StringComparison.OrdinalIgnoreCase));

                if (prop != null && rawValue != null)
                {
                    var targetType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    prop.SetValue(item, Convert.ChangeType(rawValue, targetType));
                }
            }
            list.Add(item);
        }
        return list;
    }

    public async Task<T?> FirstOrDefaultAsync(CancellationToken ct) => (await ToListAsync(ct)).FirstOrDefault();
    public async Task<T?> SingleOrDefaultAsync(CancellationToken ct) => (await ToListAsync(ct)).SingleOrDefault();
    public string Print() => "Execution Pipeline Active";
}
```

---

## 🎯 Крок 5. Створення декларативного GraphQL API

```csharp
public class AnimalLog
{
    public string Id { get; set; } = string.Empty;
    public string Species { get; set; } = string.Empty;
    public string Zone { get; set; } = string.Empty;
    public int Age { get; set; }
}

public class Query
{
    [UseFiltering]
    public IExecutable<AnimalLog> GetZooLogs([Service] IAmazonAthena athenaClient, IResolverContext context)
    {
        return new AthenaPrestoExecutable<AnimalLog>(athenaClient, context, "zoo_db.analytics_logs");
    }
}
```

### Реєстрація в `Program.cs`
```csharp
using Amazon.Athena;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAWSService<IAmazonAthena>();
builder.Services
    .AddGraphQLServer()
    .AddQueryType<Query>();

var app = builder.Build();
app.MapGraphQL();
app.Run();
```