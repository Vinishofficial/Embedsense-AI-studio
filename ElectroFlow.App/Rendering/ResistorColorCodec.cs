using SkiaSharp;

namespace ElectroFlow.App.Rendering;

public static class ResistorColorCodec
{
    private static readonly SKColor[] DigitColors =
    [
        new(0x18, 0x18, 0x1B), // 0 Black
        new(0x78, 0x35, 0x0F), // 1 Brown
        new(0xDC, 0x26, 0x26), // 2 Red
        new(0xEA, 0x58, 0x0C), // 3 Orange
        new(0xEA, 0xB3, 0x08), // 4 Yellow
        new(0x16, 0xA3, 0x4A), // 5 Green
        new(0x25, 0x63, 0xEB), // 6 Blue
        new(0x93, 0x33, 0xEA), // 7 Violet
        new(0x64, 0x74, 0x8B), // 8 Gray
        new(0xF8, 0xFA, 0xFC)  // 9 White
    ];

    private static readonly SKColor GoldBand = new(0xD4, 0xAF, 0x37);
    private static readonly SKColor SilverBand = new(0xC0, 0xC8, 0xD2);

    /// <summary>
    /// Fills a 4-element span with the 4-band IEC resistor colors for the given resistance in ohms.
    /// Zero allocations.
    /// </summary>
    public static void GetFourBands(double ohms, Span<SKColor> bands)
    {
        if (bands.Length < 4) return;
        double value = Math.Clamp(ohms, 0.1, 99_000_000.0);

        if (value < 1.0)
        {
            int scaled = (int)Math.Round(value * 100.0);
            int d1 = Math.Clamp(scaled / 10, 0, 9);
            int d2 = Math.Clamp(scaled % 10, 0, 9);
            bands[0] = DigitColors[d1];
            bands[1] = DigitColors[d2];
            bands[2] = SilverBand; // x0.01
            bands[3] = GoldBand;
            return;
        }

        if (value < 10.0)
        {
            int scaled = (int)Math.Round(value * 10.0);
            int d1 = Math.Clamp(scaled / 10, 0, 9);
            int d2 = Math.Clamp(scaled % 10, 0, 9);
            bands[0] = DigitColors[d1];
            bands[1] = DigitColors[d2];
            bands[2] = GoldBand; // x0.1
            bands[3] = GoldBand;
            return;
        }

        int exp = (int)Math.Floor(Math.Log10(value)) - 1;
        exp = Math.Clamp(exp, 0, 9);
        int twoDigits = (int)Math.Round(value / Math.Pow(10.0, exp));
        if (twoDigits >= 100)
        {
            twoDigits /= 10;
            exp = Math.Min(9, exp + 1);
        }

        int first = Math.Clamp(twoDigits / 10, 0, 9);
        int second = Math.Clamp(twoDigits % 10, 0, 9);
        bands[0] = DigitColors[first];
        bands[1] = DigitColors[second];
        bands[2] = DigitColors[exp];
        bands[3] = GoldBand; // 5% tolerance
    }

    public static string FormatOhms(double ohms)
    {
        if (ohms >= 1_000_000) return $"{ohms / 1_000_000.0:0.##} M\u03A9";
        if (ohms >= 1_000) return $"{ohms / 1_000.0:0.##} k\u03A9";
        return $"{ohms:0.##} \u03A9";
    }
}
