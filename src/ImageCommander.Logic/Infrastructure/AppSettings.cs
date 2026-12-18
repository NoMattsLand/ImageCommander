using System.Text.Json;

namespace ImageCommander.Logic.Infrastructure;

public sealed class KnownPhone
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public DateTime? LastImport { get; set; }
}

/// <summary>How "Bilder ansehen" shows the pictures.</summary>
public sealed class ViewerSettings
{
    /// <summary>List, ListWithPictures or Tiles.</summary>
    public string Mode { get; set; } = "Tiles";
    public double TileSize { get; set; } = 160;
    public bool OldestFirst { get; set; }
    /// <summary>Best rated pictures first (then by date); wins over <see cref="OldestFirst"/>.</summary>
    public bool BestFirst { get; set; }
    public bool ShowPreview { get; set; } = true;
    public bool ShowCaptions { get; set; } = true;
    /// <summary>Content search: 0 few, very fitting hits; 1 normal; 2 many.</summary>
    public int ContentBreadth { get; set; } = 1;
}

public sealed class AppSettings
{
    public string DestinationRoot { get; set; } = @"E:\AltPc\___bilder\Camera";
    public bool AutoImport { get; set; } = true;
    public bool IncludeVideos { get; set; }
    public bool IncludeWhatsAppSent { get; set; }
    public List<KnownPhone> Phones { get; set; } = new();
    public ViewerSettings Viewer { get; set; } = new();
    /// <summary>Album folders are updated as soon as an album changes.</summary>
    public bool AlbumsAutoSync { get; set; }
}

public static class AppPaths
{
    /// <summary>%AppData%\ImageCommander, or the folder in the environment variable IMAGECOMMANDER_DATA (for trying
    /// the app with other settings and an other archive without touching the real ones).</summary>
    public static string DataDirectory { get; } =
        Environment.GetEnvironmentVariable("IMAGECOMMANDER_DATA") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ImageCommander");

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    public static string LogDirectory => Path.Combine(DataDirectory, "logs");

    public static string LedgerFile(string phoneKey)
    {
        var safe = string.Concat(phoneKey.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        if (safe.Length > 80) safe = safe[..80];
        return Path.Combine(DataDirectory, "ledgers", safe + ".txt");
    }
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), Json) ?? new();
        }
        catch (JsonException) { /* corrupt file: start with defaults */ }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(AppPaths.DataDirectory);
        var tmp = AppPaths.SettingsFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
        File.Move(tmp, AppPaths.SettingsFile, overwrite: true);
    }
}

/// <summary>Appends lines to a daily log file in %AppData%\ImageCommander\logs.</summary>
public static class FileLog
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.LogDirectory);
                File.AppendAllText(Path.Combine(AppPaths.LogDirectory, $"{DateTime.Now:yyyy-MM-dd}.log"),
                    $"{DateTime.Now:HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch { /* logging must never break an import */ }
    }
}
