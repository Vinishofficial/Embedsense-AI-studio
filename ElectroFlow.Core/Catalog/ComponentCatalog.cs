using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;

namespace ElectroFlow.Core.Catalog;

public sealed class ComponentTemplate
{
    public required string TypeId { get; init; }
    public required string DisplayName { get; init; }
    public required string Category { get; init; }
    public required string DesignatorPrefix { get; init; }
    public required double Width { get; init; }
    public required double Height { get; init; }
    public required double OriginX { get; init; }
    public required double OriginY { get; init; }
    public required IReadOnlyList<PinDefinition> Pins { get; init; }
    public required IReadOnlyDictionary<string, string> DefaultProperties { get; init; }
    public string? CustomSvgMarkup { get; init; }
    public string PackageFootprint { get; init; } = "";
    public string Model3DPath { get; init; } = "";
    public bool IsUserCustom { get; init; }
}

public static class ComponentCatalog
{
    public const string DefaultBlinkSketch = """
// ElectroFlow Arduino Uno Blink Sketch
const int RED_LED = 13;
const int GREEN_LED = 12;

void setup() {
  pinMode(RED_LED, OUTPUT);
  pinMode(GREEN_LED, OUTPUT);
  Serial.begin(9600);
  Serial.println("ElectroFlow Blink Ready");
}

void loop() {
  digitalWrite(RED_LED, HIGH);
  digitalWrite(GREEN_LED, LOW);
  Serial.println("D13=HIGH D12=LOW");
  delay(250);

  digitalWrite(RED_LED, LOW);
  digitalWrite(GREEN_LED, HIGH);
  Serial.println("D13=LOW  D12=HIGH");
  delay(250);
}
""";

    private static readonly List<ComponentTemplate> TemplatesList =
    [
        new ComponentTemplate
        {
            TypeId = "arduino_uno",
            DisplayName = "Arduino Uno R3",
            Category = "Microcontrollers",
            DesignatorPrefix = "U",
            Width = 380,
            Height = 240,
            OriginX = 190,
            OriginY = 120,
            Pins =
            [
                new PinDefinition { Name = "AREF", Label = "AREF", LocalX = 40, LocalY = 20, Kind = PinKind.Passive },
                new PinDefinition { Name = "GND_TOP", Label = "GND", LocalX = 60, LocalY = 20, Kind = PinKind.Ground },
                new PinDefinition { Name = "D13", Label = "13", LocalX = 80, LocalY = 20, Kind = PinKind.DigitalIO, ArduinoPinNumber = 13 },
                new PinDefinition { Name = "D12", Label = "12", LocalX = 100, LocalY = 20, Kind = PinKind.DigitalIO, ArduinoPinNumber = 12 },
                new PinDefinition { Name = "D11", Label = "~11", LocalX = 120, LocalY = 20, Kind = PinKind.PwmOut, ArduinoPinNumber = 11 },
                new PinDefinition { Name = "D10", Label = "~10", LocalX = 140, LocalY = 20, Kind = PinKind.PwmOut, ArduinoPinNumber = 10 },
                new PinDefinition { Name = "D9", Label = "~9", LocalX = 160, LocalY = 20, Kind = PinKind.PwmOut, ArduinoPinNumber = 9 },
                new PinDefinition { Name = "D8", Label = "8", LocalX = 180, LocalY = 20, Kind = PinKind.DigitalIO, ArduinoPinNumber = 8 },
                new PinDefinition { Name = "D7", Label = "7", LocalX = 200, LocalY = 20, Kind = PinKind.DigitalIO, ArduinoPinNumber = 7 },
                new PinDefinition { Name = "D6", Label = "~6", LocalX = 220, LocalY = 20, Kind = PinKind.PwmOut, ArduinoPinNumber = 6 },
                new PinDefinition { Name = "D5", Label = "~5", LocalX = 240, LocalY = 20, Kind = PinKind.PwmOut, ArduinoPinNumber = 5 },
                new PinDefinition { Name = "D4", Label = "4", LocalX = 260, LocalY = 20, Kind = PinKind.DigitalIO, ArduinoPinNumber = 4 },
                new PinDefinition { Name = "D3", Label = "~3", LocalX = 280, LocalY = 20, Kind = PinKind.PwmOut, ArduinoPinNumber = 3 },
                new PinDefinition { Name = "D2", Label = "2", LocalX = 300, LocalY = 20, Kind = PinKind.DigitalIO, ArduinoPinNumber = 2 },
                new PinDefinition { Name = "D1", Label = "TX1", LocalX = 320, LocalY = 20, Kind = PinKind.DigitalIO, ArduinoPinNumber = 1 },
                new PinDefinition { Name = "D0", Label = "RX0", LocalX = 340, LocalY = 20, Kind = PinKind.DigitalIO, ArduinoPinNumber = 0 },

                new PinDefinition { Name = "RESET", Label = "RST", LocalX = 80, LocalY = 220, Kind = PinKind.Passive },
                new PinDefinition { Name = "3V3", Label = "3.3V", LocalX = 100, LocalY = 220, Kind = PinKind.Power },
                new PinDefinition { Name = "5V", Label = "5V", LocalX = 120, LocalY = 220, Kind = PinKind.Power },
                new PinDefinition { Name = "GND_1", Label = "GND", LocalX = 140, LocalY = 220, Kind = PinKind.Ground },
                new PinDefinition { Name = "GND_2", Label = "GND", LocalX = 160, LocalY = 220, Kind = PinKind.Ground },
                new PinDefinition { Name = "VIN", Label = "VIN", LocalX = 180, LocalY = 220, Kind = PinKind.Power },

                new PinDefinition { Name = "A0", Label = "A0", LocalX = 240, LocalY = 220, Kind = PinKind.AnalogIn, ArduinoPinNumber = 14 },
                new PinDefinition { Name = "A1", Label = "A1", LocalX = 260, LocalY = 220, Kind = PinKind.AnalogIn, ArduinoPinNumber = 15 },
                new PinDefinition { Name = "A2", Label = "A2", LocalX = 280, LocalY = 220, Kind = PinKind.AnalogIn, ArduinoPinNumber = 16 },
                new PinDefinition { Name = "A3", Label = "A3", LocalX = 300, LocalY = 220, Kind = PinKind.AnalogIn, ArduinoPinNumber = 17 },
                new PinDefinition { Name = "A4", Label = "A4", LocalX = 320, LocalY = 220, Kind = PinKind.AnalogIn, ArduinoPinNumber = 18 },
                new PinDefinition { Name = "A5", Label = "A5", LocalX = 340, LocalY = 220, Kind = PinKind.AnalogIn, ArduinoPinNumber = 19 }
            ],
            DefaultProperties = new Dictionary<string, string>
            {
                [ComponentPropertyKeys.SketchCode] = DefaultBlinkSketch,
                [ComponentPropertyKeys.FirmwarePath] = ""
            }
        },
        new ComponentTemplate
        {
            TypeId = "dc_source",
            DisplayName = "5V DC Source",
            Category = "Sources",
            DesignatorPrefix = "V",
            Width = 80,
            Height = 80,
            OriginX = 40,
            OriginY = 40,
            Pins =
            [
                new PinDefinition { Name = "POS", Label = "+", LocalX = 40, LocalY = 0, Kind = PinKind.Power },
                new PinDefinition { Name = "NEG", Label = "-", LocalX = 40, LocalY = 80, Kind = PinKind.Ground }
            ],
            DefaultProperties = new Dictionary<string, string>
            {
                [ComponentPropertyKeys.VoltageVolts] = "5"
            }
        },
        new ComponentTemplate
        {
            TypeId = "ground",
            DisplayName = "Ground (GND)",
            Category = "Sources",
            DesignatorPrefix = "GND",
            Width = 40,
            Height = 40,
            OriginX = 20,
            OriginY = 20,
            Pins =
            [
                new PinDefinition { Name = "GND", Label = "GND", LocalX = 20, LocalY = 0, Kind = PinKind.Ground }
            ],
            DefaultProperties = new Dictionary<string, string>()
        },
        new ComponentTemplate
        {
            TypeId = "resistor",
            DisplayName = "Resistor",
            Category = "Passives",
            DesignatorPrefix = "R",
            Width = 100,
            Height = 40,
            OriginX = 50,
            OriginY = 20,
            Pins =
            [
                new PinDefinition { Name = "1", Label = "1", LocalX = 0, LocalY = 20, Kind = PinKind.Passive },
                new PinDefinition { Name = "2", Label = "2", LocalX = 100, LocalY = 20, Kind = PinKind.Passive }
            ],
            DefaultProperties = new Dictionary<string, string>
            {
                [ComponentPropertyKeys.ResistanceOhms] = "220"
            }
        },
        new ComponentTemplate
        {
            TypeId = "capacitor",
            DisplayName = "Electrolytic Capacitor",
            Category = "Passives",
            DesignatorPrefix = "C",
            Width = 80,
            Height = 60,
            OriginX = 40,
            OriginY = 30,
            Pins =
            [
                new PinDefinition { Name = "POS", Label = "+", LocalX = 0, LocalY = 30, Kind = PinKind.Passive },
                new PinDefinition { Name = "NEG", Label = "-", LocalX = 80, LocalY = 30, Kind = PinKind.Passive }
            ],
            DefaultProperties = new Dictionary<string, string>
            {
                [ComponentPropertyKeys.CapacitanceFarads] = "0.0001"
            }
        },
        new ComponentTemplate
        {
            TypeId = "npn_2n2222",
            DisplayName = "NPN Transistor (2N2222)",
            Category = "Passives",
            DesignatorPrefix = "Q",
            Width = 80,
            Height = 80,
            OriginX = 40,
            OriginY = 40,
            Pins =
            [
                new PinDefinition { Name = "C", Label = "C", LocalX = 40, LocalY = 0, Kind = PinKind.Passive },
                new PinDefinition { Name = "B", Label = "B", LocalX = 0, LocalY = 40, Kind = PinKind.Passive },
                new PinDefinition { Name = "E", Label = "E", LocalX = 40, LocalY = 80, Kind = PinKind.Passive }
            ],
            DefaultProperties = new Dictionary<string, string>
            {
                [ComponentPropertyKeys.Beta] = "200"
            }
        },
        CreateLedTemplate("led_red", "Red LED", "Red", "1.85"),
        CreateLedTemplate("led_green", "Green LED", "Green", "2.15"),
        CreateLedTemplate("led_blue", "Blue LED", "Blue", "3.05"),
        CreateLedTemplate("led_yellow", "Yellow LED", "Yellow", "2.05"),
        new ComponentTemplate
        {
            TypeId = "push_button",
            DisplayName = "Push Button",
            Category = "Inputs",
            DesignatorPrefix = "BTN",
            Width = 80,
            Height = 60,
            OriginX = 40,
            OriginY = 30,
            Pins =
            [
                new PinDefinition { Name = "1", Label = "1", LocalX = 0, LocalY = 30, Kind = PinKind.Passive },
                new PinDefinition { Name = "2", Label = "2", LocalX = 80, LocalY = 30, Kind = PinKind.Passive }
            ],
            DefaultProperties = new Dictionary<string, string>
            {
                [ComponentPropertyKeys.IsClosed] = "false"
            }
        },
        new ComponentTemplate
        {
            TypeId = "toggle_switch",
            DisplayName = "Toggle Switch",
            Category = "Inputs",
            DesignatorPrefix = "SW",
            Width = 80,
            Height = 60,
            OriginX = 40,
            OriginY = 30,
            Pins =
            [
                new PinDefinition { Name = "1", Label = "1", LocalX = 0, LocalY = 30, Kind = PinKind.Passive },
                new PinDefinition { Name = "2", Label = "2", LocalX = 80, LocalY = 30, Kind = PinKind.Passive }
            ],
            DefaultProperties = new Dictionary<string, string>
            {
                [ComponentPropertyKeys.IsClosed] = "true"
            }
        },
        new ComponentTemplate
        {
            TypeId = "potentiometer",
            DisplayName = "Rotary Potentiometer",
            Category = "Inputs",
            DesignatorPrefix = "RV",
            Width = 100,
            Height = 80,
            OriginX = 50,
            OriginY = 40,
            Pins =
            [
                new PinDefinition { Name = "1", Label = "1", LocalX = 0, LocalY = 40, Kind = PinKind.Passive },
                new PinDefinition { Name = "3", Label = "3", LocalX = 100, LocalY = 40, Kind = PinKind.Passive },
                new PinDefinition { Name = "2", Label = "W", LocalX = 50, LocalY = 80, Kind = PinKind.Passive }
            ],
            DefaultProperties = new Dictionary<string, string>
            {
                [ComponentPropertyKeys.ResistanceOhms] = "1000",
                [ComponentPropertyKeys.PotentiometerPosition] = "0.5"
            }
        },
        new ComponentTemplate
        {
            TypeId = "servo_sg90",
            DisplayName = "Micro Servo (SG90)",
            Category = "Actuators",
            DesignatorPrefix = "M",
            Width = 120,
            Height = 100,
            OriginX = 60,
            OriginY = 50,
            Pins =
            [
                new PinDefinition { Name = "GND", Label = "GND", LocalX = 40, LocalY = 100, Kind = PinKind.Ground },
                new PinDefinition { Name = "VCC", Label = "VCC", LocalX = 60, LocalY = 100, Kind = PinKind.Power },
                new PinDefinition { Name = "PWM", Label = "PWM", LocalX = 80, LocalY = 100, Kind = PinKind.DigitalIO }
            ],
            DefaultProperties = new Dictionary<string, string>()
        },
        new ComponentTemplate
        {
            TypeId = "lcd_16x2",
            DisplayName = "16x2 Character LCD",
            Category = "Displays",
            DesignatorPrefix = "LCD",
            Width = 340,
            Height = 140,
            OriginX = 170,
            OriginY = 70,
            Pins =
            [
                new PinDefinition { Name = "VSS", Label = "VSS", LocalX = 20, LocalY = 0, Kind = PinKind.Ground },
                new PinDefinition { Name = "VDD", Label = "VDD", LocalX = 40, LocalY = 0, Kind = PinKind.Power },
                new PinDefinition { Name = "V0", Label = "V0", LocalX = 60, LocalY = 0, Kind = PinKind.Passive },
                new PinDefinition { Name = "RS", Label = "RS", LocalX = 80, LocalY = 0, Kind = PinKind.DigitalIO },
                new PinDefinition { Name = "RW", Label = "RW", LocalX = 100, LocalY = 0, Kind = PinKind.DigitalIO },
                new PinDefinition { Name = "E", Label = "E", LocalX = 120, LocalY = 0, Kind = PinKind.DigitalIO },
                new PinDefinition { Name = "D0", Label = "D0", LocalX = 140, LocalY = 0, Kind = PinKind.DigitalIO },
                new PinDefinition { Name = "D1", Label = "D1", LocalX = 160, LocalY = 0, Kind = PinKind.DigitalIO },
                new PinDefinition { Name = "D2", Label = "D2", LocalX = 180, LocalY = 0, Kind = PinKind.DigitalIO },
                new PinDefinition { Name = "D3", Label = "D3", LocalX = 200, LocalY = 0, Kind = PinKind.DigitalIO },
                new PinDefinition { Name = "D4", Label = "D4", LocalX = 220, LocalY = 0, Kind = PinKind.DigitalIO },
                new PinDefinition { Name = "D5", Label = "D5", LocalX = 240, LocalY = 0, Kind = PinKind.DigitalIO },
                new PinDefinition { Name = "D6", Label = "D6", LocalX = 260, LocalY = 0, Kind = PinKind.DigitalIO },
                new PinDefinition { Name = "D7", Label = "D7", LocalX = 280, LocalY = 0, Kind = PinKind.DigitalIO },
                new PinDefinition { Name = "A", Label = "A", LocalX = 300, LocalY = 0, Kind = PinKind.Power },
                new PinDefinition { Name = "K", Label = "K", LocalX = 320, LocalY = 0, Kind = PinKind.Ground }
            ],
            DefaultProperties = new Dictionary<string, string>
            {
                [ComponentPropertyKeys.Color] = "Green"
            }
        }
    ];

    private static readonly Dictionary<string, ComponentTemplate> ById =
        TemplatesList.ToDictionary(t => t.TypeId, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, ComponentTemplate> CustomById =
        new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ComponentTemplate> All => TemplatesList;

    public static IReadOnlyList<ComponentTemplate> CustomAll
    {
        get
        {
            lock (CustomById)
                return CustomById.Values.Where(t => !t.DefaultProperties.ContainsKey("legacyReplacement")).OrderBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public static IReadOnlyList<ComponentTemplate> GetAllIncludingCustom()
    {
        lock (CustomById)
        {
            if (CustomById.Count == 0) return TemplatesList;
            var merged = new List<ComponentTemplate>(TemplatesList.Count + CustomById.Count);
            merged.AddRange(TemplatesList);
            merged.AddRange(CustomById.Values.Where(t => !t.DefaultProperties.ContainsKey("legacyReplacement")).OrderBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase));
            return merged;
        }
    }

    public static ComponentTemplate? Get(string typeId)
    {
        if (ById.TryGetValue(typeId, out var builtIn)) return builtIn;
        lock (CustomById)
            return CustomById.TryGetValue(typeId, out var custom) ? custom : null;
    }

    public static bool IsCustom(string typeId)
    {
        if (ById.ContainsKey(typeId)) return false;
        lock (CustomById)
            return CustomById.ContainsKey(typeId);
    }

    public static void RegisterCustom(ComponentTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        lock (CustomById)
            CustomById[template.TypeId] = template;
    }

    public static bool UnregisterCustom(string typeId)
    {
        lock (CustomById)
            return CustomById.Remove(typeId);
    }

    public static ElectronicComponent Create(string typeId, string designator, double x, double y, int rotation = 0)
    {
        var template = Get(typeId)
            ?? throw new ArgumentException($"Unknown component typeId '{typeId}'.", nameof(typeId));

        var props = new Dictionary<string, string>(template.DefaultProperties, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(template.CustomSvgMarkup))
            props[ComponentPropertyKeys.CustomSvgMarkup] = template.CustomSvgMarkup;
        if (!string.IsNullOrWhiteSpace(template.PackageFootprint))
            props[ComponentPropertyKeys.PackageFootprint] = template.PackageFootprint;
        if (!string.IsNullOrWhiteSpace(template.Model3DPath))
            props[ComponentPropertyKeys.Model3DPath] = template.Model3DPath;

        return new ElectronicComponent
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            TypeId = template.TypeId,
            Designator = designator,
            DisplayName = template.DisplayName,
            X = LogicalGrid.Snap(x),
            Y = LogicalGrid.Snap(y),
            Width = template.Width,
            Height = template.Height,
            OriginX = template.OriginX,
            OriginY = template.OriginY,
            Rotation = LogicalGrid.NormalizeRotation(rotation),
            Pins = template.Pins.Select(p => new PinDefinition
            {
                Name = p.Name,
                Label = p.Label,
                LocalX = p.LocalX,
                LocalY = p.LocalY,
                Kind = p.Kind,
                ArduinoPinNumber = p.ArduinoPinNumber
            }).ToList(),
            Properties = props
        };
    }

    private static ComponentTemplate CreateLedTemplate(string typeId, string displayName, string color, string vf) =>
        new()
        {
            TypeId = typeId,
            DisplayName = displayName,
            Category = "Indicators",
            DesignatorPrefix = "D",
            Width = 80,
            Height = 60,
            OriginX = 40,
            OriginY = 30,
            Pins =
            [
                new PinDefinition { Name = "A", Label = "+", LocalX = 0, LocalY = 30, Kind = PinKind.Passive },
                new PinDefinition { Name = "K", Label = "-", LocalX = 80, LocalY = 30, Kind = PinKind.Passive }
            ],
            DefaultProperties = new Dictionary<string, string>
            {
                [ComponentPropertyKeys.Color] = color,
                [ComponentPropertyKeys.ForwardVoltage] = vf,
                [ComponentPropertyKeys.MaxCurrentMa] = "40"
            }
        };
}
