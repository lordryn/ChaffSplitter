using System;
using System.IO;
using System.Text.Json;
using ChaffSplitter.Models;

namespace ChaffSplitter.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string AppDataFolder
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ChaffSplitter");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string ModelsFolder
    {
        get
        {
            var dir = Path.Combine(AppDataFolder, "models");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string SettingsFilePath => Path.Combine(AppDataFolder, "settings.json");

    public AppSettings Current { get; private set; } = new();

    public event Action<AppSettings>? SettingsChanged;

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    bool migrated = false;
                    if (loaded.SilenceSplitMs < 340)
                    {
                        loaded.SilenceSplitMs = 420;
                        migrated = true;
                    }

                    if (loaded.SchemaVersion < 6)
                    {
                        loaded.SchemaVersion = 6;
                        migrated = true;
                    }

                    if (string.IsNullOrWhiteSpace(loaded.DiscordClientId))
                    {
                        loaded.DiscordClientId = AppSettings.DefaultDiscordClientId;
                        migrated = true;
                    }

                    Current = loaded;
                    if (migrated)
                        Save();
                    return Current;
                }
            }
        }
        catch
        {
            // Fall back to defaults if corrupted
        }

        Current = new AppSettings();
        Save();
        return Current;
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(Current, JsonOptions);
            File.WriteAllText(SettingsFilePath, json);
            SettingsChanged?.Invoke(Current);
        }
        catch
        {
            // Ignore transient IO locks
        }
    }
}
