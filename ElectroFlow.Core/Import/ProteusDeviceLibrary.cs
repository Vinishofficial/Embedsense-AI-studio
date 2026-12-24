using System.Buffers.Binary;
using System.Net;
using System.Text;
using ElectroFlow.Core.Models;

namespace ElectroFlow.Core.Import;

public static partial class ProteusLibraryImporter
{
    // DEVICE LIBRARY v400. Only follow live directory entries, never obsolete
    // versions of symbols that may still be present in the file.
    private static List<ImportedComponentCandidate> ReadDeviceLibrary(ReadOnlySpan<byte> data, string source)
    {
        var parts = new List<ImportedComponentCandidate>();
        try
        {
            int count = Int(data, 24);
            if (Int(data, 16) != 400 || count < 0 || count > (data.Length - 32) / 80)
                throw new InvalidDataException("Unsupported Proteus device directory.");

            for (int n = 0; n < count; n++)
            {
                var entry = data.Slice(32 + 80 * n, 80);
                int offset = Int(entry, 64);
                var device = data.Slice(offset, Int(data, offset));
                string name = Encoding.Latin1.GetString(entry[..64]).Split('\0')[0].Trim();
                if (name.Length == 0 || BinaryPrimitives.ReadUInt16LittleEndian(device[8..]) == 0) continue;
                parts.Add(ReadDevice(device, name, source));
            }
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new InvalidDataException("Invalid or truncated Proteus device record.", ex);
        }
        return parts;
    }

    private static int Int(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);

    private static string ReadString(ref ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        if (end < 0) throw new InvalidDataException("Unterminated Proteus string.");
        string value = Encoding.Latin1.GetString(bytes[..end]);
        bytes = bytes[(end + 1)..];
        return value;
    }

    private static ImportedComponentCandidate ReadDevice(ReadOnlySpan<byte> device, string name, string source)
    {
        var part = NewProteusPart(name, source);
        part.SourceFormat = $"Proteus ({source})";
        part.SimBehavior = "ic_passthrough";
        part.PackageFootprint = "CUSTOM";
        int metadata = Int(device, 4);
        string properties = Encoding.Latin1.GetString(device.Slice(metadata + 4, Int(device, metadata)));
        foreach (string line in properties.Split('\n'))
        {
            if (line.StartsWith("{PACKAGE=") && !line.Contains('"'))
                part.PackageFootprint = line.TrimEnd('\r', '}')[9..];
            if (line.StartsWith("{PREFIX=")) part.DesignatorPrefix = line.TrimEnd('\r', '}')[8..];
        }

        // First symbol is the default state. Additional states may be animated by VSM.
        var symbol = device[16..metadata];
        var pins = symbol[Int(symbol, 0)..];
        var positions = new List<(double X, double Y)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(device[8..]);
        for (int i = 0; i < count; i++)
        {
            double x = SymbolDrawing.Scale(Int(pins, 4)), y = -SymbolDrawing.Scale(Int(pins, 8));
            pins = pins[16..];
            if (!ReadString(ref pins).StartsWith("$PIN", StringComparison.Ordinal))
                throw new InvalidDataException("Unsupported Proteus pin format.");
            string label = ReadString(ref pins).Split('{')[0];
            string number = ReadString(ref pins);
            if (label.Length == 0) label = number;
            string id = SanitizePinName(label);
            if (!names.Add(id))
            {
                id += "_" + (number.Length > 0 ? number : i.ToString());
                while (!names.Add(id)) id += "_";
            }
            part.Pins.Add(new() { Name = id, Label = label, Kind = InferPinKind(label) });
            positions.Add((x, y));
        }

        var graphics = symbol[12..Int(symbol, 0)];
        var art = new SymbolDrawing(positions);
        int shapes = Int(symbol, 4);
        for (int i = 0; i < shapes; i++)
        {
            int length = Int(graphics, 0);
            if (length < 10) throw new InvalidDataException("Invalid Proteus drawing length.");
            art.Add(graphics[..length]);
            graphics = graphics[length..];
        }

        foreach (var position in positions) art.Include(position.X, position.Y);
        part.Geometry = art.Build(part.Pins, out string svg);
        part.SimBehavior = ImportedModels.Resolve(part.TypeId, part.SimBehavior, part.Geometry.Pins);
        part.CustomSvgMarkup = art.HasArtwork ? svg : null;
        var notes = new List<string>();
        if (!art.HasArtwork) notes.Add("Generated symbol • no supported source shapes");
        if (art.Unsupported.Count > 0)
            notes.Add($"Incomplete artwork • unsupported Proteus records {string.Join(", ", art.Unsupported.Order())}");
        if (art.HasControls) notes.Add("Static symbol • Proteus controls omitted");
        if (part.Geometry.Pins.Select(p => (p.LocalX, p.LocalY)).Distinct().Count() < positions.Count)
            notes.Add("Overlapping pin locations • verify before wiring");
        if (notes.Count > 0)
            part.DefaultProperties[ComponentPropertyKeys.ArtworkNotice] = string.Join(" • ", notes);
        return part;
    }

    private sealed class SymbolDrawing(List<(double X, double Y)> contacts)
    {
        // 100 mil pitch = 254000 source units = two grid steps.
        public static double Scale(int value) => Math.Round(value / 12700.0, 2);
        private readonly StringBuilder _body = new();
        private double _left = double.MaxValue, _right = double.MinValue;
        private double _top = double.MaxValue, _bottom = double.MinValue;

        public void Include(double x, double y)
        {
            _left = Math.Min(x, _left);
            _right = Math.Max(x, _right);
            _top = Math.Min(y, _top);
            _bottom = Math.Max(y, _bottom);
        }

        // Only move drawing features that terminate on a pin. The rest of
        // the artwork retains the source coordinates and proportions.
        private bool AlignContact(ref double x, ref double y)
        {
            foreach (var pin in contacts)
            {
                if (Math.Abs(x - pin.X) > 2 || Math.Abs(y - pin.Y) > 2) continue;
                x = Math.Round(pin.X / 10) * 10;
                y = Math.Round(pin.Y / 10) * 10;
                return true;
            }
            return false;
        }

        public HashSet<int> Unsupported { get; } = [];
        public bool HasControls { get; private set; }
        public bool HasArtwork => _body.Length > 0;

        public void Add(ReadOnlySpan<byte> record)
        {
            int kind = record[8];
            if (kind == 8 && record.Length >= 29)
            {
                // Markers describe origin and interactive hotspots, not SVG primitives.
                var marker = Encoding.ASCII.GetString(record[28..]).Split('\0')[0];
                if (marker == "$MKRORIGIN") return;
                if (marker is "$MKRINCREMENT" or "$MKRDECREMENT" or "$MKRTOGGLE")
                {
                    HasControls = true;
                    return;
                }
            }
            if (kind is not (0 or 1 or 2 or 3 or 4 or 7))
            {
                Unsupported.Add(kind);
                return;
            }
            var data = record[(10 + Int(record, 10))..];
            string stroke = "#" + Convert.ToHexString(record.Slice(19, 3));
            string fill = Int(record, 24) < 0 ? "none" : "#" + Convert.ToHexString(record.Slice(24, 3));
            double width = record[14] == 5 ? 0 : Math.Max(0.5, Scale(Int(record, 15)));
            double x = Scale(Int(data, 0)), y = -Scale(Int(data, 4));
            if (kind != 7) Include(x, y);
            switch (kind)
            {
                case 0:
                    double x2 = Scale(Int(data, 8)), y2 = -Scale(Int(data, 12));
                    bool vertical = x == x2, horizontal = y == y2;
                    bool start = AlignContact(ref x, ref y);
                    bool end = AlignContact(ref x2, ref y2);
                    if (start != end)
                    {
                        if (vertical) x = x2 = start ? x : x2;
                        if (horizontal) y = y2 = start ? y : y2;
                    }
                    Include(x, y);
                    Include(x2, y2);
                    _body.Append(System.Globalization.CultureInfo.InvariantCulture, $"<line x1='{x}' y1='{y}' x2='{x2}' y2='{y2}'");
                    break;
                case 1:
                    double w = Scale(Int(data, 12)), h = Scale(Int(data, 16));
                    Include(x + w, y - h);
                    _body.Append(System.Globalization.CultureInfo.InvariantCulture, $"<rect x='{Math.Min(x,x+w)}' y='{Math.Min(y,y-h)}' width='{Math.Abs(w)}' height='{Math.Abs(h)}'");
                    break;
                case 2:
                    double r = Scale(Int(data, 8));
                    AlignContact(ref x, ref y);
                    Include(x-r, y-r);
                    Include(x+r, y+r);
                    _body.Append(System.Globalization.CultureInfo.InvariantCulture, $"<circle cx='{x}' cy='{y}' r='{r}'");
                    break;
                case 3:
                    double cx1 = Scale(Int(data, 8)), cy1 = -Scale(Int(data, 12));
                    double cx2 = Scale(Int(data, 16)), cy2 = -Scale(Int(data, 20));
                    double ex = Scale(Int(data, 24)), ey = -Scale(Int(data, 28));
                    Include(cx1, cy1);
                    Include(cx2, cy2);
                    Include(ex, ey);
                    _body.Append(System.Globalization.CultureInfo.InvariantCulture, $"<path d='M{x} {y} C{cx1} {cy1} {cx2} {cy2} {ex} {ey}'");
                    fill = "none";
                    break;
                case 4:
                    double size = Scale(Int(data, 16));
                    // The second font metric limits glyph width on dense pin rows.
                    double metric = Scale(Int(data, 20));
                    double fontSize = metric > 0 ? Math.Min(size, metric) : size;
                    var text = data[60..];
                    string label = WebUtility.HtmlEncode(ReadString(ref text));
                    _body.Append(System.Globalization.CultureInfo.InvariantCulture, $"<text x='{x}' y='{y+size}' font-size='{fontSize}' fill='{stroke}'>{label}</text>");
                    return;
                case 7:
                    _body.Append("<polygon points='");
                    int points = Int(data, 0);
                    for (int i = 0; i < points; i++)
                    {
                        x = Scale(Int(data, 22 + i * 8));
                        y = -Scale(Int(data, 26 + i * 8));
                        Include(x, y);
                        _body.Append(System.Globalization.CultureInfo.InvariantCulture, $"{x},{y} ");
                    }
                    _body.Append("'");
                    break;
            }
            _body.Append(System.Globalization.CultureInfo.InvariantCulture, $" stroke='{stroke}' stroke-width='{width}' fill='{fill}'/>");
        }

        public SymbolGeometry Build(List<ImportedPinCandidate> pins, out string svg)
        {
            double dx = 10 - Math.Floor(_left / 10) * 10, dy = 10 - Math.Floor(_top / 10) * 10;
            double w = Math.Ceiling((_right + dx + 10) / 20) * 20;
            double h = Math.Ceiling((_bottom + dy + 10) / 20) * 20;
            svg = FormattableString.Invariant($"<svg xmlns='http://www.w3.org/2000/svg' width='{w}' height='{h}' viewBox='0 0 {w} {h}'><g transform='translate({dx} {dy})'>{_body}</g></svg>");
            var definitions = pins.Select((pin, i) => new PinDefinition
            {
                Name = pin.Name, Label = pin.Label, Kind = pin.Kind,
                LocalX = dx + Math.Round(contacts[i].X / 10) * 10,
                LocalY = dy + Math.Round(contacts[i].Y / 10) * 10
            }).ToList();
            return new(w, h, w / 2, h / 2, definitions);
        }
    }
}