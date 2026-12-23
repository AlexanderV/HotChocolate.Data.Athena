using System.Collections;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.Tests;

// DX-06: what the three classes of the item share.
internal static class ConfigurationTestSupport
{
    public static IConfigurationRoot Memory(params (string Key, string? Value)[] pairs)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)))
            .Build();

    public static IConfigurationRoot Json(string json)
        => new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();

    /// <summary>The options the services give for the first read, after the sections and the code are applied and checked.</summary>
    public static AthenaOptions Read(Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();

        register(services);

        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<AthenaOptions>>().Value;
    }

    public static AthenaOptions Read(IConfiguration section, Action<AthenaOptions>? configure = null, AthenaConfigurationCheckMode mode = AthenaConfigurationCheckMode.Fail)
        => Read(services => services.AddAthenaGateway(section, configure, mode));

    /// <summary>The findings of the check for a section of the options.</summary>
    public static IReadOnlyList<string> Check(IConfiguration configuration)
        => AthenaConfigurationCheck.Check(configuration.GetSection("Athena"));

    public static string[] Failures(Action action)
        => Assert.Throws<OptionsValidationException>(action).Failures.ToArray();

    // ---- the sample of the documentation

    public const string PagePath = "doc/features/DX-06-configuration-binding.md";

    /// <summary>The first block of JSON under the heading of the full example in the page of the item.</summary>
    public static string SampleJson()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(System.IO.Path.Combine(directory.FullName, "HotChocolate.Data.Athena.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.True(directory is not null, "The root of the repository is not above the test binaries: the sample of the documentation cannot be read.");

        var lines = File.ReadAllLines(System.IO.Path.Combine(directory.FullName, PagePath));
        var heading = Array.FindIndex(lines, line => line.StartsWith("## Повний приклад", StringComparison.Ordinal));

        Assert.True(heading >= 0, "The page has no heading \"Повний приклад\".");

        var start = Array.FindIndex(lines, heading, line => line.StartsWith("```json", StringComparison.Ordinal));
        var end = Array.FindIndex(lines, start + 1, line => line.StartsWith("```", StringComparison.Ordinal));

        Assert.True(start > heading && end > start, "The heading is not followed by a block of JSON.");

        return string.Join('\n', lines[(start + 1)..end]);
    }

    public static IConfigurationRoot Sample() => Json(SampleJson());

    // ---- the types of the options, walked the way a test sees them (not the way the check does)

    public static bool IsValue(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        return type == typeof(string) || type == typeof(byte[]) || type.IsPrimitive || type.IsEnum
            || type == typeof(decimal) || type == typeof(TimeSpan) || type == typeof(DateTimeOffset);
    }

    public static bool IsDictionary(Type type, out Type valueType)
    {
        valueType = typeof(object);

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IDictionary<,>) && type.GetGenericArguments()[0] == typeof(string))
        {
            valueType = type.GetGenericArguments()[1];
            return true;
        }

        return false;
    }

    public static bool IsList(Type type, out Type elementType)
    {
        elementType = typeof(object);

        if (!IsValue(type) && type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(IList<>) || type.GetGenericTypeDefinition() == typeof(ISet<>)))
        {
            elementType = type.GetGenericArguments()[0];
            return true;
        }

        return false;
    }

    public static IEnumerable<PropertyInfo> PropertiesOf(Type type)
        => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => property.GetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0);

    /// <summary>Whether two values of an option are the same value: arrays by their bytes.</summary>
    public static bool Same(object? a, object? b)
        => a is byte[] left && b is byte[] right ? left.SequenceEqual(right) : Equals(a, b);

    public sealed class LogCapture : ILoggerProvider
    {
        private readonly List<(string Category, LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_entries)
                {
                    return _entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message).ToArray();
                }
            }
        }

        public IReadOnlyList<string> Categories
        {
            get
            {
                lock (_entries)
                {
                    return _entries.Select(entry => entry.Category).Distinct().ToArray();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(LogCapture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner._entries)
                {
                    owner._entries.Add((category, logLevel, formatter(state, exception)));
                }
            }
        }
    }
}
