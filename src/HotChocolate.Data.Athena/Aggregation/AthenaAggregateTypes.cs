using System.Reflection;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Turns a field into an aggregation over <typeparamref name="T"/> that the client shapes with the
/// arguments <c>where</c>, <c>groupBy</c>, <c>having</c>, <c>order</c>, <c>grouping</c>, <c>skip</c> and <c>take</c>.
/// The resolver returns <c>context.AthenaAggregation&lt;T&gt;(table).ExecuteAsync()</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property)]
public sealed class UseAthenaAggregationAttribute<T> : ObjectFieldDescriptorAttribute where T : class, new()
{
    protected override void OnConfigure(
        IDescriptorContext context,
        IObjectFieldDescriptor descriptor,
        MemberInfo? member)
    {
        descriptor
            .Type<NonNullType<ListType<NonNullType<AthenaAggregateType<T>>>>>()
            .Argument("groupBy", a => a.Type<ListType<NonNullType<AthenaFieldEnumType<T>>>>())
            .Argument("having", a => a.Type<ListType<NonNullType<AthenaAggregateConditionInputType<T>>>>())
            .Argument("order", a => a.Type<ListType<NonNullType<AthenaAggregateOrderInputType<T>>>>())
            .Argument("grouping", a => a.Type<EnumType<AthenaGroupingMode>>())
            .Argument("skip", a => a.Type<IntType>())
            .Argument("take", a => a.Type<IntType>())
            .UseFiltering<T>();
    }
}

/// <summary>The scalar columns of <typeparamref name="T"/>, e.g. <c>OrderField</c>.</summary>
public sealed class AthenaFieldEnumType<T> : EnumType
{
    protected override void Configure(IEnumTypeDescriptor descriptor)
    {
        descriptor.Name($"{typeof(T).Name}Field");

        foreach (var column in AthenaAggregateSchema.Columns(typeof(T)))
        {
            descriptor.Value(column.Property.Name).Name(AthenaAggregateSchema.EnumName(column));
        }
    }
}

/// <summary>A group of the aggregation, e.g. <c>OrderAggregate</c>.</summary>
public sealed class AthenaAggregateType<T> : ObjectType
{
    protected override void Configure(IObjectTypeDescriptor descriptor)
    {
        descriptor.Name($"{typeof(T).Name}Aggregate");

        descriptor.Field("keys")
            .Description("The values of the `groupBy` fields, other fields are null.")
            .Type<NonNullType<AthenaAggregateKeysType<T>>>()
            .Resolve(context => context.Parent<AthenaAggregateRow>());

        descriptor.Field("count")
            .Description("The number of rows in the group.")
            .Type<LongType>()
            .Resolve(context => context.Parent<AthenaAggregateRow>().GetValue("count", typeof(long)));

        Add<AthenaFunctions.CountDistinct>(descriptor, "countDistinct");
        Add<AthenaFunctions.ApproxDistinct>(descriptor, "approxDistinct");
        Add<AthenaFunctions.Sum>(descriptor, "sum");
        Add<AthenaFunctions.Avg>(descriptor, "avg");
        Add<AthenaFunctions.Min>(descriptor, "min");
        Add<AthenaFunctions.Max>(descriptor, "max");
    }

    private static void Add<TFunction>(IObjectTypeDescriptor descriptor, string name)
        where TFunction : IAthenaFunction
    {
        // An entity without numeric columns has neither sum nor avg.
        if (!AthenaAggregateSchema.Columns(typeof(T)).Any(c => AthenaAggregateSchema.Supports(TFunction.Function, c)))
        {
            return;
        }

        descriptor.Field(name)
            .Type<NonNullType<AthenaAggregateFieldsType<T, TFunction>>>()
            .Resolve(context => context.Parent<AthenaAggregateRow>());
    }
}

/// <summary>The group keys, e.g. <c>OrderAggregateKeys</c>.</summary>
public sealed class AthenaAggregateKeysType<T> : ObjectType
{
    protected override void Configure(IObjectTypeDescriptor descriptor)
    {
        descriptor.Name($"{typeof(T).Name}AggregateKeys");

        foreach (var column in AthenaAggregateSchema.Columns(typeof(T)))
        {
            var alias = AthenaAggregateSchema.KeyAlias(column);
            var type = AthenaAggregateSchema.KeyType(column);

            descriptor.Field(AthenaAggregateSchema.FieldName(column))
                .Type(type)
                .Resolve(context => context.Parent<AthenaAggregateRow>().GetValue(alias, type));
        }
    }
}

/// <summary>The values of one function per column, e.g. <c>OrderSumFields</c>.</summary>
public sealed class AthenaAggregateFieldsType<T, TFunction> : ObjectType where TFunction : IAthenaFunction
{
    protected override void Configure(IObjectTypeDescriptor descriptor)
    {
        var function = TFunction.Function;

        descriptor.Name($"{typeof(T).Name}{function}Fields");

        foreach (var column in AthenaAggregateSchema.Columns(typeof(T)))
        {
            if (!AthenaAggregateSchema.Supports(function, column))
            {
                continue;
            }

            var alias = AthenaAggregateSchema.Alias(function, column);
            var type = AthenaAggregateSchema.ResultType(function, column);

            descriptor.Field(AthenaAggregateSchema.FieldName(column))
                .Type(type)
                .Resolve(context => context.Parent<AthenaAggregateRow>().GetValue(alias, type));
        }
    }
}

/// <summary>An item of <c>having</c>, e.g. <c>OrderAggregateConditionInput</c>.</summary>
public sealed class AthenaAggregateConditionInputType<T> : InputObjectType<AthenaAggregateCondition>
{
    protected override void Configure(IInputObjectTypeDescriptor<AthenaAggregateCondition> descriptor)
    {
        descriptor.Name($"{typeof(T).Name}AggregateConditionInput");
        descriptor.Field(c => c.Field).Type<AthenaFieldEnumType<T>>();
    }
}

/// <summary>An item of <c>order</c>, e.g. <c>OrderAggregateOrderInput</c>.</summary>
public sealed class AthenaAggregateOrderInputType<T> : InputObjectType<AthenaAggregateOrder>
{
    protected override void Configure(IInputObjectTypeDescriptor<AthenaAggregateOrder> descriptor)
    {
        descriptor.Name($"{typeof(T).Name}AggregateOrderInput");
        descriptor.Field(o => o.Key).Type<AthenaFieldEnumType<T>>();
        descriptor.Field(o => o.Field).Type<AthenaFieldEnumType<T>>();
        descriptor.Field(o => o.Direction).DefaultValue(AthenaSortDirection.Asc);
    }
}

/// <summary>Selects the function of an <see cref="AthenaAggregateFieldsType{T,TFunction}"/>.</summary>
public interface IAthenaFunction
{
    static abstract AthenaAggregateFunction Function { get; }
}

public static class AthenaFunctions
{
    public sealed class CountDistinct : IAthenaFunction
    {
        public static AthenaAggregateFunction Function => AthenaAggregateFunction.CountDistinct;
    }

    public sealed class ApproxDistinct : IAthenaFunction
    {
        public static AthenaAggregateFunction Function => AthenaAggregateFunction.ApproxDistinct;
    }

    public sealed class Sum : IAthenaFunction
    {
        public static AthenaAggregateFunction Function => AthenaAggregateFunction.Sum;
    }

    public sealed class Avg : IAthenaFunction
    {
        public static AthenaAggregateFunction Function => AthenaAggregateFunction.Avg;
    }

    public sealed class Min : IAthenaFunction
    {
        public static AthenaAggregateFunction Function => AthenaAggregateFunction.Min;
    }

    public sealed class Max : IAthenaFunction
    {
        public static AthenaAggregateFunction Function => AthenaAggregateFunction.Max;
    }
}
