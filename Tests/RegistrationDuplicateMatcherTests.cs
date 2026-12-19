using DiscoverJesus.Api.Services;
using Xunit;

namespace DiscoverJesus.Api.Tests;

public sealed class RegistrationDuplicateMatcherTests
{
    private static readonly RegistrationDetails Original = new("Alex Example", "alex@example.com", "+1 555 0100");

    [Fact]
    public void MatchesIgnoringCaseWhitespaceAndPhoneFormatting()
    {
        var other = new RegistrationDetails("  ALEX EXAMPLE  ", " ALEX@EXAMPLE.COM ", "+1 (555) 01-00.");

        Assert.True(RegistrationDuplicateMatcher.Matches(Original, other));
    }

    [Theory]
    [InlineData("Different Name", "alex@example.com", "+1 555 0100")]
    [InlineData("Alex Example", "different@example.com", "+1 555 0100")]
    [InlineData("Alex Example", "alex@example.com", "+1 555 0101")]
    [InlineData("Alex Example", "alex@example.com", "555 0100")]
    public void DoesNotMatchWhenAnyDetailDiffers(string name, string email, string mobile)
    {
        Assert.False(RegistrationDuplicateMatcher.Matches(Original, new RegistrationDetails(name, email, mobile)));
    }

    [Theory]
    [InlineData("", "alex@example.com", "+1 555 0100")]
    [InlineData("Alex Example", "  ", "+1 555 0100")]
    [InlineData("Alex Example", "alex@example.com", "( - . )")]
    public void RejectsMissingDetails(string name, string email, string mobile)
    {
        Assert.Throws<ArgumentException>(() =>
            RegistrationDuplicateMatcher.Matches(Original, new RegistrationDetails(name, email, mobile)));
    }
}
