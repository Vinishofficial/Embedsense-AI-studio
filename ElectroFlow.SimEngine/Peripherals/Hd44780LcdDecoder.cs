namespace ElectroFlow.SimEngine.Peripherals;

/// <summary>
/// Software state machine emulating a Hitachi HD44780 16x2 character LCD controller
/// in 4-bit or 8-bit bus mode, latching nibbles on falling edges of the E pin.
/// </summary>
public sealed class Hd44780LcdDecoder
{
    private readonly char[] _ddram = new char[128];
    private int _cursorAddr;
    private bool _incrementMode = true;
    private bool _displayOn = true;
    private bool _fourBitMode = true;
    private bool _waitingLowNibble;
    private byte _highNibble;
    private bool _prevEnable;

    public Hd44780LcdDecoder()
    {
        Clear();
    }

    public bool IsBacklightOn { get; set; }

    public void Reset()
    {
        Clear();
        _incrementMode = true;
        _displayOn = true;
        _fourBitMode = true;
        _waitingLowNibble = false;
        _highNibble = 0;
        _prevEnable = false;
    }

    public void Clear()
    {
        Array.Fill(_ddram, ' ');
        _cursorAddr = 0;
    }

    public void SampleBus(bool rs, bool rw, bool enable, byte data8, bool hasD0ToD3Connected)
    {
        // Latch on falling edge of E
        bool falling = _prevEnable && !enable;
        _prevEnable = enable;
        if (!falling || rw) return;

        if (!hasD0ToD3Connected || _fourBitMode)
        {
            byte nibble = (byte)((data8 >> 4) & 0x0F);
            if (!_waitingLowNibble)
            {
                // Detect 0x3 / 0x2 init nibble transitions before 4-bit mode locks
                _highNibble = nibble;
                _waitingLowNibble = true;
            }
            else
            {
                byte fullByte = (byte)((_highNibble << 4) | nibble);
                _waitingLowNibble = false;
                ProcessByte(rs, fullByte);
            }
        }
        else
        {
            ProcessByte(rs, data8);
        }
    }

    private void ProcessByte(bool rs, byte val)
    {
        if (!rs)
        {
            if (val == 0x01)
            {
                Clear();
            }
            else if (val == 0x02)
            {
                _cursorAddr = 0;
            }
            else if ((val & 0xFC) == 0x04)
            {
                _incrementMode = (val & 0x02) != 0;
            }
            else if ((val & 0xF8) == 0x08)
            {
                _displayOn = (val & 0x04) != 0;
            }
            else if ((val & 0xE0) == 0x20)
            {
                bool eightBit = (val & 0x10) != 0;
                _fourBitMode = !eightBit;
                if (!eightBit && val == 0x33) { } // part of standard 4-bit init
                else if (val == 0x32) { _fourBitMode = true; _waitingLowNibble = false; }
            }
            else if ((val & 0x80) != 0)
            {
                _cursorAddr = val & 0x7F;
            }
            return;
        }

        if (_cursorAddr >= 0 && _cursorAddr < _ddram.Length)
        {
            char ch = val is >= 0x20 and <= 0x7E ? (char)val : ' ';
            _ddram[_cursorAddr] = ch;
        }
        _cursorAddr = (_cursorAddr + (_incrementMode ? 1 : -1)) & 0x7F;
    }

    public IReadOnlyList<string> GetLines()
    {
        if (!_displayOn)
            return ["                ", "                "];

        string line0 = new(_ddram, 0x00, 16);
        string line1 = new(_ddram, 0x40, 16);
        return [line0, line1];
    }
}
