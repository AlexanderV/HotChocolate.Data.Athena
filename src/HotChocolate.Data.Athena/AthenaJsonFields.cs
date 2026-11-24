using System.Reflection;
using System.Text.RegularExpressions;
using HotChocolate.Configuration;
using HotChocolate.Data.Filters;
using HotChocolate.Types.Descriptors;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Declares a field of the filter for a value inside of a column that holds JSON as text:
/// <c>json_extract_scalar(column, path)</c>. The client filters by the name, with the operators of the type; the path is
/// written by the server and never comes from the client.
/// </summary>
/// <example>
/// <code>
/// [AthenaJsonField("userId", "$.user.id")]
/// [AthenaJsonField("amount", "$.total", Type = typeof(long))]
/// public string? Payload { get; set; }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = true)]
public sealed partial class AthenaJsonFieldAttribute : Attribute
{
    private static readonly Type[] s_types = [typeof(string), typeof(int), typeof(long), typeof(double), typeof(bool)];

    /// <param name="name">The name of the field in the filter.</param>
    /// <param name="path">
    /// The path: <c>$</c> and then <c>.name</c>, <c>[0]</c> or <c>["name with spaces"]</c>, as many as needed.
    /// Wildcards, filters and <c>..</c> are not accepted.
    /// </param>
    /// <exception cref="ArgumentException">The name or the path is not usable.</exception>
    public AthenaJsonFieldAttribute(string name, string path)
    {
        if (string.IsNullOrEmpty(name) || !FieldName().IsMatch(name))
        {
            throw new ArgumentException(
                $"The name \"{name}\" is not a name of a field of GraphQL: use letters, digits and underscores, and do not start with a digit.",
                nameof(name));
        }

        if (string.IsNullOrEmpty(path) || !PlainPath().IsMatch(path))
        {
            throw new ArgumentException(
                $"The path \"{path}\" is not a plain JSON path: write $ and then .name, [0] or [\"name\"], nothing else.",
                nameof(path));
        }

        Name = name;
        Path = path;
    }

    /// <summary>The name of the field in the filter.</summary>
    public string Name { get; }

    /// <summary>The JSON path.</summary>
    public string Path { get; }

    /// <summary>
    /// The type of the value: <see cref="string"/> (the default), <see cref="int"/>, <see cref="long"/>, <see cref="double"/> or
    /// <see cref="bool"/>. The text is converted with <c>TRY_CAST</c>, so a value of another shape is <c>NULL</c> and matches nothing.
    /// </summary>
    public Type Type { get; set; } = typeof(string);

    /// <exception cref="ArgumentException">The type is not one of the supported ones.</exception>
    public void Validate()
    {
        if (!s_types.Contains(Type))
        {
            throw new ArgumentException(
                $"The field \"{Name}\" reads {Type.Name}: only string, int, long, double and bool are read from a JSON path.");
        }
    }

    /// <summary>The Presto type of the <c>TRY_CAST</c>, <c>null</c> for text.</summary>
    internal string? CastType => Type == typeof(int) ? "integer"
        : Type == typeof(long) ? "bigint"
        : Type == typeof(double) ? "double"
        : Type == typeof(bool) ? "boolean"
        : null;

    [GeneratedRegex("^[_A-Za-z][_0-9A-Za-z]*$")]
    private static partial Regex FieldName();

    [GeneratedRegex("""^\$(\.[A-Za-z_][A-Za-z0-9_]*|\[[0-9]+\]|\["[^"\\]+"\])*$""")]
    private static partial Regex PlainPath();
}

/// <summary>Adds the fields of <see cref="AthenaJsonFieldAttribute"/> to the filter type of their entity.</summary>
internal sealed class AthenaJsonFields : TypeInterceptor
{
    public override void OnBeforeRegisterDependencies(ITypeDiscoveryContext discoveryContext, TypeSystemConfiguration configuration)
    {
        if (configuration is not FilterInputTypeConfiguration { EntityType: { } entity } filter)
        {
            return;
        }

        foreach (var property in entity.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            foreach (var attribute in property.GetCustomAttributes<AthenaJsonFieldAttribute>())
            {
                attribute.Validate();

                if (filter.Fields.Any(f => string.Equals(f.Name, attribute.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException(
                        $"The JSON field \"{attribute.Name}\" of {entity.Name}.{property.Name} has the name of another field of the filter: choose another name.");
                }

                var type = discoveryContext.DescriptorContext.GetFilterConvention(filter.Scope).GetFieldType(attribute.Type);

                filter.Fields.Add(new FilterFieldConfiguration
                {
                    Name = attribute.Name,
                    Description = $"A value inside of the JSON text of `{property.Name}`.",
                    Member = property,
                    Type = type,
                    RuntimeType = attribute.Type,
                    Scope = filter.Scope
                });

                // The type of the field may be one no property of the entity uses: it has to be registered.
                filter.Dependencies.Add(new TypeDependency(type));
            }
        }
    }
}
