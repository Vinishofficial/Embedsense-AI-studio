using System.Security;
using System.Text;
using ElectroFlow.Core.Models;

namespace ElectroFlow.Core.Import;

public static partial class ProteusLibraryImporter
{
    // Preserve simple single-unit legacy symbols. Fall back as a whole if a
    // primitive isn't supported, rather than combining partial art with DIP pins.
    private static bool TryLegacyDrawing(ImportedComponentCandidate part, List<string[]> rows)
    {
        var pins = new List<PinDefinition>();
        var svg = new StringBuilder();
        int extentX = 0, extentY = 0;
        void Include(int x, int y)
        {
            extentX = Math.Max(extentX, Math.Abs(x));
            extentY = Math.Max(extentY, Math.Abs(y));
        }
        static bool Coordinate(string s, out int value)
        {
            if (!int.TryParse(s, out value) || value is < -20000 or > 20000) return false;
            value = (int)Math.Round(value / 50.0, MidpointRounding.AwayFromZero) * 10;
            return true;
        }

        // Shape coordinates do not have to snap to the electrical grid.
        static bool ShapeCoordinate(string token, out int value)
        {
            if (!int.TryParse(token, out value) || value is < -20000 or > 20000) return false;
            value = (int)Math.Round(value / 5.0, MidpointRounding.AwayFromZero);
            return true;
        }

        bool complete = true;
        foreach (var row in rows)
        {
            if (row.Length >= 9 && row[0] == "S" && row[5] is "0" or "1" && row[6] is "0" or "1"
                && ShapeCoordinate(row[1], out int left) && ShapeCoordinate(row[2], out int top)
                && ShapeCoordinate(row[3], out int right) && ShapeCoordinate(row[4], out int bottom))
            {
                Include(left, top);
                Include(right, bottom);
                svg.Append($"<rect x='{Math.Min(left,right)}' y='{-Math.Max(top,bottom)}' width='{Math.Abs(right-left)}' height='{Math.Abs(top-bottom)}' fill='#20374B' stroke='#8CCBEA' stroke-width='2'/>");
                continue;
            }
            if (row.Length == 0) continue;
            if (row[0] != "X") { complete = false; continue; }
            if (row.Length < 12 || row[9] is not ("0" or "1") || row[10] is not ("0" or "1")
                || !Coordinate(row[3], out int x) || !Coordinate(row[4], out int y)
                || !Coordinate(row[5], out int length) || row[6] is not ("L" or "R" or "U" or "D"))
                return false;
            y = -y;
            int dx = row[6] == "R" ? 1 : row[6] == "L" ? -1 : 0;
            int dy = row[6] == "D" ? 1 : row[6] == "U" ? -1 : 0;
            int endX = x + dx * length, endY = y + dy * length;
            Include(x, y);
            Include(endX, endY);
            var pin = part.Pins[pins.Count];
            pins.Add(new PinDefinition { Name = pin.Name, Label = pin.Label, Kind = pin.Kind, LocalX = x, LocalY = y });
            if (row.Length > 12 && row[12] == "N") continue;
            if (row.Length > 12) complete = false;
            svg.Append($"<line x1='{x}' y1='{y}' x2='{endX}' y2='{endY}' stroke='#D0DCE8' stroke-width='2'/>");
            string anchor = dx == 1 ? "start" : dx == -1 ? "end" : "middle";
            svg.Append($"<text x='{endX + 4*dx}' y='{endY + 10*dy + 3}' text-anchor='{anchor}' font-size='9' fill='#EDFBFF'>{SecurityElement.Escape(pin.Label)}</text>");
        }
        if (pins.Count != part.Pins.Count || pins.Count == 0) return false;
        int ox = (extentX + 9) / 10 * 10 + 10, oy = (extentY + 9) / 10 * 10 + 10;
        part.Geometry = new(2 * ox, 2 * oy, ox, oy, pins.Select(p => new PinDefinition
        {
            Name = p.Name, Label = p.Label, Kind = p.Kind, LocalX = p.LocalX + ox, LocalY = p.LocalY + oy
        }).ToList());
        if (!complete || svg.Length == 0) return false;
        part.CustomSvgMarkup = $"<svg xmlns='http://www.w3.org/2000/svg' width='{2*ox}' height='{2*oy}' viewBox='0 0 {2*ox} {2*oy}'><g transform='translate({ox} {oy})'>{svg}</g></svg>";
        return true;
    }
}
