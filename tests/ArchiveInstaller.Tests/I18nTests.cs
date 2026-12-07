using ArchiveInstaller.Core.I18n;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class I18nTests
{
    [Fact]
    public void FormatsNamedPlaceholdersAndEscapedPercents()
    {
        var formatted = I18n.Translate("Installed %{name}", ("name", "Blender"));
        Assert.Contains("Blender", formatted, StringComparison.Ordinal);

        var percent = I18n.Translate("Progress: %{pct}%%", ("pct", 42));
        Assert.Contains("42%", percent, StringComparison.Ordinal);
    }

    [Fact]
    public void TranslatesMessagesInGermanWhenMoCatalogIsCompiled()
    {
        var localeDir = I18n.DefaultLocaleDir();
        var deMo = Path.Combine(localeDir, "de", "LC_MESSAGES", $"{I18n.Domain}.mo");
        if (!File.Exists(deMo))
        {
            return;
        }

        var prevLang = Environment.GetEnvironmentVariable("LANGUAGE");
        var prevOverride = Environment.GetEnvironmentVariable("ARCHIVE_INSTALLER_LANGUAGE");
        var prevLocale = I18n.QueryLocale();
        try
        {
            // glibc intentionally suppresses LANGUAGE lookups under C/POSIX/C.UTF-8 locales.
            // Minimal build containers only install C/C.UTF-8; skip catalog lookup there.
            if (!I18n.TrySetLocale("de_DE.UTF-8") && !I18n.TrySetLocale("en_US.UTF-8"))
            {
                return;
            }

            I18n.SetProcessEnv("ARCHIVE_INSTALLER_LANGUAGE", "de");
            I18n.Setup(localeDir);
            var translated = I18n.Translate("Choose Archive…");
            Assert.NotEqual("Choose Archive…", translated);
        }
        finally
        {
            I18n.SetProcessEnv("ARCHIVE_INSTALLER_LANGUAGE", prevOverride);
            I18n.SetProcessEnv("LANGUAGE", prevLang);
            if (!string.IsNullOrEmpty(prevLocale))
            {
                I18n.TrySetLocale(prevLocale);
            }
        }
    }
}
