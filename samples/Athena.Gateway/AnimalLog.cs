using HotChocolate.Data.Athena;

namespace Athena.Gateway;

public class AnimalLog
{
    public string Id { get; set; } = string.Empty;

    public string Species { get; set; } = string.Empty;

    public string Zone { get; set; } = string.Empty;

    public int Age { get; set; }

    [AthenaColumn("logged_at")]
    public DateTimeOffset? LoggedAt { get; set; }
}
