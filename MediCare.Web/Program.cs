using MediCare.Infrastructure;
using MediCare.Infrastructure.DemoData;
using MediCare.Infrastructure.Identity;
using MediCare.Web;
using MediCare.Web.Filters;
using MediCare.Web.Middleware;
using MediCare.Web.RateLimiting;
using MediCare.Web.Models;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;

// English (US) formatting everywhere, whatever the server's own language: 12-hour times read "2:30 PM", never "٢:٣٠ م".
var english = System.Globalization.CultureInfo.GetCultureInfo("en-US");
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = english;
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = english;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddMediCare(builder.Configuration);
GoogleSignIn.Register(builder.Services, builder.Configuration);
builder.Services.ConfigureApplicationCookie(options => AuthCookiePolicy.Apply(options.Cookie, builder.Environment.IsDevelopment()));
builder.Services.AddMediCareRateLimiting(RateLimitingOptions.Load(builder.Configuration));
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
builder.Services.AddControllersWithViews(options =>
{
    options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
})
    .AddViewLocalization()
    .AddDataAnnotationsLocalization(options =>
        options.DataAnnotationLocalizerProvider = (_, factory) => factory.Create(typeof(SharedResource)));

// Arabic keeps Latin digits and "." decimals (Egyptian Arabic formatting otherwise), so model binding and the
// client scripts that parse numbers keep working; dates and month names still come from ar-EG.
var arabicEgypt = SupportedLanguages.ArabicEgypt;
builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    options.DefaultRequestCulture = new RequestCulture(english, english);
    options.SupportedCultures = [english, arabicEgypt];
    options.SupportedUICultures = [english, CultureInfo.GetCultureInfo("ar")];
    options.RequestCultureProviders.Clear();
    options.RequestCultureProviders.Add(new CustomRequestCultureProvider(context =>
        Task.FromResult(LanguagePreference.Current(context) == LanguagePreference.Arabic
            ? new ProviderCultureResult("ar-EG", "ar")
            : null)));
});
// Razor encodes everything outside Basic Latin as numeric entities by default; let Arabic through as real characters
// (smaller pages, readable source). Other characters (such as the curly apostrophe) are encoded exactly as before.
builder.Services.AddWebEncoders(options =>
    options.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(
        System.Text.Unicode.UnicodeRanges.BasicLatin, System.Text.Unicode.UnicodeRanges.Arabic));
builder.Services.AddAuthorization();
builder.Services.AddHsts(options => options.MaxAge = TimeSpan.FromDays(365));

var app = builder.Build();

// Outside Development the clinic must really send email. Without the Gmail App Password every sign-up code and
// temporary password would only be written to the server log, so refuse to start instead.
if (!app.Environment.IsDevelopment() &&
    !app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<MediCare.Infrastructure.Email.EmailOptions>>().Value.CanSend)
{
    throw new InvalidOperationException(
        "Email:Password is not set. Outside Development the app needs it to send verification codes and temporary passwords.");
}

// The BootstrapAdmin keys are needed only until the first Admin exists; after that they can be removed from the server.
await InitialAdminSeeder.SeedAsync(app.Services, InitialAdminSettings.FromConfigurationIfPresent(builder.Configuration));

// `dotnet run -- --seed-demo` (or the "seed-demo-data" launch profile) adds the demo data set and exits.
if (args.Contains("--seed-demo", StringComparer.OrdinalIgnoreCase))
{
    if (!app.Environment.IsDevelopment())
        throw new InvalidOperationException("Demo data can be seeded only in the Development environment.");
    var demo = await DemoDataSeeder.SeedAsync(app.Services);
    Console.WriteLine(demo.Summary);
    Console.WriteLine((await DemoTodayRefresher.RefreshAsync(app.Services)).Summary);
    return;
}

// `dotnet run -- --seed-demo-today` puts a fresh live queue on today's board for the demo doctors and exits.
if (args.Contains("--seed-demo-today", StringComparer.OrdinalIgnoreCase))
{
    if (!app.Environment.IsDevelopment())
        throw new InvalidOperationException("Demo data can be seeded only in the Development environment.");
    Console.WriteLine((await DemoTodayRefresher.RefreshAsync(app.Services)).Summary);
    return;
}

app.UseMiddleware<SecurityHeadersMiddleware>();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    // One year (set with AddHsts above) instead of the 30-day default.
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseRequestLocalization();
app.UseRouting();
app.UseRateLimiter();

app.UseAuthentication();
app.UseMiddleware<MustChangePasswordMiddleware>();
app.UseAuthorization();

app.MapStaticAssets();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();


app.Run();

public partial class Program { }
