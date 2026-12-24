using SpiceSharp;
using SpiceSharp.Components;
using SpiceSharp.Entities;
using SpiceSharp.ParameterSets;
using SpiceSharp.Simulations;

namespace ElectroFlow.SimEngine.Spice;

public sealed class DynamicWaveformDescription : ParameterSet<IWaveformDescription>, IWaveformDescription
{
    private readonly Func<double> _voltageProvider;

    public DynamicWaveformDescription(Func<double> voltageProvider)
    {
        _voltageProvider = voltageProvider ?? throw new ArgumentNullException(nameof(voltageProvider));
    }

    public IWaveform Create(IBindingContext context)
    {
        context.TryGetState<IIntegrationMethod>(out var method);
        return new DynamicWaveformInstance(_voltageProvider, method);
    }

    IWaveformDescription ICloneable<IWaveformDescription>.Clone()
        => new DynamicWaveformDescription(_voltageProvider);

    private sealed class DynamicWaveformInstance : IWaveform
    {
        private const double EdgeTransitionSeconds = 5e-6; // 5 us smooth edge avoids infinite dV/dt SPICE steps

        private readonly Func<double> _voltageProvider;
        private readonly IIntegrationMethod? _method;
        private double _value;
        private double _acceptedValue;
        private double _lastAcceptedTime;
        private double _edgeStartVal;
        private double _edgeTarget;
        private double _edgeStartTime;

        public DynamicWaveformInstance(Func<double> voltageProvider, IIntegrationMethod? method)
        {
            _voltageProvider = voltageProvider;
            _method = method;
            _value = voltageProvider();
            _acceptedValue = _value;
            _edgeStartVal = _value;
            _edgeTarget = _value;
        }

        public double Value => _value;

        public void Probe()
        {
            double target = _voltageProvider();
            if (_method is null)
            {
                _value = target;
                _edgeTarget = target;
                _edgeStartVal = target;
                return;
            }

            if (Math.Abs(target - _edgeTarget) > 1e-6)
            {
                _edgeStartVal = _acceptedValue;
                _edgeTarget = target;
                _edgeStartTime = _lastAcceptedTime;
            }

            double elapsed = _method.Time - _edgeStartTime;
            if (elapsed <= 0.0)
                _value = _edgeStartVal;
            else if (elapsed >= EdgeTransitionSeconds)
                _value = _edgeTarget;
            else
                _value = _edgeStartVal + (_edgeTarget - _edgeStartVal) * (elapsed / EdgeTransitionSeconds);
        }

        public void Accept()
        {
            _acceptedValue = _value;
            if (_method is not null)
                _lastAcceptedTime = _method.Time;
        }
    }
}
