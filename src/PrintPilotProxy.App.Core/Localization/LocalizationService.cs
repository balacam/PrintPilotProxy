using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Resources;

namespace PrintPilotProxy.App.Localization;

/// <summary>
/// Central UI localization service backed by the Strings satellite resources.
/// Exposes a live indexer so WPF bindings update automatically when the
/// culture changes. Thread-safe for reads after construction.
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    public const string DefaultCultureName = "en";

    /// <summary>The 13 UI languages supported by PrintPilotProxy.</summary>
    public static readonly IReadOnlyList<string> SupportedCultureNames = new[]
    {
        "en-US", "de-DE", "fr-FR", "es-ES", "pt-BR", "it-IT", "nl-NL", "tr-TR", "pl-PL", "ro-RO", "bg-BG", "cs-CZ", "sv-SE"
    };

    /// <summary>Display names for the Language page (native language names).</summary>
    public static readonly IReadOnlyList<(string CultureName, string DisplayName)> SupportedLanguages = new[]
    {
        ("system", "System Default"),
        ("en-US", "English"),
        ("de-DE", "Deutsch"),
        ("fr-FR", "Français"),
        ("es-ES", "Español"),
        ("pt-BR", "Português"),
        ("it-IT", "Italiano"),
        ("nl-NL", "Nederlands"),
        ("tr-TR", "Türkçe"),
        ("pl-PL", "Polski"),
        ("ro-RO", "Română"),
        ("bg-BG", "Български"),
        ("cs-CZ", "Čeština"),
        ("sv-SE", "Svenska")
    };

    public static LocalizationService Instance { get; } = new();

    private readonly ResourceManager _resources;
    private readonly CultureInfo _systemCulture;
    private CultureInfo _culture;

    private LocalizationService()
    {
        _resources = new ResourceManager(
            "PrintPilotProxy.App.Resources.Strings",
            typeof(LocalizationService).Assembly);
        var systemCulture = CultureInfo.CurrentUICulture;
        _systemCulture = IsSupported(systemCulture) ? systemCulture : new CultureInfo(DefaultCultureName);
        _culture = _systemCulture;
    }

    /// <summary>The currently selected culture.</summary>
    public CultureInfo CurrentCulture => _culture;

    /// <summary>Changes whenever translated strings need to be read again.</summary>
    public int TranslationRevision { get; private set; }

    /// <summary>Live look-up of a localized string.</summary>
    public string this[string key] => GetString(key);

    public string GetString(string key)
    {
        foreach (var suffix in _keyVariants)
        {
            var variant = Lookup(key + suffix);
            if (variant is not null)
            {
                return variant;
            }
        }

        return Lookup(key) ?? key;
    }

    private string? Lookup(string key)
    {
        try
        {
            return _resources.GetString(key, _culture);
        }
        catch (MissingManifestResourceException)
        {
            return null;
        }
    }

    private string[] _keyVariants = Array.Empty<string>();

    /// <summary>The key suffixes tried before a plain key, in order (empty unless an app sets them).</summary>
    public IReadOnlyList<string> KeyVariants => _keyVariants;

    /// <summary>
    /// Makes every look-up try <c>key + suffix</c> first, for each suffix in order, then the key itself. The desktop app
    /// uses it so that text naming Windows-only things ("Windows Service", "Named Pipe", "sc start") has a Linux or
    /// macOS wording (".Linux"/".MacOS", then ".Unix") and wording for itself (".Desktop") where the WPF text names WPF.
    /// The WPF app never calls it, so every string it shows is exactly what it showed before. Variant keys are ordinary
    /// keys in Strings.resx and in every translation.
    /// </summary>
    public void UseKeyVariants(params string[] suffixes)
    {
        _keyVariants = suffixes?.Where(s => !string.IsNullOrEmpty(s)).ToArray() ?? Array.Empty<string>();
        NotifyTranslationChanged();
    }

    /// <summary>The variant suffixes for an operating system: none on Windows, ".Linux"/".MacOS" then ".Unix" elsewhere.</summary>
    public static string[] PlatformKeyVariants(bool isWindows, bool isMacOS)
        => isWindows ? Array.Empty<string>() : new[] { isMacOS ? ".MacOS" : ".Linux", ".Unix" };

    /// <summary>Localized string formatted with the current culture.</summary>
    public string GetFormat(string key, params object?[] args)
    {
        var template = GetString(key);
        try { return string.Format(_culture, template, args); }
        catch (FormatException) { return template; }
    }

    /// <summary>
    /// Applies the given culture. Null or empty selects the system UI culture;
    /// an unsupported or unknown name is ignored. Notifies all bindings.
    /// </summary>
    public void SetCulture(string? cultureName)
    {
        CultureInfo? target = null;
        if (string.IsNullOrWhiteSpace(cultureName) || cultureName == "system")
        {
            target = _systemCulture;
        }
        else
        {
            try
            {
                var candidate = new CultureInfo(cultureName);
                if (IsSupported(candidate))
                    target = candidate;
            }
            catch (CultureNotFoundException) { /* fall through */ }
        }

        if (target == null || Equals(target, _culture))
            return;

        _culture = target;
        CultureInfo.CurrentCulture = _culture;
        CultureInfo.CurrentUICulture = _culture;
        NotifyTranslationChanged();
    }

    private void NotifyTranslationChanged()
    {
        TranslationRevision++;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public static bool IsSupported(CultureInfo culture)
    {
        var name = culture.Name;
        foreach (var supported in SupportedCultureNames)
        {
            if (string.Equals(supported, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Raised with an empty property name whenever the culture changes.</summary>
    public event PropertyChangedEventHandler? PropertyChanged;
}
