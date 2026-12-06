using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MediCare.Tests;

/// <summary>
/// Guards the Arabic resource file: every English key a Phase 1 view asks for has an Arabic entry, placeholders survive
/// translation, and nothing is empty or left in English. Views are added to <see cref="Phase1Views"/> as they are translated.
/// </summary>
public sealed partial class LocalizationResourceTests
{
    // Views whose text is fully wrapped in L["..."]; the list grows batch by batch.
    private static readonly string[] Phase1Views =
    [
        "Views/Shared/_Layout.cshtml",
        "Views/Shared/_LanguageSwitch.cshtml",
        "Views/Shared/_ThemeSwitch.cshtml",
        "Views/Shared/_TempDataAlerts.cshtml",
        "Views/Home/Index.cshtml",
        "Views/Home/Privacy.cshtml",
        "Views/Shared/Error.cshtml",
        "Views/Shared/_NotificationItem.cshtml",
        "Views/Shared/Components/NotificationBell/Default.cshtml",
        "Views/Shared/PasswordReset.cshtml",
        "Views/Shared/AccountCreated.cshtml",
        "Views/Shared/_PrintLayout.cshtml",
        "Views/Account/Login.cshtml",
        "Views/Account/Register.cshtml",
        "Views/Account/_GoogleButton.cshtml",
        "Views/Account/CompleteGoogleAccount.cshtml",
        "Views/Account/VerifyEmail.cshtml",
        "Views/Account/ForgotPassword.cshtml",
        "Views/Account/ResetPassword.cshtml",
        "Views/Account/ChangePassword.cshtml",
        "Views/Account/Profile.cshtml",
        "Views/Account/AccessDenied.cshtml",
        "Views/Doctors/Index.cshtml",
        "Views/Doctors/Details.cshtml",
        "Views/Appointments/Book.cshtml",
        "Views/Appointments/Mine.cshtml",
        "Views/Appointments/Reschedule.cshtml",
        "Views/Appointments/_PatientAppointmentTable.cshtml",
        "Views/Medical/History.cshtml",
        "Views/Medical/ActivePrescriptions.cshtml",
        "Views/Notifications/Index.cshtml",
        "Views/Shared/_MedicalVisits.cshtml",
        "Views/Shared/_MedicalAttachments.cshtml",
        "Views/Shared/PrescriptionPrint.cshtml",
    ];

    // Brand names and symbols that read the same in Arabic.
    private static readonly HashSet<string> SameInArabic = new(StringComparer.Ordinal) { "MediCare", "OK" };

    [Fact]
    public void Every_key_used_in_a_phase_1_view_has_an_arabic_entry()
    {
        var entries = ArabicEntries();
        var root = WebRoot();
        var missing = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var view in Phase1Views)
        {
            var path = Path.Combine(root, view);
            Assert.True(File.Exists(path), $"Listed view not found: {view}");
            foreach (Match match in KeyRegex().Matches(File.ReadAllText(path)))
            {
                var key = match.Groups[1].Value.Replace("\\\"", "\"", StringComparison.Ordinal);
                if (!entries.ContainsKey(key))
                    missing.Add($"{view}: {key}");
            }
        }

        Assert.True(missing.Count == 0, "Missing Arabic entries:\n" + string.Join("\n", missing));
    }

    [Fact]
    public void Arabic_entries_keep_their_placeholders()
    {
        var broken = ArabicEntries()
            .Where(entry => Placeholders(entry.Key).SequenceEqual(Placeholders(entry.Value)) is false)
            .Select(entry => $"{entry.Key} => {entry.Value}")
            .ToList();

        Assert.True(broken.Count == 0, "Placeholders differ between English key and Arabic text:\n" + string.Join("\n", broken));
    }

    [Fact]
    public void No_arabic_entry_is_empty_or_identical_to_its_english_key()
    {
        var bad = ArabicEntries()
            .Where(entry => string.IsNullOrWhiteSpace(entry.Value) || (entry.Key == entry.Value && !SameInArabic.Contains(entry.Key)))
            .Select(entry => entry.Key)
            .ToList();

        Assert.True(bad.Count == 0, "Empty or untranslated Arabic entries:\n" + string.Join("\n", bad));
    }

    [Fact]
    public void Resource_keys_are_unique()
    {
        var duplicates = Document().Root!.Elements("data")
            .Select(data => (string?)data.Attribute("name") ?? string.Empty)
            .GroupBy(name => name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        Assert.True(duplicates.Count == 0, "Duplicate resource keys:\n" + string.Join("\n", duplicates));
    }

    private static List<string> Placeholders(string text) =>
        PlaceholderRegex().Matches(text).Select(match => match.Value).Distinct().Order(StringComparer.Ordinal).ToList();

    private static Dictionary<string, string> ArabicEntries()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var data in Document().Root!.Elements("data"))
            result[(string?)data.Attribute("name") ?? string.Empty] = (string?)data.Element("value") ?? string.Empty;
        return result;
    }

    private static XDocument Document() =>
        XDocument.Load(Path.Combine(WebRoot(), "Resources", "SharedResource.ar.resx"));

    private static string WebRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "MediCare.Web", "MediCare.Web.csproj");
            if (File.Exists(candidate))
                return Path.Combine(directory.FullName, "MediCare.Web");
            directory = directory.Parent;
        }

        throw new InvalidOperationException("MediCare.Web was not found above the test output folder.");
    }

    [GeneratedRegex(@"\bL\[""((?:[^""\\]|\\.)*)""")]
    private static partial Regex KeyRegex();

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex PlaceholderRegex();
}
