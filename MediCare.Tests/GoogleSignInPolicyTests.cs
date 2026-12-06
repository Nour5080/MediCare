using System.Security.Claims;
using System.Text.Json;
using MediCare.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Authentication.OAuth.Claims;
using Microsoft.Extensions.Configuration;

namespace MediCare.Tests;

public sealed class GoogleSignInPolicyTests
{
    [Theory]
    [InlineData(EmailLookup.None, false, false, false, false, GoogleEmailDecision.CreateNew)]
    [InlineData(EmailLookup.None, false, false, false, true, GoogleEmailDecision.CreateNew)]
    [InlineData(EmailLookup.Found, true, true, true, true, GoogleEmailDecision.LinkExisting)]
    [InlineData(EmailLookup.Found, true, true, true, false, GoogleEmailDecision.Refuse)]
    [InlineData(EmailLookup.Found, true, false, true, true, GoogleEmailDecision.Refuse)]
    [InlineData(EmailLookup.Found, false, true, true, true, GoogleEmailDecision.Refuse)]
    [InlineData(EmailLookup.Found, true, true, false, true, GoogleEmailDecision.Refuse)]
    [InlineData(EmailLookup.Ambiguous, true, true, true, true, GoogleEmailDecision.Refuse)]
    public void Decide_maps_the_lookup_and_account_state_to_a_sign_in_decision(
        EmailLookup lookup, bool isPatient, bool emailConfirmed, bool isActive, bool isGmail, GoogleEmailDecision expected)
    {
        Assert.Equal(expected, GoogleSignInPolicy.Decide(lookup, isPatient, emailConfirmed, isActive, isGmail));
    }

    [Theory]
    [InlineData("salma@gmail.com", true)]
    [InlineData("Salma.Ali@GMAIL.COM", true)]
    [InlineData("salma@googlemail.com", true)]
    [InlineData("salma@company.com", false)]
    [InlineData("salma@gmail.com.evil.example", false)]
    [InlineData("gmail.com@company.com", false)]
    [InlineData("", false)]
    public void Only_gmail_addresses_count_as_gmail(string email, bool expected)
    {
        Assert.Equal(expected, GoogleSignInPolicy.IsGmailAddress(email));
    }

    [Theory]
    [InlineData("client-id", "client-secret", true)]
    [InlineData("", "client-secret", false)]
    [InlineData("client-id", "", false)]
    [InlineData("   ", "client-secret", false)]
    [InlineData("client-id", "\t", false)]
    [InlineData(null, "client-secret", false)]
    [InlineData("client-id", null, false)]
    public void Google_is_configured_only_when_both_keys_are_non_blank(string? clientId, string? clientSecret, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:Google:ClientId"] = clientId,
            ["Authentication:Google:ClientSecret"] = clientSecret
        }).Build();

        Assert.Equal(expected, GoogleSignIn.IsConfigured(configuration));
    }

    [Fact]
    public void Email_verified_flag_is_read_from_google_userinfo_json()
    {
        var actions = new ClaimActionCollection();
        GoogleSignIn.MapEmailVerified(actions);

        var verified = RunUserInfo(actions, """{"sub":"1234","email":"pat@example.com","email_verified":true}""");
        var unverified = RunUserInfo(actions, """{"sub":"1234","email":"pat@example.com","email_verified":false}""");
        var missing = RunUserInfo(actions, """{"sub":"1234","email":"pat@example.com"}""");

        Assert.True(GoogleSignIn.IsEmailVerified(verified));
        Assert.False(GoogleSignIn.IsEmailVerified(unverified));
        Assert.False(GoogleSignIn.IsEmailVerified(missing));
    }

    [Fact]
    public void Email_verified_claim_is_only_emitted_as_true_or_false_text()
    {
        var actions = new ClaimActionCollection();
        GoogleSignIn.MapEmailVerified(actions);

        var verified = RunUserInfo(actions, """{"email_verified":true}""");
        var unverified = RunUserInfo(actions, """{"email_verified":false}""");
        var missing = RunUserInfo(actions, """{}""");

        Assert.Equal("true", verified.FindFirst(GoogleSignIn.EmailVerifiedClaim)?.Value);
        Assert.Equal("false", unverified.FindFirst(GoogleSignIn.EmailVerifiedClaim)?.Value);
        Assert.Null(missing.FindFirst(GoogleSignIn.EmailVerifiedClaim));
    }

    [Fact]
    public void Scheme_is_the_google_authentication_scheme()
    {
        Assert.Equal("Google", GoogleSignIn.Scheme);
    }

    [Fact]
    public async Task Remote_failure_such_as_cancel_at_google_goes_back_to_the_callback_as_handled()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:Google:ClientId"] = "client-id",
            ["Authentication:Google:ClientSecret"] = "client-secret"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        GoogleSignIn.Register(services, configuration);
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<GoogleOptions>>().Get(GoogleSignIn.Scheme);
        var http = new DefaultHttpContext();
        var scheme = new AuthenticationScheme(GoogleSignIn.Scheme, GoogleSignIn.Scheme, typeof(GoogleHandler));
        var context = new RemoteFailureContext(http, scheme, options, new Exception("access_denied"));

        await options.Events.OnRemoteFailure(context);

        Assert.Equal(StatusCodes.Status302Found, http.Response.StatusCode);
        Assert.Equal("/Account/ExternalLoginCallback?remoteError=1", http.Response.Headers.Location.ToString());
        Assert.True(context.Result?.Handled);
    }

    private static ClaimsPrincipal RunUserInfo(ClaimActionCollection actions, string json)
    {
        using var document = JsonDocument.Parse(json);
        var identity = new ClaimsIdentity("test");
        foreach (var action in actions)
            action.Run(document.RootElement, identity, "Google");
        return new ClaimsPrincipal(identity);
    }
}
