using System.Globalization;
using System.IO;
using System.Text.Json;

namespace BrainDeploy;

internal sealed record AppLanguage(string Id, string Name);

internal static class Localization
{
    private const string DefaultLocale = "en";
    internal const string SourceLocale = "zh-Hans";

    public static IReadOnlyList<AppLanguage> Languages { get; } =
    [
        new("", "System / 系统"), new(DefaultLocale, "English"), new(SourceLocale, "简体中文"),
        new("es", "Español"), new("fr", "Français"), new("de", "Deutsch"), new("it", "Italiano"),
        new("pt-BR", "Português (Brasil)"), new("ru", "Русский"), new("ja", "日本語"), new("ko", "한국어")
    ];

    public static string Preference { get; private set; } = "";
    public static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo(DefaultLocale);
    private static Dictionary<string, string> messages = ReadCatalog(DefaultLocale);
    private static readonly Dictionary<string, string> English = messages;

    private static string PreferenceFile => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "BrainDeploy", "language.txt");

    public static void Initialize()
    {
        string requested = "";
        try
        {
            if (File.Exists(PreferenceFile))
                requested = File.ReadAllText(PreferenceFile).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        Select(requested, CultureInfo.CurrentUICulture);
    }

    internal static string Resolve(string requested, CultureInfo system)
    {
        if (Languages.Any(language => language.Id.Length != 0 && language.Id == requested))
            return requested;
        return system.TwoLetterISOLanguageName switch
        {
            "zh" => SourceLocale,
            "pt" => "pt-BR",
            string candidate when Languages.Any(language => language.Id == candidate) => candidate,
            _ => DefaultLocale
        };
    }

    internal static void Select(string requested, CultureInfo system)
    {
        string locale = Resolve(requested, system);
        messages = locale == DefaultLocale ? English : ReadCatalog(locale);
        Culture = CultureInfo.GetCultureInfo(locale);
        Preference = Languages.Any(language => language.Id == requested) ? requested : "";
    }

    public static void Save(string requested)
    {
        string file = PreferenceFile;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string pending = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, requested);
            File.Move(pending, file, overwrite: true);
        }
        finally { File.Delete(pending); }
        Select(requested, CultureInfo.CurrentUICulture);
    }

    public static string Text(string source, params object?[] values)
    {
        string message = Culture.Name == SourceLocale ? source
            : messages.GetValueOrDefault(source) ?? English.GetValueOrDefault(source) ?? source;
        return values.Length == 0 ? message : string.Format(Culture, message, values);
    }

    internal static Dictionary<string, string> ReadCatalog(string locale)
    {
        using Stream? source = typeof(Localization).Assembly.GetManifestResourceStream($"BrainDeploy.Localization.{locale}.json");
        return source is null ? new() : JsonSerializer.Deserialize<Dictionary<string, string>>(source) ?? new();
    }
}
