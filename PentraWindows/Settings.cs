using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pentra;

// Stored in %APPDATA%\Pentra\settings.json. Defaults match the macOS app.
public record Settings(
    string? WallpaperPath = null,
    bool IsPaused = false,
    bool IsMuted = true,
    double Volume = 0.5,
    int ScaleMode = 0, // 0 Fill, 1 Fit, 2 Stretch
    double Blur = 0,
    double Brightness = 1,
    double Speed = 1,
    string[]? Playlist = null, // null in files saved before the playlist existed
    int PlaylistInterval = 5, // minutes; 0 never changes the wallpaper
    bool IsShuffle = false,
    int PauseBatteryThreshold = 100, // percent; 0 never pauses, 100 pauses on any battery level
    bool SmartPowerSaving = false,
    bool KeepAwake = true)
{
    // Set by App from the battery state for the renderer; never saved. 0 means full size.
    [JsonIgnore] public int MaxVideoHeight { get; init; }

    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pentra", "settings.json");

    static readonly string[] VideoExtensions = [".mp4", ".mov", ".m4v", ".3gp", ".wmv", ".gif"];
    static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".bmp", ".webp", ".heic"];

    public static readonly string FileFilter =
        "Wallpapers|" + string.Join(";", VideoExtensions.Concat(ImageExtensions).Select(e => "*" + e));

    public static bool IsSupported(string path) =>
        IsVideo(path) || ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    // GIFs count as video so the Pause control applies to them.
    public static bool IsVideo(string path) =>
        VideoExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static Settings Load()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new();
            // Versions before the playlist kept a single wallpaper: it becomes the first playlist item.
            return settings.Playlist == null && settings.WallpaperPath is { } path
                ? settings with { Playlist = [path] }
                : settings;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
    }
}
