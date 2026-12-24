using System.Text;
using ElectroFlow.App.Services.AI.Context;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Models;

namespace ElectroFlow.App.Services.AI.Tools;

public sealed record CircuitCheckReport(
    IReadOnlyList<AiFinding> Findings,
    IReadOnlyList<string> UnconnectedPins,
    IReadOnlyList<string> GroundSummary,
    string DeterministicSummary);

public static class CircuitAnalysisEngine
{
    public static CircuitCheckReport AnalyzeTopology(AiProjectContext ctx)
    {
        var findings = new List<AiFinding>();
        var unconnected = new List<string>();
        var groundSummary = new List<string>();

        if (ctx.Circuit.Components.Count == 0)
        {
            findings.Add(new AiFinding("Info", "DeterministicCheck", "Empty Schematic", "No components are currently placed on the schematic."));
            return new CircuitCheckReport(findings, unconnected, groundSummary, "The active schematic is empty (0 components, 0 wires).");
        }

        // 1. Ground analysis (Net_0 is strictly reserved for Ground)
        var net0 = ctx.Circuit.Nets.FirstOrDefault(n => n.IsGround);
        bool hasGroundComp = ctx.Circuit.Components.Any(c => string.Equals(c.TypeId, "ground", StringComparison.OrdinalIgnoreCase));
        if (net0 is not null)
        {
            var labels = net0.ConnectedPins.Select(k => AiContextBuilder.ResolvePinLabel(ctx, k)).ToList();
            groundSummary.Add($"Net_0 (Ground) connects {labels.Count} pin(s): {string.Join(", ", labels)}");
        }
        else if (hasGroundComp)
        {
            groundSummary.Add("Ground symbol exists, but no pins are wired into Net_0.");
            findings.Add(new AiFinding("Warning", "DeterministicCheck", "Disconnected Ground Symbol", "A ground symbol is present but not wired to any circuit return path."));
        }
        else
        {
            findings.Add(new AiFinding(
                "Warning",
                "DeterministicCheck",
                "Missing Explicit Ground (Net_0)",
                "No explicit Ground symbol is placed. SimEngine falls back to Arduino GND or DC Source NEG if present, but adding a Ground symbol ensures unambiguous Net_0 reference."));
            groundSummary.Add("No explicit Net_0 Ground symbol in schematic.");
        }

        // 2. Unconnected pins
        foreach (var comp in ctx.Circuit.Components)
        {
            int connectedCount = 0;
            foreach (var pin in comp.Pins)
            {
                if (string.IsNullOrEmpty(pin.NetName)) continue;
                var net = ctx.Circuit.Nets.FirstOrDefault(n => n.Name == pin.NetName);
                bool hasMate = net is not null && (net.ConnectedPins.Count > 1 || net.ConnectedWireIds.Count > 0);
                if (hasMate)
                {
                    connectedCount++;
                }
                else
                {
                    string pinDesc = $"{comp.Designator}.{pin.PinName}";
                    unconnected.Add(pinDesc);

                    bool isOptional = comp.TypeId == "arduino_uno" && pin.PinName is not ("5V" or "GND_1" or "GND_2" or "GND_TOP")
                                      || comp.TypeId == "lcd_16x2" && pin.PinName is "D0" or "D1" or "D2" or "D3" or "V0" or "RW" or "A" or "K";
                    if (!isOptional && comp.TypeId != "ground")
                    {
                        findings.Add(new AiFinding(
                            "Warning",
                            "DeterministicCheck",
                            $"Unconnected Pin: {pinDesc}",
                            $"{comp.DisplayName} ({comp.Designator}) pin '{pin.PinName}' ({pin.Kind}) is floating.",
                            pinDesc));
                    }
                }
            }

            if (connectedCount == 0)
            {
                findings.Add(new AiFinding(
                    "Warning",
                    "DeterministicCheck",
                    $"Isolated Component: {comp.Designator}",
                    $"{comp.Designator} ({comp.DisplayName}) has zero connected pins.",
                    comp.Designator));
            }
        }

        // 3. Power rail short checks & multiple voltage sources on same net
        var powerNets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var comp in ctx.Circuit.Components)
        {
            if (comp.TypeId == "dc_source")
            {
                var posNet = comp.Pins.FirstOrDefault(p => p.PinName == "POS")?.NetName;
                var negNet = comp.Pins.FirstOrDefault(p => p.PinName == "NEG")?.NetName;
                if (!string.IsNullOrEmpty(posNet) && string.Equals(posNet, negNet, StringComparison.Ordinal))
                {
                    findings.Add(new AiFinding(
                        "Error",
                        "DeterministicCheck",
                        $"Shorted DC Source: {comp.Designator}",
                        $"{comp.Designator} POS and NEG terminals are on the same net ({posNet}).",
                        comp.Designator));
                }
                if (!string.IsNullOrEmpty(posNet))
                {
                    if (!powerNets.TryGetValue(posNet, out var list)) { list = []; powerNets[posNet] = list; }
                    list.Add($"{comp.Designator}.POS");
                }
            }
            else if (comp.TypeId == "arduino_uno")
            {
                var n5 = comp.Pins.FirstOrDefault(p => p.PinName == "5V")?.NetName;
                var n3 = comp.Pins.FirstOrDefault(p => p.PinName == "3V3")?.NetName;
                if (n5 == "Net_0")
                    findings.Add(new AiFinding("Error", "DeterministicCheck", $"{comp.Designator}.5V Shorted to Ground", "Arduino 5V pin is directly shorted to Net_0 (GND).", $"{comp.Designator}.5V"));
                if (n3 == "Net_0")
                    findings.Add(new AiFinding("Error", "DeterministicCheck", $"{comp.Designator}.3V3 Shorted to Ground", "Arduino 3.3V pin is directly shorted to Net_0 (GND).", $"{comp.Designator}.3V3"));
                if (!string.IsNullOrEmpty(n5) && n5 == n3)
                    findings.Add(new AiFinding("Error", "DeterministicCheck", $"{comp.Designator} 5V/3.3V Short", "Arduino 5V and 3.3V rails are shorted together on the same net.", $"{comp.Designator}.5V"));
            }
        }

        // 4. LED series resistor & polarity checks
        foreach (var led in ctx.Circuit.Components.Where(c =>
            c.TypeId.StartsWith("led_", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Properties.GetValueOrDefault(ComponentPropertyKeys.SimBehavior), "led", StringComparison.OrdinalIgnoreCase)))
        {
            var pinA = led.Pins.FirstOrDefault(p => p.PinName == "A");
            var pinK = led.Pins.FirstOrDefault(p => p.PinName == "K");
            if (pinA?.NetName is null || pinK?.NetName is null) continue;

            if (pinA.NetName == pinK.NetName)
            {
                findings.Add(new AiFinding("Error", "DeterministicCheck", $"Shorted LED: {led.Designator}", $"{led.Designator} Anode (A) and Cathode (K) are on the same net ({pinA.NetName}).", led.Designator));
                continue;
            }

            if (pinA.NetName == "Net_0" && pinK.NetName != "Net_0")
            {
                findings.Add(new AiFinding("Warning", "DeterministicCheck", $"Possible Reverse-Biased LED: {led.Designator}", $"{led.Designator} Anode (A) is tied to Ground (Net_0) while Cathode (K) is on {pinK.NetName}. Verify LED polarity.", led.Designator));
            }

            // Check if Anode or Cathode connects directly to a voltage source / Arduino pin without any resistor/potentiometer in series on that node
            bool aDirectSource = IsDrivenDirectlyBySourceOrGpio(ctx, pinA.NetName);
            bool kDirectGround = pinK.NetName == "Net_0" || IsPowerReturn(ctx, pinK.NetName);
            if (aDirectSource && kDirectGround)
            {
                findings.Add(new AiFinding(
                    "Error",
                    "DeterministicCheck",
                    $"Missing Current-Limiting Resistor on {led.Designator}",
                    $"{led.Designator} appears wired directly between a voltage/GPIO source ({pinA.NetName}) and ground/return ({pinK.NetName}) with no series resistor. Current will exceed the 40 mA burnout threshold.",
                    led.Designator));
            }
        }

        // 5. Property validation
        foreach (var f in CheckComponentProperties(ctx))
            findings.Add(f);

        // 6. Servo & LCD checks
        foreach (var servo in ctx.Circuit.Components.Where(c => c.TypeId == "servo_sg90"))
        {
            var vcc = servo.Pins.FirstOrDefault(p => p.PinName == "VCC")?.NetName;
            var gnd = servo.Pins.FirstOrDefault(p => p.PinName == "GND")?.NetName;
            var pwm = servo.Pins.FirstOrDefault(p => p.PinName == "PWM")?.NetName;
            if (!IsNetConnectedToMultiple(ctx, vcc))
                findings.Add(new AiFinding("Warning", "DeterministicCheck", $"{servo.Designator} Missing VCC", $"{servo.Designator}.VCC is not wired to a 5V power net.", $"{servo.Designator}.VCC"));
            if (!IsNetConnectedToMultiple(ctx, gnd))
                findings.Add(new AiFinding("Warning", "DeterministicCheck", $"{servo.Designator} Missing GND", $"{servo.Designator}.GND is not wired to Ground.", $"{servo.Designator}.GND"));
            if (!IsNetConnectedToMultiple(ctx, pwm))
                findings.Add(new AiFinding("Warning", "DeterministicCheck", $"{servo.Designator} Missing PWM Signal", $"{servo.Designator}.PWM is not connected to an Arduino pin.", $"{servo.Designator}.PWM"));
        }

        foreach (var lcd in ctx.Circuit.Components.Where(c => c.TypeId == "lcd_16x2"))
        {
            foreach (string reqPin in new[] { "VDD", "VSS", "RS", "E", "D4", "D5", "D6", "D7" })
            {
                var pNet = lcd.Pins.FirstOrDefault(p => p.PinName == reqPin)?.NetName;
                if (!IsNetConnectedToMultiple(ctx, pNet))
                    findings.Add(new AiFinding("Warning", "DeterministicCheck", $"{lcd.Designator} Missing {reqPin}", $"16x2 LCD {lcd.Designator}.{reqPin} is unconnected.", $"{lcd.Designator}.{reqPin}"));
            }
        }

        string summary = BuildDeterministicSummary(ctx, findings, unconnected, groundSummary);
        return new CircuitCheckReport(findings, unconnected, groundSummary, summary);
    }

    public static IReadOnlyList<AiFinding> CheckComponentProperties(AiProjectContext ctx)
    {
        var findings = new List<AiFinding>();
        var seenDesignators = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in ctx.Circuit.Components)
        {
            if (string.IsNullOrWhiteSpace(c.Designator))
                findings.Add(new AiFinding("Warning", "DeterministicCheck", "Empty Designator", $"Component Id={c.Id} ({c.DisplayName}) has an empty designator.", c.Id));
            else if (!seenDesignators.Add(c.Designator))
                findings.Add(new AiFinding("Warning", "DeterministicCheck", $"Duplicate Designator: {c.Designator}", $"Multiple components share designator '{c.Designator}'.", c.Designator));

            if (c.TypeId == "resistor" &&
                (!double.TryParse(c.Properties.GetValueOrDefault(ComponentPropertyKeys.ResistanceOhms, "220"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double r) || r <= 0))
            {
                findings.Add(new AiFinding("Error", "DeterministicCheck", $"Invalid Resistor Value on {c.Designator}", "Resistance must be > 0 ohms.", c.Designator));
            }
            if (c.TypeId == "capacitor" &&
                (!double.TryParse(c.Properties.GetValueOrDefault(ComponentPropertyKeys.CapacitanceFarads, "0.0001"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double cap) || cap <= 0))
            {
                findings.Add(new AiFinding("Error", "DeterministicCheck", $"Invalid Capacitance on {c.Designator}", "Capacitance must be > 0 farads.", c.Designator));
            }
            if (c.TypeId == "potentiometer" &&
                double.TryParse(c.Properties.GetValueOrDefault(ComponentPropertyKeys.PotentiometerPosition, "0.5"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double pos) &&
                (pos < 0 || pos > 1))
            {
                findings.Add(new AiFinding("Warning", "DeterministicCheck", $"Potentiometer Position Out of Range on {c.Designator}", $"Position {pos} should be in [0.0, 1.0].", c.Designator));
            }
        }
        return findings;
    }

    public static IReadOnlyList<AiFinding> CheckGpioAssignments(AiProjectContext ctx, FirmwareAnalysisReport fw)
    {
        var findings = new List<AiFinding>();
        var uno = ctx.Circuit.Components.FirstOrDefault(c => c.TypeId == "arduino_uno");
        if (uno is null)
        {
            findings.Add(new AiFinding("Info", "DeterministicCheck", "No Arduino Uno R3", "No Arduino Uno R3 is present in the schematic to compare GPIO assignments."));
            return findings;
        }

        // Map Arduino pin number -> PinContext + connected external components
        var unoPinByNum = uno.Pins
            .Where(p => p.ArduinoPinNumber.HasValue)
            .ToDictionary(p => p.ArduinoPinNumber!.Value, p => p);

        var wiredArduinoPins = new Dictionary<int, List<string>>();
        var netDriversOnUno = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        foreach (var (ap, pin) in unoPinByNum)
        {
            if (string.IsNullOrEmpty(pin.NetName)) continue;
            var net = ctx.Circuit.Nets.FirstOrDefault(n => n.Name == pin.NetName);
            if (net is null) continue;

            if (!netDriversOnUno.TryGetValue(pin.NetName, out var unoList))
            {
                unoList = [];
                netDriversOnUno[pin.NetName] = unoList;
            }
            unoList.Add(ap);

            var mates = net.ConnectedPins
                .Where(k => !k.StartsWith($"{uno.Id}:", StringComparison.Ordinal))
                .Select(k => AiContextBuilder.ResolvePinLabel(ctx, k))
                .ToList();

            if (mates.Count > 0)
                wiredArduinoPins[ap] = mates;
        }

        // Check multiple Arduino pins shorted together on same net
        foreach (var kv in netDriversOnUno.Where(kv => kv.Value.Count > 1))
        {
            string pinsStr = string.Join(", ", kv.Value.Select(FormatArduinoPin));
            findings.Add(new AiFinding("Error", "DeterministicCheck", $"Shorted Arduino Pins on {kv.Key}", $"Multiple Arduino pins ({pinsStr}) are wired together on {kv.Key}.", pinsStr));
        }

        // Check every code pin reference vs schematic
        foreach (var usage in fw.PinUsages)
        {
            if (usage.PinNumber < 0 || usage.PinNumber > 19)
            {
                findings.Add(new AiFinding(
                    "Error",
                    "DeterministicCheck",
                    $"Invalid Arduino Uno Pin {usage.PinNumber}",
                    $"Line {usage.LineNumber}: {usage.CallSite} references pin {usage.PinNumber}, which does not exist on ATmega328P / Arduino Uno R3 (valid: 0..19 / A0..A5).",
                    $"Line {usage.LineNumber}"));
                continue;
            }

            if (usage.UsageKind == "analogWrite" && usage.PinNumber is not (3 or 5 or 6 or 9 or 10 or 11))
            {
                findings.Add(new AiFinding(
                    "Warning",
                    "DeterministicCheck",
                    $"Non-PWM Pin Used with analogWrite ({FormatArduinoPin(usage.PinNumber)})",
                    $"Line {usage.LineNumber}: analogWrite({FormatArduinoPin(usage.PinNumber)}, ...) targets a non-PWM pin on Arduino Uno. Hardware Timer PWM pins are D3, D5, D6, D9, D10, D11.",
                    $"{uno.Designator}.{FormatArduinoPin(usage.PinNumber)}"));
            }

            if (usage.UsageKind == "analogRead" && usage.PinNumber is < 14 or > 19)
            {
                findings.Add(new AiFinding(
                    "Warning",
                    "DeterministicCheck",
                    $"Non-Analog Pin Used with analogRead ({FormatArduinoPin(usage.PinNumber)})",
                    $"Line {usage.LineNumber}: analogRead targets {FormatArduinoPin(usage.PinNumber)}, which is not an ADC channel (A0..A5).",
                    $"{uno.Designator}.{FormatArduinoPin(usage.PinNumber)}"));
            }

            if (fw.UsesSerial && usage.PinNumber is 0 or 1)
            {
                findings.Add(new AiFinding(
                    "Warning",
                    "DeterministicCheck",
                    $"UART Conflict on {FormatArduinoPin(usage.PinNumber)}",
                    $"Line {usage.LineNumber}: Sketch uses Serial (D0=RX, D1=TX) AND GPIO call on {FormatArduinoPin(usage.PinNumber)}.",
                    $"{uno.Designator}.{FormatArduinoPin(usage.PinNumber)}"));
            }

            if (!wiredArduinoPins.ContainsKey(usage.PinNumber))
            {
                findings.Add(new AiFinding(
                    "Warning",
                    "DeterministicCheck",
                    $"Firmware Pin Not Wired: {FormatArduinoPin(usage.PinNumber)}",
                    $"Line {usage.LineNumber}: Firmware calls {usage.CallSite} on {FormatArduinoPin(usage.PinNumber)}, but {uno.Designator}.{FormatArduinoPin(usage.PinNumber)} is unconnected in the schematic.",
                    $"{uno.Designator}.{FormatArduinoPin(usage.PinNumber)}"));
            }
        }

        // Check LCD constructor pin mapping against lcd_16x2 schematic wiring
        if (fw.LcdPins is { Count: >= 6 })
        {
            var lcd = ctx.Circuit.Components.FirstOrDefault(c => c.TypeId == "lcd_16x2");
            if (lcd is null)
            {
                findings.Add(new AiFinding("Warning", "DeterministicCheck", "LiquidCrystal Used Without LCD Component", "Firmware declares LiquidCrystal, but no 16x2 LCD (lcd_16x2) exists in the schematic."));
            }
            else
            {
                string[] lcdPinNames = ["RS", "E", "D4", "D5", "D6", "D7"];
                for (int i = 0; i < 6; i++)
                {
                    int fwPin = fw.LcdPins[i];
                    string lcdPinName = lcdPinNames[i];
                    string? lcdNet = lcd.Pins.FirstOrDefault(p => p.PinName == lcdPinName)?.NetName;
                    string? unoNet = unoPinByNum.TryGetValue(fwPin, out var up) ? up.NetName : null;

                    if (string.IsNullOrEmpty(lcdNet) || string.IsNullOrEmpty(unoNet) || !string.Equals(lcdNet, unoNet, StringComparison.Ordinal))
                    {
                        findings.Add(new AiFinding(
                            "Error",
                            "DeterministicCheck",
                            $"LCD Pin Mismatch: {lcd.Designator}.{lcdPinName}",
                            $"Firmware LiquidCrystal expects {lcdPinName} on {FormatArduinoPin(fwPin)} (net '{unoNet ?? "unconnected"}'), but {lcd.Designator}.{lcdPinName} is on net '{lcdNet ?? "unconnected"}'.",
                            $"{lcd.Designator}.{lcdPinName}"));
                    }
                }
            }
        }

        // Check Servo.attach(pin) against servo_sg90 schematic wiring
        if (fw.ServoPin is int servoPin)
        {
            var servo = ctx.Circuit.Components.FirstOrDefault(c => c.TypeId == "servo_sg90");
            if (servo is null)
            {
                findings.Add(new AiFinding("Warning", "DeterministicCheck", "Servo.attach() Without Servo Component", "Firmware attaches a Servo, but no SG90 Servo exists in the schematic."));
            }
            else
            {
                string? pwmNet = servo.Pins.FirstOrDefault(p => p.PinName == "PWM")?.NetName;
                string? unoNet = unoPinByNum.TryGetValue(servoPin, out var up) ? up.NetName : null;
                if (string.IsNullOrEmpty(pwmNet) || string.IsNullOrEmpty(unoNet) || !string.Equals(pwmNet, unoNet, StringComparison.Ordinal))
                {
                    findings.Add(new AiFinding(
                        "Error",
                        "DeterministicCheck",
                        $"Servo PWM Pin Mismatch: {servo.Designator}.PWM",
                        $"Firmware calls servo.attach({FormatArduinoPin(servoPin)}), but {servo.Designator}.PWM (net '{pwmNet ?? "unconnected"}') is not wired to {uno.Designator}.{FormatArduinoPin(servoPin)} (net '{unoNet ?? "unconnected"}').",
                        $"{servo.Designator}.PWM"));
                }
            }
        }

        // Check wired Uno GPIO/Analog pins that firmware never references
        var codePinSet = fw.PinUsages.Select(u => u.PinNumber).ToHashSet();
        foreach (var kv in wiredArduinoPins)
        {
            if (fw.UsesSerial && kv.Key is 0 or 1) continue;
            if (!codePinSet.Contains(kv.Key))
            {
                findings.Add(new AiFinding(
                    "Info",
                    "DeterministicCheck",
                    $"Wired Pin Unused in Firmware: {FormatArduinoPin(kv.Key)}",
                    $"{uno.Designator}.{FormatArduinoPin(kv.Key)} is wired to [{string.Join(", ", kv.Value)}], but no direct pin call referencing {FormatArduinoPin(kv.Key)} was detected in the sketch.",
                    $"{uno.Designator}.{FormatArduinoPin(kv.Key)}"));
            }
        }

        return findings;
    }

    private static bool IsNetConnectedToMultiple(AiProjectContext ctx, string? netName)
    {
        if (string.IsNullOrEmpty(netName)) return false;
        var net = ctx.Circuit.Nets.FirstOrDefault(n => n.Name == netName);
        return net is not null && net.ConnectedPins.Count >= 2;
    }

    private static bool IsDrivenDirectlyBySourceOrGpio(AiProjectContext ctx, string netName)
    {
        var net = ctx.Circuit.Nets.FirstOrDefault(n => n.Name == netName);
        if (net is null) return false;
        foreach (var pinKey in net.ConnectedPins)
        {
            int idx = pinKey.IndexOf(':');
            if (idx <= 0) continue;
            string compId = pinKey[..idx];
            string pinName = pinKey[(idx + 1)..];
            var comp = ctx.Circuit.Components.FirstOrDefault(c => c.Id == compId);
            if (comp is null) continue;
            if (comp.TypeId == "dc_source" && pinName == "POS") return true;
            if (comp.TypeId == "arduino_uno" && (pinName.StartsWith("D", StringComparison.Ordinal) || pinName == "5V" || pinName == "3V3")) return true;
        }
        return false;
    }

    private static bool IsPowerReturn(AiProjectContext ctx, string netName)
    {
        var net = ctx.Circuit.Nets.FirstOrDefault(n => n.Name == netName);
        if (net is null) return false;
        foreach (var pinKey in net.ConnectedPins)
        {
            int idx = pinKey.IndexOf(':');
            if (idx <= 0) continue;
            var comp = ctx.Circuit.Components.FirstOrDefault(c => c.Id == pinKey[..idx]);
            string pinName = pinKey[(idx + 1)..];
            if (comp?.TypeId == "dc_source" && pinName == "NEG") return true;
            if (comp?.TypeId == "arduino_uno" && pinName.StartsWith("GND", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static string FormatArduinoPin(int ap) => ap >= 14 ? $"A{ap - 14}" : $"D{ap}";

    private static string BuildDeterministicSummary(
        AiProjectContext ctx,
        List<AiFinding> findings,
        List<string> unconnected,
        List<string> groundSummary)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Schematic '{ctx.Circuit.Title}': {ctx.Circuit.Components.Count} component(s), {ctx.Circuit.Wires.Count} wire(s), {ctx.Circuit.Nets.Count} net(s).");
        foreach (var g in groundSummary) sb.AppendLine($"Ground: {g}");
        sb.AppendLine($"Components: {string.Join(", ", ctx.Circuit.Components.Select(c => $"{c.Designator} ({c.DisplayName})"))}");
        sb.AppendLine($"Deterministic checks: {findings.Count(f => f.Severity == "Error")} error(s), {findings.Count(f => f.Severity == "Warning")} warning(s), {unconnected.Count} floating pin(s).");
        return sb.ToString().TrimEnd();
    }
}
