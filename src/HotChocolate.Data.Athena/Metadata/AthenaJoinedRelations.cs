using System.Reflection;
using System.Runtime.CompilerServices;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// Remembers which to-one relations of a row were read together with it (SRC-09). The property of such a relation holds
/// the related entity, or <c>null</c> when there is none: the relation must not read it a second time, and
/// <c>null</c> alone does not tell the two apart.
/// </summary>
internal static class AthenaJoinedRelations
{
    private static readonly ConditionalWeakTable<object, HashSet<PropertyInfo>> s_joined = new();

    /// <summary>
    /// The property as the class that declares it has it: seen through a derived class it is another object of reflection.
    /// </summary>
    public static PropertyInfo Plain(PropertyInfo property)
        => property.ReflectedType == property.DeclaringType
            ? property
            : property.DeclaringType!.GetProperty(property.Name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly) ?? property;

    public static void Mark(object row, PropertyInfo relation)
    {
        var set = s_joined.GetOrCreateValue(row);

        lock (set)
        {
            set.Add(Plain(relation));
        }
    }

    public static bool IsJoined(object row, PropertyInfo relation)
        => s_joined.TryGetValue(row, out var set) && Contains(set, relation);

    private static bool Contains(HashSet<PropertyInfo> set, PropertyInfo relation)
    {
        lock (set)
        {
            return set.Contains(Plain(relation));
        }
    }
}
