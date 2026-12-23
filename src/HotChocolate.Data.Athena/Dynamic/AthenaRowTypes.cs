using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Makes the classes of the rows of tables that have none (HC-10): a class that derives from <see cref="AthenaRow"/>, with a property per
/// column, which the library reads as it reads any entity. The same definition gives the same class.
/// </summary>
internal static class AthenaRowTypes
{
    private static readonly object s_gate = new();
    private static readonly Dictionary<string, Type> s_types = [];
    private static int s_assemblies;

    /// <summary>The class of the rows of the table; <paramref name="typeName"/> is the name of its type in a schema, by default the name of the table.</summary>
    public static Type For(AthenaTableDefinition definition, string? typeName = null)
    {
        var name = typeName ?? NameOf(definition.Table);
        var key = name + "\n" + definition.Signature;

        lock (s_gate)
        {
            if (!s_types.TryGetValue(key, out var type))
            {
                s_types.Add(key, type = new Emitter(name, definition).Build());
            }

            return type;
        }
    }

    /// <summary>The table of a class made here.</summary>
    public static AthenaTable TableOf(Type type)
        => type.GetCustomAttribute<AthenaTableAttribute>()?.Table
            ?? throw new InvalidOperationException($"`{type.Name}` is not the class of the rows of a table.");

    /// <summary>The name of the type of a table: the words of its name, each with a capital: <c>sales_orders</c> is <c>SalesOrders</c>.</summary>
    public static string NameOf(AthenaTable table) => Pascal(table.Name, "Table");

    internal static string Pascal(string name, string fallback)
    {
        var result = new StringBuilder();
        var upper = true;

        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c))
            {
                result.Append(upper ? char.ToUpperInvariant(c) : c);
                upper = false;
            }
            else
            {
                upper = true;
            }
        }

        if (result.Length == 0)
        {
            return fallback;
        }

        return char.IsDigit(result[0]) ? "C" + result : result.ToString();
    }

    // What one class takes: the columns of a table, or the fields of a row.
    private sealed record Member(string Property, string Column, Type Type, bool Fixed, bool Uuid, bool Partition, bool Key);

    private sealed class Emitter(string logicalName, AthenaTableDefinition definition)
    {
        // The classes of a table are in an assembly of their own, so that the name of the class, which is the name of its type in a
        // schema and the key of its settings, is the same for a table that changed. The assembly cannot be unloaded: the class of
        // a table that changed stays, which is cheap and rare.
        private readonly ModuleBuilder _module = AssemblyBuilder
            .DefineDynamicAssembly(new AssemblyName($"HotChocolate.Data.Athena.Rows.{Interlocked.Increment(ref s_assemblies)}"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("Rows");

        private readonly HashSet<string> _own = [logicalName];

        public Type Build()
        {
            var key = definition.Key
                ?? definition.Columns.FirstOrDefault(c => string.Equals(c.Name, "id", StringComparison.OrdinalIgnoreCase))?.Name;
            var taken = new HashSet<string>(StringComparer.Ordinal);

            var members = definition.Columns.Select(column =>
            {
                var (type, isFixed, isUuid) = Resolve(column.Type, column.Name, nullable: true);

                return new Member(
                    Unique(Pascal(column.Name, "Column"), taken),
                    column.Name,
                    type,
                    isFixed,
                    isUuid,
                    column.IsPartition,
                    string.Equals(column.Name, key, StringComparison.OrdinalIgnoreCase) && !string.Equals(column.Name, "id", StringComparison.OrdinalIgnoreCase));
            }).ToArray();

            return Define(logicalName, typeof(AthenaRow), members, positional: false, definition.Table);
        }

        // A type of a column as a type of a property: a column can always be NULL, an element of an array and a value of a map can too.
        private (Type Type, bool Fixed, bool Uuid) Resolve(AthenaDataType type, string path, bool nullable)
        {
            var isFixed = false;
            var isUuid = false;

            var resolved = type.Kind switch
            {
                AthenaTypeKind.Boolean => typeof(bool),
                AthenaTypeKind.TinyInt or AthenaTypeKind.SmallInt => typeof(short),
                AthenaTypeKind.Integer => typeof(int),
                AthenaTypeKind.BigInt => typeof(long),
                AthenaTypeKind.Real => typeof(float),
                AthenaTypeKind.Double => typeof(double),
                AthenaTypeKind.Decimal => type.Precision <= 28 ? typeof(decimal) : typeof(AthenaDecimal),
                AthenaTypeKind.Char => Fixed(ref isFixed),
                AthenaTypeKind.Varchar => typeof(string),
                AthenaTypeKind.Binary => typeof(byte[]),
                AthenaTypeKind.Date => typeof(DateOnly),
                AthenaTypeKind.Time => typeof(TimeOnly),
                AthenaTypeKind.IntervalDayToSecond => typeof(TimeSpan),
                AthenaTypeKind.IpAddress => typeof(System.Net.IPAddress),
                AthenaTypeKind.Timestamp => typeof(DateTime),
                AthenaTypeKind.TimestampWithTimeZone => typeof(DateTimeOffset),
                AthenaTypeKind.Json => typeof(JsonElement),
                AthenaTypeKind.Uuid => Uuid(ref isUuid),
                AthenaTypeKind.Array => ArrayOf(type.Element!, path, ref isFixed),
                AthenaTypeKind.Map => MapOf(type, path, ref isFixed),
                _ => RowOf(type, path)
            };

            return (nullable && resolved.IsValueType ? typeof(Nullable<>).MakeGenericType(resolved) : resolved, isFixed, isUuid);
        }

        private static Type Fixed(ref bool isFixed)
        {
            isFixed = true;

            return typeof(string);
        }

        private static Type Uuid(ref bool isUuid)
        {
            isUuid = true;

            return typeof(Guid);
        }

        private Type ArrayOf(AthenaDataType element, string path, ref bool isFixed)
        {
            var (type, elementFixed, _) = Resolve(element, path, nullable: true);
            isFixed = elementFixed;

            return typeof(List<>).MakeGenericType(type);
        }

        private Type MapOf(AthenaDataType map, string path, ref bool isFixed)
        {
            var (key, _, _) = Resolve(map.Key!, path, nullable: false);
            var (value, valueFixed, _) = Resolve(map.Value!, path, nullable: true);
            isFixed = valueFixed;

            return typeof(Dictionary<,>).MakeGenericType(key, value);
        }

        // The type of a row is a class of its own, made before the class of the table that has it.
        private Type RowOf(AthenaDataType row, string path)
        {
            var positional = row.Fields[0].Name is null;
            var taken = new HashSet<string>(StringComparer.Ordinal);
            var name = Unique(logicalName + Pascal(path, "Row"), _own);
            var index = 0;

            var members = row.Fields.Select(field =>
            {
                var (type, isFixed, isUuid) = Resolve(field.Type, $"{path}_{field.Name ?? (index + 1).ToString()}", nullable: true);
                var property = Unique(Pascal(field.Name ?? $"Field{++index}", "Field"), taken);

                return new Member(property, field.Name ?? property, type, isFixed, isUuid, Partition: false, Key: false);
            }).ToArray();

            return Define(name, typeof(object), members, positional, table: null);
        }

        private Type Define(string name, Type baseType, Member[] members, bool positional, AthenaTable? table)
        {
            var builder = _module.DefineType(
                name,
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed,
                baseType);

            builder.DefineDefaultConstructor(MethodAttributes.Public);
            builder.SetCustomAttribute(new CustomAttributeBuilder(typeof(GraphQLNameAttribute).GetConstructor([typeof(string)])!, [name]));

            if (table is { } source)
            {
                builder.SetCustomAttribute(new CustomAttributeBuilder(typeof(AthenaTableAttribute).GetConstructor([typeof(string)])!, [source.ToText()]));
            }

            if (positional)
            {
                builder.SetCustomAttribute(new CustomAttributeBuilder(
                    typeof(AthenaRowAttribute).GetConstructor(Type.EmptyTypes)!,
                    [],
                    [typeof(AthenaRowAttribute).GetProperty(nameof(AthenaRowAttribute.Positional))!],
                    [true]));
            }

            foreach (var member in members)
            {
                DefineProperty(builder, member, positional);
            }

            return builder.CreateType();
        }

        private static void DefineProperty(TypeBuilder builder, Member member, bool positional)
        {
            var field = builder.DefineField("_" + member.Property, member.Type, FieldAttributes.Private);
            var property = builder.DefineProperty(member.Property, PropertyAttributes.None, member.Type, null);
            const MethodAttributes Accessor = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName;

            var getter = builder.DefineMethod("get_" + member.Property, Accessor, member.Type, Type.EmptyTypes);
            var get = getter.GetILGenerator();
            get.Emit(OpCodes.Ldarg_0);
            get.Emit(OpCodes.Ldfld, field);
            get.Emit(OpCodes.Ret);

            var setter = builder.DefineMethod("set_" + member.Property, Accessor, typeof(void), [member.Type]);
            var set = setter.GetILGenerator();
            set.Emit(OpCodes.Ldarg_0);
            set.Emit(OpCodes.Ldarg_1);
            set.Emit(OpCodes.Stfld, field);
            set.Emit(OpCodes.Ret);

            property.SetGetMethod(getter);
            property.SetSetMethod(setter);

            // The fields of a row without names are matched by their order, a name would be a lie.
            if (!positional)
            {
                var named = new List<PropertyInfo>();
                var values = new List<object?>();

                if (member.Fixed)
                {
                    named.Add(typeof(AthenaColumnAttribute).GetProperty(nameof(AthenaColumnAttribute.FixedLength))!);
                    values.Add(true);
                }

                if (member.Uuid)
                {
                    named.Add(typeof(AthenaColumnAttribute).GetProperty(nameof(AthenaColumnAttribute.Uuid))!);
                    values.Add(true);
                }

                property.SetCustomAttribute(new CustomAttributeBuilder(
                    typeof(AthenaColumnAttribute).GetConstructor([typeof(string)])!,
                    [member.Column],
                    [.. named],
                    [.. values]));
            }

            if (member.Partition)
            {
                property.SetCustomAttribute(new CustomAttributeBuilder(typeof(AthenaPartitionAttribute).GetConstructor(Type.EmptyTypes)!, []));
            }

            if (member.Key)
            {
                property.SetCustomAttribute(new CustomAttributeBuilder(typeof(AthenaKeyAttribute).GetConstructor(Type.EmptyTypes)!, []));
            }
        }

        // Two names that differ in what the type system does not tell apart get a number.
        private static string Unique(string name, HashSet<string> taken)
        {
            var candidate = name;

            for (var n = 2; !taken.Add(candidate); n++)
            {
                candidate = name + n;
            }

            return candidate;
        }
    }
}
