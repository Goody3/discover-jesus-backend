using DiscoverJesus.Api.Models;

namespace DiscoverJesus.Api.Services;

public sealed record RegistrationDetails(string Name, string Email, string Mobile);

public static class RegistrationDuplicateMatcher
{
    public static void Validate(RegistrationDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);
        if (string.IsNullOrWhiteSpace(details.Name)
            || string.IsNullOrWhiteSpace(details.Email)
            || string.IsNullOrWhiteSpace(details.Mobile)
            || details.Name.Length > 256
            || details.Email.Length > 320
            || details.Mobile.Length > 64)
        {
            throw new ArgumentException("Registration details exceed the allowed length.");
        }
        Required(details.Name, nameof(details.Name));
        Required(details.Email, nameof(details.Email));
        RegistrationMobile.Normalize(details.Mobile);
    }

    public static bool Matches(RegistrationDetails first, RegistrationDetails second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        var firstName = Required(first.Name, nameof(first.Name));
        var secondName = Required(second.Name, nameof(second.Name));
        var firstEmail = Required(first.Email, nameof(first.Email));
        var secondEmail = Required(second.Email, nameof(second.Email));
        var firstMobile = RegistrationMobile.Normalize(first.Mobile);
        var secondMobile = RegistrationMobile.Normalize(second.Mobile);

        return string.Equals(firstName, secondName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(firstEmail, secondEmail, StringComparison.OrdinalIgnoreCase)
            && string.Equals(firstMobile, secondMobile, StringComparison.Ordinal);
    }

    private static string Required(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A non-empty value is required.", field);
        }

        return value.Trim();
    }
}
