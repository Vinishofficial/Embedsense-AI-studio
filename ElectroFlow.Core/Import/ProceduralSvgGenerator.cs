using System.Globalization;
using System.Net;
using System.Text;
using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;

namespace ElectroFlow.Core.Import;

public enum PackageLayoutStyle
{
    DualInLineIc,
    TwoPinHorizontal,
    ThreePinVertical,
    SingleHeader,
    CustomQuad
}

/// <summary>
/// Generates 10px-grid-aligned realistic SVG symbol artwork and pin definitions for user/Proteus components.
/// </summary>
public static class ProceduralSvgGenerator
{
    public static (double Width, double Height, double OriginX, double OriginY, List<PinDefinition> Pins) BuildAlignedPinLayout(
        IReadOnlyList<(string Name, string Label, PinKind Kind)> pinSpecs,
        PackageLayoutStyle style)
    {
        if (pinSpecs.Count == 0)
            pinSpecs = [("1", "1", PinKind.Passive), ("2", "2", PinKind.Passive)];

        var pins = new List<PinDefinition>(pinSpecs.Count);

        if (style == PackageLayoutStyle.TwoPinHorizontal && pinSpecs.Count == 2)
        {
            const double w = 100, h = 60;
            pins.Add(new PinDefinition { Name = pinSpecs[0].Name, Label = pinSpecs[0].Label, LocalX = 0, LocalY = 30, Kind = pinSpecs[0].Kind });
            pins.Add(new PinDefinition { Name = pinSpecs[1].Name, Label = pinSpecs[1].Label, LocalX = w, LocalY = 30, Kind = pinSpecs[1].Kind });
            return (w, h, 50, 30, pins);
        }

        if (style == PackageLayoutStyle.ThreePinVertical && pinSpecs.Count == 3)
        {
            const double w = 100, h = 80;
            pins.Add(new PinDefinition { Name = pinSpecs[0].Name, Label = pinSpecs[0].Label, LocalX = 0, LocalY = 40, Kind = pinSpecs[0].Kind });
            pins.Add(new PinDefinition { Name = pinSpecs[1].Name, Label = pinSpecs[1].Label, LocalX = 50, LocalY = 80, Kind = pinSpecs[1].Kind });
            pins.Add(new PinDefinition { Name = pinSpecs[2].Name, Label = pinSpecs[2].Label, LocalX = 100, LocalY = 40, Kind = pinSpecs[2].Kind });
            return (w, h, 50, 40, pins);
        }

        if (style == PackageLayoutStyle.SingleHeader)
        {
            int n = pinSpecs.Count;
            double h = RoundUpToMultipleOf20(Math.Max(60, n * 20 + 20));
            const double w = 100;
            double topY = Math.Round((h - (n - 1) * 20.0) * 0.5 / 10.0) * 10.0;
            for (int i = 0; i < n; i++)
            {
                double py = LogicalGrid.Snap(topY + i * 20.0);
                pins.Add(new PinDefinition { Name = pinSpecs[i].Name, Label = pinSpecs[i].Label, LocalX = w, LocalY = py, Kind = pinSpecs[i].Kind });
            }
            return (w, h, w * 0.5, h * 0.5, pins);
        }

        // Standard Proteus Dual-In-Line / IC box layout (left & right columns, 20px pin pitch, W/H multiples of 20)
        int leftCount = (pinSpecs.Count + 1) / 2;
        int rightCount = pinSpecs.Count - leftCount;
        int rows = Math.Max(1, Math.Max(leftCount, rightCount));

        double icW = pinSpecs.Count > 12 ? 180 : 140;
        double icH = RoundUpToMultipleOf20(Math.Max(60, rows * 20 + 20));
        double startY = Math.Round((icH - (rows - 1) * 20.0) * 0.5 / 10.0) * 10.0;

        for (int i = 0; i < leftCount; i++)
        {
            double py = LogicalGrid.Snap(startY + i * 20.0);
            pins.Add(new PinDefinition { Name = pinSpecs[i].Name, Label = pinSpecs[i].Label, LocalX = 0, LocalY = py, Kind = pinSpecs[i].Kind });
        }
        for (int j = 0; j < rightCount; j++)
        {
            // Proteus convention: right-side DIP pins climb upward or mirror cleanly; list top-to-bottom for easy wiring
            int idx = leftCount + j;
            double py = LogicalGrid.Snap(startY + j * 20.0);
            pins.Add(new PinDefinition { Name = pinSpecs[idx].Name, Label = pinSpecs[idx].Label, LocalX = icW, LocalY = py, Kind = pinSpecs[idx].Kind });
        }

        return (icW, icH, icW * 0.5, icH * 0.5, pins);
    }

    public static bool IsThreeLeadTab(string package, int count) =>
        count == 3 && !string.IsNullOrWhiteSpace(package) && package.Split(':')[^1].Trim().ToUpperInvariant() is
            "TO-220" or "TO220" or "TO-220-3" or "TO-220-3_VERTICAL" or "TO-220-3_HORIZONTAL";

    public static string GenerateTabPackage(string displayName, IReadOnlyList<PinDefinition> pins)
    {
        // Generated front view for a confirmed three-lead TO-220 package only.
        string title = WebUtility.HtmlEncode(Truncate(displayName, 12));
        var svg = new StringBuilder("""
            <svg xmlns="http://www.w3.org/2000/svg" width="120" height="160" viewBox="0 0 120 160">
              <defs>
                <linearGradient id="metal"><stop stop-color="#87929A"/><stop offset=".45" stop-color="#EDF2F3"/><stop offset="1" stop-color="#8D969C"/></linearGradient>
                <linearGradient id="resin" x2="0" y2="1"><stop stop-color="#404448"/><stop offset="1" stop-color="#171A1E"/></linearGradient>
              </defs>
              <path d="M22 56 V14 L27 9 H93 L98 14 V56 Z M60 20 a10 10 0 1 0 0 20 a10 10 0 1 0 0 -20" fill="url(#metal)" fill-rule="evenodd" stroke="#798187"/>
            """);
        foreach (var pin in pins)
            svg.Append(CultureInfo.InvariantCulture, $"<rect x='{pin.LocalX-3}' y='100' width='6' height='50' fill='url(#metal)'/>");
        svg.Append("<rect x='19' y='48' width='82' height='63' rx='3' fill='url(#resin)' stroke='#596269'/><path d='M22 51 H98' stroke='#72787B'/>");
        svg.Append($"<text x='60' y='74' font-size='9' fill='#F3F5EE' text-anchor='middle'>{title}</text>");
        foreach (var pin in pins)
            svg.Append(CultureInfo.InvariantCulture, $"<text x='{pin.LocalX}' y='102' font-size='7' fill='#BFD1D5' text-anchor='middle'>{WebUtility.HtmlEncode(Truncate(pin.EffectiveLabel, 4))}</text>");
        return svg.Append("</svg>").ToString();
    }

    public static string GenerateSvg(
        string displayName,
        string packageFootprint,
        string simBehavior,
        double width,
        double height,
        IReadOnlyList<PinDefinition> pins,
        string accentHex = "#38BDF8")
    {
        int w = Math.Max(40, (int)Math.Round(width));
        int h = Math.Max(40, (int)Math.Round(height));
        string safeTitle = WebUtility.HtmlEncode(Truncate(displayName, 18));
        string safePkg = WebUtility.HtmlEncode(Truncate(string.IsNullOrWhiteSpace(packageFootprint) ? "CUSTOM" : packageFootprint, 14));

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {w} {h}\" width=\"{w}\" height=\"{h}\">");
        sb.AppendLine("  <defs>");
        sb.AppendLine("    <linearGradient id=\"pkgBody\" x1=\"0\" y1=\"0\" x2=\"0\" y2=\"1\">");
        sb.AppendLine("      <stop offset=\"0%\" stop-color=\"#273244\"/>");
        sb.AppendLine("      <stop offset=\"100%\" stop-color=\"#111827\"/>");
        sb.AppendLine("    </linearGradient>");
        sb.AppendLine("  </defs>");

        int marginX = w >= 120 ? 22 : 18;
        int marginY = 8;
        int bodyW = Math.Max(20, w - marginX * 2);
        int bodyH = Math.Max(20, h - marginY * 2);

        // Pin leads from boundary (LocalX, LocalY) into component body
        foreach (var pin in pins)
        {
            double px = pin.LocalX;
            double py = pin.LocalY;
            double tx = px <= 1 ? marginX : (px >= w - 1 ? w - marginX : px);
            double ty = py <= 1 ? marginY : (py >= h - 1 ? h - marginY : py);
            string leadColor = pin.Kind switch
            {
                PinKind.Power => "#F59E0B",
                PinKind.Ground => "#38BDF8",
                PinKind.PwmOut => "#34D399",
                PinKind.AnalogIn => "#F472B6",
                _ => "#CBD5E1"
            };
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"  <line x1=\"{px:0}\" y1=\"{py:0}\" x2=\"{tx:0}\" y2=\"{ty:0}\" stroke=\"{leadColor}\" stroke-width=\"2.6\" stroke-linecap=\"round\"/>");
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"  <rect x=\"{(tx - 2):0}\" y=\"{(ty - 2):0}\" width=\"4\" height=\"4\" rx=\"1\" fill=\"#94A3B8\"/>");
        }

        // Package IC/Module body
        string border = simBehavior switch
        {
            "dc_source" => "#F59E0B",
            "led" => "#EF4444",
            "capacitor" => "#3B82F6",
            "resistor" => "#D97706",
            _ => accentHex
        };

        sb.AppendLine(CultureInfo.InvariantCulture,
            $"  <rect x=\"{marginX}\" y=\"{marginY}\" width=\"{bodyW}\" height=\"{bodyH}\" rx=\"5\" fill=\"url(#pkgBody)\" stroke=\"{border}\" stroke-width=\"1.5\"/>");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"  <rect x=\"{marginX + 3}\" y=\"{marginY + 3}\" width=\"{Math.Max(10, bodyW - 6)}\" height=\"{Math.Max(10, bodyH - 6)}\" rx=\"3\" fill=\"none\" stroke=\"{border}\" stroke-opacity=\"0.22\" stroke-width=\"0.9\"/>");

        // Pin-1 IC orientation notch & dot
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"  <circle cx=\"{marginX + 7}\" cy=\"{marginY + 7}\" r=\"2.2\" fill=\"{border}\"/>");

        // Center title & package silkscreen
        double cx = w * 0.5;
        double cy = h * 0.5;
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"  <text x=\"{cx:0.#}\" y=\"{(cy - 2):0.#}\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"9.5\" font-weight=\"bold\" fill=\"#F8FAFC\" text-anchor=\"middle\">{safeTitle}</text>");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"  <text x=\"{cx:0.#}\" y=\"{(cy + 10):0.#}\" font-family=\"Consolas, monospace\" font-size=\"7.5\" font-weight=\"bold\" fill=\"{border}\" text-anchor=\"middle\">{safePkg}</text>");

        // Pin silkscreen labels inside edges
        foreach (var pin in pins)
        {
            string lbl = WebUtility.HtmlEncode(Truncate(pin.Label, 6));
            if (pin.LocalX > 1 && pin.LocalX < w - 1 && pin.LocalY < h - 1)
            {
                // Imported contacts can be inset, including on the top edge.
                // Draw them after the generic body so it cannot hide the contacts.
                double labelX = pin.LocalX < marginX ? marginX + 5 : pin.LocalX > w - marginX ? w - marginX - 5 : pin.LocalX;
                double labelY = pin.LocalY <= 10 ? pin.LocalY + 11 : pin.LocalY >= h - 10 ? pin.LocalY - 6 : pin.LocalY + 2;
                string anchor = pin.LocalX < marginX ? "start" : pin.LocalX > w - marginX ? "end" : "middle";
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"  <circle cx='{pin.LocalX}' cy='{pin.LocalY}' r='2.5' fill='#CBD5E1'/><text x='{labelX}' y='{labelY}' font-size='7' fill='#CBD5E1' text-anchor='{anchor}'>{lbl}</text>");
            }
            else if (pin.LocalX <= 1)
            {
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"  <text x=\"{marginX + 5}\" y=\"{(pin.LocalY + 2.5):0.#}\" font-family=\"Consolas, monospace\" font-size=\"6.8\" font-weight=\"bold\" fill=\"#CBD5E1\" text-anchor=\"start\">{lbl}</text>");
            }
            else if (pin.LocalX >= w - 1)
            {
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"  <text x=\"{w - marginX - 5}\" y=\"{(pin.LocalY + 2.5):0.#}\" font-family=\"Consolas, monospace\" font-size=\"6.8\" font-weight=\"bold\" fill=\"#CBD5E1\" text-anchor=\"end\">{lbl}</text>");
            }
            else if (pin.LocalY >= h - 1)
            {
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"  <text x=\"{pin.LocalX:0.#}\" y=\"{h - marginY - 4}\" font-family=\"Consolas, monospace\" font-size=\"6.8\" font-weight=\"bold\" fill=\"#CBD5E1\" text-anchor=\"middle\">{lbl}</text>");
            }
        }

        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    private static double RoundUpToMultipleOf20(double v) => Math.Ceiling(v / 20.0) * 20.0;

    private static string Truncate(string s, int maxLen)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= maxLen ? s : s[..maxLen]);
}
