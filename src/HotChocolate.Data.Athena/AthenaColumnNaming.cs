using System.Collections.Concurrent;
using System.Reflection;
using System.Text;

namespace HotChocolate.Data.Athena;

/// <summary>How the name of a column follows from the name of its property (TYPE-09).</summary>
public enum AthenaColumnNaming
{
    /// <summary>The name of the property in lower case: <c>UserName</c> is <c>username</c>. The default.</summary>
    Lowercase,

    /// <summary>Words of the name of the property in lower case, joined with underscores: <c>UserName</c> is <c>user_name</c>.</summary>
    SnakeCase
}

/// <summary>Names the column of a property.</summary>
public interface IAthenaColumnNamingPolicy
{
    /// <summary>The name of the column that <paramref name="property"/> is mapped to.</summary>
    string GetName(PropertyInfo property);
}

/// <summary>
/// Says how the columns of the properties of an entity are named when <see cref="AthenaColumnAttribute"/> does not say it (TYPE-09).
/// On an assembly it is the policy of every type of it; on a type, of that type and of the types derived from it, and it wins over
/// the assembly. Without it the name is the property in lower case.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct, Inherited = true)]
public sealed class AthenaColumnNamingAttribute : Attribute
{
    public AthenaColumnNamingAttribute(AthenaColumnNaming naming) => Naming = naming;

    /// <param name="policy">A class that implements <see cref="IAthenaColumnNamingPolicy"/> and has a constructor without parameters.</param>
    public AthenaColumnNamingAttribute(Type policy) => Policy = policy;

    public AthenaColumnNaming Naming { get; }

    public Type? Policy { get; }
}

internal static class AthenaColumnNames
{
    private static readonly ConcurrentDictionary<Type, IAthenaColumnNamingPolicy> s_custom = new();

    /// <summary>The column of <paramref name="property"/> of the entity <paramref name="entity"/>, <paramref name="explicitName"/> if the property says it.</summary>
    public static string For(Type entity, PropertyInfo property, string? explicitName)
        => explicitName ?? PolicyOf(entity).GetName(property);

    internal static IAthenaColumnNamingPolicy PolicyOf(Type entity)
    {
        var attribute = entity.GetCustomAttribute<AthenaColumnNamingAttribute>(inherit: true)
            ?? entity.Assembly.GetCustomAttribute<AthenaColumnNamingAttribute>();

        if (attribute is null)
        {
            return LowercasePolicy.Instance;
        }

        if (attribute.Policy is { } policy)
        {
            if (!typeof(IAthenaColumnNamingPolicy).IsAssignableFrom(policy) || policy.IsAbstract || policy.GetConstructor(Type.EmptyTypes) is null)
            {
                throw new InvalidOperationException(
                    $"The naming policy of `{entity.Name}` is `{policy.Name}`: it has to be a class that implements {nameof(IAthenaColumnNamingPolicy)} and has a constructor without parameters.");
            }

            return s_custom.GetOrAdd(policy, static t => (IAthenaColumnNamingPolicy)Activator.CreateInstance(t)!);
        }

        return attribute.Naming == AthenaColumnNaming.SnakeCase ? SnakeCasePolicy.Instance : LowercasePolicy.Instance;
    }

    /// <summary><c>UserName</c> is <c>user_name</c>, <c>HTTPStatus</c> is <c>http_status</c>, <c>Line2Name</c> is <c>line2_name</c>.</summary>
    internal static string ToSnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 4);

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];

            if (char.IsUpper(c) && i > 0)
            {
                var before = name[i - 1];
                var after = i + 1 < name.Length ? name[i + 1] : '\0';

                // A word starts after a lower case letter or a digit, and at the last capital of a run before a lower case one.
                if (char.IsLower(before) || char.IsDigit(before) || (char.IsUpper(before) && char.IsLower(after)))
                {
                    builder.Append('_');
                }
            }

            builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }

    private sealed class LowercasePolicy : IAthenaColumnNamingPolicy
    {
        public static readonly LowercasePolicy Instance = new();

        public string GetName(PropertyInfo property) => property.Name.ToLowerInvariant();
    }

    private sealed class SnakeCasePolicy : IAthenaColumnNamingPolicy
    {
        public static readonly SnakeCasePolicy Instance = new();

        public string GetName(PropertyInfo property) => ToSnakeCase(property.Name);
    }
}
