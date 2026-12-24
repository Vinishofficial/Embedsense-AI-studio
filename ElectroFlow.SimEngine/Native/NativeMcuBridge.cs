using System.Runtime.InteropServices;
using System.Text;

namespace ElectroFlow.SimEngine.Native;

[StructLayout(LayoutKind.Sequential)]
public struct EfPinEvent
{
    public ulong CycleOffset;
    public byte ArduinoPin;
    public byte Level;
    public byte IsOutput;
    public byte Reserved;
}

public static partial class NativeMcuBridge
{
    private const string DllName = "ElectroFlow.NativeBridge";

    [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint mcu_init(string? firmwarePath);

    [LibraryImport(DllName)]
    public static partial void mcu_set_environment(nint handle, int pin, int model, int temperature, int humidity);

    [LibraryImport(DllName)]
    public static partial void mcu_set_dht11(nint handle, int pin, int temperature, int humidity);

    [LibraryImport(DllName)]
    public static partial void mcu_reset(nint handle);

    [LibraryImport(DllName)]
    public static partial int mcu_step_cycles(nint handle, uint cycles);

    [LibraryImport(DllName)]
    public static partial byte mcu_read_port(nint handle, int portId);

    [LibraryImport(DllName)]
    public static partial void mcu_write_pin(nint handle, int arduinoPin, int level);

    [LibraryImport(DllName)]
    public static partial void mcu_set_adc_voltage(nint handle, int adcChannel, double volts);

    [LibraryImport(DllName)]
    public static unsafe partial int mcu_uart_read(nint handle, byte* outBuffer, int maxLen);

    [LibraryImport(DllName)]
    public static unsafe partial int mcu_uart_write(nint handle, byte* data, int len);

    [LibraryImport(DllName)]
    public static partial void mcu_dispose(nint handle);

    [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mcu_load_firmware(nint handle, string firmwarePath);

    [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mcu_load_hex_text(nint handle, string intelHexText);

    [LibraryImport(DllName)]
    public static partial byte mcu_read_ddr(nint handle, int portId);

    [LibraryImport(DllName)]
    public static partial byte mcu_read_port_latch(nint handle, int portId);

    [LibraryImport(DllName)]
    public static partial double mcu_get_pin_duty(nint handle, int arduinoPin);

    [LibraryImport(DllName)]
    public static unsafe partial int mcu_poll_pin_events(nint handle, EfPinEvent* outEvents, int maxEvents);

    [LibraryImport(DllName)]
    public static partial ulong mcu_get_total_cycles(nint handle);

    [LibraryImport(DllName)]
    public static unsafe partial int mcu_get_last_error(nint handle, byte* outBuf, int maxLen);
}

public sealed class NativeMcuInstance : IDisposable
{
    private nint _handle;
    private readonly EfPinEvent[] _eventScratch = new EfPinEvent[512];
    private readonly byte[] _uartScratch = new byte[1024];

    public NativeMcuInstance(string? firmwarePath = null)
    {
        _handle = NativeMcuBridge.mcu_init(firmwarePath);
        if (_handle == 0)
            throw new InvalidOperationException("Failed to initialize native ATmega328P core.");
    }

    public bool LoadHexText(string intelHexText, out string error)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        int rc = NativeMcuBridge.mcu_load_hex_text(_handle, intelHexText);
        error = rc == 0 ? "" : ReadLastError();
        return rc == 0;
    }

    public bool LoadFirmwareFile(string path, out string error)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        int rc = NativeMcuBridge.mcu_load_firmware(_handle, path);
        error = rc == 0 ? "" : ReadLastError();
        return rc == 0;
    }

    public void Reset()
    {
        if (_handle != 0) NativeMcuBridge.mcu_reset(_handle);
    }

    public int StepCycles(uint cycles)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        return NativeMcuBridge.mcu_step_cycles(_handle, cycles);
    }

    public byte ReadPortEffective(int portId) => _handle == 0 ? (byte)0 : NativeMcuBridge.mcu_read_port(_handle, portId);
    public byte ReadDdr(int portId) => _handle == 0 ? (byte)0 : NativeMcuBridge.mcu_read_ddr(_handle, portId);
    public byte ReadPortLatch(int portId) => _handle == 0 ? (byte)0 : NativeMcuBridge.mcu_read_port_latch(_handle, portId);
    public void SetEnvironment(int pin, int model, int temperatureTenths, int humidityTenths)
        => NativeMcuBridge.mcu_set_environment(_handle, pin, model, temperatureTenths, humidityTenths);
    public void SetDht11(int pin, int temperature, int humidity)
        => NativeMcuBridge.mcu_set_dht11(_handle, pin, temperature, humidity);
    public void WritePin(int arduinoPin, int level) { if (_handle != 0) NativeMcuBridge.mcu_write_pin(_handle, arduinoPin, level); }
    public void SetAdcVoltage(int adcChannel, double volts) { if (_handle != 0) NativeMcuBridge.mcu_set_adc_voltage(_handle, adcChannel, volts); }
    public double GetPinDuty(int arduinoPin) => _handle == 0 ? 0.0 : NativeMcuBridge.mcu_get_pin_duty(_handle, arduinoPin);
    public ulong TotalCycles => _handle == 0 ? 0 : NativeMcuBridge.mcu_get_total_cycles(_handle);

    public unsafe string ReadUartString()
    {
        if (_handle == 0) return "";
        fixed (byte* p = _uartScratch)
        {
            int n = NativeMcuBridge.mcu_uart_read(_handle, p, _uartScratch.Length);
            return n > 0 ? Encoding.UTF8.GetString(_uartScratch, 0, n) : "";
        }
    }

    public unsafe int WriteUart(string text)
    {
        if (_handle == 0 || string.IsNullOrEmpty(text)) return 0;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* p = bytes)
            return NativeMcuBridge.mcu_uart_write(_handle, p, bytes.Length);
    }

    public unsafe ReadOnlySpan<EfPinEvent> PollPinEvents()
    {
        if (_handle == 0) return ReadOnlySpan<EfPinEvent>.Empty;
        fixed (EfPinEvent* p = _eventScratch)
        {
            int n = NativeMcuBridge.mcu_poll_pin_events(_handle, p, _eventScratch.Length);
            return n > 0 ? _eventScratch.AsSpan(0, n) : ReadOnlySpan<EfPinEvent>.Empty;
        }
    }

    private unsafe string ReadLastError()
    {
        byte* buf = stackalloc byte[256];
        int n = NativeMcuBridge.mcu_get_last_error(_handle, buf, 256);
        return n > 0 ? Encoding.UTF8.GetString(buf, n) : "Unknown native bridge error";
    }

    public void Dispose()
    {
        if (_handle != 0)
        {
            NativeMcuBridge.mcu_dispose(_handle);
            _handle = 0;
        }
    }
}
