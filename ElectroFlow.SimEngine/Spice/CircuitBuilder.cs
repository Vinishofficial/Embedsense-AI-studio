using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Netlist;
using SpiceSharp;
using SpiceSharp.Components;
using SpiceSharp.Simulations;

namespace ElectroFlow.SimEngine.Spice;

public sealed class CircuitBuildResult
{
    public required Circuit Circuit { get; init; }
    public required CompiledNetlist Netlist { get; init; }
    public required Dictionary<string, string> NetAliasMap { get; init; }
    public required List<BuiltComponentInfo> BuiltComponents { get; init; }
    public required HashSet<string> ActiveSpiceNodes { get; init; }
}

public sealed class BuiltComponentInfo
{
    public required ElectronicComponent Component { get; init; }
    public required string PrimarySpiceEntityName { get; set; }
    public string? SecondarySpiceEntityName { get; set; }
    public Dictionary<string, string> PinSpiceEntities { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> PinSign { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool HasCustomCurrentEntity { get; set; }
}

public sealed class CircuitBuilder
{
    public static CircuitBuildResult Build(
        SchematicDocument document,
        IReadOnlySet<string> burnedOutLedIds,
        IReadOnlyDictionary<string, double>? capacitorInitialVoltages = null,
        Func<string, int, double>? mcuPinVoltageProvider = null,
        Func<string, int, bool>? mcuPinIsOutputProvider = null,
        Func<string, int, bool>? mcuPinPullupProvider = null)
    {
        var netlist = NetlistCompiler.Compile(document);
        var circuit = new Circuit();
        var aliasMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var activeNodes = new HashSet<string>(StringComparer.Ordinal);
        var builtComponents = new List<BuiltComponentInfo>();

        // 1. Determine Spice ground mapping ("Net_0" -> "0")
        bool hasExplicitGround = netlist.Nets.Any(n => n.IsGround);
        foreach (var net in netlist.Nets)
            aliasMap[net.Name] = net.IsGround ? "0" : net.Name;

        // Unify Arduino internal GND pins; if schematic has no explicit ground symbol, anchor Arduino GND or first DC source NEG to "0"
        string? fallbackGroundNet = null;
        foreach (var comp in document.Components)
        {
            if (comp.TypeId == "arduino_uno")
            {
                string? arduinoGndNet = null;
                foreach (var pinName in new[] { "GND_TOP", "GND_1", "GND_2" })
                {
                    if (netlist.PinToNet.TryGetValue($"{comp.Id}:{pinName}", out var netName))
                    {
                        if (netName == "Net_0")
                        {
                            arduinoGndNet = "0";
                            break;
                        }
                        arduinoGndNet ??= netName;
                    }
                }
                fallbackGroundNet ??= arduinoGndNet;
                foreach (var pinName in new[] { "GND_TOP", "GND_1", "GND_2" })
                {
                    if (netlist.PinToNet.TryGetValue($"{comp.Id}:{pinName}", out var netName))
                        aliasMap[netName] = hasExplicitGround && netName != "Net_0" && arduinoGndNet != "0" ? netName : "0";
                }
            }
        }

        if (!hasExplicitGround)
        {
            if (fallbackGroundNet is not null && aliasMap.ContainsKey(fallbackGroundNet))
            {
                aliasMap[fallbackGroundNet] = "0";
                hasExplicitGround = true;
            }
            else
            {
                var firstDc = document.Components.FirstOrDefault(c => c.TypeId == "dc_source");
                if (firstDc is not null && netlist.PinToNet.TryGetValue($"{firstDc.Id}:NEG", out var negNet))
                {
                    aliasMap[negNet] = "0";
                    hasExplicitGround = true;
                }
            }
        }

        string ResolveNode(string componentId, string pinName)
        {
            string key = $"{componentId}:{pinName}";
            if (netlist.PinToNet.TryGetValue(key, out var netName) &&
                aliasMap.TryGetValue(netName, out var spiceNode))
            {
                if (spiceNode != "0") activeNodes.Add(spiceNode);
                return spiceNode;
            }
            string isolated = $"NC_{componentId}_{pinName}";
            activeNodes.Add(isolated);
            return isolated;
        }

        // Shared VoltageSwitch model
        bool addedSwitchModel = false;

        int sourceIdx = 0;
        var drivenVoltageNodes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var comp in document.Components)
        {
            var info = new BuiltComponentInfo
            {
                Component = comp,
                PrimarySpiceEntityName = $"{comp.TypeId}_{comp.Id}"
            };

            switch (comp.TypeId)
            {
                case "dc_source":
                {
                    string pos = ResolveNode(comp.Id, "POS");
                    string neg = ResolveNode(comp.Id, "NEG");
                    string vName = $"V_{comp.Id}";
                    sourceIdx++;

                    if (string.Equals(pos, neg, StringComparison.Ordinal))
                    {
                        // Shorted source guard to prevent singular voltage loop
                        string aux = $"VAUX_{comp.Id}";
                        activeNodes.Add(aux);
                        var vs = new VoltageSource(vName, aux, neg, new DynamicWaveformDescription(() => comp.GetDouble(ComponentPropertyKeys.VoltageVolts, 5.0)));
                        vs.Parameters.DcValue = comp.GetDouble(ComponentPropertyKeys.VoltageVolts, 5.0);
                        circuit.Add(vs);
                        circuit.Add(new Resistor($"RESR_{comp.Id}", aux, pos, 0.05));
                        info.PrimarySpiceEntityName = vName;
                    }
                    else if (drivenVoltageNodes.Contains($"{pos}|{neg}"))
                    {
                        // Parallel source guard
                        string aux = $"VAUX_{comp.Id}";
                        activeNodes.Add(aux);
                        var vs = new VoltageSource(vName, aux, neg, new DynamicWaveformDescription(() => comp.GetDouble(ComponentPropertyKeys.VoltageVolts, 5.0)));
                        vs.Parameters.DcValue = comp.GetDouble(ComponentPropertyKeys.VoltageVolts, 5.0);
                        circuit.Add(vs);
                        circuit.Add(new Resistor($"RESR_{comp.Id}", aux, pos, 0.01));
                        info.PrimarySpiceEntityName = vName;
                    }
                    else
                    {
                        drivenVoltageNodes.Add($"{pos}|{neg}");
                        var vs = new VoltageSource(vName, pos, neg, new DynamicWaveformDescription(() => comp.GetDouble(ComponentPropertyKeys.VoltageVolts, 5.0)));
                        vs.Parameters.DcValue = comp.GetDouble(ComponentPropertyKeys.VoltageVolts, 5.0);
                        circuit.Add(vs);
                        info.PrimarySpiceEntityName = vName;
                    }
        // VoltageSource current I(V) enters + and exits - inside SPICE
        info.PinSpiceEntities["POS"] = vName;
        info.PinSign["POS"] = 1.0;
        info.PinSpiceEntities["NEG"] = vName;
        info.PinSign["NEG"] = -1.0;
                    break;
                }

                case "resistor":
                {
                    string n1 = ResolveNode(comp.Id, "1");
                    string n2 = ResolveNode(comp.Id, "2");
                    double rVal = Math.Max(0.01, comp.GetDouble(ComponentPropertyKeys.ResistanceOhms, 220.0));
                    string rName = $"R_{comp.Id}";
                    circuit.Add(new Resistor(rName, n1, n2, rVal));
                    info.PrimarySpiceEntityName = rName;
                    info.PinSpiceEntities["1"] = rName;
                    info.PinSign["1"] = 1.0;
                    info.PinSpiceEntities["2"] = rName;
                    info.PinSign["2"] = -1.0;
                    break;
                }

                case "capacitor":
                {
                    string nPos = ResolveNode(comp.Id, "POS");
                    string nNeg = ResolveNode(comp.Id, "NEG");
                    double cVal = Math.Max(1e-12, comp.GetDouble(ComponentPropertyKeys.CapacitanceFarads, 1e-4));
                    string cName = $"C_{comp.Id}";
                    var cap = new Capacitor(cName, nPos, nNeg, cVal);
                    double v0 = capacitorInitialVoltages is not null && capacitorInitialVoltages.TryGetValue(comp.Id, out double saved)
                        ? saved
                        : 0.0;
                    cap.Parameters.InitialCondition = v0;
                    circuit.Add(cap);
                    info.PrimarySpiceEntityName = cName;
                    info.PinSpiceEntities["POS"] = cName;
                    info.PinSign["POS"] = 1.0;
                    info.PinSpiceEntities["NEG"] = cName;
                    info.PinSign["NEG"] = -1.0;
                    break;
                }

                case "potentiometer":
                {
                    string n1 = ResolveNode(comp.Id, "1");
                    string n2 = ResolveNode(comp.Id, "2"); // Wiper
                    string n3 = ResolveNode(comp.Id, "3");
                    double totalR = Math.Max(1.0, comp.GetDouble(ComponentPropertyKeys.ResistanceOhms, 1000.0));
                    double pos = Math.Clamp(comp.GetDouble(ComponentPropertyKeys.PotentiometerPosition, 0.5), 0.0, 1.0);
                    double rA = Math.Max(0.5, totalR * pos);
                    double rB = Math.Max(0.5, totalR * (1.0 - pos));

                    string rAName = $"RPOTA_{comp.Id}";
                    string rBName = $"RPOTB_{comp.Id}";
                    circuit.Add(new Resistor(rAName, n1, n2, rA));
                    circuit.Add(new Resistor(rBName, n2, n3, rB));
                    info.PrimarySpiceEntityName = rAName;
                    info.SecondarySpiceEntityName = rBName;
                    info.PinSpiceEntities["1"] = rAName;
                    info.PinSign["1"] = 1.0;
                    info.PinSpiceEntities["3"] = rBName;
                    info.PinSign["3"] = -1.0;
                    break;
                }

                case "toggle_switch":
                case "push_button":
                {
                    if (!addedSwitchModel)
                    {
                        var swModel = new VoltageSwitchModel("EF_SW_MODEL");
                        swModel.Parameters.Threshold = 2.5;
                        swModel.Parameters.Hysteresis = 0.05;
                        swModel.Parameters.OnResistance = 0.05;
                        swModel.Parameters.OffResistance = 1e8;
                        circuit.Add(swModel);
                        addedSwitchModel = true;
                    }

                    string n1 = ResolveNode(comp.Id, "1");
                    string n2 = ResolveNode(comp.Id, "2");
                    string ctrlNode = $"SWCTRL_{comp.Id}";
                    activeNodes.Add(ctrlNode);

                    bool defaultClosed = comp.TypeId == "toggle_switch";
                    var ctrlSource = new VoltageSource(
                        $"VSW_{comp.Id}",
                        ctrlNode,
                        "0",
                        new DynamicWaveformDescription(() => comp.GetBool(ComponentPropertyKeys.IsClosed, defaultClosed) ? 5.0 : 0.0));
                    ctrlSource.Parameters.DcValue = comp.GetBool(ComponentPropertyKeys.IsClosed, defaultClosed) ? 5.0 : 0.0;
                    circuit.Add(ctrlSource);

                    string swName = $"SW_{comp.Id}";
                    var sw = new VoltageSwitch(swName, n1, n2, ctrlNode, "0", "EF_SW_MODEL");
                    circuit.Add(sw);
                    info.PrimarySpiceEntityName = swName;
                    info.PinSpiceEntities["1"] = swName;
                    info.PinSign["1"] = 1.0;
                    info.PinSpiceEntities["2"] = swName;
                    info.PinSign["2"] = -1.0;
                    break;
                }

                case "led_red":
                case "led_green":
                case "led_blue":
                case "led_yellow":
                {
                    string nA = ResolveNode(comp.Id, "A");
                    string nK = ResolveNode(comp.Id, "K");
                    if (burnedOutLedIds.Contains(comp.Id))
                    {
                        string rBlown = $"RBLOWN_{comp.Id}";
                        circuit.Add(new Resistor(rBlown, nA, nK, 1e8));
                        info.PrimarySpiceEntityName = rBlown;
                        info.PinSpiceEntities["A"] = rBlown;
                        info.PinSign["A"] = 1.0;
                        info.PinSpiceEntities["K"] = rBlown;
                        info.PinSign["K"] = -1.0;
                    }
                    else
                    {
                        double vf = comp.GetDouble(ComponentPropertyKeys.ForwardVoltage, 1.85);
                        double nCoeff = Math.Max(2.0, vf / 0.9);
                        const double rs = 2.0;
                        const double vt = 0.02585;
                        const double iRef = 0.015;
                        double vJunction = Math.Max(0.4, vf - iRef * rs);
                        double isVal = iRef / (Math.Exp(vJunction / (nCoeff * vt)) - 1.0);

                        string modelName = $"LEDMOD_{comp.Id}";
                        var model = new DiodeModel(modelName);
                        model.Parameters.SaturationCurrent = isVal;
                        model.Parameters.EmissionCoefficient = nCoeff;
                        model.Parameters.Resistance = rs;
                        model.Parameters.BreakdownVoltage = 5.0;
                        circuit.Add(model);

                        string dName = $"D_{comp.Id}";
                        circuit.Add(new Diode(dName, nA, nK, modelName));
                        info.PrimarySpiceEntityName = dName;
                        info.PinSpiceEntities["A"] = dName;
                        info.PinSign["A"] = 1.0;
                        info.PinSpiceEntities["K"] = dName;
                        info.PinSign["K"] = -1.0;
                    }
                    break;
                }

                case "npn_2n2222":
                {
                    double betaF = Math.Clamp(comp.GetDouble(ComponentPropertyKeys.Beta, 200.0), 10.0, 2000.0);
                    string bjtModelName = $"NPN_{comp.Id}";
                    var bjtModel = new BipolarJunctionTransistorModel(bjtModelName);
                    bjtModel.Parameters.SetNpn(true);
                    bjtModel.Parameters.SatCur = 1e-14;
                    bjtModel.Parameters.BetaF = betaF;
                    bjtModel.Parameters.EarlyVoltageForward = 100;
                    bjtModel.Parameters.EmissionCoefficientForward = 1.0;
                    circuit.Add(bjtModel);

                    string nC = ResolveNode(comp.Id, "C");
                    string nB = ResolveNode(comp.Id, "B");
                    string nE = ResolveNode(comp.Id, "E");
                    string qName = $"Q_{comp.Id}";
                    circuit.Add(new BipolarJunctionTransistor(qName, nC, nB, nE, "0", bjtModelName));
                    info.PrimarySpiceEntityName = qName;
                    break;
                }

                case "servo_sg90":
                {
                    string nVcc = ResolveNode(comp.Id, "VCC");
                    string nGnd = ResolveNode(comp.Id, "GND");
                    string nPwm = ResolveNode(comp.Id, "PWM");
                    string rLoad = $"RSERVO_{comp.Id}";
                    circuit.Add(new Resistor(rLoad, nVcc, nGnd, 250.0));
                    circuit.Add(new Resistor($"RSERVO_IN_{comp.Id}", nPwm, nGnd, 50_000.0));
                    info.PrimarySpiceEntityName = rLoad;
                    break;
                }

                case "lcd_16x2":
                {
                    string nVdd = ResolveNode(comp.Id, "VDD");
                    string nVss = ResolveNode(comp.Id, "VSS");
                    string nA = ResolveNode(comp.Id, "A");
                    string nK = ResolveNode(comp.Id, "K");
                    string rLogic = $"RLCD_{comp.Id}";
                    circuit.Add(new Resistor(rLogic, nVdd, nVss, 2000.0));
                    circuit.Add(new Resistor($"RLCD_BL_{comp.Id}", nA, nK, 220.0));
                    foreach (var p in comp.Pins.Where(p => p.Kind == PinKind.DigitalIO))
                    {
                        string nIo = ResolveNode(comp.Id, p.Name);
                        circuit.Add(new Resistor($"RLCD_IO_{comp.Id}_{p.Name}", nIo, nVss, 1_000_000.0));
                    }
                    info.PrimarySpiceEntityName = rLogic;
                    break;
                }

                case "arduino_uno":
                {
                    string n5V = ResolveNode(comp.Id, "5V");
                    string n3V3 = ResolveNode(comp.Id, "3V3");
                    string nGnd = ResolveNode(comp.Id, "GND_1");

                    string src5v = $"VUNO5V_{comp.Id}";
                    string src5vNode = $"UNO5V_INT_{comp.Id}";
                    activeNodes.Add(src5vNode);
                    circuit.Add(new VoltageSource(src5v, src5vNode, nGnd, 5.0));
                    circuit.Add(new Resistor($"RUNO5V_{comp.Id}", src5vNode, n5V, 0.5));

                    string src3v = $"VUNO3V3_{comp.Id}";
                    string src3vNode = $"UNO3V3_INT_{comp.Id}";
                    activeNodes.Add(src3vNode);
                    circuit.Add(new VoltageSource(src3v, src3vNode, nGnd, 3.3));
                    circuit.Add(new Resistor($"RUNO3V3_{comp.Id}", src3vNode, n3V3, 0.5));

                    foreach (var pin in comp.Pins)
                    {
                        if (pin.ArduinoPinNumber is null) continue;
                        int ap = pin.ArduinoPinNumber.Value;
                        string nPin = ResolveNode(comp.Id, pin.Name);
                        bool isOut = mcuPinIsOutputProvider?.Invoke(comp.Id, ap) ?? false;

                        if (isOut)
                        {
                            string drvNode = $"UNODRV_{comp.Id}_{ap}";
                            activeNodes.Add(drvNode);
                            double initV = mcuPinVoltageProvider?.Invoke(comp.Id, ap) ?? 0.0;
                            var pinSrc = new VoltageSource(
                                $"VPIN_{comp.Id}_{ap}",
                                drvNode,
                                nGnd,
                                new DynamicWaveformDescription(() => mcuPinVoltageProvider?.Invoke(comp.Id, ap) ?? 0.0));
                            pinSrc.Parameters.DcValue = initV;
                            circuit.Add(pinSrc);

                            string rPin = $"RPIN_{comp.Id}_{ap}";
                            circuit.Add(new Resistor(rPin, drvNode, nPin, 40.0)); // Realistic ATmega328P pin Ron ~ 40 ohm
                            info.PinSpiceEntities[pin.Name] = rPin;
                            info.PinSign[pin.Name] = 1.0;
                        }
                        else
                        {
                            bool pullup = mcuPinPullupProvider?.Invoke(comp.Id, ap) ?? false;
                            if (pullup)
                            {
                                string puNode = $"UNOPU_{comp.Id}_{ap}";
                                activeNodes.Add(puNode);
                                circuit.Add(new VoltageSource($"VPU_{comp.Id}_{ap}", puNode, nGnd, 5.0));
                                string rPu = $"RPU_{comp.Id}_{ap}";
                                circuit.Add(new Resistor(rPu, puNode, nPin, 35_000.0));
                                info.PinSpiceEntities[pin.Name] = rPu;
                                info.PinSign[pin.Name] = 1.0;
                            }
                            else
                            {
                                string rIn = $"RIN_{comp.Id}_{ap}";
                                circuit.Add(new Resistor(rIn, nPin, nGnd, 10_000_000.0));
                                info.PinSpiceEntities[pin.Name] = rIn;
                                info.PinSign[pin.Name] = 1.0;
                            }
                        }
                    }
                    break;
                }

                default:
                {
                    StampCustomComponent(
                        circuit,
                        comp,
                        info,
                        burnedOutLedIds,
                        capacitorInitialVoltages,
                        activeNodes,
                        drivenVoltageNodes,
                        ref addedSwitchModel,
                        ResolveNode);
                    break;
                }
            }

            builtComponents.Add(info);
        }

        // 2. Bleed resistors (1 Gohm) to ground on every non-ground node prevent singular matrix crashes
        int bleedIdx = 0;
        foreach (var node in activeNodes)
        {
            circuit.Add(new Resistor($"RBLEED_{bleedIdx++}", node, "0", 1e9));
        }

        return new CircuitBuildResult
        {
            Circuit = circuit,
            Netlist = netlist,
            NetAliasMap = aliasMap,
            BuiltComponents = builtComponents,
            ActiveSpiceNodes = activeNodes
        };
    }

    private static void StampCustomComponent(
        Circuit circuit,
        ElectronicComponent comp,
        BuiltComponentInfo info,
        IReadOnlySet<string> burnedOutLedIds,
        IReadOnlyDictionary<string, double>? capacitorInitialVoltages,
        HashSet<string> activeNodes,
        HashSet<string> drivenVoltageNodes,
        ref bool addedSwitchModel,
        Func<string, string, string> resolveNode)
    {
        if (comp.Pins.Count == 0) return;

        string behavior = comp.GetString(ComponentPropertyKeys.SimBehavior, "ic_passthrough").ToLowerInvariant();
        if (ImportedModels.Resolve(comp) == "lm7805")
        {
            // Piecewise linear approximation: off, dropout (VI - 2 V), regulated.
            // The 5 V reference draws its output current from VI via a CCCS.
            string vi = resolveNode(comp.Id, "VI"), vo = resolveNode(comp.Id, "VO"), gnd = resolveNode(comp.Id, "GND");
            string id = comp.Id;
            string drop = $"DROP_{id}", reference = $"REF_{id}", pass = $"PASS_{id}";
            string fixedSource = $"VREF_{id}", dropSource = $"VDROP_{id}";
            string output = $"REGOUT_{id}", sense = $"VSENSE_{id}";
            circuit.Add(new VoltageSource(sense, output, vo, 0));
            circuit.Add(new VoltageSource(dropSource, vi, drop, 2));
            circuit.Add(new VoltageSource(fixedSource, reference, gnd, 5));
            circuit.Add(new CurrentControlledCurrentSource($"FLOAD_{id}", gnd, vi, fixedSource, 1));
            void Gate(string name, string from, string to, bool above, double threshold)
            {
                var model = new VoltageSwitchModel($"M{name}_{id}");
                model.Parameters.Threshold = threshold;
                model.Parameters.Hysteresis = 0.001;
                model.Parameters.OnResistance = above ? 0.025 : 1e10;
                model.Parameters.OffResistance = above ? 1e10 : 0.025;
                circuit.Add(model);
                circuit.Add(new VoltageSwitch($"S{name}_{id}", from, to, vi, gnd, model.Name));
            }
            Gate("ENABLE", drop, pass, true, 2);
            Gate("DROP", pass, output, false, 7);
            Gate("REG", reference, output, true, 7);
            circuit.Add(new Resistor($"RDIS_{id}", vo, gnd, 100_000));
            info.PrimarySpiceEntityName = sense;
            info.HasCustomCurrentEntity = true;
            info.PinSpiceEntities["VO"] = sense;
            info.PinSign["VO"] = -1;
            info.PinSpiceEntities["VI"] = sense;
            info.PinSign["VI"] = 1;
            return;
        }
        if (comp.Pins.Count >= 2 && behavior == "resistor")
        {
            string p0 = comp.Pins[0].Name, p1 = comp.Pins[1].Name;
            string n1 = resolveNode(comp.Id, p0);
            string n2 = resolveNode(comp.Id, p1);
            double rVal = Math.Max(0.01, comp.GetDouble(ComponentPropertyKeys.ResistanceOhms, 1000.0));
            string rName = $"RCUST_{comp.Id}";
            circuit.Add(new Resistor(rName, n1, n2, rVal));
            info.PrimarySpiceEntityName = rName;
            info.HasCustomCurrentEntity = true;
            info.PinSpiceEntities[p0] = rName; info.PinSign[p0] = 1.0;
            info.PinSpiceEntities[p1] = rName; info.PinSign[p1] = -1.0;
            return;
        }

        if (comp.Pins.Count >= 2 && behavior == "capacitor")
        {
            string p0 = comp.Pins[0].Name, p1 = comp.Pins[1].Name;
            string n1 = resolveNode(comp.Id, p0);
            string n2 = resolveNode(comp.Id, p1);
            double cVal = Math.Max(1e-12, comp.GetDouble(ComponentPropertyKeys.CapacitanceFarads, 1e-4));
            string cName = $"CCUST_{comp.Id}";
            var cap = new Capacitor(cName, n1, n2, cVal);
            cap.Parameters.InitialCondition = capacitorInitialVoltages is not null && capacitorInitialVoltages.TryGetValue(comp.Id, out double v0) ? v0 : 0.0;
            circuit.Add(cap);
            info.PrimarySpiceEntityName = cName;
            info.HasCustomCurrentEntity = true;
            info.PinSpiceEntities[p0] = cName; info.PinSign[p0] = 1.0;
            info.PinSpiceEntities[p1] = cName; info.PinSign[p1] = -1.0;
            return;
        }

        if (comp.Pins.Count >= 2 && behavior == "dc_source")
        {
            string p0 = comp.Pins[0].Name, p1 = comp.Pins[1].Name;
            string pos = resolveNode(comp.Id, p0);
            string neg = resolveNode(comp.Id, p1);
            string vName = $"VCUST_{comp.Id}";
            if (string.Equals(pos, neg, StringComparison.Ordinal) || drivenVoltageNodes.Contains($"{pos}|{neg}"))
            {
                string aux = $"VCAUX_{comp.Id}";
                activeNodes.Add(aux);
                var vs = new VoltageSource(vName, aux, neg, new DynamicWaveformDescription(() => comp.GetDouble(ComponentPropertyKeys.VoltageVolts, 5.0)));
                vs.Parameters.DcValue = comp.GetDouble(ComponentPropertyKeys.VoltageVolts, 5.0);
                circuit.Add(vs);
                circuit.Add(new Resistor($"RCESR_{comp.Id}", aux, pos, 0.05));
            }
            else
            {
                drivenVoltageNodes.Add($"{pos}|{neg}");
                var vs = new VoltageSource(vName, pos, neg, new DynamicWaveformDescription(() => comp.GetDouble(ComponentPropertyKeys.VoltageVolts, 5.0)));
                vs.Parameters.DcValue = comp.GetDouble(ComponentPropertyKeys.VoltageVolts, 5.0);
                circuit.Add(vs);
            }
            info.PrimarySpiceEntityName = vName;
            info.HasCustomCurrentEntity = true;
            info.PinSpiceEntities[p0] = vName; info.PinSign[p0] = 1.0;
            info.PinSpiceEntities[p1] = vName; info.PinSign[p1] = -1.0;
            return;
        }

        if (comp.Pins.Count >= 2 && behavior is "led" or "diode")
        {
            string p0 = comp.Pins[0].Name, p1 = comp.Pins[1].Name;
            string nA = resolveNode(comp.Id, p0);
            string nK = resolveNode(comp.Id, p1);
            if (burnedOutLedIds.Contains(comp.Id))
            {
                string rBlown = $"RBLOWNC_{comp.Id}";
                circuit.Add(new Resistor(rBlown, nA, nK, 1e8));
                info.PrimarySpiceEntityName = rBlown;
                info.HasCustomCurrentEntity = true;
                info.PinSpiceEntities[p0] = rBlown; info.PinSign[p0] = 1.0;
                info.PinSpiceEntities[p1] = rBlown; info.PinSign[p1] = -1.0;
            }
            else
            {
                double vf = Math.Clamp(comp.GetDouble(ComponentPropertyKeys.ForwardVoltage, 1.85), 0.4, 5.5);
                double nCoeff = Math.Max(1.8, vf / 0.9);
                const double rs = 2.0, vt = 0.02585, iRef = 0.015;
                double vJunction = Math.Max(0.35, vf - iRef * rs);
                double isVal = iRef / (Math.Exp(vJunction / (nCoeff * vt)) - 1.0);
                string modName = $"DCUSTMOD_{comp.Id}";
                var mod = new DiodeModel(modName);
                mod.Parameters.SaturationCurrent = isVal;
                mod.Parameters.EmissionCoefficient = nCoeff;
                mod.Parameters.Resistance = rs;
                circuit.Add(mod);

                string dName = $"DCUST_{comp.Id}";
                circuit.Add(new Diode(dName, nA, nK, modName));
                info.PrimarySpiceEntityName = dName;
                info.HasCustomCurrentEntity = true;
                info.PinSpiceEntities[p0] = dName; info.PinSign[p0] = 1.0;
                info.PinSpiceEntities[p1] = dName; info.PinSign[p1] = -1.0;
            }
            return;
        }

        if (comp.Pins.Count >= 2 && behavior == "switch")
        {
            if (!addedSwitchModel)
            {
                var swModel = new VoltageSwitchModel("EF_SW_MODEL");
                swModel.Parameters.Threshold = 2.5;
                swModel.Parameters.Hysteresis = 0.05;
                swModel.Parameters.OnResistance = 0.05;
                swModel.Parameters.OffResistance = 1e8;
                circuit.Add(swModel);
                addedSwitchModel = true;
            }
            string p0 = comp.Pins[0].Name, p1 = comp.Pins[1].Name;
            string n1 = resolveNode(comp.Id, p0);
            string n2 = resolveNode(comp.Id, p1);
            string ctrlNode = $"SWCCTRL_{comp.Id}";
            activeNodes.Add(ctrlNode);
            var ctrlSrc = new VoltageSource($"VSWC_{comp.Id}", ctrlNode, "0", new DynamicWaveformDescription(() => comp.GetBool(ComponentPropertyKeys.IsClosed, true) ? 5.0 : 0.0));
            ctrlSrc.Parameters.DcValue = comp.GetBool(ComponentPropertyKeys.IsClosed, true) ? 5.0 : 0.0;
            circuit.Add(ctrlSrc);
            string swName = $"SWC_{comp.Id}";
            circuit.Add(new VoltageSwitch(swName, n1, n2, ctrlNode, "0", "EF_SW_MODEL"));
            info.PrimarySpiceEntityName = swName;
            info.HasCustomCurrentEntity = true;
            info.PinSpiceEntities[p0] = swName; info.PinSign[p0] = 1.0;
            info.PinSpiceEntities[p1] = swName; info.PinSign[p1] = -1.0;
            return;
        }

        // Generic IC / Module / Connector: terminate pins with realistic 100k..1M input loads to reference ground pin
        var gndPin = comp.Pins.FirstOrDefault(p => p.Kind == PinKind.Ground);
        string refNode = gndPin is not null ? resolveNode(comp.Id, gndPin.Name) : "0";
        foreach (var pin in comp.Pins)
        {
            string nPin = resolveNode(comp.Id, pin.Name);
            if (string.Equals(nPin, refNode, StringComparison.Ordinal)) continue;
            double rLoad = pin.Kind == PinKind.Power ? 5_000.0 : 1_000_000.0;
            string rName = $"RIC_{comp.Id}_{pin.Name}";
            circuit.Add(new Resistor(rName, nPin, refNode, rLoad));
            info.PinSpiceEntities[pin.Name] = rName;
            info.PinSign[pin.Name] = 1.0;
            if (!info.HasCustomCurrentEntity)
            {
                info.PrimarySpiceEntityName = rName;
                info.HasCustomCurrentEntity = true;
            }
        }
    }
}
