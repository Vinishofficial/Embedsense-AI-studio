using ElectroFlow.Core.Geometry;
using System.Globalization;
using System.Text.Json.Serialization;

namespace ElectroFlow.Core.Models;

public static class ComponentPropertyKeys
{
    public const string ResistanceOhms = "resistanceOhms";
    public const string VoltageVolts = "voltageVolts";
    public const string CapacitanceFarads = "capacitanceFarads";
    public const string Color = "color";
    public const string ForwardVoltage = "forwardVoltage";
    public const string MaxCurrentMa = "maxCurrentMa";
    public const string IsClosed = "isClosed";
    public const string PotentiometerPosition = "potPosition";
    public const string FirmwarePath = "firmwarePath";
    public const string SketchCode = "sketchCode";
    public const string Beta = "beta";
    public const string SimBehavior = "simBehavior";
    public const string PackageFootprint = "packageFootprint";
    public const string Model3DPath = "model3DPath";
    public const string CustomSvgMarkup = "customSvgMarkup";
    public const string ArtworkNotice = "artworkNotice";
    public const string SourceLibrary = "sourceLibrary";
}

public sealed class ElectronicComponent
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public required string TypeId { get; set; }
    public string Designator { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double OriginX { get; set; }
    public double OriginY { get; set; }
    public int Rotation { get; set; }
    public List<PinDefinition> Pins { get; set; } = [];
    public Dictionary<string, string> Properties { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsInteractive => TypeId is "push_button" or "toggle_switch" or "potentiometer";

    public Point2D GetPinWorldPosition(PinDefinition pin)
    {
        var rotated = LogicalGrid.RotateAround(
            new Point2D(pin.LocalX, pin.LocalY),
            new Point2D(OriginX, OriginY),
            Rotation);
        return LogicalGrid.Snap(new Point2D(X + rotated.X, Y + rotated.Y));
    }

    public Point2D? TryGetPinWorldPosition(string pinName)
    {
        var pin = Pins.FirstOrDefault(p => string.Equals(p.Name, pinName, StringComparison.OrdinalIgnoreCase));
        return pin is null ? null : GetPinWorldPosition(pin);
    }

    public double GetDouble(string key, double fallback = 0.0)
    {
        if (Properties.TryGetValue(key, out var raw) &&
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
        {
            return val;
        }
        return fallback;
    }

    public void SetDouble(string key, double value)
        => Properties[key] = value.ToString("G10", CultureInfo.InvariantCulture);

    public bool GetBool(string key, bool fallback = false)
    {
        if (Properties.TryGetValue(key, out var raw) && bool.TryParse(raw, out bool val))
            return val;
        return fallback;
    }

    public void SetBool(string key, bool value)
        => Properties[key] = value ? "true" : "false";

    public string GetString(string key, string fallback = "")
        => Properties.TryGetValue(key, out var raw) ? raw : fallback;

    public void SetString(string key, string value)
        => Properties[key] = value;

    public ElectronicComponent Clone()
    {
        return new ElectronicComponent
        {
            Id = Id,
            TypeId = TypeId,
            Designator = Designator,
            DisplayName = DisplayName,
            X = X,
            Y = Y,
            Width = Width,
            Height = Height,
            OriginX = OriginX,
            OriginY = OriginY,
            Rotation = Rotation,
            Pins = Pins.Select(p => new PinDefinition
            {
                Name = p.Name,
                Label = p.Label,
                LocalX = p.LocalX,
                LocalY = p.LocalY,
                Kind = p.Kind,
                ArduinoPinNumber = p.ArduinoPinNumber
            }).ToList(),
            Properties = new Dictionary<string, string>(Properties, StringComparer.OrdinalIgnoreCase)
        };
    }
}
