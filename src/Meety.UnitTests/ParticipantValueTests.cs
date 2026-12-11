using Meety.Server.Conferences;

namespace Meety.UnitTests;

public sealed class ParticipantValueTests
{
    [Theory]
    [InlineData("caller")]
    [InlineData("7f2c1a9e-user:42")]
    [InlineData("Åsa 👩‍💻")]
    public void Text_IsAccepted(string value) => Assert.True(ParticipantValue.IsValid(value));

    [Fact]
    public void Length_IsOneTo128()
    {
        Assert.True(ParticipantValue.IsValid(new string('x', ParticipantValue.MaxLength)));
        Assert.False(ParticipantValue.IsValid(new string('x', ParticipantValue.MaxLength + 1)));
        Assert.False(ParticipantValue.IsValid(string.Empty));
        Assert.False(ParticipantValue.IsValid("  "));
    }

    [Fact]
    public void ControlCharactersAndBrokenUnicode_AreRefused()
    {
        Assert.False(ParticipantValue.IsValid("a\nb"));
        Assert.False(ParticipantValue.IsValid("a\0"));
        Assert.False(ParticipantValue.IsValid("a\uD800")); // would become the same bytes as any other broken text
    }
}
