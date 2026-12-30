using System;
using System.Threading.Tasks;
using QingDesk.Services;

internal static class TemperatureChecks
{
    internal static void Run(Action<bool, string> check)
    {
        const string cpu = "/intelcpu/0/temperature/1";
        const string gpu = "/gpu-nvidia/0/temperature/0";
        var package = TemperatureSensor.SelectMonitor("LibreHardwareMonitor", [
            (gpu, "GPU Core", 77), (cpu, "CPU Core #1", 63), (cpu, "CPU Package", 48)]);
        check(package is { Label: "CPU 温度", Celsius: 48 } && package.Source.Contains("Package"),
            "CPU package takes precedence over hotter core and GPU readings");
        check(TemperatureSensor.SelectMonitor("LibreHardwareMonitor", [("/amdcpu/0/temperature/2", "Core (Tctl/Tdie)", 61)])
            is { Label: "CPU 温度", Celsius: 61 }, "AMD package sensor is recognized");
        check(TemperatureSensor.SelectMonitor("OpenHardwareMonitor", [
            (cpu, "CPU Core #1", 44), (cpu, "CPU Core #2", 53), (cpu, "Core Distance to TjMax", 87)])
            is { Celsius: 53 }, "Hottest core excludes distances to thermal limits");
        check(TemperatureSensor.SelectMonitor("LibreHardwareMonitor", [
            (cpu, "CPU Package", double.NaN), (cpu, "CPU Core", 255), (gpu, "GPU Core", 46)])
            is { Label: "GPU 温度", Celsius: 46 }, "Fallback GPU temperature is never labelled as CPU");
        var zone = TemperatureSensor.ThermalZone("TZ00", 3010, 300);
        check(zone is { Label: "系统热区" } && Math.Abs(zone.Celsius - 27.85) < 0.001
            && TemperatureSensor.ThermalZone("TZ00", 0, 300)?.Celsius is > 26 and < 27,
            "Windows thermal zone units and precision are converted to Celsius");
        check(TemperatureSensor.ThermalZone("TZ00", 0, 0) == null &&
            TemperatureSensor.SelectMonitor("LibreHardwareMonitor", [(cpu, "CPU Package", 0), ("/hdd/0", "Core", 40)]) == null,
            "Unavailable or unrelated sensors never produce a placeholder temperature");

        if (Environment.GetEnvironmentVariable("QINGDESK_TEST_HARDWARE") != "1") return;
        var sample = Task.Run(new TemperatureSensor().Read).WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        Console.WriteLine(sample == null ? "  温度暂不可用" : $"  {sample.Label} {sample.Celsius:F1}℃ ({sample.Source})");
    }
}
