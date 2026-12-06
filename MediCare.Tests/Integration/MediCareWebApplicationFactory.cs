using System.Security.Claims;
using MediCare.Application.Abstractions;
using MediCare.Infrastructure.Persistence;
using MediCare.Infrastructure.Storage;
using MediCare.Web.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace MediCare.Tests.Integration;

/// <summary>
/// Runs the real MediCare.Web application in-process against a disposable LocalDB database.
/// Configuration overrides are in memory only; the configured MediCare database is never touched.
/// The host runs as "Development" with an https base address, so the Secure auth cookie is sent back by the test client.
/// </summary>
public sealed class MediCareWebApplicationFactory : WebApplicationFactory<Program>
{
    public const string AdminEmail = "page-tests-admin@example.invalid";
    public const string AdminPassword = "PageTests-Admin-Pa55word!";
    public const string AdminFullName = "Page Test Administrator";
    public const string ClinicTimeZoneId = "Africa/Cairo";
    public static readonly Uri BaseAddress = new("https://localhost");

    private readonly IntegrationDatabase _database;
    private readonly string _storagePath;
    private readonly int _authPermitLimit;
    private readonly int _authWindowSeconds;

    /// <param name="authPermitLimit">Sign-in and password-change POSTs allowed per client per window. Large by default.</param>
    /// <param name="authWindowSeconds">Length of the sign-in rate-limit window.</param>
    public MediCareWebApplicationFactory(int authPermitLimit = 100_000, int authWindowSeconds = 60)
    {
        _authPermitLimit = authPermitLimit;
        _authWindowSeconds = authWindowSeconds;
        _storagePath = Path.Combine(Path.GetTempPath(), "medicare-page-tests-" + Guid.NewGuid().ToString("N"));
        // Created before the host starts: Program seeds the bootstrap Admin at startup and that needs the schema.
        _database = IntegrationDatabase.CreateAndMigrate();
    }

    public string DatabaseName => _database.DatabaseName;

    /// <summary>Every email the app sent through this host.</summary>
    public CapturingEmailSender Emails { get; } = new();

    /// <summary>Client that keeps its own cookie jar and never follows redirects, so tests can assert each redirect.</summary>
    public HttpClient CreateSessionClient() =>
        CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true,
            BaseAddress = BaseAddress
        });

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseContentRoot(FindWebProjectDirectory());

        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:MediCare"] = _database.ConnectionString,
                ["Clinic:TimeZoneId"] = ClinicTimeZoneId,
                ["BootstrapAdmin:Email"] = AdminEmail,
                ["BootstrapAdmin:Password"] = AdminPassword,
                ["BootstrapAdmin:FullName"] = AdminFullName,
                ["MedicalFiles:StoragePath"] = _storagePath
            });
        });

        builder.ConfigureTestServices(services =>
        {
            // Program reads the connection string and the rate-limit values while it registers its services, before these
            // in-memory overrides are visible to it. Both registrations are therefore replaced here, so the host can only
            // reach the disposable database and uses the test limits.
            services.RemoveAll<DbContextOptions<MediCareDbContext>>();
            services.AddDbContext<MediCareDbContext>(options => options.UseSqlServer(_database.ConnectionString));

            // Medical files are stored in a temp folder for this host only, never under the web project.
            services.RemoveAll<IMedicalFileStore>();
            services.AddSingleton<IMedicalFileStore>(new FileSystemMedicalFileStore(_storagePath));
            // The policies are registered once by Program; drop that registration so the test limits can be registered instead.
            services.RemoveAll<Microsoft.Extensions.Options.IConfigureOptions<Microsoft.AspNetCore.RateLimiting.RateLimiterOptions>>();
            services.AddMediCareRateLimiting(new RateLimitingOptions
            {
                Auth = new RateLimitRule { PermitLimit = _authPermitLimit, WindowSeconds = _authWindowSeconds },
                Register = new RateLimitRule { PermitLimit = 100_000, WindowSeconds = 3600 },
                Otp = new RateLimitRule { PermitLimit = 100_000, WindowSeconds = 600 }
            });

            // Verification emails are captured in memory so tests can read the code.
            services.RemoveAll<MediCare.Infrastructure.Email.IEmailSender>();
            services.AddSingleton<MediCare.Infrastructure.Email.IEmailSender>(Emails);

            // The disruption maintenance loop would run timers against the test database; the tests do not need it.
            services.RemoveAll<IHostedService>();

            // The test host runs in Development and loads MediCare.Web's user-secrets, so once the Google keys are set
            // there, Program would register the Google scheme and the tests would depend on the developer's machine.
            // Take the scheme out so "Google is not configured" is always what the tests see.
            services.PostConfigure<Microsoft.AspNetCore.Authentication.AuthenticationOptions>(options =>
            {
                if (options.Schemes is List<Microsoft.AspNetCore.Authentication.AuthenticationSchemeBuilder> schemes)
                    schemes.RemoveAll(scheme => scheme.Name == MediCare.Web.GoogleSignIn.Scheme);
            });

            // Stand-in for the Google round trip, in the test host only: signs the external cookie in with the claims
            // Google would return, so the app's callback runs unchanged.
            services.AddSingleton<IStartupFilter, FakeExternalLoginStartupFilter>();
        });
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            if (disposing)
            {
                _database.Dispose();
                TryDeleteStorage();
            }
        }
    }

    private void TryDeleteStorage()
    {
        try
        {
            if (Directory.Exists(_storagePath))
                Directory.Delete(_storagePath, recursive: true);
        }
        catch (IOException)
        {
            // A file still held open by a finished request must not fail the test run; the temp folder is outside the repo.
        }
    }

    private static string FindWebProjectDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "MediCare.slnx")))
                return Path.Combine(directory.FullName, "MediCare.Web");
        }
        throw new InvalidOperationException("The solution folder (MediCare.slnx) could not be found above the test output folder.");
    }
}

/// <summary>
/// GET /__test/external-login?sub=&amp;email=&amp;name=&amp;verified= signs into the Identity external cookie as if Google had
/// answered. Email and the verified claim are left out when their query value is empty or missing.
/// </summary>
internal sealed class FakeExternalLoginStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, pipeline) =>
        {
            if (!context.Request.Path.Equals("/__test/external-login", StringComparison.Ordinal))
            {
                await pipeline();
                return;
            }

            var query = context.Request.Query;
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, query["sub"].ToString()) };
            if (!string.IsNullOrEmpty(query["email"]))
                claims.Add(new Claim(ClaimTypes.Email, query["email"].ToString()));
            if (!string.IsNullOrEmpty(query["name"]))
                claims.Add(new Claim(ClaimTypes.Name, query["name"].ToString()));
            if (!string.IsNullOrEmpty(query["verified"]))
                claims.Add(new Claim(MediCare.Web.GoogleSignIn.EmailVerifiedClaim, query["verified"].ToString()));

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "Google"));
            var properties = new AuthenticationProperties();
            properties.Items["LoginProvider"] = "Google";
            await context.SignInAsync(IdentityConstants.ExternalScheme, principal, properties);
            context.Response.StatusCode = StatusCodes.Status200OK;
        });
        next(app);
    };
}

/// <summary>Keeps sent emails in memory instead of sending them.</summary>
public sealed class CapturingEmailSender : MediCare.Infrastructure.Email.IEmailSender
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<MediCare.Infrastructure.Email.EmailMessage> _sent = new();

    public IReadOnlyList<MediCare.Infrastructure.Email.EmailMessage> Sent => _sent.ToArray();

    public Task SendAsync(MediCare.Infrastructure.Email.EmailMessage message, CancellationToken cancellationToken)
    {
        _sent.Enqueue(message);
        return Task.CompletedTask;
    }

    /// <summary>The 6-digit code from the latest email to <paramref name="address"/>.</summary>
    public string LatestCodeFor(string address)
    {
        var message = Sent.Last(item => string.Equals(item.ToAddress, address, StringComparison.OrdinalIgnoreCase));
        var match = System.Text.RegularExpressions.Regex.Match(message.Subject, @"^(\d{3}) (\d{3})");
        return match.Groups[1].Value + match.Groups[2].Value;
    }
}
