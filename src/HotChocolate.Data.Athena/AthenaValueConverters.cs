using System.Globalization;
using System.Reflection;
using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Turns the value a column stores into the value of the property and back (TYPE-05): a column that holds epoch
/// milliseconds is read as a <see cref="DateTimeOffset"/>, and a <see cref="DateTimeOffset"/> in a filter is
/// compared as the number the column holds. The converter is named by <see cref="AthenaConverterAttribute"/>.
/// </summary>
/// <remarks>
/// One instance serves every query, so it must not keep state. It is never called for <c>NULL</c>.
/// </remarks>
/// <typeparam name="TModel">The type of the property.</typeparam>
/// <typeparam name="TStored">The type of the column: a number, text, <see cref="bool"/>, a date or a moment, or an enum.</typeparam>
public abstract class AthenaValueConverter<TModel, TStored> : IAthenaValueConverter
    where TModel : notnull
    where TStored : notnull
{
    /// <summary>The value of the property for the value of the column.</summary>
    public abstract TModel FromStored(TStored stored);

    /// <summary>The value of the column for the value of the property: what a filter compares the column with.</summary>
    public abstract TStored ToStored(TModel model);

    Type IAthenaValueConverter.ModelType => typeof(TModel);

    Type IAthenaValueConverter.StoredType => typeof(TStored);

    object IAthenaValueConverter.FromStored(object stored) => FromStored((TStored)stored);

    object IAthenaValueConverter.ToStored(object model) => ToStored((TModel)model);
}

/// <summary>The converter without its types, the way the library calls it.</summary>
internal interface IAthenaValueConverter
{
    Type ModelType { get; }

    Type StoredType { get; }

    object FromStored(object stored);

    object ToStored(object model);
}

/// <summary>
/// Reads the column of the property through a converter (TYPE-05): <c>[AthenaConverter(typeof(AthenaEpochMillisecondsConverter))]</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaConverterAttribute(Type converter) : Attribute
{
    /// <summary>A class derived from <see cref="AthenaValueConverter{TModel, TStored}"/> with a constructor without parameters.</summary>
    public Type Converter { get; } = converter;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, IAthenaValueConverter> s_instances = new();

    internal IAthenaValueConverter Create(PropertyInfo property)
    {
        var owner = $"{property.DeclaringType?.Name}.{property.Name}";
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

        if (!typeof(IAthenaValueConverter).IsAssignableFrom(Converter) || Converter.IsAbstract || Converter.GetConstructor(Type.EmptyTypes) is null)
        {
            throw new InvalidOperationException(
                $"The converter of `{owner}` is `{Converter.Name}`: it has to be a class derived from {nameof(AthenaValueConverter<int, int>)}<TModel, TStored> that is not abstract and has a constructor without parameters.");
        }

        var converter = s_instances.GetOrAdd(Converter, static t => (IAthenaValueConverter)Activator.CreateInstance(t)!);

        if (converter.ModelType != type)
        {
            throw new InvalidOperationException(
                $"The converter of `{owner}` is `{Converter.Name}`, which converts {converter.ModelType.Name}, but the property is {type.Name}.");
        }

        if (AthenaRowMapper.GetKind(converter.StoredType) != AthenaColumnKind.Scalar)
        {
            throw new InvalidOperationException(
                $"The converter of `{owner}` stores {converter.StoredType.Name}: only a number, text, bool, date, moment or enum can be the value of a column.");
        }

        return converter;
    }
}

/// <summary>The value of a <c>uuid</c> column, which a literal of its own stands for.</summary>
internal readonly record struct AthenaUuidLiteral(Guid Value);

/// <summary>A column of the type <c>uuid</c> (<see cref="AthenaColumnAttribute.Uuid"/>): read as a guid, compared with a <c>UUID '...'</c> literal.</summary>
internal sealed class AthenaUuidConverter : IAthenaValueConverter
{
    public static AthenaUuidConverter Instance { get; } = new();

    public Type ModelType => typeof(Guid);

    public Type StoredType => typeof(Guid);

    public object FromStored(object stored) => stored;

    public object ToStored(object model) => new AthenaUuidLiteral((Guid)model);
}

/// <summary>A column of epoch milliseconds (<c>bigint</c>) as a <see cref="DateTimeOffset"/> (UTC).</summary>
public sealed class AthenaEpochMillisecondsConverter : AthenaValueConverter<DateTimeOffset, long>
{
    public override DateTimeOffset FromStored(long stored) => DateTimeOffset.FromUnixTimeMilliseconds(stored);

    public override long ToStored(DateTimeOffset model) => model.ToUnixTimeMilliseconds();
}

/// <summary>A column of epoch seconds (<c>bigint</c>) as a <see cref="DateTimeOffset"/> (UTC).</summary>
public sealed class AthenaEpochSecondsConverter : AthenaValueConverter<DateTimeOffset, long>
{
    public override DateTimeOffset FromStored(long stored) => DateTimeOffset.FromUnixTimeSeconds(stored);

    public override long ToStored(DateTimeOffset model) => model.ToUnixTimeSeconds();
}

/// <summary>A column of text <c>'Y'</c> and <c>'N'</c> as a <see cref="bool"/>.</summary>
public sealed class AthenaYesNoConverter : AthenaValueConverter<bool, string>
{
    public override bool FromStored(string stored)
        => stored switch
        {
            "Y" or "y" => true,
            "N" or "n" => false,
            _ => throw new FormatException("The value is neither Y nor N.")
        };

    public override string ToStored(bool model) => model ? "Y" : "N";
}

/// <summary>
/// A column of dates written as text (<c>varchar</c>) as a <see cref="DateOnly"/>; the text is <c>yyyy-MM-dd</c>.
/// Derive from it to read another form: <c>protected override string Format =&gt; "dd.MM.yyyy";</c>.
/// </summary>
/// <remarks>
/// The engine compares the text, not the date: <c>gt</c> and <c>lt</c> follow the date only when the text sorts as the date does.
/// </remarks>
public class AthenaDateTextConverter : AthenaValueConverter<DateOnly, string>
{
    /// <summary>The form of the text, as the custom format of <see cref="DateOnly"/>.</summary>
    protected virtual string Format => "yyyy-MM-dd";

    public override DateOnly FromStored(string stored) => DateOnly.ParseExact(stored, Format, CultureInfo.InvariantCulture);

    public override string ToStored(DateOnly model) => model.ToString(Format, CultureInfo.InvariantCulture);
}
