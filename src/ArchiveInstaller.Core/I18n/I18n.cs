using System.Globalization;
using System.Runtime.InteropServices;

namespace ArchiveInstaller.Core.I18n;

public static partial class I18n
{
    public const string Domain = VersionInfo.AppId;

    private const int LcMessages = 5;
    private const int LcAll = 6;

    [LibraryImport("libc", EntryPoint = "setlocale", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint NativeSetLocale(int category, string? locale);

    [LibraryImport("libc", EntryPoint = "bindtextdomain", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint NativeBindTextDomain(string domainName, string dirName);

    [LibraryImport("libc", EntryPoint = "bind_textdomain_codeset", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint NativeBindTextDomainCodeset(string domainName, string codeset);

    [LibraryImport("libc", EntryPoint = "dgettext", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint NativeDGettext(string domainName, string messageId);

    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int NativeSetEnv(string name, string value, int overwrite);

    [LibraryImport("libc", EntryPoint = "unsetenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int NativeUnsetEnv(string name);

    public static string? QueryLocale()
    {
        var ptr = NativeSetLocale(LcAll, null);
        return ptr == 0 ? null : Marshal.PtrToStringUTF8(ptr);
    }

    public static bool TrySetLocale(string locale) => NativeSetLocale(LcAll, locale) != 0;

    public static void SetProcessEnv(string name, string? value)
    {
        Environment.SetEnvironmentVariable(name, value);
        if (value is null)
        {
            _ = NativeUnsetEnv(name);
        }
        else
        {
            _ = NativeSetEnv(name, value, 1);
        }
    }

    public static void Setup(string? localeDir = null)
    {
        var dir = localeDir ?? DefaultLocaleDir();
        if (NativeSetLocale(LcAll, string.Empty) == 0)
        {
            NativeSetLocale(LcAll, "C");
        }

        var overrideLang = Environment.GetEnvironmentVariable("ARCHIVE_INSTALLER_LANGUAGE");
        if (!string.IsNullOrEmpty(overrideLang))
        {
            SetProcessEnv("LANGUAGE", overrideLang);
            if (overrideLang == "en")
            {
                if (NativeSetLocale(LcMessages, "C.UTF-8") == 0)
                {
                    NativeSetLocale(LcMessages, "C");
                }
            }
        }

        NativeBindTextDomain(Domain, dir);
        NativeBindTextDomainCodeset(Domain, "UTF-8");
    }

    public static string DefaultLocaleDir()
    {
        var exeDir = AppContext.BaseDirectory;
        foreach (var candidate in new[]
                 {
                     Path.GetFullPath(Path.Combine(exeDir, "..", "share", "locale")),
                     Path.GetFullPath(Path.Combine(exeDir, "..", "..", "share", "locale")),
                 })
        {
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        var current = new DirectoryInfo(exeDir);
        while (current is not null)
        {
            var poCandidate = Path.Combine(current.FullName, "po");
            if (File.Exists(Path.Combine(poCandidate, "LINGUAS")))
            {
                return poCandidate;
            }

            current = current.Parent;
        }

        return Path.GetFullPath(Path.Combine(exeDir, "po"));
    }

    public static void BindToolkitDomains()
    {
        var directory = DefaultLocaleDir();
        if (!Directory.Exists(directory))
        {
            return;
        }

        string[] domains = ["gtk40", "libadwaita", "glib20"];
        foreach (var domain in domains)
        {
            var found = Directory.EnumerateDirectories(directory)
                .Any(langDir => File.Exists(Path.Combine(langDir, "LC_MESSAGES", $"{domain}.mo")));
            if (!found)
            {
                continue;
            }

            NativeBindTextDomain(domain, directory);
            NativeBindTextDomainCodeset(domain, "UTF-8");
        }
    }

    public static string Translate(string message)
    {
        var ptr = NativeDGettext(Domain, message);
        return ptr == 0 ? message : (Marshal.PtrToStringUTF8(ptr) ?? message);
    }

    public static string Translate(string message, params (string Key, object? Value)[] values)
    {
        var translated = Translate(message);
        if (values.Length == 0)
        {
            return translated;
        }

        return FormatNamed(translated, values);
    }

    public static string T(string message) => Translate(message);

    public static string T(string message, params (string Key, object? Value)[] values) => Translate(message, values);

    private static string FormatNamed(string template, params (string Key, object? Value)[] values)
    {
        var result = template;
        foreach (var (key, value) in values)
        {
            var text = value switch
            {
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                null => string.Empty,
                _ => value.ToString() ?? string.Empty,
            };
            result = result.Replace($"%{{{key}}}", text, StringComparison.Ordinal);
        }

        // Preserve Crystal printf-style escaped percent signs ("%%" -> "%") in catalogs.
        return result.Replace("%%", "%", StringComparison.Ordinal);
    }
}
