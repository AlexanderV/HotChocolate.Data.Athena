namespace HotChocolate.Data.Athena;

/// <summary>
/// The group of an error code, the same as the column "Група" of the table in the error reference (<c>doc/errors.md</c>).
/// <see cref="AthenaErrorCodes.GroupOf(string?)"/> gives the group of a code, <see cref="AthenaException.Group"/> the one of an exception.
/// </summary>
public enum AthenaErrorGroup
{
    /// <summary>No code, or a code this library does not give.</summary>
    None = 0,

    /// <summary>The gateway did not let the request go to Athena because of a rule of the server (rights, limits of arguments, operators, partitions).</summary>
    Policy,

    /// <summary>The request or the descriptor of the client cannot be answered: a cursor, a sort or a job that does not fit.</summary>
    Request,

    /// <summary>The server's own text or declaration is wrong: the SQL of a source, a named query.</summary>
    Server,

    /// <summary>A limit of cost was reached: a budget, a quota, a timeout, the size of a query or of a result.</summary>
    Limit,

    /// <summary>Athena, or the way to it, failed: throttling, a failed query, a rejected call, an open circuit.</summary>
    AthenaFailure,

    /// <summary>A value of the table cannot be read as the type of the property.</summary>
    Data,

    /// <summary>A resource of the gateway is used up: the queue.</summary>
    Gateway,

    /// <summary>The audit of the query could not be written.</summary>
    Audit
}
