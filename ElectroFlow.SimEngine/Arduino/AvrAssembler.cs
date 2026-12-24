using System.Text;

namespace ElectroFlow.SimEngine.Arduino;

/// <summary>
/// Minimal, exact ATmega328P AVR machine-code emitter and Intel HEX generator.
/// Produces genuine 16-bit/32-bit AVR opcodes executed directly by ElectroFlow.NativeBridge.
/// </summary>
public sealed class AvrAssembler
{
    private readonly List<ushort> _words = [];
    private readonly Dictionary<string, int> _labels = new(StringComparer.Ordinal);
    private readonly List<(int WordIndex, string Label, FixupKind Kind)> _fixups = [];

    private enum FixupKind
    {
        Rjmp,
        Rcall,
        Branch,
        JmpWord,
        CallWord,
        ByteAddrLo,
        ByteAddrHi
    }

    public int CurrentWordAddress => _words.Count;

    public void Org(int wordAddress)
    {
        while (_words.Count < wordAddress)
            _words.Add(0x0000); // NOP
    }

    public void Label(string name)
    {
        _labels[name] = _words.Count;
    }

    public void EmitWord(ushort word) => _words.Add(word);

    public void EmitBytes(ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i += 2)
        {
            byte lo = bytes[i];
            byte hi = (i + 1 < bytes.Length) ? bytes[i + 1] : (byte)0;
            _words.Add((ushort)(lo | (hi << 8)));
        }
    }

    public void EmitAsciiZ(string text)
    {
        byte[] raw = Encoding.ASCII.GetBytes(text);
        byte[] withNull = new byte[raw.Length + 1];
        Array.Copy(raw, withNull, raw.Length);
        EmitBytes(withNull);
    }

    public void Nop() => _words.Add(0x0000);
    public void Ret() => _words.Add(0x9508);
    public void Reti() => _words.Add(0x9518);
    public void Sei() => _words.Add(0x9478);
    public void Cli() => _words.Add(0x94F8);

    public void Push(int r) => _words.Add((ushort)(0x920F | ((r & 0x1F) << 4)));
    public void Pop(int r) => _words.Add((ushort)(0x900F | ((r & 0x1F) << 4)));

    public void Ldi(int r, byte k)
    {
        if (r is < 16 or > 31) throw new ArgumentOutOfRangeException(nameof(r));
        int d = r - 16;
        _words.Add((ushort)(0xE000 | ((k & 0xF0) << 4) | (d << 4) | (k & 0x0F)));
    }

    public void LdiByteAddr(int rLow, int rHigh, string label)
    {
        _fixups.Add((_words.Count, label, FixupKind.ByteAddrLo));
        Ldi(rLow, 0);
        _fixups.Add((_words.Count, label, FixupKind.ByteAddrHi));
        Ldi(rHigh, 0);
    }

    public void Mov(int rd, int rr) => _words.Add((ushort)(0x2C00 | ((rr & 0x10) << 5) | ((rd & 0x1F) << 4) | (rr & 0x0F)));
    public void Movw(int rdPair, int rrPair) => _words.Add((ushort)(0x0100 | (((rdPair >> 1) & 0x0F) << 4) | ((rrPair >> 1) & 0x0F)));

    public void Add(int rd, int rr) => _words.Add((ushort)(0x0C00 | ((rr & 0x10) << 5) | ((rd & 0x1F) << 4) | (rr & 0x0F)));
    public void Adc(int rd, int rr) => _words.Add((ushort)(0x1C00 | ((rr & 0x10) << 5) | ((rd & 0x1F) << 4) | (rr & 0x0F)));
    public void Sub(int rd, int rr) => _words.Add((ushort)(0x1800 | ((rr & 0x10) << 5) | ((rd & 0x1F) << 4) | (rr & 0x0F)));
    public void Sbc(int rd, int rr) => _words.Add((ushort)(0x0800 | ((rr & 0x10) << 5) | ((rd & 0x1F) << 4) | (rr & 0x0F)));
    public void Subi(int r, byte k) => _words.Add((ushort)(0x5000 | ((k & 0xF0) << 4) | ((r - 16) << 4) | (k & 0x0F)));
    public void Sbci(int r, byte k) => _words.Add((ushort)(0x4000 | ((k & 0xF0) << 4) | ((r - 16) << 4) | (k & 0x0F)));
    public void Adiw(int rPair, byte k6)
    {
        int d = (rPair - 24) / 2;
        _words.Add((ushort)(0x9600 | ((k6 & 0x30) << 2) | (d << 4) | (k6 & 0x0F)));
    }
    public void Sbiw(int rPair, byte k6)
    {
        int d = (rPair - 24) / 2;
        _words.Add((ushort)(0x9700 | ((k6 & 0x30) << 2) | (d << 4) | (k6 & 0x0F)));
    }

    public void And(int rd, int rr) => _words.Add((ushort)(0x2000 | ((rr & 0x10) << 5) | ((rd & 0x1F) << 4) | (rr & 0x0F)));
    public void Eor(int rd, int rr) => _words.Add((ushort)(0x2400 | ((rr & 0x10) << 5) | ((rd & 0x1F) << 4) | (rr & 0x0F)));
    public void Or(int rd, int rr) => _words.Add((ushort)(0x2800 | ((rr & 0x10) << 5) | ((rd & 0x1F) << 4) | (rr & 0x0F)));
    public void Andi(int r, byte k) => _words.Add((ushort)(0x7000 | ((k & 0xF0) << 4) | ((r - 16) << 4) | (k & 0x0F)));
    public void Ori(int r, byte k) => _words.Add((ushort)(0x6000 | ((k & 0xF0) << 4) | ((r - 16) << 4) | (k & 0x0F)));
    public void Inc(int r) => _words.Add((ushort)(0x9403 | ((r & 0x1F) << 4)));
    public void Dec(int r) => _words.Add((ushort)(0x940A | ((r & 0x1F) << 4)));
    public void Lsr(int r) => _words.Add((ushort)(0x9406 | ((r & 0x1F) << 4)));
    public void Asr(int r) => _words.Add((ushort)(0x9405 | ((r & 0x1F) << 4)));
    public void Ror(int r) => _words.Add((ushort)(0x9407 | ((r & 0x1F) << 4)));
    public void Mul(int rd, int rr) => _words.Add((ushort)(0x9C00 | ((rr & 0x10) << 5) | ((rd & 0x1F) << 4) | (rr & 0x0F)));

    public void Cp(int rd, int rr) => _words.Add((ushort)(0x1400 | ((rr & 0x10) << 5) | ((rd & 0x1F) << 4) | (rr & 0x0F)));
    public void Cpc(int rd, int rr) => _words.Add((ushort)(0x0400 | ((rr & 0x10) << 5) | ((rd & 0x1F) << 4) | (rr & 0x0F)));
    public void Cpi(int r, byte k) => _words.Add((ushort)(0x3000 | ((k & 0xF0) << 4) | ((r - 16) << 4) | (k & 0x0F)));

    public void In(int r, byte ioAddr) => _words.Add((ushort)(0xB000 | ((ioAddr & 0x30) << 5) | ((r & 0x1F) << 4) | (ioAddr & 0x0F)));
    public void Out(byte ioAddr, int r) => _words.Add((ushort)(0xB800 | ((ioAddr & 0x30) << 5) | ((r & 0x1F) << 4) | (ioAddr & 0x0F)));
    public void Sbi(byte ioAddr, int bit) => _words.Add((ushort)(0x9A00 | ((ioAddr & 0x1F) << 3) | (bit & 0x07)));
    public void Cbi(byte ioAddr, int bit) => _words.Add((ushort)(0x9800 | ((ioAddr & 0x1F) << 3) | (bit & 0x07)));
    public void Sbic(byte ioAddr, int bit) => _words.Add((ushort)(0x9900 | ((ioAddr & 0x1F) << 3) | (bit & 0x07)));
    public void Sbis(byte ioAddr, int bit) => _words.Add((ushort)(0x9B00 | ((ioAddr & 0x1F) << 3) | (bit & 0x07)));
    public void Sbrc(int r, int bit) => _words.Add((ushort)(0xFC00 | ((r & 0x1F) << 4) | (bit & 0x07)));
    public void Sbrs(int r, int bit) => _words.Add((ushort)(0xFE00 | ((r & 0x1F) << 4) | (bit & 0x07)));

    public void Lds(int r, ushort dataAddr) { _words.Add((ushort)(0x9000 | ((r & 0x1F) << 4))); _words.Add(dataAddr); }
    public void Sts(ushort dataAddr, int r) { _words.Add((ushort)(0x9200 | ((r & 0x1F) << 4))); _words.Add(dataAddr); }

    public void LdZ(int r) => _words.Add((ushort)(0x8000 | ((r & 0x1F) << 4)));
    public void StZ(int r) => _words.Add((ushort)(0x8200 | ((r & 0x1F) << 4)));
    public void LdZInc(int r) => _words.Add((ushort)(0x9001 | ((r & 0x1F) << 4)));
    public void LpmZInc(int r) => _words.Add((ushort)(0x9005 | ((r & 0x1F) << 4)));

    public void Rjmp(string label) { _fixups.Add((_words.Count, label, FixupKind.Rjmp)); _words.Add(0xC000); }
    public void Rcall(string label) { _fixups.Add((_words.Count, label, FixupKind.Rcall)); _words.Add(0xD000); }
    public void Jmp(string label) { _words.Add(0x940C); _fixups.Add((_words.Count, label, FixupKind.JmpWord)); _words.Add(0); }
    public void Call(string label) { _words.Add(0x940E); _fixups.Add((_words.Count, label, FixupKind.CallWord)); _words.Add(0); }

    public void Breq(string label) => Brbs(1, label);
    public void Brne(string label) { _fixups.Add((_words.Count, label, FixupKind.Branch)); _words.Add(0xF401); }
    public void Brcc(string label) => Brbc(0, label);
    public void Brcs(string label) => Brbs(0, label);
    public void Brlt(string label) => Brbs(4, label);
    public void Brge(string label) => Brbc(4, label);

    private void Brbs(int sbit, string label)
    {
        _fixups.Add((_words.Count, label, FixupKind.Branch));
        _words.Add((ushort)(0xF000 | (sbit & 0x07)));
    }

    private void Brbc(int sbit, string label)
    {
        _fixups.Add((_words.Count, label, FixupKind.Branch));
        _words.Add((ushort)(0xF400 | (sbit & 0x07)));
    }

    public string BuildIntelHex()
    {
        ushort[] resolved = [.. _words];
        foreach (var (idx, label, kind) in _fixups)
        {
            if (!_labels.TryGetValue(label, out int targetWord))
                throw new InvalidOperationException($"Undefined AVR label '{label}'.");

            switch (kind)
            {
                case FixupKind.Rjmp:
                case FixupKind.Rcall:
                {
                    int rel = targetWord - (idx + 1);
                    if (rel is < -2048 or > 2047)
                        throw new InvalidOperationException($"Relative branch to '{label}' out of range ({rel}).");
                    ushort opcodeBase = kind == FixupKind.Rjmp ? (ushort)0xC000 : (ushort)0xD000;
                    resolved[idx] = (ushort)(opcodeBase | (rel & 0x0FFF));
                    break;
                }
                case FixupKind.Branch:
                {
                    int rel = targetWord - (idx + 1);
                    if (rel is < -64 or > 63)
                        throw new InvalidOperationException($"Conditional branch to '{label}' out of range ({rel}).");
                    resolved[idx] = (ushort)(resolved[idx] | ((rel & 0x7F) << 3));
                    break;
                }
                case FixupKind.JmpWord:
                case FixupKind.CallWord:
                    resolved[idx] = (ushort)(targetWord & 0xFFFF);
                    break;
                case FixupKind.ByteAddrLo:
                {
                    int byteAddr = targetWord * 2;
                    byte k = (byte)(byteAddr & 0xFF);
                    resolved[idx] = (ushort)((resolved[idx] & 0xF0F0) | ((k & 0xF0) << 4) | (k & 0x0F));
                    break;
                }
                case FixupKind.ByteAddrHi:
                {
                    int byteAddr = targetWord * 2;
                    byte k = (byte)((byteAddr >> 8) & 0xFF);
                    resolved[idx] = (ushort)((resolved[idx] & 0xF0F0) | ((k & 0xF0) << 4) | (k & 0x0F));
                    break;
                }
            }
        }

        var sb = new StringBuilder();
        byte[] allBytes = new byte[resolved.Length * 2];
        for (int i = 0; i < resolved.Length; i++)
        {
            allBytes[i * 2] = (byte)(resolved[i] & 0xFF);
            allBytes[i * 2 + 1] = (byte)((resolved[i] >> 8) & 0xFF);
        }

        const int recordSize = 16;
        for (int offset = 0; offset < allBytes.Length; offset += recordSize)
        {
            int len = Math.Min(recordSize, allBytes.Length - offset);
            byte sum = (byte)(len + ((offset >> 8) & 0xFF) + (offset & 0xFF));
            sb.Append(':');
            sb.Append($"{len:X2}{offset:X4}00");
            for (int j = 0; j < len; j++)
            {
                byte b = allBytes[offset + j];
                sum += b;
                sb.Append($"{b:X2}");
            }
            byte checksum = (byte)((-sum) & 0xFF);
            sb.AppendLine($"{checksum:X2}");
        }
        sb.AppendLine(":00000001FF");
        return sb.ToString();
    }
}
