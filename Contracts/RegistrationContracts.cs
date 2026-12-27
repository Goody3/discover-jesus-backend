using Fido2NetLib;

namespace DiscoverJesus.Api.Contracts;

/// <summary>Account details to check for a possible duplicate.</summary>
public sealed record DuplicateRegistrationCheckRequest(string Name, string Email, string Mobile);

/// <summary>Indicates whether all provided details match an existing account.</summary>
public sealed record DuplicateRegistrationCheckResponse(bool IsDuplicate);

/// <summary>Details for starting self-registration. ConfirmDuplicate is retained for compatibility and ignored.</summary>
public sealed record StartSelfRegistrationRequest(string Name, string Email, string Mobile, bool ConfirmDuplicate);

/// <summary>Passkey creation options and an opaque continuation for this registration.</summary>
public sealed record SelfRegistrationOptionsResponse(
    Guid ChallengeId, string Continuation, CredentialCreateOptions Options);

/// <summary>Passkey response and continuation for a pending registration.</summary>
public sealed record CompleteSelfRegistrationRequest(
    Guid ChallengeId, string Continuation, AuthenticatorAttestationRawResponse Credential);

/// <summary>Identifies the newly created account; this is not a session or authorization token.</summary>
public sealed record SelfRegistrationResponse(Guid AccountId);
