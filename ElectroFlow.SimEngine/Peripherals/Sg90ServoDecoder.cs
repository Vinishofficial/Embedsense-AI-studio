namespace ElectroFlow.SimEngine.Peripherals;

/// <summary>
/// Measures cycle-accurate PWM high pulse widths (544 us .. 2400 us at 50 Hz)
/// and smoothly slews the SG90 servo horn angle (0..180 deg).
/// </summary>
public sealed class Sg90ServoDecoder
{
    private bool _isHigh;
    private ulong _riseCycle;

    public double TargetAngleDeg { get; private set; } = 90.0;
    public double CurrentAngleDeg { get; private set; } = 90.0;

    public void Reset()
    {
        _isHigh = false;
        _riseCycle = 0;
        TargetAngleDeg = 90.0;
        CurrentAngleDeg = 90.0;
    }

    public void OnEdge(ulong cycle, bool levelHigh)
    {
        if (!_isHigh && levelHigh)
        {
            _isHigh = true;
            _riseCycle = cycle;
        }
        else if (_isHigh && !levelHigh)
        {
            _isHigh = false;
            ulong deltaCycles = cycle >= _riseCycle ? cycle - _riseCycle : 0;
            double pulseUs = deltaCycles / 16.0; // 16 MHz clock

            if (pulseUs is >= 400.0 and <= 2600.0)
            {
                // Standard Arduino Servo.h maps 544 us -> 0 deg, 2400 us -> 180 deg
                double angle = (pulseUs - 544.0) / (2400.0 - 544.0) * 180.0;
                TargetAngleDeg = Math.Clamp(angle, 0.0, 180.0);
            }
        }
    }

    public void AdvanceTime(double dtSeconds)
    {
        // SG90 slewing speed ~ 500 deg/sec
        double maxStep = Math.Max(0.5, 500.0 * dtSeconds);
        double diff = TargetAngleDeg - CurrentAngleDeg;
        if (Math.Abs(diff) <= maxStep)
            CurrentAngleDeg = TargetAngleDeg;
        else
            CurrentAngleDeg += Math.Sign(diff) * maxStep;
    }
}
