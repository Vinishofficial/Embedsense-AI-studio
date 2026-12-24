using System.Globalization;
using System.Text;

namespace ElectroFlow.SimEngine.Arduino;

public sealed record CompileResult(
    bool Success,
    string? IntelHexText,
    string? FirmwareFilePath,
    string LogOutput,
    bool UsedArduinoCli);

/// <summary>
/// Compiles Arduino (.ino) sketches directly into genuine ATmega328P AVR machine code (.hex)
/// when arduino-cli is unavailable, supporting GPIO, Timer PWM, ADC, UART, Servo (Timer1 ISR),
/// and 4-bit HD44780 LiquidCrystal.
/// </summary>
public sealed class BuiltinInoCompiler
{
    private const ushort SramVarsBase = 0x0100;
    private const ushort SramServoPin = 0x0200;
    private const ushort SramServoTicksLo = 0x0202;
    private const ushort SramServoTicksHi = 0x0203;
    private const ushort SramServoPhase = 0x0204;
    private const ushort SramServoEnabled = 0x0205;
    private const ushort SramLcdRs = 0x0210;
    private const ushort SramLcdEn = 0x0211;
    private const ushort SramLcdD4 = 0x0212;
    private const ushort SramLcdD5 = 0x0213;
    private const ushort SramLcdD6 = 0x0214;
    private const ushort SramLcdD7 = 0x0215;
    private const ushort SramMillis0 = 0x0220;

    private enum TokKind { Ident, Number, StringLit, Symbol, Eof }
    private readonly record struct Token(TokKind Kind, string Text, int Line);

    private readonly List<Token> _tokens = [];
    private int _pos;

    private readonly Dictionary<string, int> _constants = new(StringComparer.Ordinal)
    {
        ["LOW"] = 0, ["HIGH"] = 1,
        ["INPUT"] = 0, ["OUTPUT"] = 1, ["INPUT_PULLUP"] = 2,
        ["LED_BUILTIN"] = 13,
        ["A0"] = 14, ["A1"] = 15, ["A2"] = 16, ["A3"] = 17, ["A4"] = 18, ["A5"] = 19,
        ["true"] = 1, ["false"] = 0
    };

    private readonly Dictionary<string, ushort> _variables = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ushort> _byteArrays = new();
    private ushort _nextVarAddr = SramVarsBase;

    private string? _servoVarName;
    private string? _lcdVarName;
    private int[] _lcdPins = [12, 11, 5, 4, 3, 2]; // default RS, E, D4..D7

    private readonly List<(string Label, string Value)> _stringPool = [];
    private int _labelCounter;

    private sealed class FuncDef
    {
        public required string Name { get; init; }
        public required List<Token> BodyTokens { get; init; }
    }

    private readonly List<FuncDef> _functions = [];
    private readonly List<(string Name, List<Token>? InitExpr)> _globalVarInits = [];

    public static CompileResult Compile(string sketchCode)
    {
        try
        {
            var compiler = new BuiltinInoCompiler();
            string hex = compiler.CompileInternal(sketchCode ?? "");
            return new CompileResult(
                true,
                hex,
                null,
                "Compiled with built-in ElectroFlow AVR compiler (ATmega328P @ 16 MHz, Intel HEX ready).",
                UsedArduinoCli: false);
        }
        catch (Exception ex)
        {
            return new CompileResult(
                false,
                null,
                null,
                $"Sketch compile error: {ex.Message}",
                UsedArduinoCli: false);
        }
    }

    private string NextLabel(string prefix) => $"{prefix}_{_labelCounter++}";

    private ushort GetOrAllocVar(string name)
    {
        if (_variables.TryGetValue(name, out ushort addr)) return addr;
        if (_nextVarAddr + 2 > SramServoPin) throw new InvalidOperationException("Variable storage exhausted.");
        addr = _nextVarAddr;
        _nextVarAddr += 2;
        _variables[name] = addr;
        return addr;
    }

    private string InternString(string text)
    {
        foreach (var (lbl, val) in _stringPool)
        {
            if (string.Equals(val, text, StringComparison.Ordinal))
                return lbl;
        }
        string label = NextLabel("str");
        _stringPool.Add((label, text));
        return label;
    }

    private string CompileInternal(string source)
    {
        PreprocessAndTokenize(source);
        ParseTopLevel();

        var asm = new AvrAssembler();

        // Interrupt Vector Table (ATmega328P word addresses)
        asm.Org(0x0000); asm.Jmp("reset_entry");
        asm.Org(0x0016); asm.Jmp("isr_timer1_compa");
        asm.Org(0x0020); asm.Jmp("isr_timer0_ovf");
        asm.Org(0x0024);

        EmitRuntimeLibrary(asm);

        // Reset Entry Point
        asm.Label("reset_entry");
        asm.Cli();
        asm.Ldi(16, 0xFF); asm.Out(0x3D, 16); // SPL = 0xFF
        asm.Ldi(16, 0x08); asm.Out(0x3E, 16); // SPH = 0x08

        // Clear runtime state SRAM (0x0100..0x023F)
        asm.Ldi(30, 0x00); asm.Ldi(31, 0x01); // Z = 0x0100
        asm.Ldi(16, 0x00);
        asm.Label("clr_sram_loop");
        asm.StZ(16);
        asm.Adiw(30, 1);
        asm.Cpi(31, 0x02);
        asm.Brlt("clr_sram_loop");
        asm.Cpi(30, 0x40);
        asm.Brlt("clr_sram_loop");

        // Configure Timer0 Overflow @ /64 for millis()
        asm.Ldi(16, 0x03); asm.Out(0x25, 16); // TCCR0B = /64
        asm.Ldi(16, 0x01); asm.Sts(0x006E, 16); // TIMSK0 = TOIE0

        // Store default LCD pin mapping
        asm.Ldi(16, (byte)_lcdPins[0]); asm.Sts(SramLcdRs, 16);
        asm.Ldi(16, (byte)_lcdPins[1]); asm.Sts(SramLcdEn, 16);
        asm.Ldi(16, (byte)_lcdPins[2]); asm.Sts(SramLcdD4, 16);
        asm.Ldi(16, (byte)_lcdPins[3]); asm.Sts(SramLcdD5, 16);
        asm.Ldi(16, (byte)_lcdPins[4]); asm.Sts(SramLcdD6, 16);
        asm.Ldi(16, (byte)_lcdPins[5]); asm.Sts(SramLcdD7, 16);

        // Initialize global variables
        foreach (var (varName, initToks) in _globalVarInits)
        {
            ushort addr = GetOrAllocVar(varName);
            if (initToks is not null && initToks.Count > 0)
            {
                var sub = new BuiltinInoCompiler();
                // Evaluate expression in main compiler context
                EmitExprFromTokens(asm, initToks);
                asm.Sts(addr, 24);
                asm.Sts((ushort)(addr + 1), 25);
            }
        }

        asm.Sei();

        if (_functions.Any(f => string.Equals(f.Name, "setup", StringComparison.Ordinal)))
            asm.Call("fn_setup");

        asm.Label("main_loop");
        if (_functions.Any(f => string.Equals(f.Name, "loop", StringComparison.Ordinal)))
            asm.Call("fn_loop");
        asm.Jmp("main_loop");

        // Compile all functions
        foreach (var fn in _functions)
        {
            asm.Label($"fn_{fn.Name}");
            EmitStatementList(asm, fn.BodyTokens);
            asm.Ret();
        }

        // Emit string literals into Flash
        foreach (var (lbl, val) in _stringPool)
        {
            asm.Label(lbl);
            asm.EmitAsciiZ(val);
        }

        return asm.BuildIntelHex();
    }

    private void EmitExprFromTokens(AvrAssembler asm, List<Token> exprTokens)
    {
        var savedTokens = new List<Token>(_tokens);
        int savedPos = _pos;
        _tokens.Clear();
        _tokens.AddRange(exprTokens);
        _tokens.Add(new Token(TokKind.Eof, "", 0));
        _pos = 0;
        EmitExpr(asm);
        _tokens.Clear();
        _tokens.AddRange(savedTokens);
        _pos = savedPos;
    }

    private void EmitStatementList(AvrAssembler asm, List<Token> bodyTokens)
    {
        var savedTokens = new List<Token>(_tokens);
        int savedPos = _pos;
        _tokens.Clear();
        _tokens.AddRange(bodyTokens);
        _tokens.Add(new Token(TokKind.Eof, "", 0));
        _pos = 0;
        while (Peek().Kind != TokKind.Eof)
            EmitStatement(asm);
        _tokens.Clear();
        _tokens.AddRange(savedTokens);
        _pos = savedPos;
    }

    private void PreprocessAndTokenize(string source)
    {
        _tokens.Clear();
        var lines = source.Split('\n');
        int lineNum = 0;
        foreach (var rawLine in lines)
        {
            lineNum++;
            string line = rawLine.Trim();
            if (line.StartsWith("#define", StringComparison.Ordinal))
            {
                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int val))
                    _constants[parts[1]] = val;
                continue;
            }
            if (line.StartsWith("#include", StringComparison.Ordinal) || line.StartsWith("#", StringComparison.Ordinal))
                continue;

            int i = 0;
            while (i < rawLine.Length)
            {
                char c = rawLine[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '/' && i + 1 < rawLine.Length && rawLine[i + 1] == '/') break;
                if (c == '"')
                {
                    i++;
                    var sb = new StringBuilder();
                    while (i < rawLine.Length && rawLine[i] != '"')
                    {
                        if (rawLine[i] == '\\' && i + 1 < rawLine.Length)
                        {
                            i++;
                            sb.Append(rawLine[i] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => rawLine[i] });
                        }
                        else sb.Append(rawLine[i]);
                        i++;
                    }
                    if (i < rawLine.Length) i++;
                    _tokens.Add(new Token(TokKind.StringLit, sb.ToString(), lineNum));
                    continue;
                }
                if (char.IsDigit(c))
                {
                    int start = i;
                    while (i < rawLine.Length && (char.IsLetterOrDigit(rawLine[i]) || rawLine[i] == '.')) i++;
                    _tokens.Add(new Token(TokKind.Number, rawLine[start..i], lineNum));
                    continue;
                }
                if (char.IsLetter(c) || c == '_')
                {
                    int start = i;
                    while (i < rawLine.Length && (char.IsLetterOrDigit(rawLine[i]) || rawLine[i] == '_')) i++;
                    _tokens.Add(new Token(TokKind.Ident, rawLine[start..i], lineNum));
                    continue;
                }
                if (i + 1 < rawLine.Length)
                {
                    string two = rawLine.Substring(i, 2);
                    if (two is "==" or "!=" or "<=" or ">=" or "++" or "--" or "+=" or "-=" or "&&" or "||" or "<<" or "|=")
                    {
                        _tokens.Add(new Token(TokKind.Symbol, two, lineNum));
                        i += 2;
                        continue;
                    }
                }
                _tokens.Add(new Token(TokKind.Symbol, c.ToString(), lineNum));
                i++;
            }
        }
        _tokens.Add(new Token(TokKind.Eof, "", lineNum));
        _pos = 0;
    }

    private Token Peek(int offset = 0) => (_pos + offset < _tokens.Count) ? _tokens[_pos + offset] : _tokens[^1];
    private Token Consume() { var t = Peek(); if (_pos < _tokens.Count - 1) _pos++; return t; }
    private bool Match(string text) { if (Peek().Text == text) { Consume(); return true; } return false; }

    private void ParseTopLevel()
    {
        while (Peek().Kind != TokKind.Eof)
        {
            if (Match("const"))
            {
                Consume(); // type (int, etc.)
                string name = Consume().Text;
                Match("=");
                int val = EvalConstExpr();
                _constants[name] = val;
                Match(";");
                continue;
            }

            if (Peek().Text is "Servo" or "LiquidCrystal")
            {
                string cls = Consume().Text;
                string objName = Consume().Text;
                if (cls == "Servo")
                {
                    _servoVarName = objName;
                    Match(";");
                }
                else
                {
                    _lcdVarName = objName;
                    if (Match("("))
                    {
                        var args = new List<int>();
                        while (!Match(")") && Peek().Kind != TokKind.Eof)
                        {
                            args.Add(EvalConstExpr());
                            Match(",");
                        }
                        if (args.Count >= 6) _lcdPins = [.. args.Take(6)];
                    }
                    Match(";");
                }
                continue;
            }

            if (Peek().Text is "void" or "int" or "long" or "unsigned" or "byte" or "bool")
            {
                string retType = Consume().Text;
                if (retType == "unsigned" && Peek().Text is "int" or "long") Consume();
                string name = Consume().Text;

                if (Match("("))
                {
                    while (!Match(")") && Peek().Kind != TokKind.Eof) Consume();
                    if (Match("{"))
                    {
                        var body = CaptureBlockTokens();
                        _functions.Add(new FuncDef { Name = name, BodyTokens = body });
                    }
                    else Match(";");
                }
                else
                {
                    List<Token>? initExpr = null;
                    if (Match("="))
                    {
                        initExpr = [];
                        while (Peek().Text != ";" && Peek().Kind != TokKind.Eof)
                            initExpr.Add(Consume());
                    }
                    Match(";");
                    _globalVarInits.Add((name, initExpr));
                }
                continue;
            }

            Consume();
        }
    }

    private List<Token> CaptureBlockTokens()
    {
        var body = new List<Token>();
        int depth = 1;
        while (Peek().Kind != TokKind.Eof && depth > 0)
        {
            var t = Consume();
            if (t.Text == "{") depth++;
            else if (t.Text == "}")
            {
                depth--;
                if (depth == 0) break;
            }
            body.Add(t);
        }
        return body;
    }

    private int EvalConstExpr()
    {
        var t = Consume();
        if (t.Kind == TokKind.Number)
        {
            if (t.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(t.Text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hx))
                return hx;
            if (double.TryParse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                return (int)Math.Round(dv);
        }
        if (_constants.TryGetValue(t.Text, out int cv))
            return cv;
        return 0;
    }

    private void EmitStatement(AvrAssembler asm)
    {
        if (Match(";")) return;

        if (Match("{"))
        {
            while (!Match("}") && Peek().Kind != TokKind.Eof)
                EmitStatement(asm);
            return;
        }

        if (Match("const"))
        {
            Consume();
            string cname = Consume().Text;
            Match("=");
            _constants[cname] = EvalConstExpr();
            Match(";");
            return;
        }

        if (Peek().Text is "int" or "long" or "byte" or "bool" or "unsigned")
        {
            string tp = Consume().Text;
            if (tp == "unsigned" && Peek().Text is "int" or "long") Consume();
            string vname = Consume().Text;
            if (tp == "byte" && Match("["))
            {
                int size = EvalConstExpr();
                if (!Match("]") || size < 1 || size > SramServoPin - _nextVarAddr)
                    throw new InvalidOperationException("Invalid byte array size.");
                ushort start = _nextVarAddr;
                _byteArrays[vname] = start;
                _nextVarAddr += (ushort)size;
                if (Match("="))
                {
                    if (!Match("{")) throw new InvalidOperationException("Expected byte array initializer.");
                    int i = 0;
                    while (!Match("}"))
                    {
                        if (i >= size || Peek().Kind == TokKind.Eof) throw new InvalidOperationException("Invalid byte array initializer.");
                        EmitExpr(asm);
                        asm.Sts((ushort)(start + i++), 24);
                        Match(",");
                    }
                    asm.Ldi(24, 0);
                    while (i < size) asm.Sts((ushort)(start + i++), 24);
                }
                Match(";");
                return;
            }
            ushort addr = GetOrAllocVar(vname);
            if (Match("="))
            {
                EmitExpr(asm);
                asm.Sts(addr, 24);
                asm.Sts((ushort)(addr + 1), 25);
            }
            Match(";");
            return;
        }

        if (Match("if"))
        {
            Match("(");
            EmitExpr(asm);
            Match(")");
            string lblElse = NextLabel("else");
            string lblEnd = NextLabel("endif");
            string lblTrue = NextLabel("if_true");
            asm.Mov(16, 24);
            asm.Or(16, 25);
            asm.Brne(lblTrue);
            asm.Jmp(lblElse);
            asm.Label(lblTrue);
            EmitStatement(asm);
            asm.Jmp(lblEnd);
            asm.Label(lblElse);
            if (Match("else"))
                EmitStatement(asm);
            asm.Label(lblEnd);
            return;
        }

        if (Match("while"))
        {
            string lblStart = NextLabel("while_start");
            string lblEnd = NextLabel("while_end");
            asm.Label(lblStart);
            Match("(");
            EmitExpr(asm);
            Match(")");
            asm.Mov(16, 24);
            asm.Or(16, 25);
            string lblBody = NextLabel("while_body");
            asm.Brne(lblBody);
            asm.Jmp(lblEnd);
            asm.Label(lblBody);
            EmitStatement(asm);
            asm.Jmp(lblStart);
            asm.Label(lblEnd);
            return;
        }

        if (Match("for"))
        {
            Match("(");
            if (Peek().Text != ";") EmitStatement(asm); else Match(";");

            var condToks = new List<Token>();
            while (Peek().Text != ";" && Peek().Kind != TokKind.Eof) condToks.Add(Consume());
            Match(";");

            var stepToks = new List<Token>();
            int paren = 0;
            while (Peek().Kind != TokKind.Eof)
            {
                if (Peek().Text == "(") paren++;
                else if (Peek().Text == ")")
                {
                    if (paren == 0) break;
                    paren--;
                }
                stepToks.Add(Consume());
            }
            Match(")");

            string lblCond = NextLabel("for_cond");
            string lblBody = NextLabel("for_body");
            string lblEnd = NextLabel("for_end");

            asm.Label(lblCond);
            if (condToks.Count > 0)
            {
                EmitExprFromTokens(asm, condToks);
                asm.Mov(16, 24);
                asm.Or(16, 25);
                asm.Brne(lblBody);
                asm.Jmp(lblEnd);
            }
            asm.Label(lblBody);
            EmitStatement(asm);
            if (stepToks.Count > 0)
            {
                stepToks.Add(new Token(TokKind.Symbol, ";", 0));
                EmitStatementList(asm, stepToks);
            }
            asm.Jmp(lblCond);
            asm.Label(lblEnd);
            return;
        }

        if (Match("return"))
        {
            if (Peek().Text != ";") EmitExpr(asm);
            Match(";");
            asm.Ret();
            return;
        }

        if (_byteArrays.TryGetValue(Peek().Text, out ushort array) && Peek(1).Text == "[")
        {
            Consume();
            EmitArrayAddress(asm, array);
            asm.Push(30); asm.Push(31);
            bool merge = Match("|=");
            if (!merge && !Match("=")) throw new InvalidOperationException("Expected byte array assignment.");
            EmitExpr(asm);
            asm.Pop(31); asm.Pop(30);
            if (merge) { asm.LdZ(16); asm.Or(24, 16); }
            asm.StZ(24);
            Match(";");
            return;
        }

        // Assignment or increment/decrement or call
        if (Peek().Kind == TokKind.Ident && Peek(1).Text is "=" or "+=" or "-=" or "++" or "--")
        {
            string vname = Consume().Text;
            ushort addr = GetOrAllocVar(vname);
            string op = Consume().Text;
            if (op == "=")
            {
                EmitExpr(asm);
                asm.Sts(addr, 24);
                asm.Sts((ushort)(addr + 1), 25);
            }
            else if (op == "+=")
            {
                EmitExpr(asm);
                asm.Lds(18, addr);
                asm.Lds(19, (ushort)(addr + 1));
                asm.Add(24, 18);
                asm.Adc(25, 19);
                asm.Sts(addr, 24);
                asm.Sts((ushort)(addr + 1), 25);
            }
            else if (op == "-=")
            {
                EmitExpr(asm);
                asm.Lds(18, addr);
                asm.Lds(19, (ushort)(addr + 1));
                asm.Sub(18, 24);
                asm.Sbc(19, 25);
                asm.Sts(addr, 18);
                asm.Sts((ushort)(addr + 1), 19);
            }
            else if (op == "++")
            {
                asm.Lds(24, addr);
                asm.Lds(25, (ushort)(addr + 1));
                asm.Adiw(24, 1);
                asm.Sts(addr, 24);
                asm.Sts((ushort)(addr + 1), 25);
            }
            else if (op == "--")
            {
                asm.Lds(24, addr);
                asm.Lds(25, (ushort)(addr + 1));
                asm.Sbiw(24, 1);
                asm.Sts(addr, 24);
                asm.Sts((ushort)(addr + 1), 25);
            }
            Match(";");
            return;
        }

        EmitExpr(asm);
        Match(";");
    }

    private void EmitExpr(AvrAssembler asm) => EmitLogicalOr(asm);

    private void EmitLogicalOr(AvrAssembler asm)
    {
        EmitLogicalAnd(asm);
        while (Match("||"))
        {
            asm.Push(24); asm.Push(25);
            EmitLogicalAnd(asm);
            asm.Pop(19); asm.Pop(18);
            asm.Or(24, 18);
            asm.Or(25, 19);
            asm.Or(24, 25);
            string t = NextLabel("or_t");
            string d = NextLabel("or_d");
            asm.Brne(t);
            asm.Ldi(24, 0); asm.Ldi(25, 0); asm.Rjmp(d);
            asm.Label(t);
            asm.Ldi(24, 1); asm.Ldi(25, 0);
            asm.Label(d);
        }
    }

    private void EmitLogicalAnd(AvrAssembler asm)
    {
        EmitComparison(asm);
        while (Match("&&"))
        {
            asm.Push(24); asm.Push(25);
            EmitComparison(asm);
            asm.Pop(19); asm.Pop(18);
            string f = NextLabel("and_f");
            string d = NextLabel("and_d");
            asm.Mov(16, 18); asm.Or(16, 19); asm.Breq(f);
            asm.Mov(16, 24); asm.Or(16, 25); asm.Breq(f);
            asm.Ldi(24, 1); asm.Ldi(25, 0); asm.Rjmp(d);
            asm.Label(f);
            asm.Ldi(24, 0); asm.Ldi(25, 0);
            asm.Label(d);
        }
    }

    private void EmitComparison(AvrAssembler asm)
    {
        EmitShift(asm);
        while (Peek().Text is "==" or "!=" or "<" or "<=" or ">" or ">=")
        {
            string op = Consume().Text;
            asm.Push(24); asm.Push(25);
            EmitShift(asm);
            asm.Movw(20, 24); // R21:R20 = rhs
            asm.Pop(19); asm.Pop(18); // R19:R18 = lhs

            string lblTrue = NextLabel("cmp_t");
            string lblDone = NextLabel("cmp_d");

            switch (op)
            {
                case "==":
                    asm.Cp(18, 20); asm.Cpc(19, 21); asm.Breq(lblTrue);
                    break;
                case "!=":
                    asm.Cp(18, 20); asm.Cpc(19, 21); asm.Brne(lblTrue);
                    break;
                case "<":
                    asm.Cp(18, 20); asm.Cpc(19, 21); asm.Brlt(lblTrue);
                    break;
                case ">=":
                    asm.Cp(18, 20); asm.Cpc(19, 21); asm.Brge(lblTrue);
                    break;
                case ">":
                    asm.Cp(20, 18); asm.Cpc(21, 19); asm.Brlt(lblTrue);
                    break;
                case "<=":
                    asm.Cp(20, 18); asm.Cpc(21, 19); asm.Brge(lblTrue);
                    break;
            }
            asm.Ldi(24, 0); asm.Ldi(25, 0); asm.Rjmp(lblDone);
            asm.Label(lblTrue);
            asm.Ldi(24, 1); asm.Ldi(25, 0);
            asm.Label(lblDone);
        }
    }

    private void EmitArrayAddress(AvrAssembler asm, ushort start)
    {
        Match("[");
        EmitExpr(asm);
        if (!Match("]")) throw new InvalidOperationException("Missing closing array bracket.");
        asm.Ldi(30, (byte)start); asm.Ldi(31, (byte)(start >> 8));
        asm.Add(30, 24); asm.Adc(31, 25);
    }

    private void EmitShift(AvrAssembler asm)
    {
        EmitAddSub(asm);
        while (Match("<<"))
        {
            asm.Push(24); asm.Push(25);
            EmitAddSub(asm);
            asm.Mov(16, 24);
            asm.Pop(25); asm.Pop(24);
            string loop = NextLabel("shift"), done = NextLabel("shift_done");
            asm.Cpi(16, 0); asm.Breq(done);
            asm.Label(loop);
            asm.Add(24, 24); asm.Adc(25, 25);
            asm.Dec(16); asm.Brne(loop);
            asm.Label(done);
        }
    }

    private void EmitAddSub(AvrAssembler asm)
    {
        EmitMulDiv(asm);
        while (Peek().Text is "+" or "-")
        {
            string op = Consume().Text;
            asm.Push(24); asm.Push(25);
            EmitMulDiv(asm);
            asm.Movw(20, 24); // rhs
            asm.Pop(25); asm.Pop(24); // lhs
            if (op == "+")
            {
                asm.Add(24, 20);
                asm.Adc(25, 21);
            }
            else
            {
                asm.Sub(24, 20);
                asm.Sbc(25, 21);
            }
        }
    }

    private void EmitMulDiv(AvrAssembler asm)
    {
        EmitUnary(asm);
        while (Peek().Text is "*" or "/" or "%")
        {
            string op = Consume().Text;
            asm.Push(24); asm.Push(25);
            EmitUnary(asm);
            asm.Movw(22, 24); // rhs -> R23:R22
            asm.Pop(25); asm.Pop(24); // lhs -> R25:R24
            if (op == "*") asm.Call("rt_mul16");
            else if (op == "/") asm.Call("rt_div16");
            else { asm.Call("rt_div16"); asm.Movw(24, 22); } // remainder in R23:R22
        }
    }

    private void EmitUnary(AvrAssembler asm)
    {
        if (Match("-"))
        {
            EmitUnary(asm);
            asm.Ldi(18, 0); asm.Ldi(19, 0);
            asm.Sub(18, 24); asm.Sbc(19, 25);
            asm.Movw(24, 18);
            return;
        }
        if (Match("!"))
        {
            EmitUnary(asm);
            asm.Mov(16, 24); asm.Or(16, 25);
            string z = NextLabel("not_z");
            string d = NextLabel("not_d");
            asm.Breq(z);
            asm.Ldi(24, 0); asm.Ldi(25, 0); asm.Rjmp(d);
            asm.Label(z);
            asm.Ldi(24, 1); asm.Ldi(25, 0);
            asm.Label(d);
            return;
        }
        EmitPrimary(asm);
    }

    private void EmitPrimary(AvrAssembler asm)
    {
        if (Match("("))
        {
            EmitExpr(asm);
            Match(")");
            return;
        }

        var t = Consume();
        if (t.Kind == TokKind.Number)
        {
            int v = t.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(t.Text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hx)
                ? hx
                : (int)Math.Round(double.Parse(t.Text, CultureInfo.InvariantCulture));
            short sv = (short)v;
            asm.Ldi(24, (byte)(sv & 0xFF));
            asm.Ldi(25, (byte)((sv >> 8) & 0xFF));
            return;
        }

        if (t.Kind == TokKind.Ident)
        {
            // Object method call: Serial.print, lcd.print, servo.write, etc.
            if (Match("."))
            {
                string method = Consume().Text;
                Match("(");
                EmitObjectMethodCall(asm, t.Text, method);
                return;
            }

            if (Match("("))
            {
                EmitBuiltinOrUserCall(asm, t.Text);
                return;
            }

            if (_constants.TryGetValue(t.Text, out int cv))
            {
                short sv = (short)cv;
                asm.Ldi(24, (byte)(sv & 0xFF));
                asm.Ldi(25, (byte)((sv >> 8) & 0xFF));
                return;
            }

            if (_byteArrays.TryGetValue(t.Text, out ushort array) && Peek().Text == "[")
            {
                EmitArrayAddress(asm, array);
                asm.LdZ(24); asm.Ldi(25, 0);
                return;
            }
            ushort addr = GetOrAllocVar(t.Text);
            asm.Lds(24, addr);
            asm.Lds(25, (ushort)(addr + 1));
            return;
        }

        asm.Ldi(24, 0); asm.Ldi(25, 0);
    }

    private void EmitObjectMethodCall(AvrAssembler asm, string objName, string method)
    {
        if (objName == "Wire")
        {
            // Blocking transactions on the simulator bus. Registers 0xE0..E5
            // are private to this runtime and do not emulate the AVR TWI ISR.
            asm.Ldi(25, 0);
            switch (method)
            {
                case "begin": break;
                case "beginTransmission":
                    EmitExpr(asm); asm.Sts(0xE0, 24);
                    break;
                case "write":
                    EmitExpr(asm); asm.Sts(0xE1, 24); asm.Ldi(24, 1);
                    break;
                case "endTransmission":
                    if (Peek().Text != ")") EmitExpr(asm);
                    asm.Sts(0xE2, 24); asm.Lds(24, 0xE2);
                    break;
                case "requestFrom":
                    EmitExpr(asm); asm.Sts(0xE0, 24);
                    if (!Match(",")) throw new InvalidOperationException("Wire.requestFrom expects address and length.");
                    EmitExpr(asm); asm.Sts(0xE3, 24); asm.Lds(24, 0xE3);
                    break;
                case "available": asm.Lds(24, 0xE4); break;
                case "read":
                    string empty = NextLabel("wire_empty"), done = NextLabel("wire_done");
                    asm.Lds(24, 0xE4); asm.Cpi(24, 0); asm.Breq(empty);
                    asm.Lds(24, 0xE5); asm.Rjmp(done);
                    asm.Label(empty); asm.Ldi(24, 255); asm.Ldi(25, 255);
                    asm.Label(done);
                    break;
                default: throw new InvalidOperationException($"Unsupported simulated Wire method {method}.");
            }
            if (method != "read") asm.Ldi(25, 0);
            if (!Match(")")) throw new InvalidOperationException($"Unsupported Wire.{method} arguments.");
            return;
        }
        if (string.Equals(objName, "Serial", StringComparison.Ordinal))
        {
            if (method == "begin")
            {
                if (Peek().Text != ")") EmitExpr(asm);
                Match(")");
                asm.Ldi(16, 0x18); asm.Sts(0x00C1, 16); // RXEN0 | TXEN0
                asm.Ldi(16, 0x20); asm.Sts(0x00C0, 16);
                return;
            }
            if (method is "print" or "println")
            {
                if (Peek().Kind == TokKind.StringLit)
                {
                    string txt = Consume().Text;
                    if (method == "println") txt += "\r\n";
                    string lbl = InternString(txt);
                    asm.LdiByteAddr(30, 31, lbl);
                    asm.Call("rt_uart_puts_flash");
                    while (Match(",")) Consume();
                    Match(")");
                    return;
                }
                if (Peek().Text != ")")
                {
                    EmitExpr(asm);
                    if (Match(",")) while (Peek().Text != ")" && Peek().Kind != TokKind.Eof) Consume();
                    asm.Call("rt_uart_print_i16");
                }
                if (method == "println")
                {
                    asm.Ldi(24, (byte)'\r'); asm.Call("rt_uart_putc");
                    asm.Ldi(24, (byte)'\n'); asm.Call("rt_uart_putc");
                }
                Match(")");
                return;
            }
        }

        if (string.Equals(objName, _servoVarName, StringComparison.Ordinal))
        {
            if (method == "attach")
            {
                EmitExpr(asm);
                Match(")");
                asm.Sts(SramServoPin, 24);
                asm.Ldi(22, 1);
                asm.Call("rt_pin_mode");
                // Set default 90 deg = 1472 us = 2944 ticks
                asm.Ldi(16, 0x80); asm.Sts(SramServoTicksLo, 16);
                asm.Ldi(16, 0x0B); asm.Sts(SramServoTicksHi, 16);
                asm.Ldi(16, 1); asm.Sts(SramServoEnabled, 16);
                // Configure Timer1 /8 (0.5 us/tick) + OCIE1A
                asm.Ldi(16, 0x00); asm.Sts(0x0080, 16); // TCCR1A = 0
                asm.Ldi(16, 0x02); asm.Sts(0x0081, 16); // TCCR1B = /8
                asm.Ldi(16, 0x00); asm.Sts(0x0089, 16); // OCR1AH
                asm.Ldi(16, 0x64); asm.Sts(0x0088, 16); // OCR1AL = 100
                asm.Ldi(16, 0x02); asm.Sts(0x006F, 16); // TIMSK1 = OCIE1A
                return;
            }
            if (method == "write")
            {
                EmitExpr(asm);
                Match(")");
                asm.Call("rt_servo_set_angle");
                return;
            }
        }

        if (string.Equals(objName, _lcdVarName, StringComparison.Ordinal))
        {
            if (method == "begin")
            {
                while (!Match(")") && Peek().Kind != TokKind.Eof) Consume();
                asm.Call("rt_lcd_init");
                return;
            }
            if (method == "clear")
            {
                Match(")");
                asm.Ldi(24, 0x01); asm.Ldi(22, 0);
                asm.Call("rt_lcd_byte");
                asm.Ldi(24, 2); asm.Ldi(25, 0); asm.Call("rt_delay_ms");
                return;
            }
            if (method == "setCursor")
            {
                EmitExpr(asm); // col
                asm.Push(24);
                Match(",");
                EmitExpr(asm); // row
                Match(")");
                asm.Pop(22); // col
                // addr = 0x80 | (row ? 0x40 : 0) | (col & 0x0F)
                asm.Andi(22, 0x0F);
                asm.Ldi(18, 0x80);
                asm.Sbrc(24, 0);
                asm.Ori(18, 0x40);
                asm.Or(22, 18);
                asm.Mov(24, 22);
                asm.Ldi(22, 0);
                asm.Call("rt_lcd_byte");
                return;
            }
            if (method == "print")
            {
                if (Peek().Kind == TokKind.StringLit)
                {
                    string lbl = InternString(Consume().Text);
                    Match(")");
                    asm.LdiByteAddr(30, 31, lbl);
                    asm.Call("rt_lcd_puts_flash");
                    return;
                }
                EmitExpr(asm);
                Match(")");
                asm.Call("rt_lcd_print_i16");
                return;
            }
        }

        while (!Match(")") && Peek().Kind != TokKind.Eof) Consume();
    }

    private void EmitBuiltinOrUserCall(AvrAssembler asm, string fnName)
    {
        switch (fnName)
        {
            case "pinMode":
                EmitExpr(asm); asm.Push(24);
                Match(",");
                EmitExpr(asm); Match(")");
                asm.Mov(22, 24); asm.Pop(24);
                asm.Call("rt_pin_mode");
                return;

            case "digitalWrite":
                EmitExpr(asm); asm.Push(24);
                Match(",");
                EmitExpr(asm); Match(")");
                asm.Mov(22, 24); asm.Pop(24);
                asm.Call("rt_digital_write");
                return;

            case "digitalRead":
                EmitExpr(asm); Match(")");
                asm.Call("rt_digital_read");
                asm.Ldi(25, 0);
                return;

            case "analogWrite":
                EmitExpr(asm); asm.Push(24);
                Match(",");
                EmitExpr(asm); Match(")");
                asm.Mov(22, 24); asm.Pop(24);
                asm.Call("rt_analog_write");
                return;

            case "analogRead":
                EmitExpr(asm); Match(")");
                asm.Call("rt_analog_read");
                return;

            case "delay":
                EmitExpr(asm); Match(")");
                asm.Call("rt_delay_ms");
                return;

            case "delayMicroseconds":
                EmitExpr(asm); Match(")");
                asm.Call("rt_delay_us");
                return;

            case "micros":
                Match(")");
                // NativeBridge latches the high byte on the low read. Elapsed
                // subtraction wraps modulo 65536 like other built-in expressions.
                asm.Lds(24, 0xF0);
                asm.Lds(25, 0xF1);
                return;

            case "millis":
                Match(")");
                asm.Cli();
                asm.Lds(24, SramMillis0);
                asm.Lds(25, (ushort)(SramMillis0 + 1));
                asm.Sei();
                return;

            case "constrain":
                EmitExpr(asm); asm.Push(24); asm.Push(25); // x
                Match(",");
                EmitExpr(asm); asm.Push(24); asm.Push(25); // lo
                Match(",");
                EmitExpr(asm); Match(")");
                asm.Movw(20, 24); // hi -> R21:R20
                asm.Pop(23); asm.Pop(22); // lo -> R23:R22
                asm.Pop(25); asm.Pop(24); // x -> R25:R24
                string l1 = NextLabel("con_lo"), l2 = NextLabel("con_hi"), ld = NextLabel("con_done");
                asm.Cp(24, 22); asm.Cpc(25, 23); asm.Brge(l1);
                asm.Movw(24, 22); asm.Rjmp(ld);
                asm.Label(l1);
                asm.Cp(20, 24); asm.Cpc(21, 25); asm.Brge(l2);
                asm.Movw(24, 20);
                asm.Label(l2);
                asm.Label(ld);
                return;

            case "map":
                // map(x, inMin, inMax, outMin, outMax) using 32-bit intermediate (no 16-bit overflow!)
                EmitExpr(asm); asm.Push(24); asm.Push(25); Match(","); // x
                EmitExpr(asm); asm.Push(24); asm.Push(25); Match(","); // inMin
                EmitExpr(asm); asm.Push(24); asm.Push(25); Match(","); // inMax
                EmitExpr(asm); asm.Push(24); asm.Push(25); Match(","); // outMin
                EmitExpr(asm); Match(")"); // outMax -> R25:R24
                asm.Movw(16, 24); // outMax -> R17:R16
                asm.Pop(19); asm.Pop(18); // outMin -> R19:R18
                asm.Pop(21); asm.Pop(20); // inMax -> R21:R20
                asm.Pop(23); asm.Pop(22); // inMin -> R23:R22
                asm.Pop(25); asm.Pop(24); // x -> R25:R24
                asm.Push(18); asm.Push(19); // save outMin
                asm.Sub(24, 22); asm.Sbc(25, 23); // a = x - inMin
                asm.Sub(16, 18); asm.Sbc(17, 19); // b = outMax - outMin
                asm.Sub(20, 22); asm.Sbc(21, 23); // den = inMax - inMin
                asm.Movw(22, 16); // R23:R22 = b
                // Push den, call rt_muldiv_u32_16(a=R25:R24, b=R23:R22, den=R21:R20)
                asm.Call("rt_muldiv32");
                asm.Pop(19); asm.Pop(18); // outMin
                asm.Add(24, 18); asm.Adc(25, 19);
                return;

            default:
                while (!Match(")") && Peek().Kind != TokKind.Eof) Consume();
                if (_functions.Any(f => string.Equals(f.Name, fnName, StringComparison.Ordinal)))
                    asm.Call($"fn_{fnName}");
                return;
        }
    }

    private void EmitRuntimeLibrary(AvrAssembler asm)
    {
        // Pin mapping table in Flash: 20 entries * 2 bytes (port_io_addr, bit_mask)
        asm.Label("rt_pin_table");
        for (int p = 0; p < 8; p++) asm.EmitWord((ushort)(0x0B | ((1 << p) << 8)));      // PORTD (0x0B)
        for (int p = 0; p < 6; p++) asm.EmitWord((ushort)(0x05 | ((1 << p) << 8)));      // PORTB (0x05)
        for (int p = 0; p < 6; p++) asm.EmitWord((ushort)(0x08 | ((1 << p) << 8)));      // PORTC (0x08)

        // Helper: rt_resolve_pin (R24=pin -> R18=port_io, R19=mask, Z=data_addr_of_PORTx)
        asm.Label("rt_resolve_pin");
        asm.Cpi(24, 20);
        asm.Brcc("rt_pin_invalid");
        asm.LdiByteAddr(30, 31, "rt_pin_table");
        asm.Mov(18, 24);
        asm.Add(18, 18); // *2
        asm.Add(30, 18);
        asm.Ldi(19, 0);
        asm.Adc(31, 19);
        asm.LpmZInc(18); // port_io
        asm.LpmZInc(19); // mask
        asm.Mov(30, 18);
        asm.Subi(30, unchecked((byte)-0x20)); // +0x20 -> data space PORTx
        asm.Ldi(31, 0);
        asm.Ret();
        asm.Label("rt_pin_invalid");
        asm.Ldi(19, 0);
        asm.Ldi(30, 0x3E); asm.Ldi(31, 0); // harmless scratch
        asm.Ret();

        // rt_pin_mode(R24=pin, R22=mode: 0=IN, 1=OUT, 2=IN_PULLUP)
        asm.Label("rt_pin_mode");
        asm.Call("rt_resolve_pin");
        asm.Cpi(19, 0); asm.Breq("rt_pm_done");
        asm.Sbiw(30, 1); // Z -> DDRx
        asm.Cpi(22, 1); asm.Breq("rt_pm_out");
        // Input
        asm.LdZ(16);
        asm.Mov(17, 19); asm.EmitWord((ushort)(0x9510)); // COM R17 (0x9400 | 17<<4)
        asm.And(16, 17);
        asm.StZ(16);
        asm.Adiw(30, 1); // Z -> PORTx
        asm.LdZ(16);
        asm.Cpi(22, 2); asm.Breq("rt_pm_pu");
        asm.And(16, 17);
        asm.StZ(16);
        asm.Ret();
        asm.Label("rt_pm_pu");
        asm.Or(16, 19);
        asm.StZ(16);
        asm.Ret();
        asm.Label("rt_pm_out");
        asm.LdZ(16);
        asm.Or(16, 19);
        asm.StZ(16);
        asm.Label("rt_pm_done");
        asm.Ret();

        // rt_digital_write(R24=pin, R22=val)
        asm.Label("rt_digital_write");
        asm.Call("rt_resolve_pin");
        asm.Cpi(19, 0); asm.Breq("rt_dw_done");
        asm.LdZ(16);
        asm.Cpi(22, 0); asm.Breq("rt_dw_low");
        asm.Or(16, 19);
        asm.StZ(16);
        asm.Ret();
        asm.Label("rt_dw_low");
        asm.Mov(17, 19); asm.EmitWord(0x9510); // COM R17
        asm.And(16, 17);
        asm.StZ(16);
        asm.Label("rt_dw_done");
        asm.Ret();

        // rt_digital_read(R24=pin -> R24=0|1)
        asm.Label("rt_digital_read");
        asm.Call("rt_resolve_pin");
        asm.Cpi(19, 0); asm.Breq("rt_dr_zero");
        asm.Sbiw(30, 2); // Z -> PINx
        asm.LdZ(16);
        asm.And(16, 19);
        asm.Breq("rt_dr_zero");
        asm.Ldi(24, 1); asm.Ret();
        asm.Label("rt_dr_zero");
        asm.Ldi(24, 0); asm.Ret();

        // rt_analog_write(R24=pin, R22=duty)
        asm.Label("rt_analog_write");
        asm.Push(24); asm.Push(22);
        asm.Ldi(22, 1); asm.Call("rt_pin_mode");
        asm.Pop(22); asm.Pop(24);
        asm.Cpi(22, 0); asm.Brne("rt_aw_nz");
        asm.Jmp("rt_aw_digital_off");
        asm.Label("rt_aw_nz");
        asm.Cpi(22, 255); asm.Brne("rt_aw_pwm");
        asm.Ldi(22, 1); asm.Jmp("rt_digital_write");
        asm.Label("rt_aw_digital_off");
        asm.Ldi(22, 0); asm.Jmp("rt_digital_write");
        asm.Label("rt_aw_pwm");
        // D6 (OC0A), D5 (OC0B), D9 (OC1A), D10 (OC1B), D11 (OC2A), D3 (OC2B)
        asm.Cpi(24, 6); asm.Breq("rt_pwm_d6");
        asm.Cpi(24, 5); asm.Breq("rt_pwm_d5");
        asm.Cpi(24, 9); asm.Breq("rt_pwm_d9");
        asm.Cpi(24, 10); asm.Breq("rt_pwm_d10");
        asm.Cpi(24, 11); asm.Breq("rt_pwm_d11");
        asm.Cpi(24, 3); asm.Breq("rt_pwm_d3");
        // Fallback threshold
        asm.Cpi(22, 128); asm.Brge("rt_aw_hi");
        asm.Ldi(22, 0); asm.Jmp("rt_digital_write");
        asm.Label("rt_aw_hi");
        asm.Ldi(22, 1); asm.Jmp("rt_digital_write");

        asm.Label("rt_pwm_d6");
        asm.In(16, 0x24); asm.Ori(16, 0x83); asm.Out(0x24, 16); // TCCR0A COM0A1|WGM01|WGM00
        asm.Out(0x27, 22); asm.Ret(); // OCR0A
        asm.Label("rt_pwm_d5");
        asm.In(16, 0x24); asm.Ori(16, 0x23); asm.Out(0x24, 16); // TCCR0A COM0B1|WGM01|WGM00
        asm.Out(0x28, 22); asm.Ret(); // OCR0B
        asm.Label("rt_pwm_d9");
        asm.Lds(16, 0x0080); asm.Ori(16, 0x81); asm.Sts(0x0080, 16); // TCCR1A COM1A1|WGM10
        asm.Ldi(16, 0x0B); asm.Sts(0x0081, 16); // TCCR1B WGM12|/64
        asm.Ldi(16, 0); asm.Sts(0x0089, 16); asm.Sts(0x0088, 22); asm.Ret(); // OCR1A
        asm.Label("rt_pwm_d10");
        asm.Lds(16, 0x0080); asm.Ori(16, 0x21); asm.Sts(0x0080, 16); // TCCR1A COM1B1|WGM10
        asm.Ldi(16, 0x0B); asm.Sts(0x0081, 16);
        asm.Ldi(16, 0); asm.Sts(0x008B, 16); asm.Sts(0x008A, 22); asm.Ret(); // OCR1B
        asm.Label("rt_pwm_d11");
        asm.Lds(16, 0x00B0); asm.Ori(16, 0x83); asm.Sts(0x00B0, 16); // TCCR2A
        asm.Ldi(16, 0x04); asm.Sts(0x00B1, 16);
        asm.Sts(0x00B3, 22); asm.Ret();
        asm.Label("rt_pwm_d3");
        asm.Lds(16, 0x00B0); asm.Ori(16, 0x23); asm.Sts(0x00B0, 16);
        asm.Ldi(16, 0x04); asm.Sts(0x00B1, 16);
        asm.Sts(0x00B4, 22); asm.Ret();

        // rt_analog_read(R24=chOrPin -> R25:R24=0..1023)
        asm.Label("rt_analog_read");
        asm.Cpi(24, 14);
        asm.Brlt("rt_ar_ch_ok");
        asm.Subi(24, 14);
        asm.Label("rt_ar_ch_ok");
        asm.Andi(24, 0x07);
        asm.Ori(24, 0x40); // AVcc ref
        asm.Sts(0x007C, 24); // ADMUX
        asm.Ldi(16, 0xC7); asm.Sts(0x007A, 16); // ADCSRA ADEN|ADSC|/128
        asm.Label("rt_ar_wait");
        asm.Lds(16, 0x007A);
        asm.Sbrc(16, 6);
        asm.Rjmp("rt_ar_wait");
        asm.Lds(24, 0x0078); // ADCL
        asm.Lds(25, 0x0079); // ADCH
        asm.Ret();

        // rt_delay_ms(R25:R24=ms) -> 16,000 cycles per ms
        asm.Label("rt_delay_ms");
        asm.Mov(16, 24); asm.Or(16, 25); asm.Breq("rt_dms_done");
        asm.Label("rt_dms_outer");
        asm.Ldi(26, 0x98); asm.Ldi(27, 0x0F); // 3992 iterations * 4 cycles = 15,968 cycles
        asm.Label("rt_dms_inner");
        asm.Sbiw(26, 1);
        asm.Brne("rt_dms_inner");
        asm.Sbiw(24, 1);
        asm.Brne("rt_dms_outer");
        asm.Label("rt_dms_done");
        asm.Ret();

        // rt_delay_us(R25:R24=us) -> ~16 cycles per us
        asm.Label("rt_delay_us");
        asm.Mov(16, 24); asm.Or(16, 25); asm.Breq("rt_dus_done");
        asm.Label("rt_dus_loop");
        for (int n = 0; n < 12; n++) asm.Nop();
        asm.Sbiw(24, 1);
        asm.Brne("rt_dus_loop");
        asm.Label("rt_dus_done");
        asm.Ret();

        // rt_uart_putc(R24=ch)
        asm.Label("rt_uart_putc");
        asm.Lds(16, 0x00C0);
        asm.Sbrs(16, 5); // UDRE0
        asm.Rjmp("rt_uart_putc");
        asm.Sts(0x00C6, 24);
        asm.Ret();

        // rt_uart_puts_flash(Z=ptr)
        asm.Label("rt_uart_puts_flash");
        asm.LpmZInc(24);
        asm.Cpi(24, 0); asm.Breq("rt_upf_done");
        asm.Call("rt_uart_putc");
        asm.Rjmp("rt_uart_puts_flash");
        asm.Label("rt_upf_done");
        asm.Ret();

        // rt_uart_print_i16(R25:R24)
        asm.Label("rt_uart_print_i16");
        asm.Ldi(22, 0); // mode 0 = UART
        asm.Jmp("rt_print_i16_common");

        asm.Label("rt_lcd_print_i16");
        asm.Ldi(22, 1); // mode 1 = LCD

        asm.Label("rt_print_i16_common");
        asm.Push(22);
        asm.Sbrs(25, 7); asm.Rjmp("rt_pi_pos");
        // Negative
        asm.Push(24); asm.Push(25);
        asm.Ldi(24, (byte)'-');
        asm.Call("rt_emit_char_mode");
        asm.Pop(25); asm.Pop(24);
        asm.Ldi(16, 0); asm.Ldi(17, 0);
        asm.Sub(16, 24); asm.Sbc(17, 25);
        asm.Movw(24, 16);

        asm.Label("rt_pi_pos");
        // Convert unsigned R25:R24 using repeated subtraction table [10000, 1000, 100, 10, 1]
        asm.Pop(22); // mode
        asm.Ldi(20, 0); // started flag
        asm.Ldi(18, 0x10); asm.Ldi(19, 0x27); asm.Call("rt_emit_digit"); // 10000
        asm.Ldi(18, 0xE8); asm.Ldi(19, 0x03); asm.Call("rt_emit_digit"); // 1000
        asm.Ldi(18, 100);  asm.Ldi(19, 0);    asm.Call("rt_emit_digit"); // 100
        asm.Ldi(18, 10);   asm.Ldi(19, 0);    asm.Call("rt_emit_digit"); // 10
        asm.Ldi(20, 1); // always print ones digit
        asm.Ldi(18, 1);    asm.Ldi(19, 0);    asm.Call("rt_emit_digit"); // 1
        asm.Ret();

        asm.Label("rt_emit_digit");
        asm.Ldi(21, (byte)'0');
        asm.Label("rt_ed_loop");
        asm.Cp(24, 18); asm.Cpc(25, 19);
        asm.Brcs("rt_ed_done");
        asm.Sub(24, 18); asm.Sbc(25, 19);
        asm.Inc(21);
        asm.Rjmp("rt_ed_loop");
        asm.Label("rt_ed_done");
        asm.Cpi(21, (byte)'0'); asm.Brne("rt_ed_print");
        asm.Cpi(20, 0); asm.Breq("rt_ed_ret");
        asm.Label("rt_ed_print");
        asm.Ldi(20, 1);
        asm.Push(24); asm.Push(25); asm.Push(20); asm.Push(22);
        asm.Mov(24, 21);
        asm.Call("rt_emit_char_mode");
        asm.Pop(22); asm.Pop(20); asm.Pop(25); asm.Pop(24);
        asm.Label("rt_ed_ret");
        asm.Ret();

        asm.Label("rt_emit_char_mode");
        asm.Push(22);
        asm.Cpi(22, 0); asm.Brne("rt_ecm_lcd");
        asm.Call("rt_uart_putc");
        asm.Pop(22); asm.Ret();
        asm.Label("rt_ecm_lcd");
        asm.Ldi(22, 1); asm.Call("rt_lcd_byte");
        asm.Pop(22); asm.Ret();

        // rt_muldiv32(a=R25:R24, b=R23:R22, den=R21:R20 -> R25:R24) unsigned 32-bit intermediate
        asm.Label("rt_muldiv32");
        asm.Mov(16, 20); asm.Or(16, 21); asm.Brne("rt_md32_go");
        asm.Ldi(24, 0); asm.Ldi(25, 0); asm.Ret();
        asm.Label("rt_md32_go");
        // Clamp negative a to 0
        asm.Sbrs(25, 7); asm.Rjmp("rt_md32_pos");
        asm.Ldi(24, 0); asm.Ldi(25, 0);
        asm.Label("rt_md32_pos");
        // 16x16 -> 32 unsigned product in R19:R18:R17:R16
        asm.Ldi(16, 0); asm.Ldi(17, 0); asm.Ldi(18, 0); asm.Ldi(19, 0);
        asm.Mul(24, 22); asm.Mov(16, 0); asm.Mov(17, 1);
        asm.Mul(25, 23); asm.Mov(18, 0); asm.Mov(19, 1);
        asm.Mul(24, 23); asm.Add(17, 0); asm.Adc(18, 1); asm.Ldi(26, 0); asm.Adc(19, 26);
        asm.Mul(25, 22); asm.Add(17, 0); asm.Adc(18, 1); asm.Adc(19, 26);
        asm.Eor(1, 1);
        // Divide 32-bit R19:R18:R17:R16 by 16-bit R21:R20 -> quotient in R17:R16
        asm.Ldi(22, 0); asm.Ldi(23, 0); // remainder R23:R22
        asm.Ldi(27, 32); // 32 bits
        asm.Label("rt_md32_loop");
        asm.Add(16, 16); asm.Adc(17, 17); asm.Adc(18, 18); asm.Adc(19, 19);
        asm.Adc(22, 22); asm.Adc(23, 23);
        asm.Cp(22, 20); asm.Cpc(23, 21);
        asm.Brcs("rt_md32_next");
        asm.Sub(22, 20); asm.Sbc(23, 21);
        asm.Ori(16, 1);
        asm.Label("rt_md32_next");
        asm.Dec(27);
        asm.Brne("rt_md32_loop");
        asm.Movw(24, 16);
        asm.Ret();

        // rt_mul16(R25:R24 * R23:R22 -> R25:R24)
        asm.Label("rt_mul16");
        asm.Mul(24, 22); asm.Movw(18, 0);
        asm.Mul(24, 23); asm.Add(19, 0);
        asm.Mul(25, 22); asm.Add(19, 0);
        asm.Eor(1, 1);
        asm.Movw(24, 18);
        asm.Ret();

        // rt_div16(R25:R24 / R23:R22 -> quotient R25:R24, remainder R23:R22)
        asm.Label("rt_div16");
        asm.Mov(16, 22); asm.Or(16, 23); asm.Breq("rt_div_zero");
        asm.Push(20); asm.Push(21);
        // Save sign
        asm.Mov(20, 25); asm.Eor(20, 23); // bit 7 = result negative
        asm.Sbrs(25, 7); asm.Rjmp("rt_d_p1");
        asm.Ldi(16, 0); asm.Ldi(17, 0); asm.Sub(16, 24); asm.Sbc(17, 25); asm.Movw(24, 16);
        asm.Label("rt_d_p1");
        asm.Sbrs(23, 7); asm.Rjmp("rt_d_p2");
        asm.Ldi(16, 0); asm.Ldi(17, 0); asm.Sub(16, 22); asm.Sbc(17, 23); asm.Movw(22, 16);
        asm.Label("rt_d_p2");
        // Unsigned shift-subtract: R19:R18 = remainder, R25:R24 = dividend/quotient, R23:R22 = divisor
        asm.Ldi(18, 0); asm.Ldi(19, 0);
        asm.Ldi(21, 16);
        asm.Label("rt_d_loop");
        asm.Add(24, 24); asm.Adc(25, 25);
        asm.Adc(18, 18); asm.Adc(19, 19);
        asm.Cp(18, 22); asm.Cpc(19, 23);
        asm.Brcs("rt_d_next");
        asm.Sub(18, 22); asm.Sbc(19, 23);
        asm.Ori(24, 1);
        asm.Label("rt_d_next");
        asm.Dec(21);
        asm.Brne("rt_d_loop");
        asm.Movw(22, 18); // remainder
        asm.Sbrs(20, 7); asm.Rjmp("rt_d_done");
        asm.Ldi(16, 0); asm.Ldi(17, 0); asm.Sub(16, 24); asm.Sbc(17, 25); asm.Movw(24, 16);
        asm.Label("rt_d_done");
        asm.Pop(21); asm.Pop(20);
        asm.Ret();
        asm.Label("rt_div_zero");
        asm.Ldi(24, 0); asm.Ldi(25, 0); asm.Ldi(22, 0); asm.Ldi(23, 0);
        asm.Ret();

        // rt_servo_set_angle(R25:R24 = angle 0..180)
        // pulse_ticks (0.5us/tick) = 1088 + angle * 20  (0->544us, 90->1444us, 180->2344us)
        asm.Label("rt_servo_set_angle");
        asm.Cpi(25, 0); asm.Breq("rt_ssa_ok");
        asm.Sbrs(25, 7); asm.Rjmp("rt_ssa_clamp_hi");
        asm.Ldi(24, 0); asm.Rjmp("rt_ssa_ok");
        asm.Label("rt_ssa_clamp_hi");
        asm.Ldi(24, 180);
        asm.Label("rt_ssa_ok");
        asm.Cpi(24, 181); asm.Brcs("rt_ssa_calc");
        asm.Ldi(24, 180);
        asm.Label("rt_ssa_calc");
        asm.Ldi(22, 20);
        asm.Mul(24, 22);
        asm.Movw(24, 0);
        asm.Eor(1, 1);
        // + 1088 (0x0440)
        asm.Ldi(18, 0x40); asm.Ldi(19, 0x04);
        asm.Add(24, 18); asm.Adc(25, 19);
        asm.Cli();
        asm.Sts(SramServoTicksLo, 24);
        asm.Sts(SramServoTicksHi, 25);
        asm.Sei();
        asm.Ret();

        // Timer0 Overflow ISR -> increment 32-bit millis_counter
        asm.Label("isr_timer0_ovf");
        asm.Push(16); asm.In(16, 0x3F); asm.Push(16);
        asm.Push(24); asm.Push(25);
        asm.Lds(24, SramMillis0);
        asm.Lds(25, (ushort)(SramMillis0 + 1));
        asm.Adiw(24, 1);
        asm.Sts(SramMillis0, 24);
        asm.Sts((ushort)(SramMillis0 + 1), 25);
        asm.Pop(25); asm.Pop(24);
        asm.Pop(16); asm.Out(0x3F, 16); asm.Pop(16);
        asm.Reti();

        // Timer1 COMPA ISR -> Servo 50Hz hardware pulse generator
        asm.Label("isr_timer1_compa");
        asm.Push(16); asm.In(16, 0x3F); asm.Push(16);
        asm.Push(17); asm.Push(18); asm.Push(19);
        asm.Push(22); asm.Push(24); asm.Push(25);
        asm.Push(30); asm.Push(31);

        asm.Lds(16, SramServoEnabled);
        asm.Cpi(16, 0); asm.Breq("isr_s_done");

        asm.Lds(24, SramServoPin);
        asm.Lds(16, SramServoPhase);
        asm.Cpi(16, 0); asm.Brne("isr_s_falling");

        // Rising edge: set pin HIGH, OCR1A += pulseTicks, phase = 1
        asm.Ldi(22, 1);
        asm.Call("rt_digital_write");
        asm.Ldi(16, 1); asm.Sts(SramServoPhase, 16);
        asm.Lds(18, 0x0088); asm.Lds(19, 0x0089); // OCR1A
        asm.Lds(24, SramServoTicksLo); asm.Lds(25, SramServoTicksHi);
        asm.Add(18, 24); asm.Adc(19, 25);
        asm.Sts(0x0089, 19); asm.Sts(0x0088, 18); // High byte first!
        asm.Rjmp("isr_s_done");

        asm.Label("isr_s_falling");
        // Falling edge: set pin LOW, OCR1A += (40000 - pulseTicks), phase = 0
        asm.Ldi(22, 0);
        asm.Call("rt_digital_write");
        asm.Ldi(16, 0); asm.Sts(SramServoPhase, 16);
        asm.Ldi(24, 0x40); asm.Ldi(25, 0x9C); // 40000 = 0x9C40
        asm.Lds(18, SramServoTicksLo); asm.Lds(19, SramServoTicksHi);
        asm.Sub(24, 18); asm.Sbc(25, 19);
        asm.Lds(18, 0x0088); asm.Lds(19, 0x0089);
        asm.Add(18, 24); asm.Adc(19, 25);
        asm.Sts(0x0089, 19); asm.Sts(0x0088, 18);

        asm.Label("isr_s_done");
        asm.Pop(31); asm.Pop(30);
        asm.Pop(25); asm.Pop(24); asm.Pop(22);
        asm.Pop(19); asm.Pop(18); asm.Pop(17);
        asm.Pop(16); asm.Out(0x3F, 16); asm.Pop(16);
        asm.Reti();

        // HD44780 4-bit LCD driver
        asm.Label("rt_lcd_init");
        for (int idx = 0; idx < 6; idx++)
        {
            asm.Lds(24, (ushort)(SramLcdRs + idx));
            asm.Ldi(22, 1);
            asm.Call("rt_pin_mode");
        }
        asm.Ldi(24, 2); asm.Ldi(25, 0); asm.Call("rt_delay_ms");
        asm.Ldi(24, 0x33); asm.Ldi(22, 0); asm.Call("rt_lcd_byte");
        asm.Ldi(24, 0x32); asm.Ldi(22, 0); asm.Call("rt_lcd_byte");
        asm.Ldi(24, 0x28); asm.Ldi(22, 0); asm.Call("rt_lcd_byte"); // 4-bit, 2-line
        asm.Ldi(24, 0x0C); asm.Ldi(22, 0); asm.Call("rt_lcd_byte"); // Display ON
        asm.Ldi(24, 0x06); asm.Ldi(22, 0); asm.Call("rt_lcd_byte"); // Increment
        asm.Ldi(24, 0x01); asm.Ldi(22, 0); asm.Call("rt_lcd_byte"); // Clear
        asm.Ret();

        // rt_lcd_byte(R24=byte, R22=rs)
        asm.Label("rt_lcd_byte");
        asm.Push(24); asm.Push(22);
        // Set RS
        asm.Lds(24, SramLcdRs);
        asm.Call("rt_digital_write");
        asm.Pop(22); asm.Pop(24);
        asm.Push(24);
        // High nibble
        asm.Lsr(24); asm.Lsr(24); asm.Lsr(24); asm.Lsr(24);
        asm.Call("rt_lcd_write4");
        // Low nibble
        asm.Pop(24);
        asm.Andi(24, 0x0F);
        asm.Call("rt_lcd_write4");
        asm.Ret();

        // rt_lcd_write4(R24=nibble0..3)
        asm.Label("rt_lcd_write4");
        asm.Push(24);
        for (int b = 0; b < 4; b++)
        {
            asm.Pop(20); asm.Push(20);
            asm.Ldi(22, 0);
            asm.Sbrc(20, b);
            asm.Ldi(22, 1);
            asm.Lds(24, (ushort)(SramLcdD4 + b));
            asm.Call("rt_digital_write");
        }
        asm.Pop(24);
        // Pulse E HIGH -> 2 us -> LOW -> 40 us
        asm.Lds(24, SramLcdEn); asm.Ldi(22, 1); asm.Call("rt_digital_write");
        asm.Ldi(24, 2); asm.Ldi(25, 0); asm.Call("rt_delay_us");
        asm.Lds(24, SramLcdEn); asm.Ldi(22, 0); asm.Call("rt_digital_write");
        asm.Ldi(24, 40); asm.Ldi(25, 0); asm.Call("rt_delay_us");
        asm.Ret();

        // rt_lcd_puts_flash(Z=ptr)
        asm.Label("rt_lcd_puts_flash");
        asm.LpmZInc(24);
        asm.Cpi(24, 0); asm.Breq("rt_lpf_done");
        asm.Push(30); asm.Push(31);
        asm.Ldi(22, 1);
        asm.Call("rt_lcd_byte");
        asm.Pop(31); asm.Pop(30);
        asm.Rjmp("rt_lcd_puts_flash");
        asm.Label("rt_lpf_done");
        asm.Ret();
    }
}
