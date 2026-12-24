using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.Core.Models;
using ElectroFlow.SimEngine.Arduino;

namespace ElectroFlow.App.Services.AI.Tools;

public sealed record FirmwarePinUsage(
    int PinNumber,
    string UsageKind,
    int LineNumber,
    string CallSite);

public sealed record FirmwareAnalysisReport(
    bool HasSetup,
    bool HasLoop,
    bool UsesSerial,
    int? ServoPin,
    IReadOnlyList<int>? LcdPins,
    IReadOnlyDictionary<string, int> ResolvedConstants,
    IReadOnlyList<FirmwarePinUsage> PinUsages,
    IReadOnlyList<string> CompatibilityNotes,
    bool ArduinoCliAvailable);

public static partial class FirmwareAnalysisEngine
{
    [GeneratedRegex(@"^\s*#define\s+([A-Za-z_]\w*)\s+([A-Za-z0-9_x]+)", RegexOptions.Multiline)]
    private static partial Regex DefineRegex();

    [GeneratedRegex(@"\bconst\s+(?:int|byte|unsigned\s+int|long)\s+([A-Za-z_]\w*)\s*=\s*([A-Za-z0-9_x]+)\s*;")]
    private static partial Regex ConstIntRegex();

    [GeneratedRegex(@"\bLiquidCrystal\s+[A-Za-z_]\w*\s*\(([^)]+)\)\s*;")]
    private static partial Regex LcdCtorRegex();

    [GeneratedRegex(@"\b(pinMode|digitalWrite|digitalRead|analogWrite|analogRead)\s*\(\s*([A-Za-z_0-9]+)(?:\s*,\s*([^)]+))?\s*\)")]
    private static partial Regex PinCallRegex();

    [GeneratedRegex(@"\b([A-Za-z_]\w*)\.attach\s*\(\s*([A-Za-z_0-9]+)\s*\)")]
    private static partial Regex ServoAttachRegex();

    public static FirmwareAnalysisReport AnalyzeSketch(string? sketchCode)
    {
        string code = sketchCode ?? "";
        bool cliAvailable = !string.IsNullOrEmpty(ArduinoCompilerService.FindArduinoCli());

        var constants = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["LOW"] = 0, ["HIGH"] = 1,
            ["INPUT"] = 0, ["OUTPUT"] = 1, ["INPUT_PULLUP"] = 2,
            ["LED_BUILTIN"] = 13,
            ["A0"] = 14, ["A1"] = 15, ["A2"] = 16, ["A3"] = 17, ["A4"] = 18, ["A5"] = 19
        };

        foreach (Match m in DefineRegex().Matches(code))
        {
            if (TryResolvePinToken(m.Groups[2].Value, constants, out int val))
                constants[m.Groups[1].Value] = val;
        }
        foreach (Match m in ConstIntRegex().Matches(code))
        {
            if (TryResolvePinToken(m.Groups[2].Value, constants, out int val))
                constants[m.Groups[1].Value] = val;
        }

        var pinUsages = new List<FirmwarePinUsage>();
        var lines = code.Replace("\r\n", "\n").Split('\n');

        for (int idx = 0; idx < lines.Length; idx++)
        {
            int lineNum = idx + 1;
            string line = StripLineComment(lines[idx]);
            if (string.IsNullOrWhiteSpace(line)) continue;

            foreach (Match m in PinCallRegex().Matches(line))
            {
                string fn = m.Groups[1].Value;
                string pinTok = m.Groups[2].Value;
                if (TryResolvePinToken(pinTok, constants, out int pinNum))
                    pinUsages.Add(new FirmwarePinUsage(pinNum, fn, lineNum, m.Value));
            }

            foreach (Match m in ServoAttachRegex().Matches(line))
            {
                if (TryResolvePinToken(m.Groups[2].Value, constants, out int pinNum))
                    pinUsages.Add(new FirmwarePinUsage(pinNum, "Servo.attach", lineNum, m.Value));
            }
        }

        int? servoPin = pinUsages.FirstOrDefault(u => u.UsageKind == "Servo.attach")?.PinNumber;

        List<int>? lcdPins = null;
        var lcdMatch = LcdCtorRegex().Match(code);
        if (lcdMatch.Success)
        {
            lcdPins = [];
            foreach (string rawArg in lcdMatch.Groups[1].Value.Split(','))
            {
                if (TryResolvePinToken(rawArg.Trim(), constants, out int p))
                {
                    lcdPins.Add(p);
                    pinUsages.Add(new FirmwarePinUsage(p, "LiquidCrystal", 1, lcdMatch.Value));
                }
            }
        }

        bool hasSetup = Regex.IsMatch(code, @"\bvoid\s+setup\s*\(");
        bool hasLoop = Regex.IsMatch(code, @"\bvoid\s+loop\s*\(");
        bool usesSerial = Regex.IsMatch(code, @"\bSerial\s*\.");

        var notes = new List<string>();
        if (!hasSetup) notes.Add("Missing 'void setup()' function.");
        if (!hasLoop) notes.Add("Missing 'void loop()' function.");

        if (!cliAvailable)
        {
            if (Regex.IsMatch(code, @"\b(float|double|String)\b"))
                notes.Add("Built-in ElectroFlow AVR compiler uses 16-bit integer math and does not support 'float', 'double', or 'String' (install arduino-cli for full AVR-GCC).");
            if (Regex.IsMatch(code, @"\bswitch\s*\("))
                notes.Add("Built-in ElectroFlow AVR compiler does not support 'switch/case'; use 'if / else if' instead.");
            if (Regex.IsMatch(code, @"#include\s*<(Wire|SPI|EEPROM|SoftwareSerial)\.h>"))
                notes.Add("Built-in ElectroFlow AVR compiler only emulates <Servo.h> and <LiquidCrystal.h>; external libraries require arduino-cli.");
        }

        return new FirmwareAnalysisReport(
            hasSetup,
            hasLoop,
            usesSerial,
            servoPin,
            lcdPins,
            constants,
            pinUsages,
            notes,
            cliAvailable);
    }

    public static IReadOnlyList<DiffLine> ComputeLineDiff(string originalCode, string proposedCode)
    {
        string[] oldLines = (originalCode ?? "").Replace("\r\n", "\n").Split('\n');
        string[] newLines = (proposedCode ?? "").Replace("\r\n", "\n").Split('\n');

        int m = oldLines.Length;
        int n = newLines.Length;
        var dp = new int[m + 1, n + 1];

        for (int i = m - 1; i >= 0; i--)
        {
            for (int j = n - 1; j >= 0; j--)
            {
                dp[i, j] = string.Equals(oldLines[i], newLines[j], StringComparison.Ordinal)
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var result = new List<DiffLine>();
        int x = 0, y = 0;
        while (x < m && y < n)
        {
            if (string.Equals(oldLines[x], newLines[y], StringComparison.Ordinal))
            {
                result.Add(new DiffLine(' ', x + 1, y + 1, oldLines[x]));
                x++;
                y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                result.Add(new DiffLine('-', x + 1, null, oldLines[x]));
                x++;
            }
            else
            {
                result.Add(new DiffLine('+', null, y + 1, newLines[y]));
                y++;
            }
        }
        while (x < m)
        {
            result.Add(new DiffLine('-', x + 1, null, oldLines[x]));
            x++;
        }
        while (y < n)
        {
            result.Add(new DiffLine('+', null, y + 1, newLines[y]));
            y++;
        }
        return result;
    }

    public static string GenerateStarterSketchFromSchematic(AiProjectContext ctx, string behaviorHint = "")
    {
        var uno = ctx.Circuit.Components.FirstOrDefault(c => c.TypeId == "arduino_uno");
        if (uno is null)
            return "// No Arduino Uno R3 found in schematic.\nvoid setup() {}\nvoid loop() {}\n";

        var sb = new StringBuilder();
        sb.AppendLine("// Generated by ElectroFlow AI Engineering Assistant (ATmega328P / Arduino Uno R3)");

        var servo = ctx.Circuit.Components.FirstOrDefault(c => c.TypeId == "servo_sg90");
        var lcd = ctx.Circuit.Components.FirstOrDefault(c => c.TypeId == "lcd_16x2");

        int? servoPin = FindConnectedArduinoPin(ctx, uno, servo, "PWM");
        int[]? lcdPins = lcd is null ? null : new[]
        {
            FindConnectedArduinoPin(ctx, uno, lcd, "RS") ?? 12,
            FindConnectedArduinoPin(ctx, uno, lcd, "E") ?? 11,
            FindConnectedArduinoPin(ctx, uno, lcd, "D4") ?? 5,
            FindConnectedArduinoPin(ctx, uno, lcd, "D5") ?? 4,
            FindConnectedArduinoPin(ctx, uno, lcd, "D6") ?? 3,
            FindConnectedArduinoPin(ctx, uno, lcd, "D7") ?? 2
        };

        var ledPins = new List<(string Designator, int Pin)>();
        foreach (var led in ctx.Circuit.Components.Where(c => c.TypeId.StartsWith("led_", StringComparison.OrdinalIgnoreCase)))
        {
            var p = FindArduinoPinThroughPassiveChain(ctx, uno, led, "A");
            if (p.HasValue)
                ledPins.Add((led.Designator, p.Value));
        }

        int? potPin = null;
        foreach (var pot in ctx.Circuit.Components.Where(c => c.TypeId == "potentiometer"))
        {
            potPin = FindConnectedArduinoPin(ctx, uno, pot, "2");
            if (potPin.HasValue) break;
        }

        int? buttonPin = null;
        foreach (var btn in ctx.Circuit.Components.Where(c => c.TypeId is "push_button" or "toggle_switch"))
        {
            buttonPin = FindConnectedArduinoPin(ctx, uno, btn, "1") ?? FindConnectedArduinoPin(ctx, uno, btn, "2");
            if (buttonPin.HasValue) break;
        }

        if (servo is not null) sb.AppendLine("#include <Servo.h>");
        if (lcd is not null) sb.AppendLine("#include <LiquidCrystal.h>");
        sb.AppendLine();

        foreach (var (des, pin) in ledPins)
            sb.AppendLine($"const int PIN_{SanitizeIdent(des)} = {pin};");
        if (buttonPin.HasValue)
            sb.AppendLine($"const int PIN_INPUT = {buttonPin.Value};");
        if (potPin.HasValue)
            sb.AppendLine($"const int PIN_POT = {(potPin.Value >= 14 ? $"A{potPin.Value - 14}" : potPin.Value.ToString(CultureInfo.InvariantCulture))};");

        if (servo is not null) sb.AppendLine("Servo myServo;");
        if (lcdPins is not null)
            sb.AppendLine($"LiquidCrystal lcd({string.Join(", ", lcdPins)});");

        sb.AppendLine();
        sb.AppendLine("void setup() {");
        sb.AppendLine("  Serial.begin(9600);");
        foreach (var (des, _) in ledPins)
            sb.AppendLine($"  pinMode(PIN_{SanitizeIdent(des)}, OUTPUT);");
        if (buttonPin.HasValue)
            sb.AppendLine("  pinMode(PIN_INPUT, INPUT_PULLUP);");
        if (servo is not null)
            sb.AppendLine($"  myServo.attach({servoPin ?? 9});");
        if (lcd is not null)
        {
            sb.AppendLine("  lcd.begin(16, 2);");
            sb.AppendLine("  lcd.setCursor(0, 0);");
            sb.AppendLine("  lcd.print(\"ElectroFlow Ready\");");
        }
        sb.AppendLine("  Serial.println(\"Firmware initialized\");");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("void loop() {");
        if (potPin.HasValue && servo is not null)
        {
            sb.AppendLine("  int raw = analogRead(PIN_POT);");
            sb.AppendLine("  int angle = map(raw, 0, 1023, 0, 180);");
            sb.AppendLine("  myServo.write(angle);");
            if (lcd is not null)
            {
                sb.AppendLine("  lcd.setCursor(0, 1);");
                sb.AppendLine("  lcd.print(\"Angle: \");");
                sb.AppendLine("  lcd.print(angle);");
                sb.AppendLine("  lcd.print(\"   \");");
            }
            sb.AppendLine("  Serial.print(\"Angle=\");");
            sb.AppendLine("  Serial.println(angle);");
        }
        else if (ledPins.Count > 0)
        {
            foreach (var (des, _) in ledPins)
                sb.AppendLine($"  digitalWrite(PIN_{SanitizeIdent(des)}, HIGH);");
            sb.AppendLine("  delay(250);");
            foreach (var (des, _) in ledPins)
                sb.AppendLine($"  digitalWrite(PIN_{SanitizeIdent(des)}, LOW);");
            sb.AppendLine("  delay(250);");
        }
        else
        {
            sb.AppendLine("  delay(50);");
        }
        sb.AppendLine("}");

        return sb.ToString();
    }

    public static IReadOnlyList<string> AnalyzeCompilerErrors(string compilerLog)
    {
        if (string.IsNullOrWhiteSpace(compilerLog))
            return ["Compiler log is empty."];

        var lines = compilerLog.Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l))
            .ToList();

        var diagnostics = new List<string>();
        foreach (string line in lines)
        {
            if (line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("warning", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(line);
            }
        }
        return diagnostics.Count > 0 ? diagnostics : lines;
    }

    private static int? FindConnectedArduinoPin(AiProjectContext ctx, AiComponentContext uno, AiComponentContext? comp, string pinName)
    {
        if (comp is null) return null;
        string? targetNet = comp.Pins.FirstOrDefault(p => string.Equals(p.PinName, pinName, StringComparison.OrdinalIgnoreCase))?.NetName;
        if (string.IsNullOrEmpty(targetNet)) return null;
        var unoPin = uno.Pins.FirstOrDefault(p => p.ArduinoPinNumber.HasValue && string.Equals(p.NetName, targetNet, StringComparison.Ordinal));
        return unoPin?.ArduinoPinNumber;
    }

    private static int? FindArduinoPinThroughPassiveChain(AiProjectContext ctx, AiComponentContext uno, AiComponentContext target, string startPin)
    {
        string? startNet = target.Pins.FirstOrDefault(p => p.PinName == startPin)?.NetName;
        if (string.IsNullOrEmpty(startNet)) return null;

        var direct = uno.Pins.FirstOrDefault(p => p.ArduinoPinNumber.HasValue && p.NetName == startNet);
        if (direct is not null) return direct.ArduinoPinNumber;

        // Walk 1-hop through series resistor or switch
        var net = ctx.Circuit.Nets.FirstOrDefault(n => n.Name == startNet);
        if (net is null) return null;
        foreach (var pinKey in net.ConnectedPins)
        {
            int idx = pinKey.IndexOf(':');
            if (idx <= 0) continue;
            var neighbor = ctx.Circuit.Components.FirstOrDefault(c => c.Id == pinKey[..idx]);
            if (neighbor is null || neighbor.Id == target.Id) continue;
            if (neighbor.TypeId is "resistor" or "toggle_switch" or "push_button")
            {
                foreach (var otherPin in neighbor.Pins)
                {
                    if (otherPin.PinName == pinKey[(idx + 1)..] || string.IsNullOrEmpty(otherPin.NetName)) continue;
                    var uPin = uno.Pins.FirstOrDefault(p => p.ArduinoPinNumber.HasValue && p.NetName == otherPin.NetName);
                    if (uPin is not null) return uPin.ArduinoPinNumber;
                }
            }
        }
        return null;
    }

    private static string SanitizeIdent(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
            sb.Append(char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_');
        return sb.Length == 0 ? "PIN" : sb.ToString();
    }

    private static bool TryResolvePinToken(string token, Dictionary<string, int> constants, out int value)
    {
        token = token.Trim();
        if (constants.TryGetValue(token, out value))
            return true;
        if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;
        if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(token[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
            return true;
        return false;
    }

    private static string StripLineComment(string line)
    {
        int idx = line.IndexOf("//", StringComparison.Ordinal);
        return idx >= 0 ? line[..idx] : line;
    }
}
