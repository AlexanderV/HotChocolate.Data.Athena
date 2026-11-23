namespace HotChocolate.Data.Athena;

/// <summary>
/// What happens to a <c>take</c> above <see cref="AthenaOptions.MaxLimit"/> or a <c>skip</c> above
/// <see cref="AthenaOptions.MaxOffset"/>.
/// </summary>
public enum AthenaLimitHandling
{
    /// <summary>The value is lowered to the limit and the query runs.</summary>
    Clamp,

    /// <summary>
    /// The query is refused before it starts: <see cref="AthenaErrorCodes.LimitTooLarge"/> for <c>take</c>,
    /// <see cref="AthenaErrorCodes.OffsetTooLarge"/> for <c>skip</c>.
    /// </summary>
    Refuse
}
