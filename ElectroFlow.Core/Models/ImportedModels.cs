namespace ElectroFlow.Core.Models;

public static class ImportedModels
{
    // Older schematics embed the original passive behavior and pin list.
    public static string Resolve(string typeId, string behavior, IReadOnlyList<PinDefinition> pins)
    {
        if (behavior is "" or "ic_passthrough")
            behavior = typeId switch
            {
                "prot_dht11_sensor" => "dht11",
                "prot_dht22_sensor" => "dht22",
                "prot_hdc1080" => "hdc1080",
                "prot_lm7805_to220" => "lm7805",
                _ => behavior
            };
        bool Has(string name) => pins.Any(p => p.Name == name);
        bool valid = behavior switch
        {
            "dht11" or "dht22" => Has("VCC") && Has("GND") && Has("DATA"),
            "hdc1080" => Has("VCC") && Has("GND") && Has("SDA") && Has("SCL"),
            "lm7805" => Has("VI") && Has("GND") && Has("VO"),
            _ => true
        };
        return valid ? behavior : "ic_passthrough";
    }

    public static string Resolve(ElectronicComponent component) =>
        Resolve(component.TypeId, component.GetString(ComponentPropertyKeys.SimBehavior), component.Pins);
}

public readonly record struct EnvironmentSample(int TemperatureTenths, int HumidityTenths)
{
    public static EnvironmentSample Read(ElectronicComponent part)
    {
        var model = ImportedModels.Resolve(part);
        if (model == "dht11")
        {
            var dht = Dht11Settings.Read(part);
            return new(dht.Temperature * 10, dht.Humidity * 10);
        }
        return new((int)Math.Round(Math.Clamp(part.GetDouble(Dht11Settings.TemperatureKey, 24), -40, model == "dht22" ? 80 : 125) * 10),
            (int)Math.Round(Math.Clamp(part.GetDouble(Dht11Settings.HumidityKey, 55), 0, 100) * 10));
    }

    public string Display => $"{TemperatureTenths / 10.0:0.#}°C {HumidityTenths / 10.0:0.#}%";
}
