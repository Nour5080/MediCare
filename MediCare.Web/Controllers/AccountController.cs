using System.Security.Claims;
using MediCare.Application.Abstractions;
using MediCare.Application.Services;
using MediCare.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using MediCare.Web.Models;
using MediCare.Web.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Localization;

namespace MediCare.Web.Controllers;

public sealed class AccountController(
    SignInManager<ApplicationUser> signInManager,
    UserManager<ApplicationUser> userManager,
    MediCare.Application.Services.IAccountProvisioningService accountProvisioningService,
    IAccountProfileService profileService,
    IEmailVerificationService emailVerification,
    TimeProvider time,
    IWebHostEnvironment environment,
    IConfiguration configuration,
    Microsoft.Extensions.Options.IOptions<MediCare.Infrastructure.Email.EmailOptions> emailOptions,
    IPasswordResetService passwordReset,
    IPasswordResetLinkMailer passwordResetLinkMailer,
    Microsoft.Extensions.Caching.Memory.IMemoryCache memoryCache,
    ILogger<AccountController> logger,
    IStringLocalizer<SharedResource> localizer,
    Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider schemeProvider) : Controller
{
    /// <summary>Minimum gap between two "Forgot password" resets of the same account, so it cannot be used to flood an inbox or keep an account locked out.</summary>
    private static readonly TimeSpan ForgotPasswordCooldown = TimeSpan.FromMinutes(10);

    [Authorize]
    [HttpGet]
    public async Task<IActionResult> Profile(CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier), out var userId))
            return Challenge();

        var profile = await profileService.GetAsync(userId, cancellationToken);
        if (profile is null)
            return Challenge();

        return View(new ProfilePageModel
        {
            Profile = profile,
            NameForm = new ProfileNameForm { FullName = profile.FullName },
            EmailForm = new ProfileEmailForm { Email = profile.Email }
        });
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ProfileName(ProfileNameForm form, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier), out var userId))
            return Challenge();

        var result = ModelState.IsValid
            ? await profileService.ChangeFullNameAsync(userId, form.FullName, cancellationToken)
            : new AccountProfileResult(false, "Enter a name of up to 200 characters.");
        SetProfileResult(result);

        // The top bar shows the name from the sign-in cookie; reissue it so the new name appears straight away.
        if (result.Succeeded && await signInManager.UserManager.FindByIdAsync(userId.ToString()) is { } user)
            await signInManager.RefreshSignInAsync(user);
        return RedirectToAction(nameof(Profile));
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ProfileEmail(ProfileEmailForm form, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier), out var userId))
            return Challenge();

        var result = ModelState.IsValid
            ? await profileService.ChangeEmailAsync(userId, form.Email, cancellationToken)
            : new AccountProfileResult(false, "Enter a valid email address.");
        SetProfileResult(result);

        // A new address is not trusted until a code sent to it is entered, so send one and go to the verify page.
        if (result.Succeeded && await userManager.FindByIdAsync(userId.ToString()) is { } user && EmailCodeRules.IsPending(user))
        {
            var sent = await emailVerification.SendCodeAsync(user, SiteUrl, cancellationToken);
            if (sent.Status == EmailCodeSendStatus.Failed)
                TempData["VerifySendFailed"] = true;
            return RedirectToAction(nameof(VerifyEmail));
        }
        return RedirectToAction(nameof(Profile));
    }

    public static string LoginFailureMessage(string? userName) =>
        InputChecks.LooksLikePhone((userName ?? string.Empty).Trim())
            ? "The mobile number or password is incorrect. Check the number you registered with and that Caps Lock is off. After 5 wrong tries, sign-in pauses for 15 minutes."
            : "The username or password is incorrect. Staff sign in with their work email; check it and that Caps Lock is off. After 5 wrong tries, sign-in pauses for 15 minutes.";

    private void SetProfileResult(AccountProfileResult result) =>
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Message;

    [AllowAnonymous]
    public IActionResult Login(string? returnUrl = null) => View(new LoginViewModel { ReturnUrl = returnUrl });

    [AllowAnonymous]
    [HttpGet]
    public IActionResult AccessDenied() => View();

    [AllowAnonymous]
    [HttpGet]
    public IActionResult Register() => View(new PatientRegistrationViewModel());

    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Register)]
    public async Task<IActionResult> Register(PatientRegistrationViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return View(model);

        var result = await accountProvisioningService.RegisterPatientAsync(
            new MediCare.Application.Services.RegisterPatientAccountRequest(model.PhoneNumber, model.FullName, model.Email, model.Password),
            cancellationToken);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
                ModelState.AddModelError(string.Empty, localizer[error].Value);
            return View(model);
        }

        // Signed in straight away; the session middleware keeps the account on the verify page until the code is entered.
        var user = await userManager.FindByNameAsync(result.CanonicalPhone!);
        if (user is null)
            return RedirectToAction(nameof(Login));
        await signInManager.SignInAsync(user, isPersistent: false);
        var sent = await emailVerification.SendCodeAsync(user, SiteUrl, cancellationToken);
        if (sent.Status == EmailCodeSendStatus.Failed)
            TempData["VerifySendFailed"] = true;
        return RedirectToAction(nameof(VerifyEmail));
    }

    [Authorize]
    [HttpGet]
    public async Task<IActionResult> VerifyEmail(CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Challenge();
        if (!EmailCodeRules.IsPending(user))
            return RedirectToAction("Index", "Home");

        // This page only shows the state of the current code. Codes are sent by sign-up, sign-in, Resend and Change email
        // (all POSTs), so opening this page never sends an email.
        var sendFailed = TempData["VerifySendFailed"] is true;
        var state = emailVerification.GetState(user);

        ViewData["PublicChrome"] = true;
        // Local development without a Gmail App Password writes the code to the console instead of sending it; say so
        // on the page, so nobody waits for an email that will never arrive. Never shown outside Development.
        ViewData["CodeInConsole"] = environment.IsDevelopment() && !emailOptions.Value.CanSend;
        return View(new VerifyEmailViewModel
        {
            FirstName = MediCare.Infrastructure.Email.VerificationEmail.FirstName(user.FullName),
            MaskedEmail = state.MaskedEmail,
            ExpiresAtUnixMs = state.ExpiresAtUtc?.ToUnixTimeMilliseconds(),
            ServerNowUnixMs = time.GetUtcNow().ToUnixTimeMilliseconds(),
            LifetimeSeconds = (int)EmailCodeRules.Lifetime.TotalSeconds,
            CooldownSeconds = state.CooldownSeconds,
            TriesLeft = state.TriesLeft,
            SendFailed = sendFailed
        });
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Otp)]
    public async Task<IActionResult> VerifyEmail(string[]? code)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Challenge();

        // The script posts the whole code once; without JavaScript each of the six boxes posts its own digit.
        var result = await emailVerification.VerifyAsync(user, string.Concat(code ?? []));
        var home = Url.Action("Index", "Home") ?? "/";
        if (!IsFetch)
        {
            if (result.Status is not (EmailCodeCheckStatus.Confirmed or EmailCodeCheckStatus.NotPending))
                TempData["VerifyMessage"] = VerifyMessage(result);
            return result.Status is EmailCodeCheckStatus.Confirmed or EmailCodeCheckStatus.NotPending
                ? Redirect(home)
                : RedirectToAction(nameof(VerifyEmail));
        }

        return result.Status switch
        {
            EmailCodeCheckStatus.Confirmed or EmailCodeCheckStatus.NotPending => Json(new { status = "ok", redirect = home }),
            EmailCodeCheckStatus.Wrong => Json(new { status = "wrong", triesLeft = result.TriesLeft, message = VerifyMessage(result) }),
            EmailCodeCheckStatus.Expired => Json(State(user, "expired", VerifyMessage(result))),
            _ => Json(State(user, "locked", VerifyMessage(result)))
        };
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Otp)]
    public async Task<IActionResult> ResendCode(CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Challenge();

        var sent = await emailVerification.SendCodeAsync(user, SiteUrl, cancellationToken);
        var (status, message) = sent.Status switch
        {
            EmailCodeSendStatus.Sent => ("sent", "A new code is on its way."),
            EmailCodeSendStatus.CoolingDown => ("cooldown", localizer["Wait {0} seconds before asking for another code.", sent.CooldownSeconds].Value),
            EmailCodeSendStatus.NotPending => ("ok", null),
            _ => ("failed", "We couldn't send the email just now. Try again in a moment.")
        };
        if (!IsFetch)
        {
            if (message is not null)
                TempData["VerifyMessage"] = message;
            return RedirectToAction(nameof(VerifyEmail));
        }
        return Json(State(user, status, Translate(message)));
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Otp)]
    public async Task<IActionResult> ChangeEmail(string? email, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Challenge();

        var changed = await emailVerification.ChangeEmailAsync(user, email, SiteUrl, cancellationToken);
        var message = !changed.Succeeded
            ? changed.Error
            : changed.Send?.Status == EmailCodeSendStatus.Sent
                ? "Address updated. We sent a new code to it."
                : "Address updated, but we couldn't send the email just now. Press Resend in a moment.";
        if (!IsFetch)
        {
            TempData["VerifyMessage"] = message;
            return RedirectToAction(nameof(VerifyEmail));
        }
        return Json(State(user, changed.Succeeded ? "changed" : "error", Translate(message)));
    }

    private bool IsFetch => string.Equals(Request.Headers["X-Requested-With"], "fetch", StringComparison.Ordinal);

    private string SiteUrl => PublicSiteUrl.Resolve(configuration, Request);

    /// <summary>Messages for the page script are translated here (the page itself translates TempData text when it shows it). Text with no entry stays English.</summary>
    private string? Translate(string? message) => string.IsNullOrEmpty(message) ? message : localizer[message].Value;

    private object State(ApplicationUser user, string status, string? message)
    {
        var state = emailVerification.GetState(user);
        return new
        {
            status,
            message,
            maskedEmail = state.MaskedEmail,
            expiresAt = state.ExpiresAtUtc?.ToUnixTimeMilliseconds(),
            serverNow = time.GetUtcNow().ToUnixTimeMilliseconds(),
            cooldown = state.CooldownSeconds,
            triesLeft = state.TriesLeft
        };
    }

    private string VerifyMessage(EmailCodeCheck result) => result.Status switch
    {
        EmailCodeCheckStatus.Wrong => localizer[result.TriesLeft == 1 ? "That code doesn't match. {0} try left." : "That code doesn't match. {0} tries left.", result.TriesLeft].Value,
        EmailCodeCheckStatus.Expired => localizer["This code has expired. Send a new one to continue."].Value,
        EmailCodeCheckStatus.Locked => localizer["Too many wrong tries. Send a new code to continue."].Value,
        _ => string.Empty
    };

    [HttpPost]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> Login(LoginViewModel model)
    {
        // Field-level checks first, so a typo gets a message about that field instead of "incorrect password".
        if (InputChecks.LoginUserNameProblem(model.UserName, localizer) is string userNameProblem)
        {
            ModelState.Remove(nameof(LoginViewModel.UserName));
            ModelState.AddModelError(nameof(LoginViewModel.UserName), userNameProblem);
        }
        if (InputChecks.LoginPasswordProblem(model.Password, localizer) is string passwordProblem)
        {
            ModelState.Remove(nameof(LoginViewModel.Password));
            ModelState.AddModelError(nameof(LoginViewModel.Password), passwordProblem);
        }
        if (!ModelState.IsValid)
            return View(model);

        var userName = LoginUserName.Resolve(model.UserName);
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        // Too many recent wrong passwords for this account from this address: refuse without checking the password.
        if (LoginThrottle.IsBlocked(memoryCache, userName, clientIp))
        {
            ModelState.AddModelError(string.Empty, localizer[LoginFailureMessage(model.UserName)].Value);
            return View(model);
        }

        var result = await signInManager.PasswordSignInAsync(userName, model.Password, model.RememberMe, lockoutOnFailure: true);
        if (result.Succeeded)
        {
            // Deactivated accounts get the same generic message as a wrong password, so account state is not revealed.
            var user = await userManager.FindByNameAsync(userName);
            if (AccountAccessPolicy.IsSessionAllowed(user is not null, user?.IsActive ?? false))
            {
                LoginThrottle.Clear(memoryCache, userName, clientIp);

                // A patient with no live code (expired, or signing in again later) gets a fresh one here, not on a GET.
                if (user is not null && EmailCodeRules.IsPending(user))
                {
                    var state = emailVerification.GetState(user);
                    if (state.ExpiresAtUtc is null && state.CooldownSeconds == 0)
                    {
                        var sent = await emailVerification.SendCodeAsync(user, SiteUrl, HttpContext.RequestAborted);
                        if (sent.Status == EmailCodeSendStatus.Failed)
                            TempData["VerifySendFailed"] = true;
                    }
                }

                return Url.IsLocalUrl(model.ReturnUrl) ? LocalRedirect(model.ReturnUrl!) : RedirectToAction("Index", "Home");
            }

            await signInManager.SignOutAsync();
        }

        // Every other outcome counts as a failed attempt: a wrong password, an unknown account, a lockout or a deactivated account.
        LoginThrottle.RecordFailure(memoryCache, userName, clientIp);

        // One message for a wrong password, an unknown account, a deactivated account and a lockout, so the page never
        // reveals which accounts exist; it still says what to check.
        ModelState.AddModelError(string.Empty, localizer[LoginFailureMessage(model.UserName)].Value);
        return View(model);
    }

    private const string GoogleNotFinished = "Google sign-in didn't finish. Try again.";
    private const string GoogleNoConfirmedEmail = "Your Google account has no confirmed email. Use the form instead.";
    private const string GoogleEmailInUse = "An account already uses this email. Sign in with your mobile number.";
    private const string GooglePhoneInUse = "This number already has an account. Sign in with it.";
    private const string GoogleCannotSignIn = "We couldn't sign you in with Google. If you have an account, sign in with your mobile number.";

    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> ExternalLogin(string? returnUrl = null)
    {
        if (await schemeProvider.GetSchemeAsync(GoogleSignIn.Scheme) is null)
            return NotFound();

        var callback = Url.Action(nameof(ExternalLoginCallback), new { returnUrl = LocalOrNull(returnUrl) });
        var properties = signInManager.ConfigureExternalAuthenticationProperties(GoogleSignIn.Scheme, callback);
        return Challenge(properties, GoogleSignIn.Scheme);
    }

    [AllowAnonymous]
    [HttpGet]
    public async Task<IActionResult> ExternalLoginCallback(string? returnUrl = null, string? remoteError = null)
    {
        returnUrl = LocalOrNull(returnUrl);
        var info = string.IsNullOrEmpty(remoteError) ? await signInManager.GetExternalLoginInfoAsync() : null;
        if (info is null || info.LoginProvider != GoogleSignIn.Scheme)
            return await GoogleRefusedAsync(GoogleNotFinished, returnUrl);

        // Already linked: sign in, with the same deactivated-account rule as a password sign-in.
        var signedIn = await signInManager.ExternalLoginSignInAsync(info.LoginProvider, info.ProviderKey, isPersistent: false, bypassTwoFactor: true);
        if (signedIn.Succeeded)
        {
            var linked = await userManager.FindByLoginAsync(info.LoginProvider, info.ProviderKey);
            if (!AccountAccessPolicy.IsSessionAllowed(linked is not null, linked?.IsActive ?? false))
            {
                await signInManager.SignOutAsync();
                return await GoogleRefusedAsync(GoogleCannotSignIn, returnUrl);
            }
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
            return LocalOrHome(returnUrl);
        }
        if (signedIn.IsLockedOut || signedIn.IsNotAllowed)
            return await GoogleRefusedAsync(GoogleCannotSignIn, returnUrl);

        var email = info.Principal.FindFirstValue(ClaimTypes.Email);
        if (string.IsNullOrWhiteSpace(email) || !GoogleSignIn.IsEmailVerified(info.Principal))
            return await GoogleRefusedAsync(GoogleNoConfirmedEmail, returnUrl);

        ApplicationUser? existing = null;
        var lookup = EmailLookup.None;
        try
        {
            existing = await userManager.FindByEmailAsync(email);
            if (existing is not null)
                lookup = EmailLookup.Found;
        }
        catch (InvalidOperationException)
        {
            // Two accounts share this address; there is no safe account to pick.
            lookup = EmailLookup.Ambiguous;
        }

        var isPatient = false;
        if (existing is not null)
        {
            var roles = await userManager.GetRolesAsync(existing);
            isPatient = roles.Count == 1 && roles[0] == MediCareRoles.Patient;
        }

        switch (GoogleSignInPolicy.Decide(lookup, isPatient, existing?.EmailConfirmed ?? false, existing?.IsActive ?? false,
                    GoogleSignInPolicy.IsGmailAddress(email)))
        {
            case GoogleEmailDecision.LinkExisting:
                if (await userManager.IsLockedOutAsync(existing!))
                    return await GoogleRefusedAsync(GoogleCannotSignIn, returnUrl);
                var added = await userManager.AddLoginAsync(existing!, info);
                if (!added.Succeeded)
                    return await GoogleRefusedAsync(GoogleNotFinished, returnUrl);
                await signInManager.SignInAsync(existing!, isPersistent: false);
                await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
                return LocalOrHome(returnUrl);
            case GoogleEmailDecision.CreateNew:
                return RedirectToAction(nameof(CompleteGoogleAccount), new { returnUrl });
            default:
                return await GoogleRefusedAsync(GoogleEmailInUse, returnUrl);
        }
    }

    [AllowAnonymous]
    [HttpGet]
    public async Task<IActionResult> CompleteGoogleAccount(string? returnUrl = null)
    {
        var pending = await ReadPendingGoogleAsync();
        if (pending is null)
            return await GoogleRefusedAsync(GoogleNotFinished, returnUrl);

        return View(new CompleteGoogleAccountViewModel
        {
            FullName = Truncate(pending.Value.Info.Principal.FindFirstValue(ClaimTypes.Name), 200),
            Email = pending.Value.Email,
            ReturnUrl = LocalOrNull(returnUrl)
        });
    }

    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Register)]
    public async Task<IActionResult> CompleteGoogleAccount(CompleteGoogleAccountViewModel model, CancellationToken cancellationToken)
    {
        var pending = await ReadPendingGoogleAsync();
        if (pending is null)
            return await GoogleRefusedAsync(GoogleNotFinished, model.ReturnUrl);

        var (info, email) = pending.Value;
        model.Email = email;
        model.ReturnUrl = LocalOrNull(model.ReturnUrl);
        if (!ModelState.IsValid)
            return View(model);

        var result = await accountProvisioningService.RegisterExternalPatientAsync(
            new RegisterExternalPatientRequest(model.PhoneNumber, model.FullName, email, info.LoginProvider, info.ProviderKey),
            cancellationToken);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
            {
                // The design's wording for a number that already has an account (e.g. made by reception).
                var text = error == "A patient account already uses this phone number." ? GooglePhoneInUse : error;
                ModelState.AddModelError(string.Empty, localizer[text].Value);
            }
            return View(model);
        }

        var user = await userManager.FindByNameAsync(result.CanonicalPhone!);
        if (user is null)
            return RedirectToAction(nameof(Login));
        await signInManager.SignInAsync(user, isPersistent: false);
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        return LocalOrHome(model.ReturnUrl);
    }

    /// <summary>
    /// The Google sign-in waiting for its finish page, or null. The checks of the callback are repeated here because the
    /// external cookie exists before the callback runs, so the finish page can be opened directly.
    /// </summary>
    private async Task<(ExternalLoginInfo Info, string Email)?> ReadPendingGoogleAsync()
    {
        var info = await signInManager.GetExternalLoginInfoAsync();
        if (info is null || info.LoginProvider != GoogleSignIn.Scheme)
            return null;
        var email = info.Principal.FindFirstValue(ClaimTypes.Email);
        if (string.IsNullOrWhiteSpace(email) || !GoogleSignIn.IsEmailVerified(info.Principal))
            return null;
        return (info, email);
    }

    private async Task<IActionResult> GoogleRefusedAsync(string message, string? returnUrl)
    {
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        TempData["ErrorMessage"] = message;
        return RedirectToAction(nameof(Login), new { returnUrl = LocalOrNull(returnUrl) });
    }

    private string? LocalOrNull(string? returnUrl) => Url.IsLocalUrl(returnUrl) ? returnUrl : null;

    private IActionResult LocalOrHome(string? returnUrl) =>
        Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl!) : RedirectToAction("Index", "Home");

    private static string Truncate(string? value, int length) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= length ? value : value[..length];

    [AllowAnonymous]
    [HttpGet]
    public IActionResult ForgotPassword() => View(new ForgotPasswordViewModel());

    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Otp)]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordViewModel model, CancellationToken cancellationToken)
    {
        if (InputChecks.LoginUserNameProblem(model.UserName, localizer) is string problem)
        {
            ModelState.Remove(nameof(ForgotPasswordViewModel.UserName));
            ModelState.AddModelError(nameof(ForgotPasswordViewModel.UserName), problem);
        }
        if (!ModelState.IsValid)
            return View(model);

        await SendResetLinkAsync(model.UserName, cancellationToken);

        // Same answer whether or not an account matched, so this page cannot be used to find out who has an account.
        TempData["ForgotPasswordSent"] = true;
        return RedirectToAction(nameof(ForgotPassword));
    }

    private async Task SendResetLinkAsync(string input, CancellationToken cancellationToken)
    {
        var userName = LoginUserName.Resolve(input);
        var user = await userManager.FindByNameAsync(userName);
        // Patients sign in with their mobile number, so their email is not their user name; look it up as an address.
        if (user is null && userName.Contains('@'))
        {
            try
            {
                user = await userManager.FindByEmailAsync(userName);
            }
            catch (InvalidOperationException)
            {
                // Two accounts share this address; there is no safe account to pick.
                return;
            }
        }

        // Only an active account with a confirmed address gets a link; anything else could not be delivered safely.
        if (user is null || !user.IsActive || !user.EmailConfirmed || string.IsNullOrWhiteSpace(user.Email))
            return;

        var cooldownKey = "forgot-password:" + user.Id;
        if (memoryCache.TryGetValue(cooldownKey, out _))
            return;
        memoryCache.Set(cooldownKey, true, ForgotPasswordCooldown);

        if (!await passwordReset.CanResetOwnPasswordAsync(user.Id, cancellationToken))
        {
            memoryCache.Remove(cooldownKey);
            return;
        }

        logger.LogInformation("Account {UserId} asked for a password reset link from the sign-in page.", user.Id);
        // Nothing changes on the account until the link is used, so this cannot lock anyone out: the current password keeps
        // working, and the link is one-time and expires after an hour.
        var mail = await passwordResetLinkMailer.SendAsync(user.Id, SiteUrl, cancellationToken);
        // A failed send must not also make the owner wait out the cooldown.
        if (mail.Status != TemporaryPasswordMailStatus.Sent)
            memoryCache.Remove(cooldownKey);
    }

    /// <summary>The link is valid only for an account that may still reset its own password.</summary>
    private async Task<ApplicationUser?> FindResettableUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null || !user.IsActive || !await passwordReset.CanResetOwnPasswordAsync(user.Id, cancellationToken))
            return null;
        return user;
    }

    [AllowAnonymous]
    [HttpGet]
    public async Task<IActionResult> ResetPassword(Guid userId, string? token, CancellationToken cancellationToken)
    {
        // The page carries a one-time token, so browsers and proxies must not keep it.
        Response.Headers.CacheControl = "no-store, no-cache";

        var user = await FindResettableUserAsync(userId, cancellationToken);
        if (user is null || string.IsNullOrEmpty(token) ||
            !await userManager.VerifyUserTokenAsync(user, userManager.Options.Tokens.PasswordResetTokenProvider, UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token))
            return View(new ResetPasswordViewModel { LinkInvalid = true });

        return View(new ResetPasswordViewModel { UserId = userId, Token = token });
    }

    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Otp)]
    public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store, no-cache";

        if (string.IsNullOrEmpty(model.Token))
            return View(new ResetPasswordViewModel { LinkInvalid = true });
        if (!ModelState.IsValid)
            return View(model);

        var user = await FindResettableUserAsync(model.UserId, cancellationToken);
        if (user is null)
            return View(new ResetPasswordViewModel { LinkInvalid = true });

        // A password chosen through the emailed link also clears a forced temporary-password change and any lockout. Set
        // here, these are saved in the same write as the new password (and not at all if the reset fails).
        user.MustChangePassword = false;
        user.LockoutEnd = null;
        user.AccessFailedCount = 0;

        // Identity checks the one-time token and the password rules. It also changes the security stamp, which ends every
        // other session and makes the link single-use.
        var result = await userManager.ResetPasswordAsync(user, model.Token, model.NewPassword);
        if (!result.Succeeded)
        {
            if (result.Errors.Any(error => error.Code == "InvalidToken"))
                return View(new ResetPasswordViewModel { LinkInvalid = true });

            foreach (var error in result.Errors)
                ModelState.AddModelError(string.Empty, localizer[error.Description].Value);
            return View(model);
        }

        logger.LogInformation("Account {UserId} chose a new password from a reset link.", user.Id);
        TempData["StatusMessage"] = "Your password was changed. Sign in with the new one.";
        return RedirectToAction(nameof(Login));
    }

    [Authorize]
    [HttpGet]
    public async Task<IActionResult> ChangePassword()
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Challenge();
        // Accounts made with Google have no password to change; the page offers an emailed link instead.
        ViewBag.NoPassword = !await userManager.HasPasswordAsync(user);
        return View(new ChangePasswordViewModel());
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Otp)]
    public async Task<IActionResult> SendSetPasswordLink(CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Challenge();
        if (await userManager.HasPasswordAsync(user))
            return RedirectToAction(nameof(ChangePassword));

        const string failed = "We couldn't send the link. Try again later.";
        if (!user.IsActive || !user.EmailConfirmed || string.IsNullOrWhiteSpace(user.Email))
        {
            TempData["ErrorMessage"] = failed;
            return RedirectToAction(nameof(ChangePassword));
        }

        var cooldownKey = "set-password:" + user.Id;
        if (memoryCache.TryGetValue(cooldownKey, out _))
        {
            TempData["StatusMessage"] = SetPasswordLinkSent;
            return RedirectToAction(nameof(ChangePassword));
        }
        memoryCache.Set(cooldownKey, true, ForgotPasswordCooldown);

        var sent = await passwordReset.CanResetOwnPasswordAsync(user.Id, cancellationToken) &&
                   (await passwordResetLinkMailer.SendAsync(user.Id, SiteUrl, cancellationToken)).Status == TemporaryPasswordMailStatus.Sent;
        if (!sent)
            memoryCache.Remove(cooldownKey);
        TempData[sent ? "StatusMessage" : "ErrorMessage"] = sent ? SetPasswordLinkSent : failed;
        return RedirectToAction(nameof(ChangePassword));
    }

    private const string SetPasswordLinkSent = "Check your email for a link to set your password.";

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null)
            return Challenge();
        if (!await userManager.HasPasswordAsync(user))
            return RedirectToAction(nameof(ChangePassword));
        if (!ModelState.IsValid)
            return View(model);

        // Identity persists this flag with the password hash in its single user update.
        var previousMustChangePassword = user.MustChangePassword;
        user.MustChangePassword = false;
        var changed = await userManager.ChangePasswordAsync(user, model.CurrentPassword, model.NewPassword);
        if (!changed.Succeeded)
        {
            user.MustChangePassword = previousMustChangePassword;
            foreach (var error in changed.Errors)
                ModelState.AddModelError(string.Empty, localizer[error.Description].Value);
            return View(model);
        }

        // The security stamp changed with the password; refresh the cookie so the user stays signed in.
        await signInManager.RefreshSignInAsync(user);
        return RedirectToAction("Index", "Home");
    }

    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await signInManager.SignOutAsync();
        return RedirectToAction("Index", "Home");
    }
}
