using System.Net;
using System.Text.RegularExpressions;
using MediCare.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace MediCare.Tests.Integration;

/// <summary>
/// "Continue with Google" for patients, end to end. The Google round trip is replaced by a test-only endpoint that
/// signs the external cookie in with the claims Google would return (see MediCareWebApplicationFactory).
/// </summary>
[Collection(PageWorldCollection.Name)]
public sealed partial class GoogleSignInFlowTests(PageWorldFixture world)
{
    private const string FinishPath = "/Account/CompleteGoogleAccount";
    private const string CallbackPath = "/Account/ExternalLoginCallback";
    private const string LoginPath = "/Account/Login";
    private const string EmailInUse = "An account already uses this email. Sign in with your mobile number.";
    private const string NoConfirmedEmail = "Your Google account has no confirmed email. Use the form instead.";

    private static string NewSub() => "sub-" + Guid.NewGuid().ToString("N");
    private static string NewEmail() => $"google-{Guid.NewGuid():N}@example.invalid";

    private static async Task FakeGoogleLoginAsync(PageSession session, string sub, string email, string name = "Gina Google", string? verified = "true")
    {
        var query = $"sub={Uri.EscapeDataString(sub)}&email={Uri.EscapeDataString(email)}&name={Uri.EscapeDataString(name)}";
        if (verified is not null)
            query += "&verified=" + verified;
        var response = await session.GetAsync("/__test/external-login?" + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<(PageSession Session, string Sub, string Email, string Phone)> SignUpWithGoogleAsync()
    {
        var sub = NewSub();
        var email = NewEmail();
        var (phone, _) = PageTestData.NewEgyptianPhone();
        var session = PageSession.Anonymous(world.Factory);
        await FakeGoogleLoginAsync(session, sub, email);

        var callback = await session.GetAsync(CallbackPath);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal(FinishPath, PageSession.LocationPath(callback));

        var finish = await session.PostFormAsync(FinishPath, FinishPath,
            [new("FullName", "Gina Google"), new("PhoneNumber", phone), new("ReturnUrl", "")]);
        Assert.Equal(HttpStatusCode.Redirect, finish.StatusCode);
        Assert.Equal("/", PageSession.LocationPath(finish));
        return (session, sub, email, phone);
    }

    private async Task<T> WithUserAsync<T>(string email, Func<UserManager<ApplicationUser>, ApplicationUser?, Task<T>> action)
    {
        using var scope = world.Factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await action(users, await users.FindByEmailAsync(email));
    }

    private async Task<SeededPatient> CreatePatientWithEmailAsync(string email, bool confirmed)
    {
        var patient = await world.Data.CreatePatientAsync();
        using var scope = world.Factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(patient.UserId.ToString()) ?? throw new InvalidOperationException("Test patient not found.");
        user.Email = email;
        user.EmailConfirmed = confirmed;
        Assert.True((await users.UpdateAsync(user)).Succeeded);
        return patient;
    }

    [Fact]
    public async Task New_google_patient_finishes_with_a_number_and_lands_signed_in()
    {
        var sub = NewSub();
        var email = NewEmail();
        var (phone, _) = PageTestData.NewEgyptianPhone();
        var session = PageSession.Anonymous(world.Factory);
        await FakeGoogleLoginAsync(session, sub, email, "Gina Google");

        var callback = await session.GetAsync(CallbackPath);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal(FinishPath, PageSession.LocationPath(callback));

        var page = await session.GetOkHtmlAsync(FinishPath);
        Assert.Contains(email, page, StringComparison.Ordinal);
        Assert.Contains("value=\"Gina Google\"", page, StringComparison.Ordinal);

        var finish = await session.PostFormAsync(FinishPath, FinishPath,
            [new("FullName", "Gina Google"), new("PhoneNumber", phone), new("ReturnUrl", "")]);
        Assert.Equal(HttpStatusCode.Redirect, finish.StatusCode);
        Assert.Equal("/", PageSession.LocationPath(finish));

        var mine = await session.GetAsync("/Appointments/Mine");
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);

        await WithUserAsync(email, async (users, user) =>
        {
            Assert.NotNull(user);
            Assert.True(user.EmailConfirmed);
            Assert.Null(user.PasswordHash);
            var login = Assert.Single(await users.GetLoginsAsync(user));
            Assert.Equal("Google", login.LoginProvider);
            Assert.Equal(sub, login.ProviderKey);
            return true;
        });
    }

    [Fact]
    public async Task Remote_error_shows_the_did_not_finish_message_on_sign_in()
    {
        var session = PageSession.Anonymous(world.Factory);

        var response = await session.GetAsync(CallbackPath + "?remoteError=1");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(LoginPath, PageSession.LocationPath(response));
        Assert.Contains("Google sign-in didn't finish. Try again.", WebUtility.HtmlDecode(await session.GetOkHtmlAsync(LoginPath)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Google_made_patient_sees_a_notice_instead_of_password_fields()
    {
        var (session, _, _, _) = await SignUpWithGoogleAsync();

        var html = await session.GetOkHtmlAsync("/Account/ChangePassword");

        Assert.Contains("Your account signs in with Google and has no password yet.", html, StringComparison.Ordinal);
        Assert.Contains("Email me a link", html, StringComparison.Ordinal);
        Assert.DoesNotContain("CurrentPassword", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Google_made_patient_gets_one_set_password_email_and_a_cooldown()
    {
        var (session, _, email, _) = await SignUpWithGoogleAsync();
        int Count() => world.Factory.Emails.Sent.Count(message => string.Equals(message.ToAddress, email, StringComparison.OrdinalIgnoreCase));
        var before = Count();

        var first = await session.PostFormAsync("/Account/SendSetPasswordLink", "/Account/ChangePassword", []);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal("/Account/ChangePassword", PageSession.LocationPath(first));
        Assert.Equal(before + 1, Count());

        var second = await session.PostFormAsync("/Account/SendSetPasswordLink", "/Account/ChangePassword", []);
        Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        Assert.Equal(before + 1, Count());
    }

    [Fact]
    public async Task Change_password_post_for_a_google_made_patient_goes_back_to_the_page()
    {
        var (session, _, _, _) = await SignUpWithGoogleAsync();

        var response = await session.PostFormAsync("/Account/ChangePassword", "/Account/ChangePassword",
            [new("CurrentPassword", "Whatever1!"), new("NewPassword", "NewPassw0rd!x"), new("ConfirmPassword", "NewPassw0rd!x")]);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Account/ChangePassword", PageSession.LocationPath(response));
    }

    [Fact]
    public async Task Returning_google_patient_is_signed_in_straight_away()
    {
        var (_, sub, email, _) = await SignUpWithGoogleAsync();

        var later = PageSession.Anonymous(world.Factory);
        await FakeGoogleLoginAsync(later, sub, email);
        var callback = await later.GetAsync(CallbackPath);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", PageSession.LocationPath(callback));
        Assert.Equal(HttpStatusCode.OK, (await later.GetAsync("/Appointments/Mine")).StatusCode);
    }

    [Fact]
    public async Task Gmail_address_of_a_confirmed_patient_links_and_signs_in()
    {
        var email = $"google-{Guid.NewGuid():N}@gmail.com";
        await CreatePatientWithEmailAsync(email, confirmed: true);
        var sub = NewSub();
        var session = PageSession.Anonymous(world.Factory);

        await FakeGoogleLoginAsync(session, sub, email);
        var callback = await session.GetAsync(CallbackPath);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", PageSession.LocationPath(callback));
        Assert.Equal(HttpStatusCode.OK, (await session.GetAsync("/Appointments/Mine")).StatusCode);
        await WithUserAsync(email, async (users, user) =>
        {
            var login = Assert.Single(await users.GetLoginsAsync(user!));
            Assert.Equal("Google", login.LoginProvider);
            Assert.Equal(sub, login.ProviderKey);
            return true;
        });
    }

    [Fact]
    public async Task Google_email_of_an_unconfirmed_staff_or_non_gmail_account_is_refused()
    {
        var unconfirmedEmail = $"google-{Guid.NewGuid():N}@gmail.com";
        await CreatePatientWithEmailAsync(unconfirmedEmail, confirmed: false);
        // A confirmed patient, but the address is not Gmail: Google cannot vouch that its owner still holds it.
        var nonGmailEmail = NewEmail();
        await CreatePatientWithEmailAsync(nonGmailEmail, confirmed: true);

        foreach (var email in new[] { unconfirmedEmail, MediCareWebApplicationFactory.AdminEmail, nonGmailEmail })
        {
            var session = PageSession.Anonymous(world.Factory);
            await FakeGoogleLoginAsync(session, NewSub(), email);

            var callback = await session.GetAsync(CallbackPath);
            Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
            Assert.Equal(LoginPath, PageSession.LocationPath(callback));
            Assert.Contains(EmailInUse, await session.GetOkHtmlAsync(LoginPath), StringComparison.Ordinal);
            Assert.NotEqual(HttpStatusCode.OK, (await session.GetAsync("/Appointments/Mine")).StatusCode);

            // The refusal must also end the Google sign-in, so the finish page cannot be opened with the old cookie.
            var finish = await session.GetAsync(FinishPath);
            Assert.Equal(HttpStatusCode.Redirect, finish.StatusCode);
            Assert.Equal(LoginPath, PageSession.LocationPath(finish));

            await WithUserAsync(email, async (users, user) =>
            {
                Assert.Empty(await users.GetLoginsAsync(user!));
                return true;
            });
        }
    }

    [Fact]
    public async Task Number_that_already_has_an_account_is_refused_on_the_finish_page()
    {
        var existing = await world.Data.CreatePatientAsync();
        var email = NewEmail();
        var session = PageSession.Anonymous(world.Factory);
        await FakeGoogleLoginAsync(session, NewSub(), email);
        Assert.Equal(FinishPath, PageSession.LocationPath(await session.GetAsync(CallbackPath)));

        var finish = await session.PostFormAsync(FinishPath, FinishPath,
            [new("FullName", "Gina Google"), new("PhoneNumber", existing.PhoneNumber), new("ReturnUrl", "")]);

        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        Assert.Contains("This number already has an account. Sign in with it.", await finish.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await WithUserAsync(email, (_, user) =>
        {
            Assert.Null(user);
            return Task.FromResult(true);
        });
    }

    [Fact]
    public async Task Deactivated_google_patient_cannot_sign_in()
    {
        var (_, sub, email, _) = await SignUpWithGoogleAsync();
        await WithUserAsync(email, async (users, user) =>
        {
            user!.IsActive = false;
            Assert.True((await users.UpdateAsync(user)).Succeeded);
            return true;
        });

        var later = PageSession.Anonymous(world.Factory);
        await FakeGoogleLoginAsync(later, sub, email);
        var callback = await later.GetAsync(CallbackPath);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal(LoginPath, PageSession.LocationPath(callback));
        var mine = await later.GetAsync("/Appointments/Mine");
        Assert.NotEqual(HttpStatusCode.OK, mine.StatusCode);
    }

    [Theory]
    [InlineData("false", true)]
    [InlineData(null, true)]
    [InlineData("true", false)]
    public async Task Unverified_or_missing_google_email_is_refused(string? verified, bool hasEmail)
    {
        var email = hasEmail ? NewEmail() : string.Empty;
        var session = PageSession.Anonymous(world.Factory);
        await FakeGoogleLoginAsync(session, NewSub(), email, verified: verified);

        var callback = await session.GetAsync(CallbackPath);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal(LoginPath, PageSession.LocationPath(callback));
        Assert.Contains(NoConfirmedEmail, await session.GetOkHtmlAsync(LoginPath), StringComparison.Ordinal);

        // Going straight to the finish page with the same external cookie must not get around the refusal.
        var direct = await session.GetAsync(FinishPath);
        Assert.Equal(HttpStatusCode.Redirect, direct.StatusCode);
        Assert.Equal(LoginPath, PageSession.LocationPath(direct));
        var (phone, _) = PageTestData.NewEgyptianPhone();
        var post = await session.PostFormAsync(FinishPath, LoginPath, [new("FullName", "Gina Google"), new("PhoneNumber", phone)]);
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Equal(LoginPath, PageSession.LocationPath(post));
        if (hasEmail)
            await WithUserAsync(email, (_, user) =>
            {
                Assert.Null(user);
                return Task.FromResult(true);
            });
    }

    [Fact]
    public async Task Finish_page_without_a_pending_google_login_redirects_to_sign_in()
    {
        var session = PageSession.Anonymous(world.Factory);

        var get = await session.GetAsync(FinishPath);
        Assert.Equal(HttpStatusCode.Redirect, get.StatusCode);
        Assert.Equal(LoginPath, PageSession.LocationPath(get));

        var (phone, _) = PageTestData.NewEgyptianPhone();
        var post = await session.PostFormAsync(FinishPath, LoginPath, [new("FullName", "Gina Google"), new("PhoneNumber", phone)]);
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Equal(LoginPath, PageSession.LocationPath(post));
    }

    [Fact]
    public async Task Google_made_account_can_get_a_reset_link_for_a_password()
    {
        var (_, _, email, _) = await SignUpWithGoogleAsync();
        var anonymous = PageSession.Anonymous(world.Factory);

        var response = await anonymous.PostFormAsync("/Account/ForgotPassword", "/Account/ForgotPassword", [new("UserName", email)]);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Single(world.Factory.Emails.Sent, message => string.Equals(message.ToAddress, email, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task External_login_returns_404_when_google_is_not_registered()
    {
        var session = PageSession.Anonymous(world.Factory);

        var response = await session.PostFormAsync("/Account/ExternalLogin", LoginPath, [new("returnUrl", "")]);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Google_button_is_hidden_when_google_is_not_configured()
    {
        var session = PageSession.Anonymous(world.Factory);

        foreach (var path in new[] { LoginPath, "/Account/Register" })
            Assert.DoesNotContain("Continue with Google", await session.GetOkHtmlAsync(path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sign_in_and_register_pages_have_no_nested_forms()
    {
        var session = PageSession.Anonymous(world.Factory);

        foreach (var path in new[] { LoginPath, "/Account/Register" })
        {
            var html = await session.GetOkHtmlAsync(path);
            var cardStart = html.IndexOf("class=\"mc-signin-card\"", StringComparison.Ordinal);
            Assert.True(cardStart >= 0, $"{path}: no mc-signin-card element.");
            var tagStart = html.LastIndexOf('<', cardStart);
            Assert.StartsWith("<div", html[tagStart..], StringComparison.Ordinal);

            var sectionEnd = html.IndexOf("</section>", cardStart, StringComparison.Ordinal);
            Assert.True(sectionEnd > cardStart, $"{path}: sign-in card is not closed inside its section.");
            var card = html[cardStart..sectionEnd];

            var depth = 0;
            var maxDepth = 0;
            var formTags = 0;
            foreach (Match tag in FormTagRegex().Matches(card))
            {
                if (tag.Value == "</form>")
                {
                    depth--;
                    continue;
                }
                formTags++;
                depth++;
                maxDepth = Math.Max(maxDepth, depth);
            }

            Assert.True(formTags >= 1, $"{path}: the sign-in card has no form.");
            Assert.True(maxDepth == 1, $"{path}: a form is nested inside another form, so the browser would drop it.");
            Assert.Equal(0, depth);
        }
    }

    [GeneratedRegex(@"<form\b|</form>", RegexOptions.IgnoreCase)]
    private static partial Regex FormTagRegex();
}
