using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Windows.ApplicationModel.Resources;

namespace Akiroute.Helpers;

/// <summary>
/// Static localization helper for unpackaged WinUI 3 apps. Strings come from the
/// Strings/{locale}/Resources.resw files; the language is negotiated locally
/// from the Windows UI language because MRT Core's default context on unpackaged
/// apps can resolve to en-US even when the Windows display language (and the
/// Chinese XAML literals) are zh-CN — which split the UI into Chinese chrome and
/// English code-side strings. The resw folder matching the negotiated language
/// is authoritative; <see cref="ResourceLoader"/> is only a fallback (e.g. when
/// loose resw files are absent), and unit tests work off the en-US dictionary.
///
/// Usage in code-behind / view models:
/// <code>string text = Loc.Get("Status.Connected");</code>
///
/// 静态本地化辅助类。未打包应用的 MRT Core 默认语言上下文可能解析到 en-US，
/// 与中文 XAML 造成中英文混排，因此语言在本地协商（取 Windows UI 语言）：
/// 先查协商语言对应的 resw 字典，ResourceLoader 仅作回退，单元测试走
/// en-US 字典回退。
/// </summary>
public static class Loc
{
    private static readonly ResourceLoader? s_loader = CreateLoader();
    private static readonly string s_language = ResolveLanguageFolder();
    private static readonly Dictionary<string, string> s_localized = LoadResw(s_language);
    private static readonly Dictionary<string, string> s_english = s_language == "en-US"
        ? s_localized
        : LoadResw("en-US");

    /// <summary>Keys already reported as missing — each is logged only once.</summary>
    private static readonly HashSet<string> s_reportedMisses = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns the localized string for <paramref name="key"/>, or the key itself
    /// when the resource is not found (a missing entry renders as its key in the
    /// UI, which is at least diagnosable — and each miss is logged once).
    /// </summary>
    /// <param name="key">The resource key (e.g. "Status.Connected").</param>
    /// <returns>Localized string or the key as fallback.</returns>
    public static string Get(string key)
    {
        // Authoritative: the negotiated language's own resw dictionary.
        if (s_localized.TryGetValue(key, out var localized))
        {
            return localized;
        }

        // Fallback: MRT Core (may resolve a different language than the
        // negotiation when loose resw files are unavailable).
        if (s_loader is not null)
        {
            try
            {
                var value = s_loader.GetString(key);
                // ResourceLoader returns the key itself when not found —
                // treat that as a miss and continue below.
                if (!string.IsNullOrEmpty(value) && value != key)
                {
                    return value;
                }
            }
            catch
            {
                // ResourceLoader threw (e.g. no WinUI runtime); fall through.
            }
        }

        // Last resort for a missing zh entry: the English value.
        if (s_english.TryGetValue(key, out var english))
        {
            return english;
        }

        lock (s_reportedMisses)
        {
            if (s_reportedMisses.Add(key))
            {
                AppLogger.Warn($"[Loc] Missing resource key: {key}");
            }
        }

        return key;
    }

    /// <summary>
    /// Picks the resw folder whose language matches the Windows UI language
    /// (GetUserDefaultUILanguage), falling back to the .NET UI culture and
    /// finally en-US. Only zh-CN and en-US resources are shipped.
    /// </summary>
    private static string ResolveLanguageFolder()
    {
        foreach (var candidate in new[] { GetWindowsUiLanguage(), CultureInfo.CurrentUICulture.Name })
        {
            if (!string.IsNullOrEmpty(candidate) && candidate.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                return "zh-CN";
            }
        }

        return "en-US";
    }

    [DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();

    private static string GetWindowsUiLanguage()
    {
        try
        {
            return CultureInfo.GetCultureInfo(GetUserDefaultUILanguage()).Name;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static ResourceLoader? CreateLoader()
    {
        try
        {
            return new ResourceLoader("Akiroute/Resources");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Parses a resw file directly into a key/value dictionary. Used as the
    /// authoritative lookup because it can be pinned to the negotiated language
    /// (the ResourceLoader cannot), and it also serves unit tests where MRT Core
    /// is unavailable.
    /// </summary>
    private static Dictionary<string, string> LoadResw(string languageFolder)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            // Loose resw next to the executing assembly (build output / package).
            var baseDir = AppContext.BaseDirectory;
            var reswPath = Path.Combine(baseDir, "Strings", languageFolder, "Resources.resw");
            if (!File.Exists(reswPath))
            {
                // Project source directory (unit tests referencing the main project).
                var projectDir = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Akiroute"));
                reswPath = Path.Combine(projectDir, "Strings", languageFolder, "Resources.resw");
            }

            if (!File.Exists(reswPath))
            {
                return dict;
            }

            var doc = XDocument.Load(reswPath);
            foreach (var data in doc.Descendants("data"))
            {
                var name = data.Attribute("name")?.Value;
                var value = data.Element("value")?.Value;
                if (name is not null && value is not null)
                {
                    dict[name] = value;
                }
            }
        }
        catch
        {
            // Swallow: fallback is best-effort.
        }

        return dict;
    }
}
