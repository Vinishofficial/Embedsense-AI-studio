namespace ElectroFlow.Core.Models;

public readonly record struct Dht11Settings(int Temperature, int Humidity)
{
    public const string TemperatureKey = "simTemperatureC";
    public const string HumidityKey = "simHumidityPercent";

    public static bool Matches(ElectronicComponent part) =>
        (part.TypeId == "prot_dht11_sensor" || part.GetString(ComponentPropertyKeys.SimBehavior) == "dht11")
        && part.Pins.Any(p => p.Name == "DATA") && part.Pins.Any(p => p.Name == "VCC")
        && part.Pins.Any(p => p.Name == "GND");

    public static Dht11Settings Read(ElectronicComponent part) => new(
        Math.Clamp((int)part.GetDouble(TemperatureKey, 24), 0, 50),
        Math.Clamp((int)part.GetDouble(HumidityKey, 55), 20, 90));

    public string Display => $"{Temperature}°C  {Humidity}% RH";
}
