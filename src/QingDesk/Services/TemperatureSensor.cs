using System.Globalization;
using System.Runtime.InteropServices;

namespace QingDesk.Services;

internal sealed record TemperatureReading(string Label, double Celsius, string Source);

internal sealed class TemperatureSensor
{
    private long _retryLibre, _retryOpen;

    internal TemperatureReading? Read()
    {
        var libre = ReadMonitor("LibreHardwareMonitor", ref _retryLibre);
        if (libre?.Label == "CPU 温度") return libre;
        var open = ReadMonitor("OpenHardwareMonitor", ref _retryOpen);
        if (open?.Label == "CPU 温度") return open;
        return libre ?? open ?? ReadThermalZones();
    }

    private static TemperatureReading? ReadMonitor(string provider, ref long retryAt)
    {
        if (Environment.TickCount64 < retryAt) return null;
        List<(string Id, string Name, double Value)> sensors = [];
        Query(@"root\" + provider, "SELECT Identifier, Name, Value FROM Sensor WHERE SensorType='Temperature'", row =>
        {
            if (Field(row, "Identifier") is string id && Field(row, "Name") is string name)
                sensors.Add((id, name, Number(row, "Value")));
        });
        var reading = SelectMonitor(provider, sensors);
        // An optional monitor may start later. Avoid failing WMI connections every sample.
        if (reading == null) retryAt = Environment.TickCount64 + 60_000;
        return reading;
    }

    internal static TemperatureReading? SelectMonitor(string provider, IEnumerable<(string Id, string Name, double Value)> sensors)
    {
        TemperatureReading? best = null;
        int priority = 0;
        foreach (var (id, name, value) in sensors)
        {
            if (!Valid(value)) continue;
            var device = id.TrimStart('/').Split('/', 2)[0];
            var channel = name.ToUpperInvariant();
            var rank = 0;
            if (device.Contains("cpu", StringComparison.OrdinalIgnoreCase))
            {
                // A distance to the thermal limit is not a temperature reading.
                if (channel.Contains("DISTANCE") || channel.Contains("TJMAX")) continue;
                if (channel.Contains("PACKAGE") || channel.Contains("TCTL") || channel.Contains("TDIE")) rank = 3;
                else if (channel.Contains("CORE") || channel == "CPU") rank = 2;
            }
            else if (device.Contains("gpu", StringComparison.OrdinalIgnoreCase) &&
                     channel is "GPU CORE" or "GPU TEMPERATURE" or "GPU") rank = 1;
            if (rank == 0 || rank < priority || (rank == priority && best?.Celsius >= value)) continue;
            priority = rank;
            best = new(rank == 1 ? "GPU 温度" : "CPU 温度", value, $"{provider} · {name}");
        }
        return best;
    }

    private static TemperatureReading? ReadThermalZones()
    {
        TemperatureReading? hottest = null;
        Query(@"root\cimv2", "SELECT Name, HighPrecisionTemperature, Temperature FROM Win32_PerfRawData_Counters_ThermalZoneInformation", row =>
        {
            var zone = ThermalZone(Field(row, "Name") as string, Number(row, "HighPrecisionTemperature"), Number(row, "Temperature"));
            if (zone != null && (hottest == null || zone.Celsius > hottest.Celsius)) hottest = zone;
        });
        return hottest;
    }

    internal static TemperatureReading? ThermalZone(string? name, double tenthsKelvin, double kelvin)
    {
        var celsius = tenthsKelvin / 10 - 273.15;
        if (!Valid(celsius)) celsius = kelvin - 273.15;
        return Valid(celsius) ? new("系统热区", celsius, $"Windows · {name}") : null;
    }

    private static bool Valid(double celsius) => celsius is > 0 and <= 125;

    private static double Number(object row, string name)
    {
        var value = Field(row, name);
        return value is null or DBNull ? double.NaN : Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }

    private static object? Field(object row, string name)
    {
        object property = ((dynamic)row).Item(name);
        try { return ((dynamic)property).Value; }
        finally { Marshal.ReleaseComObject(property); }
    }

    private static void Query(string scope, string query, Action<object> read)
    {
        object? locator = null, service = null, results = null;
        try
        {
            if (Type.GetTypeFromProgID("WbemScripting.SWbemLocator") is not { } type) return;
            locator = Activator.CreateInstance(type)!;
            service = ((dynamic)locator).ConnectServer(".", scope);
            results = ((dynamic)service).ExecQuery(query, "WQL", 16);
            int count = ((dynamic)results).Count;
            for (int i = 0; i < count; i++)
            {
                object row = ((dynamic)results).ItemIndex(i);
                object? properties = null;
                try
                {
                    properties = ((dynamic)row).Properties_;
                    read(properties);
                }
                finally
                {
                    if (properties != null) Marshal.ReleaseComObject(properties);
                    Marshal.ReleaseComObject(row);
                }
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidCastException
            or FormatException or OverflowException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            // Providers are optional and may disappear while being queried.
        }
        finally
        {
            if (results != null) Marshal.ReleaseComObject(results);
            if (service != null) Marshal.ReleaseComObject(service);
            if (locator != null) Marshal.ReleaseComObject(locator);
        }
    }
}
