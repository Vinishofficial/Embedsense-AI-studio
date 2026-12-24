using System.Text.Json;
using System.Text.Json.Serialization;
using ElectroFlow.App.Services.AI.Models;

namespace ElectroFlow.App.Services.AI.History;

/// <summary>
/// Persists non-secret AI settings to LocalApplicationData JSON.
/// Never stores or serializes API keys.
/// </summary>
public sealed class AiSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly string _storageDir;

    public AiSettingsStore(string? storageDirectory = null)
    {
        _storageDir = storageDirectory ?? Security.AiCredentialStore.DefaultStorageDirectory;
    }

    public string SettingsFilePath => Path.Combine(_storageDir, "ai_settings.json");

    public AiProviderSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
                return new AiProviderSettings();

            string json = File.ReadAllText(SettingsFilePath);
            var loaded = JsonSerializer.Deserialize<AiProviderSettings>(json, JsonOptions);
            return loaded ?? new AiProviderSettings();
        }
        catch
        {
            return new AiProviderSettings();
        }
    }

    public void Save(AiProviderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Directory.CreateDirectory(_storageDir);
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(SettingsFilePath, json);
    }
}
