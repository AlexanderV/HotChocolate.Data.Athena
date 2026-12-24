using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// The mapping between the properties of an entity and the columns of an Athena table.
/// </summary>
public sealed class AthenaEntityMap
{
    private static readonly ConcurrentDictionary<Type, AthenaEntityMap> s_maps = new();

    private readonly Dictionary<string, AthenaColumn> _byProperty;
    private readonly Dictionary<string, AthenaColumn> _byColumn;

    private AthenaEntityMap(Type type)
    {
        Type = type;
        Hierarchy = AthenaHierarchy.For(type);

        var nullability = new NullabilityInfoContext();

        // A property that only a constructor sets is a column too (TYPE-08).
        var constructed = AthenaEntityFactory.BoundProperties(type);

        var columns = type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => (p.CanWrite || constructed.Contains(p.Name))
                && p.GetIndexParameters().Length == 0
                && !p.IsDefined(typeof(AthenaIgnoreAttribute))
                && !p.IsDefined(typeof(AthenaRelationAttribute)))
            // The fields of a row without names are matched by the order of the properties in the class.
            .OrderBy(p => p.MetadataToken)
            .Select(p => (p, a: p.GetCustomAttribute<AthenaColumnAttribute>(), partition: p.GetCustomAttribute<AthenaPartitionAttribute>()))
            .Select(x => (x.p, x.a, x.partition, encoding: AthenaPartitionEncoding.Create(x.p, x.partition, AthenaColumnNames.For(type, x.p, x.a?.Name))))
            .Select(x => (x.p, x.a, x.partition, x.encoding, converter: ConverterOf(type, x.p, x.partition is not null)))
            .Select(x => new AthenaColumn(
                x.p,
                AthenaColumnNames.For(type, x.p, x.a?.Name),
                x.partition is not null,
                AthenaRowMapper.GetKind(x.converter?.StoredType ?? x.p.PropertyType))
            {
                Converter = x.converter,
                IsRequiredPartition = x.partition is { Required: true } or { Equality: true },
                IsEqualityPartition = x.partition is { Equality: true },
                PartitionTransform = x.partition?.Transform ?? AthenaPartitionTransform.Identity,
                IsBoundedPartition = x.partition is { BoundedRange: true } or { MaxRange: > 0 },
                MaxPartitionRange = x.partition is { MaxRange: > 0 and var maxRange } ? maxRange : null,
                PartitionScanEstimate = x.partition is { ScanEstimatePerValue: > 0 and var perValue } ? perValue : null,
                IsFixedLength = x.a?.FixedLength == true,
                NullHandling = x.a?.NullHandlingOverride,
                InvalidValueHandling = x.a?.InvalidValueHandlingOverride,
                NonFiniteNumberHandling = x.a?.NonFiniteNumberHandlingOverride,
                Encoding = x.encoding,
                Arguments = ArgumentsOf(type, x.p),
                Template = x.p.IsDefined(typeof(AthenaArgumentAttribute)) ? x.p.GetCustomAttribute<AthenaExpressionAttribute>()?.Sql : null,
                Expression = x.encoding?.ValueExpression
                    ?? TryCast(type, x.p, x.a, x.partition is not null, x.converter?.StoredType ?? x.p.PropertyType)
                    ?? Unfilled(x.p, x.p.GetCustomAttribute<AthenaExpressionAttribute>()?.Sql)
                    // The element of an unnested array and its position are known by the names the statement gives them.
                    ?? (x.p.IsDefined(typeof(AthenaUnnestAttribute)) ? AthenaQueryDefinition.ElementAlias : null)
                    ?? (x.p.IsDefined(typeof(AthenaOrdinalityAttribute)) ? AthenaQueryDefinition.OrdinalityAlias : null),
                IsNullable = Nullable.GetUnderlyingType(x.p.PropertyType) is not null
                    || (!x.p.PropertyType.IsValueType && nullability.Create(x.p).WriteState != NullabilityState.NotNull)
            })
            .ToArray();

        // What a computed column reads decides who may use it and what they see of it.
        var stored = columns
            .Where(c => c.Encoding is not null || !(c.Property.IsDefined(typeof(AthenaExpressionAttribute)) || IsUnnested(c.Property)))
            .ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        _stored = stored;

        Columns = columns
            .Select(c => GetReads(type, c, stored) is { Count: > 0 } reads
                ? c with { Reads = reads, InheritsAccess = c.Property.GetCustomAttribute<AthenaExpressionAttribute>()!.InheritAccess }
                : c)
            .ToArray();

        IsPositional = type.GetCustomAttribute<AthenaRowAttribute>()?.Positional == true;
        Keys = FindKeys(type, Columns);
        Unnest = FindUnnest(type, Columns);

        _byProperty = Columns.ToDictionary(c => c.Property.Name);
        _byColumn = Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        if (Hierarchy is not null)
        {
            if (Unnest is not null)
            {
                throw new InvalidOperationException($"`{type.Name}` is part of a hierarchy of types and unnests an array, which is not supported.");
            }

            Discriminator = _byProperty.GetValueOrDefault(Hierarchy.Discriminator.Name) is { Kind: AthenaColumnKind.Scalar } column
                ? column
                : throw new InvalidOperationException(
                    $"`{Hierarchy.Root.Name}.{Hierarchy.Discriminator.Name}` is the discriminator of a hierarchy: it has to be a column that holds a plain value.");
        }
    }

    /// <summary>The type the map is of.</summary>
    internal Type Type { get; }

    /// <summary>The hierarchy of types over one table the type belongs to (GQL-10), <c>null</c> for a type of its own.</summary>
    internal AthenaHierarchy? Hierarchy { get; }

    /// <summary>The column that says which type a row is, <c>null</c> outside of a hierarchy.</summary>
    internal AthenaColumn? Discriminator { get; }

    /// <summary>The columns of the properties of the type, those it inherits too.</summary>
    public IReadOnlyList<AthenaColumn> Columns { get; }

    /// <summary>
    /// The columns a row can have: those of the type, and for a type whose rows can be of subtypes (GQL-10) the columns of the
    /// subtypes too, each once.
    /// </summary>
    internal IReadOnlyList<AthenaColumn> RowColumns => _rowColumns ??= BuildRowColumns();

    private IReadOnlyList<AthenaColumn>? _rowColumns;

    // Two subtypes may share a column; it is read once, so both have to read it the same way.
    private IReadOnlyList<AthenaColumn> BuildRowColumns()
    {
        if (Hierarchy is not { IsPolymorphic: true })
        {
            return Columns;
        }

        var columns = new List<AthenaColumn>(Columns);
        var byName = Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var subtype in Hierarchy.Subtypes.Where(s => s.Type != Type))
        {
            foreach (var column in For(subtype.Type).Columns)
            {
                if (!byName.TryGetValue(column.Name, out var known))
                {
                    byName.Add(column.Name, column);
                    columns.Add(column);
                }
                else if (known.SelectSql != column.SelectSql
                    || known.Kind != column.Kind
                    || known.IsPartition != column.IsPartition
                    || known.Converter?.GetType() != column.Converter?.GetType()
                    || (column.Kind == AthenaColumnKind.Json && known.Property.PropertyType != column.Property.PropertyType))
                {
                    throw new InvalidOperationException(
                        $"The types of the hierarchy of `{Hierarchy.Root.Name}` read the column `{column.Name}` in different ways "
                        + $"(`{known.Property.ReflectedType?.Name}.{known.Property.Name}`, `{column.Property.ReflectedType?.Name}.{column.Property.Name}`): "
                        + "a row has one value of a column, give the properties the same mapping or name the columns apart.");
                }
            }
        }

        return columns;
    }

    /// <summary>
    /// The columns that identify a row: the properties with <see cref="AthenaKeyAttribute"/> in the order of
    /// <see cref="AthenaKeyAttribute.Order"/>, else <c>Id</c>; empty when the entity has neither.
    /// </summary>
    internal IReadOnlyList<AthenaColumn> Keys { get; }

    /// <summary>The column that identifies a row, when one column does: <c>null</c> for an entity without a key and for a composite key.</summary>
    internal AthenaColumn? Key => Keys.Count == 1 ? Keys[0] : null;

    private static IReadOnlyList<AthenaColumn> FindKeys(Type type, IReadOnlyList<AthenaColumn> columns)
    {
        var marked = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.IsDefined(typeof(AthenaKeyAttribute)))
            // A stable sort: the columns of one place stay in the order of the declaration.
            .OrderBy(p => p.GetCustomAttribute<AthenaKeyAttribute>()!.Order)
            .ToArray();

        if (marked.Length > 0)
        {
            return
            [
                .. marked.Select(property => columns.FirstOrDefault(c => c.Property == property)
                    ?? throw new InvalidOperationException(
                        $"`{type.Name}.{property.Name}` has [AthenaKey] but is not a column of the entity: it is ignored, read-only or a relation."))
            ];
        }

        return columns.FirstOrDefault(c => c.Property.Name == "Id") is { } id ? [id] : [];
    }

    private static IReadOnlyList<AthenaColumnRead> GetReads(Type type, AthenaColumn column, Dictionary<string, AthenaColumn> stored)
    {
        var expression = column.Property.GetCustomAttribute<AthenaExpressionAttribute>();

        if (expression is null || column.Encoding is not null)
        {
            return [];
        }

        try
        {
            // The columns it reads do not depend on the values of its arguments.
            return AthenaExpressionReads.Find(column.Expression ?? expression.Sql, stored.GetValueOrDefault);
        }
        catch (GraphQLException) when (!expression.InheritAccess)
        {
            // Nothing depends on what such a column reads but the way it is sorted by.
            return [];
        }
        catch (GraphQLException error)
        {
            throw new InvalidOperationException(
                $"The expression of `{type.Name}.{column.Property.Name}` is not a single SQL expression, so the columns "
                + $"it reads cannot be found: {error.Message} Correct it, or set "
                + $"{nameof(AthenaExpressionAttribute.InheritAccess)} = false when the value needs no protection of its columns.");
        }
    }

    public bool HasPartitions => RowColumns.Any(c => c.IsPartition);

    private readonly Dictionary<string, AthenaColumn> _stored = [];

    // The column is read as the type of the property, and a value that does not fit is NULL (SRC-15).
    private static string? TryCast(Type entity, PropertyInfo property, AthenaColumnAttribute? column, bool isPartition, Type valueType)
    {
        if (column is not { TryCast: true })
        {
            return column?.CastType is null
                ? null
                : throw new InvalidOperationException($"`{entity.Name}.{property.Name}` has a CastType but not TryCast = true.");
        }

        var name = $"`{entity.Name}.{property.Name}`";

        if (isPartition)
        {
            throw new InvalidOperationException($"{name} is a partition column: TryCast would keep the engine from pruning by it.");
        }

        if (property.IsDefined(typeof(AthenaExpressionAttribute)) || IsUnnested(property))
        {
            throw new InvalidOperationException($"{name} has TryCast and is computed: the expression is what decides its type.");
        }

        var type = AthenaCastTypes.For(valueType, column.CastType)
            ?? throw new InvalidOperationException(
                $"{name}: TryCast does not know the SQL type of {(Nullable.GetUnderlyingType(valueType) ?? valueType).Name}. Name it with CastType, for example CastType = \"decimal(10, 2)\".");

        var physical = PrestoSqlFormatter.QuoteIdentifier(AthenaColumnNames.For(entity, property, column.Name));

        return $"TRY_CAST({physical} AS {type})";
    }

    // The column holds another type than the property does (TYPE-05).
    private static IAthenaValueConverter? ConverterOf(Type entity, PropertyInfo property, bool isPartition)
    {
        var attribute = property.GetCustomAttribute<AthenaConverterAttribute>();
        var uuid = property.GetCustomAttribute<AthenaColumnAttribute>() is { Uuid: true };

        if (attribute is null && !uuid)
        {
            return null;
        }

        var name = $"`{entity.Name}.{property.Name}`";

        if (isPartition)
        {
            throw new InvalidOperationException(
                $"{name} is a partition column and has a converter or is a uuid: the engine prunes partitions by what they store, and the limits of a range are counted in what the property holds.");
        }

        if (uuid)
        {
            return attribute is not null
                ? throw new InvalidOperationException($"{name} is a uuid and has a converter: it is one or the other.")
                : (Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType) == typeof(Guid)
                    ? AthenaUuidConverter.Instance
                    : throw new InvalidOperationException($"{name} is a uuid, and the property is {property.PropertyType.Name}: it has to be a Guid.");
        }

        if (IsUnnested(property))
        {
            throw new InvalidOperationException(
                $"{name} is the {(property.IsDefined(typeof(AthenaOrdinalityAttribute)) ? "position" : "element")} of an unnested array and has a converter, which is not supported.");
        }

        return attribute!.Create(property);
    }

    private static AthenaArgumentAttribute[]? ArgumentsOf(Type type, PropertyInfo property)
    {
        var arguments = property.GetCustomAttributes<AthenaArgumentAttribute>().ToArray();

        if (arguments.Length == 0)
        {
            return null;
        }

        var template = property.GetCustomAttribute<AthenaExpressionAttribute>()?.Sql
            ?? throw new InvalidOperationException($"`{type.Name}.{property.Name}` has [AthenaArgument] but no [AthenaExpression]: the arguments belong to its expression.");

        if (property.PropertyType.IsValueType && Nullable.GetUnderlyingType(property.PropertyType) is null)
        {
            throw new InvalidOperationException(
                $"`{type.Name}.{property.Name}` has arguments, so it has no value where they were not given: make it nullable.");
        }

        var named = arguments.Select(a => a.Name).ToArray();
        var places = AthenaArgumentAttribute.Place().Matches(template).Select(m => m.Groups[1].Value).ToHashSet();

        if (named.Distinct().Count() != named.Length)
        {
            throw new InvalidOperationException($"`{type.Name}.{property.Name}` names an argument twice.");
        }

        if (places.Except(named).FirstOrDefault() is { } missing)
        {
            throw new InvalidOperationException($"The expression of `{type.Name}.{property.Name}` has the place `{{{missing}}}`, which no [AthenaArgument] declares.");
        }

        if (named.Except(places).FirstOrDefault() is { } unused)
        {
            throw new InvalidOperationException($"`{type.Name}.{property.Name}` declares the argument `{unused}`, which its expression does not use.");
        }

        return arguments;
    }

    // The places of the arguments hold NULL until a query fills them in: the column is a valid expression without them.
    private static string? Unfilled(PropertyInfo property, string? sql)
        => sql is not null && property.IsDefined(typeof(AthenaArgumentAttribute))
            ? AthenaArgumentAttribute.Place().Replace(sql, "NULL")
            : sql;

    /// <summary>
    /// The column with the values of its arguments in their places; what it reads of other columns is read again, because
    /// the expression is another text now.
    /// </summary>
    internal AthenaColumn Fill(AthenaColumn column, IReadOnlyDictionary<string, string> literals)
    {
        var sql = AthenaArgumentAttribute.Place().Replace(column.Template!, match => literals[match.Groups[1].Value]);

        // A column of a subtype reads the columns of that type.
        var stored = Hierarchy is not null && column.Property.ReflectedType is { } owner && owner != Type ? For(owner)._stored : _stored;

        return column with
        {
            Expression = sql,
            Reads = column.Reads.Count == 0 ? column.Reads : AthenaExpressionReads.Find(sql, stored.GetValueOrDefault)
        };
    }

    /// <summary>
    /// The array the rows are unnested by (<see cref="AthenaUnnestAttribute"/>), <c>null</c> for an entity whose rows are
    /// the rows of the table.
    /// </summary>
    internal AthenaUnnest? Unnest { get; }

    /// <summary>The property that holds the element of <see cref="Unnest"/>.</summary>
    internal AthenaColumn? ElementColumn => Unnest is null ? null : Columns.First(c => c.Property.IsDefined(typeof(AthenaUnnestAttribute)));

    /// <summary>The property that holds the position of the element in its array (SRC-23), <c>null</c> when the entity does not ask for it.</summary>
    internal AthenaColumn? OrdinalityColumn => Unnest is { Ordinality: true } ? Columns.First(c => c.Property.IsDefined(typeof(AthenaOrdinalityAttribute))) : null;

    // The element of an unnested array and its position are not columns of the table: the statement makes them.
    private static bool IsUnnested(PropertyInfo property)
        => property.IsDefined(typeof(AthenaUnnestAttribute)) || property.IsDefined(typeof(AthenaOrdinalityAttribute));

    private AthenaUnnest? FindUnnest(Type type, IReadOnlyList<AthenaColumn> columns)
    {
        var marked = columns.Where(c => c.Property.IsDefined(typeof(AthenaUnnestAttribute))).ToArray();
        var positions = columns.Where(c => c.Property.IsDefined(typeof(AthenaOrdinalityAttribute))).ToArray();

        if (marked.Length == 0)
        {
            return positions.Length == 0
                ? null
                : throw new InvalidOperationException(
                    $"`{type.Name}.{positions[0].Property.Name}` has [AthenaOrdinality], and the entity unnests no array: the position is the position of an element, so mark the element with [AthenaUnnest].");
        }

        if (marked.Length > 1)
        {
            throw new InvalidOperationException(
                $"`{type.Name}` unnests {marked.Length} arrays ({string.Join(", ", marked.Select(c => c.Property.Name))}): the rows would "
                + "multiply by the product of their lengths. An entity unnests one array.");
        }

        var element = marked[0];

        if (element.Property.IsDefined(typeof(AthenaExpressionAttribute)))
        {
            throw new InvalidOperationException(
                $"`{type.Name}.{element.Property.Name}` has [AthenaUnnest] and [AthenaExpression]: it is the element of the array, nothing else.");
        }

        // An element is a value or a row: an array inside of an array is not read.
        if (element.Kind == AthenaColumnKind.Binary
            || (element.Kind == AthenaColumnKind.Json && AthenaRelationAttribute.GetElementType(element.Property.PropertyType) is not null))
        {
            throw new InvalidOperationException(
                $"`{type.Name}.{element.Property.Name}` is the element of an array, and its type `{element.Property.PropertyType.Name}` is "
                + "neither a plain value nor a row.");
        }

        var attribute = element.Property.GetCustomAttribute<AthenaUnnestAttribute>()!;

        var array = PrestoSqlFormatter.QuoteIdentifier(attribute.Column);

        CheckPosition(type, element, positions);

        // The engine spreads the fields of a row over columns; wrapped in a row of its own, the element stays one value.
        return new AthenaUnnest(element.Kind == AthenaColumnKind.Json ? $"transform({array}, x -> ROW(x))" : array, attribute.KeepEmpty, positions.Length == 1);
    }

    // The position is one number that the statement makes: nothing else may be said of the property (SRC-23).
    private static void CheckPosition(Type type, AthenaColumn element, AthenaColumn[] positions)
    {
        if (positions.Length > 1)
        {
            throw new InvalidOperationException(
                $"`{type.Name}` has {positions.Length} properties with [AthenaOrdinality] ({string.Join(", ", positions.Select(c => c.Property.Name))}): "
                + "an entity unnests one array and has one position.");
        }

        if (positions is not [{ } position])
        {
            return;
        }

        var name = $"`{type.Name}.{position.Property.Name}`";

        if (position.Property == element.Property)
        {
            throw new InvalidOperationException($"{name} has [AthenaUnnest] and [AthenaOrdinality]: it is the element or its position, not both.");
        }

        if ((Nullable.GetUnderlyingType(position.Property.PropertyType) ?? position.Property.PropertyType) != typeof(long))
        {
            throw new InvalidOperationException(
                $"{name} is the position of an element, and its type `{position.Property.PropertyType.Name}` is not `long` or `long?`: the engine counts in bigint.");
        }

        if (position.Property.IsDefined(typeof(AthenaExpressionAttribute)) || position.IsPartition)
        {
            throw new InvalidOperationException($"{name} has [AthenaOrdinality] and an expression or a partition: it is the position of the element, nothing else.");
        }
    }

    /// <summary>The type stands for a <c>row</c> whose fields have no names.</summary>
    public bool IsPositional { get; }

    /// <summary>
    /// The expression of the field <paramref name="column"/> of the row <paramref name="row"/>:
    /// <c>row."name"</c>, or <c>row[2]</c> when the fields have no names.
    /// </summary>
    public string FieldSql(string row, AthenaColumn column)
        => IsPositional ? $"{row}[{Columns.ToList().IndexOf(column) + 1}]" : $"{row}.{column.Sql}";

    public static AthenaEntityMap For<T>() => For(typeof(T));

    public static AthenaEntityMap For(Type type) => s_maps.GetOrAdd(type, static t => new AthenaEntityMap(t));

    public AthenaColumn? FindByMember(MemberInfo? member)
        => member is null ? null : FindByProperty(member.Name, member.ReflectedType);

    /// <summary>
    /// The column of the property <paramref name="property"/> of <paramref name="owner"/>. For a property of a subtype of the
    /// type (GQL-10) it is the column of the rows that goes by the name of its column.
    /// </summary>
    internal AthenaColumn? FindByProperty(string property, Type? owner)
    {
        if (Hierarchy is not null && owner is not null && owner != Type && Type.IsAssignableFrom(owner))
        {
            return For(owner)._byProperty.GetValueOrDefault(property) is { } own ? FindByColumn(own.Name) : null;
        }

        return _byProperty.GetValueOrDefault(property);
    }

    /// <summary>
    /// Returns the column of the property that <paramref name="property"/> selects: <c>x => x.Zone</c>.
    /// </summary>
    public AthenaColumn GetColumn(LambdaExpression property)
    {
        var body = property.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert
            ? convert.Operand
            : property.Body;

        return FindByMember((body as MemberExpression)?.Member)
            ?? throw new ArgumentException($"`{property}` does not select a mapped property.", nameof(property));
    }

    /// <summary>
    /// Returns the columns of the properties that <paramref name="properties"/> selects: one property (<c>x => x.Zone</c>)
    /// or several, as an anonymous object (<c>x => new { x.Zone, x.Id }</c>) or an array (<c>x => new object[] { x.Zone, x.Id }</c>).
    /// </summary>
    /// <exception cref="ArgumentException">A selected member is not a mapped property, none is selected, or a property is there twice.</exception>
    public IReadOnlyList<AthenaColumn> GetColumns(LambdaExpression properties)
    {
        var body = properties.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : properties.Body;
        IReadOnlyList<Expression> parts = body switch
        {
            NewExpression created => created.Arguments,
            NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array => array.Expressions,
            _ => [body]
        };

        if (parts.Count == 0)
        {
            throw new ArgumentException($"`{properties}` selects no property.", nameof(properties));
        }

        var columns = parts
            .Select(part => GetColumn(Expression.Lambda(part, properties.Parameters)))
            .ToArray();

        if (columns.GroupBy(c => c.Name).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            throw new ArgumentException($"`{properties}` selects `{twice.Key}` twice.", nameof(properties));
        }

        return columns;
    }

    public AthenaColumn? FindByColumn(string name)
        => _byColumn.TryGetValue(name, out var column)
            ? column
            : Hierarchy is { IsPolymorphic: true }
                ? RowColumns.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                : null;
}

public sealed record AthenaColumn(PropertyInfo Property, string Name, bool IsPartition, AthenaColumnKind Kind)
{
    /// <summary>Every query has to restrict this partition column.</summary>
    public bool IsRequiredPartition { get; init; }

    /// <summary>Every query has to restrict this partition column with an equality or a list.</summary>
    public bool IsEqualityPartition { get; init; }

    /// <summary>How an Iceberg table derives its partition from this column.</summary>
    public AthenaPartitionTransform PartitionTransform { get; init; }

    /// <summary>The partition is a hash bucket of this column: only equalities restrict it.</summary>
    public bool IsBucketPartition => PartitionTransform == AthenaPartitionTransform.Bucket;

    /// <summary>A range restricts this partition column only when it has both ends.</summary>
    public bool IsBoundedPartition { get; init; }

    /// <summary>The widest range that restricts this partition column, see <see cref="AthenaPartitionAttribute.MaxRange"/>.</summary>
    public double? MaxPartitionRange { get; init; }

    /// <summary>The bytes a query scans for one value of this partition column, see <see cref="AthenaPartitionAttribute.ScanEstimatePerValue"/>.</summary>
    public long? PartitionScanEstimate { get; init; }

    /// <summary>Turns the value the column holds into the value of the property and back (TYPE-05), <c>null</c> for a column that holds the type of its property.</summary>
    internal IAthenaValueConverter? Converter { get; init; }

    /// <summary>A converter that changes the value, not only the way it is written (a uuid does not).</summary>
    internal bool IsConverted => Converter is not null and not AthenaUuidConverter;

    /// <summary>The type the column holds: the type of the property, or what its converter stores.</summary>
    internal Type StoredType => Converter?.StoredType ?? Property.PropertyType;

    /// <summary>The value of the column for <paramref name="model"/>, a value of the property: what the engine is asked to compare the column with.</summary>
    internal object? ToStored(object? model)
    {
        if (Converter is not { } converter || model is null)
        {
            return model;
        }

        // Hot Chocolate hands over a DateTimeOffset for the scalars of dates and moments.
        model = model switch
        {
            DateTimeOffset moment when converter.ModelType == typeof(DateOnly) => DateOnly.FromDateTime(moment.UtcDateTime),
            DateTimeOffset moment when converter.ModelType == typeof(DateTime) => moment.UtcDateTime,
            DateTime moment when converter.ModelType == typeof(DateTimeOffset) => new DateTimeOffset(moment),
            _ => model
        };

        return converter.ModelType.IsInstanceOfType(model)
            ? converter.ToStored(model)
            : throw AthenaException.Create($"`{Property.Name}` is compared with {model.GetType().Name}, and the property is {converter.ModelType.Name}.");
    }

    /// <summary>The column may contain <c>NULL</c>. Reference types without annotations count as nullable.</summary>
    public bool IsNullable { get; init; }

    /// <summary>Overrides <see cref="AthenaOptions.NullHandling"/>.</summary>
    public AthenaNullHandling? NullHandling { get; init; }

    /// <summary>Overrides <see cref="AthenaOptions.InvalidValueHandling"/>.</summary>
    public AthenaInvalidValueHandling? InvalidValueHandling { get; init; }

    /// <summary>Overrides <see cref="AthenaOptions.NonFiniteNumberHandling"/>.</summary>
    public AthenaNonFiniteHandling? NonFiniteNumberHandling { get; init; }

    /// <summary>The SQL expression the value is computed with, <c>null</c> for a plain column.</summary>
    public string? Expression { get; init; }

    /// <summary>The arguments of the expression (SRC-14), <c>null</c> for a column without any.</summary>
    internal IReadOnlyList<AthenaArgumentAttribute>? Arguments { get; init; }

    /// <summary>The expression with the places of its arguments, <see cref="Expression"/> has <c>NULL</c> in them.</summary>
    internal string? Template { get; init; }

    /// <summary>
    /// The partition holds the date of this column in another form; <see cref="Expression"/> turns it into the date.
    /// </summary>
    internal AthenaPartitionEncoding? Encoding { get; init; }

    /// <summary><c>column = value</c>, written against the stored form of a partition when it has one.</summary>
    internal string EqualsSql(object value) => Encoding?.Compare("=", value) ?? PrestoSqlFormatter.FormatEquals(Sql, value);

    /// <summary><c>column IN (values)</c>, written against the stored form of a partition when it has one.</summary>
    internal string InSql(IReadOnlyCollection<object?> values) => Encoding?.In(values) ?? PrestoSqlFormatter.FormatIn(Sql, values);

    /// <summary>
    /// The current user sees the column masked (<see cref="AthenaColumnMask"/>): <see cref="Expression"/> is
    /// the masked value, and every use of the column works with it.
    /// </summary>
    public bool IsMasked { get; init; }

    /// <summary>Where the expression of a computed column reads the columns of the table.</summary>
    internal IReadOnlyList<AthenaColumnRead> Reads { get; init; } = [];

    /// <summary>The computed column is as protected as the columns it reads, see <see cref="AthenaExpressionAttribute.InheritAccess"/>.</summary>
    internal bool InheritsAccess { get; init; }

    /// <summary>The reads whose permissions and masks the column takes over.</summary>
    internal IReadOnlyList<AthenaColumnRead> ProtectedReads => InheritsAccess ? Reads : [];

    /// <summary>
    /// The computed column reads masked columns, and <see cref="Expression"/> reads their masked values.
    /// <c>null</c> when it reads none, or when the column has a mask of its own on top.
    /// </summary>
    internal AthenaMaskedReads? MaskedReads { get; init; }

    /// <summary>The quoted name of the column in the result.</summary>
    public string Alias { get; } = PrestoSqlFormatter.QuoteIdentifier(Name);

    /// <summary>The column is <c>char(n)</c>, or a collection of such values.</summary>
    public bool IsFixedLength { get; init; }

    /// <summary>The column is a field of a row that another column of the entity holds (MIX-01, MIX-02), not a column of the table.</summary>
    internal AthenaRowField? RowField { get; init; }

    /// <summary>The expression to compare and sort by.</summary>
    public string Sql => Expression is null ? Alias : $"({Expression})";

    /// <summary>
    /// The expression whose value is returned or matched against a pattern: without the padding of <c>char(n)</c>.
    /// </summary>
    public string ValueSql => IsFixedLength && Kind == AthenaColumnKind.Scalar ? $"rtrim({Sql})" : Sql;

    /// <summary>The select item. Complex values are read as JSON, their textual form cannot be parsed reliably.</summary>
    public string SelectSql => SelectSqlOf(null);

    /// <summary>The select item that reads only the fields of the rows that <paramref name="selection"/> names (TYPE-03).</summary>
    internal string SelectSqlOf(AthenaNestedSelection? selection)
    {
        var value = Expression ?? Alias;

        if (IsMasked && MaskedReads is null)
        {
            // The mask is the whole value: there is nothing left to convert to JSON or to trim.
            return $"{value} AS {Alias}";
        }

        if (Kind == AthenaColumnKind.Json)
        {
            return $"{AthenaJsonProjection.Build(Property.PropertyType, value, Sql, IsFixedLength, selection)} AS {Alias}";
        }

        if (IsFixedLength)
        {
            return $"{ValueSql} AS {Alias}";
        }

        return Expression is null ? Alias : $"{value} AS {Alias}";
    }
}

public enum AthenaColumnKind
{
    /// <summary>A value that is converted from its textual form.</summary>
    Scalar,

    /// <summary><c>varbinary</c>, printed by Athena as space separated hex bytes.</summary>
    Binary,

    /// <summary><c>array</c>, <c>map</c>, <c>row</c> or <c>json</c>.</summary>
    Json
}
