namespace ITDesk.Core.Tests;

public class RemoteIdTests
{
    [Theory]
    [InlineData(ConnectionType.TeamViewer, "123 456 789", "123456789")]
    [InlineData(ConnectionType.TeamViewer, "1234567890", "1234567890")]
    [InlineData(ConnectionType.TeamViewer, "abc@ad", null)]
    [InlineData(ConnectionType.TeamViewer, "12", null)]
    [InlineData(ConnectionType.AnyDesk, "987 654 321", "987654321")]
    [InlineData(ConnectionType.AnyDesk, "Empfang@ad", "empfang@ad")]
    [InlineData(ConnectionType.AnyDesk, "-x@ad; rm", null)]
    [InlineData(ConnectionType.AnyDesk, "@ad", null)]
    public void Normalizes_and_validates(ConnectionType type, string input, string? expected) =>
        Assert.Equal(expected, RemoteId.Normalize(type, input));

    [Fact]
    public void Displays_in_groups_of_three() => Assert.Equal("123 456 789 0", RemoteId.Display("1234567890"));
}
