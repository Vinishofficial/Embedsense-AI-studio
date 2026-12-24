using System.Text.Json;
using System.Text.Json.Serialization;
using ElectroFlow.Core.Models;

namespace ElectroFlow.Core.Catalog;

public sealed class ComponentManifest
{
    public required string TypeId { get; init; }
    public required string DisplayName { get; init; }
    public required string Category { get; init; }
    public required string DesignatorPrefix { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public double OriginX { get; init; }
    public double OriginY { get; init; }
    public List<PinDefinition> Pins { get; init; } = [];
    public Dictionary<string, string> DefaultProperties { get; init; } = new();

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static string Serialize(ComponentManifest manifest)
        => JsonSerializer.Serialize(manifest, Options);

    public static ComponentManifest Deserialize(string json)
        => JsonSerializer.Deserialize<ComponentManifest>(json, Options)
           ?? throw new InvalidDataException("Invalid component JSON manifest.");
}
