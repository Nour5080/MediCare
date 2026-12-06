using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.OAuth.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MediCare.Web;

/// <summary>
/// "Continue with Google" registration for patients. The scheme is only registered when both keys are configured,
/// so the app runs unchanged without them.
/// </summary>
public static class GoogleSignIn
{
    public const string Scheme = GoogleDefaults.AuthenticationScheme;
    public const string EmailVerifiedClaim = "medicare:email_verified";

    private const string ClientIdKey = "Authentication:Google:ClientId";
    private const string ClientSecretKey = "Authentication:Google:ClientSecret";

    public static bool IsConfigured(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration[ClientIdKey]) &&
        !string.IsNullOrWhiteSpace(configuration[ClientSecretKey]);

    public static void Register(IServiceCollection services, IConfiguration configuration)
    {
        if (!IsConfigured(configuration))
            return;

        services.AddAuthentication().AddGoogle(options =>
        {
            options.ClientId = configuration[ClientIdKey]!;
            options.ClientSecret = configuration[ClientSecretKey]!;
            MapEmailVerified(options.ClaimActions);
            // Cancel at Google or a missing correlation cookie would otherwise surface as a 500 page.
            options.Events.OnRemoteFailure = context =>
            {
                context.Response.Redirect("/Account/ExternalLoginCallback?remoteError=1");
                context.HandleResponse();
                return Task.CompletedTask;
            };
        });
    }

    /// <summary>
    /// Copies Google's verified-email flag into a claim of "true" or "false". GoogleDefaults.UserInformationEndpoint is
    /// https://www.googleapis.com/oauth2/v3/userinfo, which returns the flag under "email_verified" as a JSON boolean.
    /// When the key is missing nothing is emitted.
    /// </summary>
    public static void MapEmailVerified(ClaimActionCollection actions) =>
        actions.Add(new CustomJsonClaimAction(EmailVerifiedClaim, ClaimValueTypes.String, json =>
        {
            if (json.TryGetProperty("email_verified", out var value) &&
                (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False))
            {
                return value.GetBoolean() ? "true" : "false";
            }

            return null!;
        }));

    public static bool IsEmailVerified(ClaimsPrincipal principal) =>
        principal.HasClaim(EmailVerifiedClaim, "true");
}

public enum EmailLookup
{
    None,
    Found,
    Ambiguous
}

public enum GoogleEmailDecision
{
    CreateNew,
    LinkExisting,
    Refuse
}

public static class GoogleSignInPolicy
{
    /// <summary>
    /// Only an unused email creates a new account. A single, confirmed, active patient account is linked, and only
    /// for a Gmail address: for other domains Google cannot vouch that the Google account's owner still holds the
    /// address. Everything else (several matches, staff, unconfirmed or inactive accounts, non-Gmail) is refused.
    /// </summary>
    public static GoogleEmailDecision Decide(EmailLookup lookup, bool isPatient, bool emailConfirmed, bool isActive, bool isGmail) =>
        lookup switch
        {
            EmailLookup.None => GoogleEmailDecision.CreateNew,
            EmailLookup.Found when isPatient && emailConfirmed && isActive && isGmail => GoogleEmailDecision.LinkExisting,
            _ => GoogleEmailDecision.Refuse
        };

    public static bool IsGmailAddress(string email)
    {
        var at = email.LastIndexOf('@');
        if (at < 0)
            return false;
        var domain = email[(at + 1)..];
        return domain.Equals("gmail.com", StringComparison.OrdinalIgnoreCase) ||
               domain.Equals("googlemail.com", StringComparison.OrdinalIgnoreCase);
    }
}
