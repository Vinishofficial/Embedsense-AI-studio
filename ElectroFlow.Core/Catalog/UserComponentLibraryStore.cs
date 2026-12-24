using System.Text.Json;
using System.Text.Json.Serialization;
using ElectroFlow.Core.Models;

namespace ElectroFlow.Core.Catalog;

public sealed class SavedCustomComponentRecord
{
    public required string TypeId { get; set; }
    public required string DisplayName { get; set; }
    public string Category { get; set; } = "Custom Parts";
    public string DesignatorPrefix { get; set; } = "U";
    public double Width { get; set; } = 140;
    public double Height { get; set; } = 100;
    public double OriginX { get; set; } = 70;
    public double OriginY { get; set; } = 50;
    public List<PinDefinition> Pins { get; set; } = [];
    public Dictionary<string, string> DefaultProperties { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? CustomSvgMarkup { get; set; }
    public string PackageFootprint { get; set; } = "";
    public string Model3DPath { get; set; } = "";
}

/// <summary>
/// Persists user-created and Proteus/CAD-imported components in LocalApplicationData and registers them into ComponentCatalog.
/// </summary>
public static class UserComponentLibraryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static string DefaultLibraryDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ElectroFlow",
        "UserLibrary");

    public static string GetStoreFilePath(string? directory = null)
        => Path.Combine(directory ?? DefaultLibraryDirectory, "user_library.json");

    public static IReadOnlyList<ComponentTemplate> LoadAndRegisterAll(string? directory = null)
    {
        string path = GetStoreFilePath(directory);
        if (!File.Exists(path)) return [];

        try
        {
            string json = File.ReadAllText(path);
            var records = JsonSerializer.Deserialize<List<SavedCustomComponentRecord>>(json, JsonOptions) ?? [];
            var loaded = new List<ComponentTemplate>(records.Count);
            foreach (var rec in records)
            {
                var tmpl = ToTemplate(rec);
                ComponentCatalog.RegisterCustom(tmpl);
                loaded.Add(tmpl);
            }
            return loaded;
        }
        catch
        {
            return [];
        }
    }

    public static void SaveOrUpdate(ComponentTemplate template, string? directory = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ComponentCatalog.RegisterCustom(template);

        string dir = directory ?? DefaultLibraryDirectory;
        Directory.CreateDirectory(dir);
        string path = GetStoreFilePath(dir);

        var records = LoadRecordsInternal(path);
        records.RemoveAll(r => string.Equals(r.TypeId, template.TypeId, StringComparison.OrdinalIgnoreCase));
        records.Add(ToRecord(template));

        File.WriteAllText(path, JsonSerializer.Serialize(records, JsonOptions));
    }

    public static bool Remove(string typeId, string? directory = null)
    {
        bool removedCatalog = ComponentCatalog.UnregisterCustom(typeId);
        string path = GetStoreFilePath(directory);
        if (!File.Exists(path)) return removedCatalog;

        var records = LoadRecordsInternal(path);
        int removedDisk = records.RemoveAll(r => string.Equals(r.TypeId, typeId, StringComparison.OrdinalIgnoreCase));
        if (removedDisk > 0)
            File.WriteAllText(path, JsonSerializer.Serialize(records, JsonOptions));
        return removedCatalog || removedDisk > 0;
    }

    public static void ExportEfcomp(ComponentTemplate template, string filePath)
    {
        var manifest = new ComponentManifest
        {
            TypeId = template.TypeId,
            DisplayName = template.DisplayName,
            Category = template.Category,
            DesignatorPrefix = template.DesignatorPrefix,
            Width = template.Width,
            Height = template.Height,
            OriginX = template.OriginX,
            OriginY = template.OriginY,
            Pins = template.Pins.ToList(),
            DefaultProperties = new Dictionary<string, string>(template.DefaultProperties, StringComparer.OrdinalIgnoreCase)
        };
        if (!string.IsNullOrWhiteSpace(template.CustomSvgMarkup))
            manifest.DefaultProperties[ComponentPropertyKeys.CustomSvgMarkup] = template.CustomSvgMarkup;
        if (!string.IsNullOrWhiteSpace(template.PackageFootprint))
            manifest.DefaultProperties[ComponentPropertyKeys.PackageFootprint] = template.PackageFootprint;
        if (!string.IsNullOrWhiteSpace(template.Model3DPath))
            manifest.DefaultProperties[ComponentPropertyKeys.Model3DPath] = template.Model3DPath;

        File.WriteAllText(filePath, ComponentManifest.Serialize(manifest));
    }

    private static List<SavedCustomComponentRecord> LoadRecordsInternal(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<SavedCustomComponentRecord>>(File.ReadAllText(path), JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static ComponentTemplate ToTemplate(SavedCustomComponentRecord r) => new()
    {
        TypeId = r.TypeId,
        DisplayName = r.DisplayName,
        Category = string.IsNullOrWhiteSpace(r.Category) ? "Custom Parts" : r.Category,
        DesignatorPrefix = string.IsNullOrWhiteSpace(r.DesignatorPrefix) ? "U" : r.DesignatorPrefix,
        Width = r.Width > 0 ? r.Width : 140,
        Height = r.Height > 0 ? r.Height : 100,
        OriginX = r.OriginX,
        OriginY = r.OriginY,
        Pins = r.Pins,
        DefaultProperties = r.DefaultProperties,
        CustomSvgMarkup = r.CustomSvgMarkup,
        PackageFootprint = r.PackageFootprint,
        Model3DPath = r.Model3DPath,
        IsUserCustom = true
    };

    private static SavedCustomComponentRecord ToRecord(ComponentTemplate t) => new()
    {
        TypeId = t.TypeId,
        DisplayName = t.DisplayName,
        Category = t.Category,
        DesignatorPrefix = t.DesignatorPrefix,
        Width = t.Width,
        Height = t.Height,
        OriginX = t.OriginX,
        OriginY = t.OriginY,
        Pins = t.Pins.ToList(),
        DefaultProperties = new Dictionary<string, string>(t.DefaultProperties, StringComparer.OrdinalIgnoreCase),
        CustomSvgMarkup = t.CustomSvgMarkup,
        PackageFootprint = t.PackageFootprint,
        Model3DPath = t.Model3DPath
    };
}
