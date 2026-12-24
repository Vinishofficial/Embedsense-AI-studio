using Avalonia.Media.Imaging;

namespace ElectroFlow.App.ViewModels;

public sealed class ComponentPaletteItem
{
    public required string TypeId { get; init; }
    public required string DisplayName { get; init; }
    public required string Category { get; init; }
    public string Subtitle { get; init; } = "";
    public string SpecLine { get; init; } = "";
    public string PinCountBadge { get; init; } = "2P";
    public bool IsCustomPart { get; init; }
    public bool Has3DModel { get; init; }
    public string FilterBucket { get; init; } = "Analog"; // MCU | Analog | IO
    public Bitmap? Thumbnail { get; init; }
}

public sealed class ComponentPaletteGroup
{
    public required string Category { get; init; }
    public required List<ComponentPaletteItem> Items { get; init; }
}
