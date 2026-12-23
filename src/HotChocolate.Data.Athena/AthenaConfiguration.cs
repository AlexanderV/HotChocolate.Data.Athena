using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What <c>AddAthenaGateway(IConfiguration, ...)</c> does with a configuration that does not fit <see cref="AthenaOptions"/>
/// (DX-06): a key that is not a property (<c>Athena:MaxRetrys</c>), a value that cannot be converted (the binder of .NET drops it
/// without a word inside a dictionary or a list), or one that .NET reads differently from what its author means
/// (<c>"30"</c> for a <see cref="TimeSpan"/> is thirty days).
/// </summary>
public enum AthenaConfigurationCheckMode
{
    /// <summary>The host does not start: the options of the first read throw an <see cref="OptionsValidationException"/> with every finding at once.</summary>
    Fail,

    /// <summary>The findings go to the log as warnings (category <c>HotChocolate.Data.Athena.Configuration</c>) and the configuration is bound as it is.</summary>
    Warn,

    /// <summary>The configuration is bound the way <c>services.Configure&lt;AthenaOptions&gt;(section)</c> does it, with no check.</summary>
    Ignore
}

/// <summary>
/// Binds <see cref="AthenaOptions"/> from a configuration section (DX-06): first the check of the keys and values, then the binder of .NET.
/// </summary>
internal static class AthenaConfigurationBinding
{
    internal const string LogCategory = "HotChocolate.Data.Athena.Configuration";

    /// <summary>
    /// Adds a step to the configuration of <see cref="AthenaOptions"/> that reads the section. The steps run in the order of
    /// registration, so what is registered later changes what the section has set. The section is read when the options are
    /// first created, and not again: a change of the file is not seen (hot reload is DX-05).
    /// </summary>
    public static void Add(IServiceCollection services, IConfiguration configuration, AthenaConfigurationCheckMode mode)
    {
        // Both the monitor of ValidateOnStart and IOptions create the options, so a warning would be written twice.
        var sync = new object();
        string? reported = null;

        services.AddOptions<AthenaOptions>().Configure<IServiceProvider>((options, provider) =>
        {
            if (mode != AthenaConfigurationCheckMode.Ignore)
            {
                var findings = AthenaConfigurationCheck.Check(configuration);

                if (findings.Count > 0 && mode == AthenaConfigurationCheckMode.Fail)
                {
                    throw new OptionsValidationException(Microsoft.Extensions.Options.Options.DefaultName, typeof(AthenaOptions), findings);
                }

                // A section that is not there is no reason to stop: the defaults may be what the application wants.
                IReadOnlyList<string> warnings = AthenaConfigurationCheck.IsEmpty(configuration, out var section)
                    ? [$"The configuration section \"{section}\" of the Athena gateway has no keys: AthenaOptions keeps its defaults. Check the name of the section."]
                    : findings;
                var logger = provider.GetService<ILoggerFactory>()?.CreateLogger(LogCategory);
                bool fresh;

                lock (sync)
                {
                    var key = string.Join('\n', warnings);

                    fresh = key != reported;
                    reported = key;
                }

                if (fresh && logger is not null)
                {
                    foreach (var warning in warnings)
                    {
                        logger.LogWarning("{Finding}", warning);
                    }
                }
            }

            configuration.Bind(options);
        });
    }
}

/// <summary>
/// Compares a configuration section with the properties of <see cref="AthenaOptions"/> the way the binder of .NET reads them, and
/// lists what the binder would drop, ignore or read differently from what the author of the file means. It reports only what it is
/// sure of: a node whose type it cannot classify is left alone. Values of keys (<c>byte[]</c>) never go into a finding.
/// </summary>
internal sealed class AthenaConfigurationCheck
{
    private readonly List<string> _findings = [];
    private readonly bool _wholeConfiguration;

    private AthenaConfigurationCheck(bool wholeConfiguration) => _wholeConfiguration = wholeConfiguration;

    /// <summary>What is wrong with <paramref name="configuration"/> as the section of <see cref="AthenaOptions"/>; nothing when it is fine.</summary>
    public static IReadOnlyList<string> Check(IConfiguration configuration)
        => Check(configuration, typeof(AthenaOptions), null);

    /// <param name="configuration">The section, or the whole configuration by mistake.</param>
    /// <param name="root">The type the section is bound to.</param>
    /// <param name="prototype">The instance the binder would bind into, when it is known; otherwise one is created.</param>
    internal static IReadOnlyList<string> Check(IConfiguration configuration, Type root, object? prototype)
    {
        var check = new AthenaConfigurationCheck(configuration is not IConfigurationSection);

        check.Visit(configuration, root, prototype, top: true);

        return check._findings;
    }

    /// <summary>No key and no value: the section does not exist (a typo in its name) or is empty.</summary>
    internal static bool IsEmpty(IConfiguration configuration, out string section)
    {
        section = configuration is IConfigurationSection s ? s.Path : string.Empty;

        if (configuration is IConfigurationSection { Value.Length: > 0 })
        {
            return false;
        }

        return !configuration.GetChildren().Any();
    }

    private void Visit(IConfiguration node, Type declared, object? prototype, bool top = false)
    {
        var type = Nullable.GetUnderlyingType(declared) ?? declared;
        var path = node is IConfigurationSection section ? section.Path : string.Empty;
        var text = (node as IConfigurationSection)?.Value;
        var children = node.GetChildren().ToArray();

        // A number, a text, a time, a name of an enum, the base64 of a key.
        if (IsValue(type))
        {
            if (children.Length > 0)
            {
                // The binder reads an array of bytes from indexed keys as well.
                if (type != typeof(byte[]))
                {
                    Add($"{path} has sub-keys, but it is one value ({type.Name}).");
                }
            }
            else if (!string.IsNullOrEmpty(text))
            {
                CheckValue(path, type, text);
            }
            else if (text is { Length: 0 } && declared.IsValueType && declared == type)
            {
                // An empty value (or a JSON null) is ignored by a nullable property and is no number, time or name for the other ones:
                // the binder throws for a plain property and drops the entry of a dictionary.
                Add($"{path} is empty, but it is a value of type {type.Name} that has to be set: write a value or remove the key.");
            }

            return;
        }

        // The entries of a dictionary have any keys; each is checked as the type of the value.
        if (TryDictionaryValue(type, out var valueType))
        {
            if (children.Length == 0 && !string.IsNullOrEmpty(text))
            {
                Add($"{path} has a value, but it is a dictionary: write a sub-key for each entry ({path}:<key>).");
                return;
            }

            foreach (var child in children)
            {
                Visit(child, valueType, null);
            }

            return;
        }

        if (TryElement(type, out var elementType))
        {
            if (children.Length == 0 && !string.IsNullOrEmpty(text))
            {
                Add($"{path} has a value, but it is a list: write a JSON array or the keys {path}:0, {path}:1.");
                return;
            }

            foreach (var child in children)
            {
                Visit(child, elementType, null);
            }

            return;
        }

        if (children.Length == 0 && string.IsNullOrEmpty(text))
        {
            return;
        }

        var unclassified = false;
        var instance = prototype ?? Create(type, out unclassified);

        if (instance is null)
        {
            // The binder of .NET 8 also builds a class from the parameters of its only constructor, by the names of properties: not looked into.
            if (!unclassified)
            {
                Add($"{path} cannot be set from configuration: {type.Name} {Why(type)}.");
            }

            return;
        }

        if (children.Length == 0)
        {
            Add($"{path} has a value, but {type.Name} is made of properties: write them as sub-keys ({path}:<property>).");
            return;
        }

        var properties = Properties(instance.GetType());

        foreach (var child in children)
        {
            if (!properties.TryGetValue(child.Key, out var property))
            {
                Unknown(child, instance.GetType(), properties.Keys, top);
                continue;
            }

            // The getter of a property that holds a value is not called: the binder does not call it either.
            var holdsValue = IsValue(Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType);
            var current = holdsValue ? null : property.GetValue(instance);

            // The binder fills the object a get-only property holds; it cannot set a value it has no setter for.
            if (property.SetMethod is not { IsPublic: true } && current is null)
            {
                if (HasContent(child))
                {
                    Add($"{child.Path} cannot be set from configuration: {instance.GetType().Name}.{property.Name} has no public setter.");
                }

                continue;
            }

            Visit(child, property.PropertyType, current);
        }
    }

    private void Unknown(IConfigurationSection key, Type owner, IEnumerable<string> names, bool top)
    {
        var hint = string.Empty;

        if (top && _wholeConfiguration && key.Key.Equals("Athena", StringComparison.OrdinalIgnoreCase))
        {
            hint = "; it looks like the whole configuration was passed: pass the section, configuration.GetSection(\"Athena\").";
        }
        else if (Closest(key.Key, names) is { } near)
        {
            hint = $"; did you mean {near}?";
        }

        Add($"{key.Path} is not a property of {owner.Name}{(hint.Length == 0 ? "." : hint)}");
    }

    private void CheckValue(string path, Type type, string text)
    {
        var converter = TypeDescriptor.GetConverter(type);

        // The same order as the binder: the converter of the type first, the base64 of a byte array after it.
        if (converter.CanConvertFrom(typeof(string)))
        {
            object? converted;

            try
            {
                converted = converter.ConvertFromInvariantString(text);
            }
            catch (Exception)
            {
                Add($"{path} (\"{text}\") is not a valid {type.Name}.");
                return;
            }

            Misread(path, type, text, converted);
            return;
        }

        if (type == typeof(byte[]))
        {
            try
            {
                _ = Convert.FromBase64String(text);
            }
            catch (FormatException)
            {
                Add($"{path} is not valid base64 (the value is not shown).");
            }
        }
    }

    // A value .NET accepts and reads differently from what its author means.
    private void Misread(string path, Type type, string text, object? converted)
    {
        if (type == typeof(TimeSpan) && converted is TimeSpan span && span != TimeSpan.Zero && ReadsAsDays(text))
        {
            var days = span.TotalDays.ToString("0.##", CultureInfo.InvariantCulture);

            Add($"{path} (\"{text}\") reads as {days} days: write hours, minutes and seconds as \"hh:mm:ss\" (\"00:00:30\"), and days with a dot, \"d.hh:mm:ss\" (\"{days}.00:00:00\").");
        }
        else if (type.IsEnum)
        {
            var names = Enum.GetNames(type);
            var flags = type.IsDefined(typeof(FlagsAttribute), inherit: false);
            var parts = text.Split(',', StringSplitOptions.TrimEntries);

            if (!flags && parts.Length > 1)
            {
                Add($"{path} (\"{text}\") is a list, but {type.Name} takes one name: use one of {string.Join(", ", names)}.");
            }
            else if (parts.Any(part => !names.Contains(part, StringComparer.OrdinalIgnoreCase)))
            {
                Add($"{path} (\"{text}\") is not a name of {type.Name}: use {string.Join(", ", names)}{(flags ? " (several of them separated by a comma)" : string.Empty)}.");
            }
        }
        else if (type == typeof(DateTimeOffset)
            && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment)
            && moment.Kind == DateTimeKind.Unspecified)
        {
            Add($"{path} (\"{text}\") has no offset, so it is read in the time zone of the machine: write it with Z or an offset, \"{moment.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)}Z\".");
        }
    }

    private void Add(string finding) => _findings.Add($"Configuration key {finding}");

    private static bool HasContent(IConfigurationSection section)
        => !string.IsNullOrEmpty(section.Value) || section.GetChildren().Any();

    // "30" and "-1" are days for TimeSpan, and so is "24:00:00": there are not 24 hours in "hh:mm:ss", so the text is read as "d:hh:mm".
    private static bool ReadsAsDays(string text)
    {
        var trimmed = text.Trim().TrimStart('-');

        if (trimmed.All(char.IsAsciiDigit))
        {
            return true;
        }

        var parts = trimmed.Split(':');

        if (parts.Length != 3 || parts[0].Length == 0 || !parts[0].All(char.IsAsciiDigit))
        {
            return false;
        }

        // More than 23 in the place of the hours, without counting the zeros before the number.
        var hours = parts[0].TrimStart('0');

        return hours.Length > 2 || (hours.Length == 2 && string.CompareOrdinal(hours, "23") > 0);
    }

    // The types the binder converts from a string: the converter of the type, a byte array from base64.
    private static bool IsValue(Type type)
        => type == typeof(string) || type == typeof(object) || type == typeof(byte[]) || TypeDescriptor.GetConverter(type).CanConvertFrom(typeof(string));

    private static bool TryDictionaryValue(Type type, out Type valueType)
    {
        foreach (var candidate in new[] { type }.Concat(type.GetInterfaces()))
        {
            if (candidate.IsGenericType
                && candidate.GetGenericTypeDefinition() is var definition
                && (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>)))
            {
                valueType = candidate.GetGenericArguments()[1];
                return true;
            }
        }

        valueType = typeof(object);
        return false;
    }

    private static bool TryElement(Type type, out Type elementType)
    {
        // An array is an IEnumerable<T> too.
        foreach (var candidate in new[] { type }.Concat(type.GetInterfaces()))
        {
            if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                elementType = candidate.GetGenericArguments()[0];
                return true;
            }
        }

        elementType = typeof(object);
        return false;
    }

    // The properties the binder reads: public, with a public getter, no indexers; the keys of a configuration do not mind the case.
    private static Dictionary<string, PropertyInfo> Properties(Type type)
    {
        var properties = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0)
            {
                properties.TryAdd(property.Name, property);
            }
        }

        return properties;
    }

    // Null when the binder cannot make one (unclassified: it is not known that it cannot).
    private static object? Create(Type type, out bool unclassified)
    {
        unclassified = false;

        if (type.IsInterface || type.IsAbstract || typeof(Delegate).IsAssignableFrom(type))
        {
            return null;
        }

        if (!type.IsValueType && type.GetConstructor(Type.EmptyTypes) is null)
        {
            // One constructor with parameters is bound by the names of its parameters; several of them the binder refuses.
            unclassified = type.GetConstructors().Length == 1;
            return null;
        }

        try
        {
            return Activator.CreateInstance(type);
        }
        catch (Exception)
        {
            unclassified = true;
            return null;
        }
    }

    private static string Why(Type type)
        => typeof(Delegate).IsAssignableFrom(type)
            ? "is a delegate"
            : type.IsInterface || type.IsAbstract
                ? "is an interface or an abstract class: there is nothing to create"
                : type.GetConstructors().Length == 0
                    ? "has no public constructor"
                    : "has several constructors with parameters and none without";

    // The nearest name, when it is near enough to be a typo.
    private static string? Closest(string key, IEnumerable<string> names)
    {
        var limit = Math.Min(key.Length / 3, 3);
        string? best = null;
        var bestDistance = int.MaxValue;

        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            var distance = Distance(key.ToLowerInvariant(), name.ToLowerInvariant());

            if (distance <= limit && distance < bestDistance)
            {
                best = name;
                bestDistance = distance;
            }
        }

        return best;
    }

    // The number of edits (insert, delete, change, swap of two neighbours) from one text to the other.
    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];

        for (var i = 0; i <= a.Length; i++)
        {
            d[i, 0] = i;
        }

        for (var j = 0; j <= b.Length; j++)
        {
            d[0, j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;

                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);

                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
                }
            }
        }

        return d[a.Length, b.Length];
    }
}
