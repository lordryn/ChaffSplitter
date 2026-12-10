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

    private readonly string _settingsFilePath;

    public SettingsService(string? customSettingsFilePath = null)
    {
        _settingsFilePath = string.IsNullOrWhiteSpace(customSettingsFilePath)
            ? SettingsFilePath
            : customSettingsFilePath;
    }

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
            if (File.Exists(_settingsFilePath))
            {
                var json = File.ReadAllText(_settingsFilePath);
                bool hasPlaintextSecrets = DpapiSecretProtector.JsonHasPlaintextSecrets(
                    json,
                    nameof(AppSettings.RemoteApiKey),
                    nameof(AppSettings.DiscordClientSecret));

                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    bool migrated = hasPlaintextSecrets;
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
            var dir = Path.GetDirectoryName(_settingsFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(Current, JsonOptions);
            var tmpPath = _settingsFilePath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, _settingsFilePath, overwrite: true);
            SettingsChanged?.Invoke(Current);
        }
        catch
        {
            // Ignore transient IO locks
        }
    }
}
