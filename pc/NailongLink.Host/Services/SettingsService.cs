using System.IO;
using System.Text.Json;
using NailongLink.Host.Models;

namespace NailongLink.Host.Services;

public sealed class SettingsService
{
    public static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NailongLink");

    private static readonly string SettingsPath = Path.Combine(DataDir, "settings.json");

    public AppSettings Load()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath).TrimStart('\uFEFF');
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null) return loaded;
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch { }
    }
}
