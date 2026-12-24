using System.Text;
using System.Text.RegularExpressions;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Models;

namespace ElectroFlow.Core.Import;

public sealed class ImportedPinCandidate
{
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
    public PinKind Kind { get; set; } = PinKind.Passive;
}

public sealed record SymbolGeometry(double Width, double Height, double OriginX, double OriginY, IReadOnlyList<PinDefinition> Pins);

public sealed class ImportedComponentCandidate
{
    public required string TypeId { get; set; }
    public required string DisplayName { get; set; }
    public string Category { get; set; } = "Custom Parts";
    public string DesignatorPrefix { get; set; } = "U";
    public string PackageFootprint { get; set; } = "DIP-8";
    public string SimBehavior { get; set; } = "ic_passthrough";
    public string SourceFormat { get; set; } = "Proteus Library";
    public string? Model3DPath { get; set; }
    public SymbolGeometry? Geometry { get; set; }
    public string? CustomSvgMarkup { get; set; }
    public PackageLayoutStyle LayoutStyle { get; set; } = PackageLayoutStyle.DualInLineIc;
    public Dictionary<string, string> DefaultProperties { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ImportedPinCandidate> Pins { get; set; } = [];
}

/// <summary>
/// Parses Proteus (.LIB, .IDX, .MDF, .SEC, .EDF, .MOD), SPICE (.sub, .lib),
/// KiCad (.lib, .kicad_sym), ElectroFlow (.efcomp, .json), and 3D CAD models (.step, .obj, .stl, .wrl).
/// </summary>
public static partial class ProteusLibraryImporter
{
    public static IReadOnlyList<ImportedComponentCandidate> ImportFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("Library or model file not found.", filePath);

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (Model3DParser.IsSupportedExtension(filePath))
        {
            var mesh = Model3DParser.LoadFromFile(filePath);
            string baseName = Path.GetFileNameWithoutExtension(filePath);
            var candidate = CreateFrom3DModel(baseName, filePath, mesh);
            return [candidate];
        }

        if (ext is ".json" or ".efcomp")
        {
            string json = File.ReadAllText(filePath);
            var manifest = ComponentManifest.Deserialize(json);
            return
            [
                new ImportedComponentCandidate
                {
                    TypeId = SanitizeTypeId(manifest.TypeId),
                    DisplayName = manifest.DisplayName,
                    Category = string.IsNullOrWhiteSpace(manifest.Category) ? "Custom Parts" : manifest.Category,
                    DesignatorPrefix = string.IsNullOrWhiteSpace(manifest.DesignatorPrefix) ? "U" : manifest.DesignatorPrefix,
                    PackageFootprint = manifest.DefaultProperties.GetValueOrDefault(ComponentPropertyKeys.PackageFootprint, "CUSTOM"),
                    SimBehavior = manifest.DefaultProperties.GetValueOrDefault(ComponentPropertyKeys.SimBehavior, "ic_passthrough"),
                    SourceFormat = "ElectroFlow Component (.efcomp/.json)",
                    Model3DPath = manifest.DefaultProperties.GetValueOrDefault(ComponentPropertyKeys.Model3DPath),
                    CustomSvgMarkup = manifest.DefaultProperties.GetValueOrDefault(ComponentPropertyKeys.CustomSvgMarkup),
                    Geometry = manifest.Width > 0 && manifest.Height > 0
                        ? new(manifest.Width, manifest.Height, manifest.OriginX, manifest.OriginY, manifest.Pins)
                        : null,
                    DefaultProperties = new Dictionary<string, string>(manifest.DefaultProperties, StringComparer.OrdinalIgnoreCase),
                    Pins = manifest.Pins.Select(p => new ImportedPinCandidate { Name = p.Name, Label = p.Label, Kind = p.Kind }).ToList()
                }
            ];
        }

        if (ext == ".idx")
        {
            filePath = Path.ChangeExtension(filePath, ".LIB");
            if (!File.Exists(filePath)) filePath = Path.ChangeExtension(filePath, ".lib");
            if (!File.Exists(filePath))
                throw new FileNotFoundException("Select the matching Proteus .LIB file. An index alone contains no symbols.");
        }

        byte[] raw = File.ReadAllBytes(filePath);
        if (raw.AsSpan().StartsWith("DEVICE LIBRARY"u8))
            return ReadDeviceLibrary(raw, Path.GetFileName(filePath));
        if (IsMostlyText(raw))
        {
            string text = Encoding.UTF8.GetString(raw);
            var parsed = ParseTextLibrary(filePath, text);
            if (parsed.Count > 0)
                return parsed;
        }

        else if (Path.GetExtension(filePath).Equals(".lib", StringComparison.OrdinalIgnoreCase)
                 && !raw.AsSpan().StartsWith("PACKAGE LIBRARY"u8))
        {
            // Legacy token-only libraries: require a part followed by recognizable pins.
            var tokens = Regex.Matches(Encoding.ASCII.GetString(raw), @"[A-Za-z][A-Za-z0-9_+-]*")
                .Select(m => m.Value).ToArray();
            if (tokens.Length >= 3 && tokens.Skip(1).All(t => PinKeywords.Contains(t)))
            {
                var part = NewProteusPart(tokens[0], Path.GetFileName(filePath));
                part.SourceFormat = "Legacy binary (generated symbol)";
                foreach (string pin in tokens.Skip(1))
                    part.Pins.Add(new() { Name = pin, Label = pin, Kind = InferPinKind(pin) });
                DeduplicatePins(part.Pins);
                return [part];
            }
        }
        return [];
    }

    private static readonly HashSet<string> PinKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "VCC", "VDD", "GND", "VSS", "IN", "OUT", "CLK", "RST", "RESET", "CS", "SDA", "SCL",
        "MOSI", "MISO", "TX", "RX", "EN", "VIN", "VOUT", "TRIG", "ECHO"
    };

    public static ImportedComponentCandidate CreateFrom3DModel(string baseName, string modelPath, Model3DMesh mesh)
    {
        string cleanName = string.IsNullOrWhiteSpace(baseName) ? "Custom3DPart" : baseName.Replace('_', ' ');
        string pkgGuess = GuessFootprintFromName(baseName);
        var defaultPins = BuildDefaultPinsForFootprint(pkgGuess);
        var layout = defaultPins.Count <= 2
            ? PackageLayoutStyle.TwoPinHorizontal
            : defaultPins.Count == 3
                ? PackageLayoutStyle.ThreePinVertical
                : PackageLayoutStyle.DualInLineIc;

        return new ImportedComponentCandidate
        {
            TypeId = SanitizeTypeId($"usr3d_{baseName}"),
            DisplayName = cleanName,
            Category = "Custom Parts",
            DesignatorPrefix = GuessPrefixFromName(baseName),
            PackageFootprint = pkgGuess,
            SimBehavior = GuessSimBehavior(baseName, defaultPins.Count),
            DefaultProperties = { [ComponentPropertyKeys.ArtworkNotice] = "Generated symbol • placeholder pins from package guess" },
            SourceFormat = $"{mesh.FormatLabel} ({mesh.RawSizeMm.X:0.#}x{mesh.RawSizeMm.Z:0.#} mm)",
            Model3DPath = modelPath,
            LayoutStyle = layout,
            Pins = defaultPins
        };
    }

    private static List<ImportedComponentCandidate> ParseTextLibrary(string filePath, string text)
    {
        var results = new List<ImportedComponentCandidate>();
        string fileName = Path.GetFileName(filePath);

        // 1. SPICE .SUBCKT blocks (Proteus .MOD / .LIB / SPICE libraries)
        ParseSpiceSubcircuits(text, fileName, results);

        // 2. Proteus ASCII *PART / *COMPONENT sections
        ParseProteusAsciiParts(text, fileName, results);

        // 3. KiCad legacy .lib (DEF / ENDDEF) or modern .kicad_sym
        if (results.Count == 0)
            ParseKiCadSymbols(text, fileName, results);

        // 4. EDIF (.EDF) cells
        if (results.Count == 0 && text.Contains("(edif", StringComparison.OrdinalIgnoreCase))
            ParseEdifCells(text, fileName, results);

        return results;
    }

    private static void ParseSpiceSubcircuits(string text, string fileName, List<ImportedComponentCandidate> results)
    {
        foreach (Match m in SpiceSubcktRegex().Matches(text))
        {
            string partName = m.Groups[1].Value.Trim();
            string pinsRaw = m.Groups[2].Value.Trim();
            if (string.IsNullOrEmpty(partName)) continue;

            var pinNames = pinsRaw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Where(p => !p.StartsWith("PARAMS:", StringComparison.OrdinalIgnoreCase) && !p.Contains('='))
                .ToList();
            if (pinNames.Count == 0) continue;

            var pins = pinNames.Select(p => new ImportedPinCandidate
            {
                Name = SanitizePinName(p),
                Label = TruncatePinLabel(p),
                Kind = InferPinKind(p)
            }).ToList();

            DeduplicatePins(pins);
            string behavior = GuessSimBehavior(partName, pins.Count);
            results.Add(new ImportedComponentCandidate
            {
                TypeId = SanitizeTypeId($"prot_{partName}"),
                DisplayName = partName,
                Category = GuessCategory(partName, behavior),
                DesignatorPrefix = GuessPrefixFromName(partName),
                PackageFootprint = GuessFootprintFromName(partName, pins.Count),
                SimBehavior = behavior,
                SourceFormat = $"Proteus/SPICE ({fileName})",
                LayoutStyle = pins.Count == 2 ? PackageLayoutStyle.TwoPinHorizontal : PackageLayoutStyle.DualInLineIc,
                Pins = pins
            });
        }
    }

    private static void ParseProteusAsciiParts(string text, string fileName, List<ImportedComponentCandidate> results)
    {
        ImportedComponentCandidate? current = null;
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("*PART", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("*COMPONENT", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("*DEVICE", StringComparison.OrdinalIgnoreCase))
            {
                if (current is not null) FinalizeProteusPart(current, results);
                string rest = line[(line.IndexOf(' ') + 1)..].Trim();
                string name = rest.Length > 0 && !rest.StartsWith('*') ? rest.Split(',')[0].Trim() : $"ProteusPart{results.Count + 1}";
                current = NewProteusPart(name, fileName);
                continue;
            }

            if (current is null) continue;

            if (line.StartsWith("*END", StringComparison.OrdinalIgnoreCase))
            {
                FinalizeProteusPart(current, results);
                current = null;
            }
            else if (line.StartsWith("NAME=", StringComparison.OrdinalIgnoreCase))
            {
                current.DisplayName = line[5..].Trim();
                current.TypeId = SanitizeTypeId($"prot_{current.DisplayName}");
            }
            else if (line.StartsWith("PREFIX=", StringComparison.OrdinalIgnoreCase))
            {
                current.DesignatorPrefix = line[7..].Trim();
            }
            else if (line.StartsWith("PACKAGE=", StringComparison.OrdinalIgnoreCase) ||
                     line.StartsWith("FOOTPRINT=", StringComparison.OrdinalIgnoreCase))
            {
                current.PackageFootprint = line[(line.IndexOf('=') + 1)..].Trim();
            }
            else if (line.StartsWith("PIN=", StringComparison.OrdinalIgnoreCase) ||
                     line.StartsWith("#PIN", StringComparison.OrdinalIgnoreCase))
            {
                string pSpec = line.Contains('=') ? line[(line.IndexOf('=') + 1)..] : line[4..];
                string pName = pSpec.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? $"P{current.Pins.Count + 1}";
                current.Pins.Add(new ImportedPinCandidate
                {
                    Name = SanitizePinName(pName),
                    Label = TruncatePinLabel(pName),
                    Kind = InferPinKind(pName)
                });
            }
        }

        if (current is not null)
            FinalizeProteusPart(current, results);
    }

    private static void ParseKiCadSymbols(string text, string fileName, List<ImportedComponentCandidate> results)
    {
        ImportedComponentCandidate? cur = null;
        var drawing = new List<string[]>();
        bool inDrawing = false;
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("DEF ", StringComparison.Ordinal))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3)
                {
                    drawing.Clear();
                    inDrawing = false;
                    cur = NewProteusPart(parts[1], fileName);
                    cur.DesignatorPrefix = parts[2].Trim('"');
                    cur.SourceFormat = $"KiCad Library ({fileName})";
                }
            }
            else if (line == "DRAW") inDrawing = true;
            else if (line == "ENDDRAW") inDrawing = false;
            else if (cur != null && line.StartsWith("F2 \"", StringComparison.Ordinal))
            {
                var footprint = line.Split('"')[1];
                if (footprint.Length > 0) cur.PackageFootprint = footprint;
            }
            else if (inDrawing && !line.StartsWith("X ", StringComparison.Ordinal))
                drawing.Add(line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            else if (line.StartsWith("X ", StringComparison.Ordinal) && cur is not null)
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    drawing.Add(parts);
                    string pinName = parts[1] == "~" && parts.Length >= 3 ? parts[2] : parts[1];
                    cur.Pins.Add(new ImportedPinCandidate
                    {
                        Name = SanitizePinName(pinName),
                        Label = TruncatePinLabel(pinName),
                        Kind = InferPinKind(pinName)
                    });
                }
            }
            else if (line.StartsWith("ENDDEF", StringComparison.Ordinal) && cur is not null)
            {
                FinalizeProteusPart(cur, results);
                if (!TryLegacyDrawing(cur, drawing))
                {
                    cur.SourceFormat += " • generated symbol";
                    cur.DefaultProperties.TryAdd(ComponentPropertyKeys.ArtworkNotice,
                        "Generated symbol • unsupported KiCad drawing or pin layout");
                }
                if (cur.Geometry != null)
                    cur.SimBehavior = ImportedModels.Resolve(cur.TypeId, cur.SimBehavior, cur.Geometry.Pins);
                cur = null;
            }
        }

        if (results.Count == 0 && text.Contains("(symbol ", StringComparison.Ordinal))
        {
            foreach (Match sym in KiCadSymRegex().Matches(text))
            {
                string symName = sym.Groups[1].Value;
                if (symName.Contains('_') && symName.EndsWith("_0", StringComparison.Ordinal)) continue;
                if (symName.Contains('_') && symName.EndsWith("_1", StringComparison.Ordinal)) continue;
                var part = NewProteusPart(symName, fileName);
                part.SourceFormat = $"KiCad Symbol ({fileName})";
                FinalizeProteusPart(part, results);
                if (results.Count >= 64) break;
            }
        }
    }

    private static void ParseEdifCells(string text, string fileName, List<ImportedComponentCandidate> results)
    {
        foreach (Match cell in EdifCellRegex().Matches(text))
        {
            string cellName = cell.Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(cellName)) continue;
            var part = NewProteusPart(cellName, fileName);
            part.SourceFormat = $"EDIF (.edf {fileName})";
            FinalizeProteusPart(part, results);
            if (results.Count >= 64) break;
        }
    }

    private static ImportedComponentCandidate NewProteusPart(string name, string fileName)
    {
        string behavior = GuessSimBehavior(name, 8);
        return new ImportedComponentCandidate
        {
            TypeId = SanitizeTypeId($"prot_{name}"),
            DisplayName = name,
            Category = GuessCategory(name, behavior),
            DesignatorPrefix = GuessPrefixFromName(name),
            PackageFootprint = GuessFootprintFromName(name),
            SimBehavior = behavior,
            SourceFormat = $"Proteus ASCII ({fileName})"
        };
    }

    private static void FinalizeProteusPart(ImportedComponentCandidate part, List<ImportedComponentCandidate> results)
    {
        if (part.Pins.Count == 0)
        {
            part.SourceFormat += " • placeholder pins, verify before wiring";
            part.DefaultProperties[ComponentPropertyKeys.ArtworkNotice] = "Generated symbol • placeholder pins, verify before wiring";
            part.Pins.AddRange(BuildDefaultPinsForFootprint(part.PackageFootprint));
        }
        DeduplicatePins(part.Pins);
        part.LayoutStyle = part.Pins.Count == 2
            ? PackageLayoutStyle.TwoPinHorizontal
            : part.Pins.Count == 3
                ? PackageLayoutStyle.ThreePinVertical
                : PackageLayoutStyle.DualInLineIc;
        results.Add(part);
    }

    private static void DeduplicatePins(List<ImportedPinCandidate> pins)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < pins.Count; i++)
        {
            string baseName = pins[i].Name;
            string name = baseName;
            int n = 2;
            while (!seen.Add(name))
                name = $"{baseName}_{n++}";
            pins[i].Name = name;
        }
    }

    public static List<ImportedPinCandidate> BuildDefaultPinsForFootprint(string footprint)
    {
        string fp = footprint.ToUpperInvariant();
        if (fp.Contains("AXIAL") || fp.Contains("0805") || fp.Contains("0603"))
        {
            return
            [
                new ImportedPinCandidate { Name = "1", Label = "1", Kind = PinKind.Passive },
                new ImportedPinCandidate { Name = "2", Label = "2", Kind = PinKind.Passive }
            ];
        }
        if (fp.Contains("RADIAL") || fp.Contains("LED"))
        {
            return
            [
                new ImportedPinCandidate { Name = "A", Label = "+", Kind = PinKind.Passive },
                new ImportedPinCandidate { Name = "K", Label = "-", Kind = PinKind.Passive }
            ];
        }
        if (fp.Contains("TO-220") || fp.Contains("TO-92") || fp.Contains("SOT-23"))
        {
            return
            [
                new ImportedPinCandidate { Name = "IN", Label = "1", Kind = PinKind.Passive },
                new ImportedPinCandidate { Name = "GND", Label = "2", Kind = PinKind.Ground },
                new ImportedPinCandidate { Name = "OUT", Label = "3", Kind = PinKind.Passive }
            ];
        }
        int count = fp.Contains("16") ? 16 : fp.Contains("14") ? 14 : 8;
        var list = new List<ImportedPinCandidate>(count);
        for (int i = 1; i <= count; i++)
        {
            if (i == count / 2)
                list.Add(new ImportedPinCandidate { Name = "GND", Label = "GND", Kind = PinKind.Ground });
            else if (i == count)
                list.Add(new ImportedPinCandidate { Name = "VCC", Label = "VCC", Kind = PinKind.Power });
            else
                list.Add(new ImportedPinCandidate { Name = $"P{i}", Label = $"{i}", Kind = PinKind.Passive });
        }
        return list;
    }

    public static string SanitizeTypeId(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        string clean = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(clean) ? $"custom_{Guid.NewGuid().ToString("N")[..6]}" : clean;
    }

    private static string SanitizePinName(string raw)
    {
        var sb = new StringBuilder();
        foreach (char ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '+' or '-')
                sb.Append(ch);
        }
        return sb.Length == 0 ? "PIN" : sb.ToString();
    }

    private static string TruncatePinLabel(string raw)
        => raw.Length <= 6 ? raw : raw[..6];

    private static PinKind InferPinKind(string pinName)
    {
        string u = pinName.ToUpperInvariant();
        if (u is "GND" or "VSS" or "0" or "AGND" or "DGND" or "COM") return PinKind.Ground;
        if (u is "VCC" or "VDD" or "5V" or "3V3" or "VIN" or "VBAT" or "V+" or "VS") return PinKind.Power;
        if (u.Contains("PWM")) return PinKind.PwmOut;
        if (u.StartsWith("A", StringComparison.Ordinal) && u.Length <= 3 && char.IsDigit(u[^1])) return PinKind.AnalogIn;
        return PinKind.Passive;
    }

    private static string GuessSimBehavior(string name, int pinCount)
    {
        string u = name.ToUpperInvariant();
        if (pinCount == 2)
        {
            if (u.Contains("RES") || u.StartsWith("R_", StringComparison.Ordinal)) return "resistor";
            if (u.Contains("CAP") || u.StartsWith("C_", StringComparison.Ordinal)) return "capacitor";
            if (u.Contains("LED") || u.Contains("DIODE") || u.Contains("1N4")) return "led";
            if (u.Contains("SW") || u.Contains("BTN")) return "switch";
            if (u.Contains("BAT") || u.Contains("VCC") || u.Contains("SOURCE")) return "dc_source";
        }
        return "ic_passthrough";
    }

    private static string GuessCategory(string name, string behavior) => behavior switch
    {
        "resistor" or "capacitor" => "Passives",
        "led" => "Indicators",
        "switch" => "Inputs",
        "dc_source" => "Sources",
        _ => name.Contains("MCU", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("ATMEGA", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("STM32", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("ESP", StringComparison.OrdinalIgnoreCase)
            ? "Microcontrollers"
            : "Custom Parts"
    };

    private static string GuessPrefixFromName(string name)
    {
        string u = name.ToUpperInvariant();
        if (u.StartsWith("RES", StringComparison.Ordinal) || u.Contains("OHM")) return "R";
        if (u.StartsWith("CAP", StringComparison.Ordinal)) return "C";
        if (u.Contains("LED") || u.StartsWith("1N", StringComparison.Ordinal)) return "D";
        if (u.StartsWith("2N", StringComparison.Ordinal) || u.StartsWith("BC", StringComparison.Ordinal)) return "Q";
        if (u.Contains("CONN") || u.Contains("HDR")) return "J";
        return "U";
    }

    private static string GuessFootprintFromName(string name, int pinCount = 8)
    {
        string u = name.ToUpperInvariant();
        if (u.Contains("SOIC")) return "SOIC-8";
        if (u.Contains("SOT23") || u.Contains("SOT-23")) return "SOT-23";
        if (Regex.IsMatch(u, @"(?:^|[^A-Z0-9])TO-?220(?:-3)?(?:$|[_ .])")) return "TO-220";
        if (u.Contains("TO92") || u.Contains("2N2222") || u.Contains("BC547")) return "TO-92";
        if (u.Contains("LED")) return "LED-5MM";
        if (u.Contains("CAP")) return "RADIAL-5MM";
        if (u.Contains("RES") || pinCount == 2) return "AXIAL-0.4";
        if (pinCount == 3) return "CUSTOM";
        if (pinCount >= 16) return "DIP-16";
        if (pinCount == 14) return "DIP-14";
        return "DIP-8";
    }

    private static bool IsMostlyText(byte[] raw)
    {
        int check = Math.Min(raw.Length, 2048);
        if (check == 0) return true;
        int control = 0;
        for (int i = 0; i < check; i++)
        {
            byte b = raw[i];
            if (b < 9 || (b is > 13 and < 32)) control++;
        }
        return control < check * 0.08;
    }

    [GeneratedRegex(@"^\s*\.SUBCKT\s+([A-Za-z0-9_\-\.]+)\s+([^\r\n;]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex SpiceSubcktRegex();

    [GeneratedRegex(@"\(\s*symbol\s+""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex KiCadSymRegex();

    [GeneratedRegex(@"\(\s*cell\s+([A-Za-z0-9_\-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex EdifCellRegex();

}
