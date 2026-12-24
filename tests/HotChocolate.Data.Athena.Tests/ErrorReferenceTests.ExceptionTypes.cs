namespace HotChocolate.Data.Athena.Tests;

// DX-02: the groups and the retry column of the reference are those of the exception types, and they cannot drift apart.
public partial class ErrorReferenceTests
{
    private static readonly Dictionary<string, AthenaErrorGroup> s_groupsOfNames = new(StringComparer.Ordinal)
    {
        ["відмова політики"] = AthenaErrorGroup.Policy,
        ["запит клієнта"] = AthenaErrorGroup.Request,
        ["помилка сервера"] = AthenaErrorGroup.Server,
        ["межа вартості"] = AthenaErrorGroup.Limit,
        ["збій Athena"] = AthenaErrorGroup.AthenaFailure,
        ["дані"] = AthenaErrorGroup.Data,
        ["ресурс шлюзу"] = AthenaErrorGroup.Gateway,
        ["аудит"] = AthenaErrorGroup.Audit
    };

    [Fact]
    public void Every_group_of_the_reference_has_a_value_of_AthenaErrorGroup()
    {
        Assert.Equal(s_groups.Order(StringComparer.Ordinal), s_groupsOfNames.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(
            Enum.GetValues<AthenaErrorGroup>().Where(group => group != AthenaErrorGroup.None).Order(),
            s_groupsOfNames.Values.Order());
    }

    [Fact]
    public void The_group_of_a_row_is_the_group_AthenaErrorCodes_gives_its_code()
    {
        foreach (var row in Rows())
        {
            Assert.True(
                s_groupsOfNames[row.Group] == AthenaErrorCodes.GroupOf(row.Code),
                $"{row.Code} is in the group \"{row.Group}\" of the reference, AthenaErrorCodes.GroupOf says {AthenaErrorCodes.GroupOf(row.Code)}.");
        }
    }

    [Fact]
    public void The_column_Retry_of_a_row_is_what_IsTransient_says()
    {
        foreach (var row in Rows())
        {
            var error = ErrorBuilder.New().SetMessage("A message.").SetCode(row.Code).Build();
            var transient = AthenaException.Create(error).IsTransient;

            // Whether Athena's own failure may be repeated is up to Athena: "за `retryable`".
            if (row.Code == AthenaErrorCodes.QueryFailed)
            {
                Assert.StartsWith("за", row.Retry, StringComparison.Ordinal);
                Assert.False(transient);
                Assert.True(
                    AthenaException.Create(ErrorBuilder.New().SetMessage("m").SetCode(row.Code).SetExtension("retryable", true).Build()).IsTransient);

                continue;
            }

            Assert.True(
                transient == !row.Retry.StartsWith("ні", StringComparison.Ordinal),
                $"The column \"Повторити\" of {row.Code} says \"{row.Retry}\", IsTransient says {transient}.");
        }
    }
}
