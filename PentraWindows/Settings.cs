using System.IO;
using System.Text.Json;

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
    double Speed = 1)
{
    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pentra", "settings.json");

    static readonly string[] VideoExtensions = [".mp4", ".mov", ".m4v", ".3gp", ".wmv", ".gif"];

    public const string FileFilter =
        "Wallpapers|*.mp4;*.mov;*.m4v;*.3gp;*.wmv;*.gif;*.jpg;*.jpeg;*.png;*.bmp;*.webp;*.heic";

    // GIFs count as video so the Pause control applies to them.
    public static bool IsVideo(string path) =>
        VideoExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static Settings Load()
    {
        try
        {
            return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new();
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
