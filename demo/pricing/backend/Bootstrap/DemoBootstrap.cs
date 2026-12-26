using System.Globalization;
using System.Reflection;
using Demo.Api.Trino;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Demo.Api.Bootstrap;

/// <summary>What the bootstrap has done so far; the readiness check and <c>/demo/status</c> read it.</summary>
public sealed class DemoBootstrapState
{
    private readonly object _lock = new();
    private readonly List<string> _steps = [];

    public volatile string Phase = "waiting";

    public string? Error { get; private set; }

    public long PricesRows { get; private set; }

    public long ProductsRows { get; private set; }

    public long OffersRows { get; private set; }

    public bool IsReady => Phase == "ready";

    public IReadOnlyList<string> Steps
    {
        get
        {
            lock (_lock)
            {
                return [.. _steps];
            }
        }
    }

    public void Step(string text)
    {
        lock (_lock)
        {
            _steps.Add(text);

            // The bootstrap repeats itself when Trino loses the tables: keep the log short.
            if (_steps.Count > 40)
            {
                _steps.RemoveRange(0, _steps.Count - 40);
            }
        }
    }

    public void Fail(string error)
    {
        Error = error;
        Phase = "failed";
    }

    public void Complete(long pricesRows, long productsRows, long offersRows)
    {
        PricesRows = pricesRows;
        ProductsRows = productsRows;
        OffersRows = offersRows;
        Error = null;
        Phase = "ready";
    }
}

/// <summary>
/// Waits for Trino, then lays the tables out: the two parquet files as external tables, the directory of the terms and the price
/// list of Frankfurt derived from them. Every statement is idempotent. After that it keeps watching: when the tables disappear from Trino (the container
/// was recreated and the metastore with it) or Trino stops answering, the readiness check goes red and the tables are laid out
/// again, without a restart of the API.
/// </summary>
public sealed class DemoBootstrap(TrinoAthenaEngine engine, DemoBootstrapState state, ILogger<DemoBootstrap> logger) : BackgroundService
{
    private static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await LayOutAsync(stoppingToken);
                await WatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Bootstrap failed");
                state.Fail(ex.Message);

                try
                {
                    await Task.Delay(RetryAfterFailure, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task LayOutAsync(CancellationToken stoppingToken)
    {
        state.Phase = "waiting";
        state.Step("Чекаю на Trino");

        while (!await engine.IsReadyAsync(stoppingToken))
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }

        state.Phase = "running";

        foreach (var (name, sql) in ReadScripts())
        {
            state.Step($"Виконую {name}");
            logger.LogInformation("Bootstrap: {Script}", name);
            await engine.ExecuteAsync(sql, stoppingToken);
        }

        var prices = await CountAsync("prices", stoppingToken);
        var products = await CountAsync("products", stoppingToken);

        if (prices == 0 || products == 0)
        {
            throw new InvalidOperationException("Таблиця prices або products порожня: у каталозі demo/pricing/tmp немає файлів parquet.");
        }

        var offers = await CountAsync("offers", stoppingToken);

        state.Step($"Готово: {prices:N0} цін, {products:N0} продуктів, {offers:N0} пропозицій");
        state.Complete(prices, products, offers);
        logger.LogInformation("Bootstrap finished: {Prices} prices, {Products} products, {Offers} offers", prices, products, offers);
    }

    private async Task<long> CountAsync(string table, CancellationToken stoppingToken)
        => long.Parse((await engine.ExecuteAsync($"SELECT count(*) FROM hive.demo.{table}", stoppingToken))[0][0]!, CultureInfo.InvariantCulture);

    /// <summary>Returns when the four tables are no longer in Trino or Trino does not answer: the caller lays them out again.</summary>
    private async Task WatchAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            await Task.Delay(WatchInterval, stoppingToken);

            try
            {
                var present = (await engine.ExecuteAsync(
                    "SELECT count(*) FROM hive.information_schema.tables WHERE table_schema = 'demo' AND table_name IN ('prices', 'products', 'terms', 'offers')",
                    stoppingToken))[0][0];

                if (present == "4")
                {
                    continue;
                }

                logger.LogWarning("The tables of the demo are not in Trino any more (the container was recreated?): laying them out again");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Trino does not answer: waiting for it and laying the tables out again");
            }

            state.Phase = "waiting";
            return;
        }
    }

    private static IEnumerable<(string Name, string Sql)> ReadScripts()
    {
        var assembly = typeof(DemoBootstrap).Assembly;

        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            yield return (resource["Demo.Api.Bootstrap.".Length..], reader.ReadToEnd());
        }
    }
}

public sealed class DemoBootstrapHealthCheck(DemoBootstrapState state) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(state.Phase switch
        {
            "ready" => HealthCheckResult.Healthy("Дані розгорнуто"),
            "failed" => HealthCheckResult.Unhealthy(state.Error),
            _ => HealthCheckResult.Unhealthy($"Розгортання даних: {state.Phase}")
        });
}
