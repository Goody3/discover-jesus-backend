using System.Text;

namespace DiscoverJesus.Api.Models;

public sealed class RegisteredAccountProfile
{
    private string mobile = "";

    public Guid AccountId { get; init; }
    public required string Name { get; set; }
    public required string Email { get; set; }
    public required string Mobile
    {
        get => mobile;
        set
        {
            var lookupKey = RegistrationMobile.LookupKey(value);
            mobile = value;
            NormalizedMobile = lookupKey;
        }
    }

    public byte[] NormalizedMobile { get; private set; } = [];
    public DateTimeOffset? EmailVerifiedAt { get; set; }
    public DateTimeOffset? MobileVerifiedAt { get; set; }
}

internal static class RegistrationMobile
{
    internal static byte[] LookupKey(string mobile) => Encoding.Unicode.GetBytes(Normalize(mobile));

    internal static string Normalize(string mobile)
    {
        if (string.IsNullOrWhiteSpace(mobile))
        {
            throw new ArgumentException("A mobile number is required.", nameof(RegisteredAccountProfile.Mobile));
        }

        var normalized = string.Concat(mobile.Trim().Where(character => character is not (' ' or '(' or ')' or '-' or '.')));
        if (normalized.Length == 0)
        {
            throw new ArgumentException("A mobile number is required.", nameof(RegisteredAccountProfile.Mobile));
        }

        return normalized;
    }
}
