using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace FactoryST;

public sealed class PlcHardwareProfile
{
    public string ProfileName { get; set; } = "Factory I/O Full SoftPLC";
    public int DigitalInputCount { get; set; } = 64;   // 1 .. 64 (%IX0.0 .. %IX7.7)
    public int DigitalOutputCount { get; set; } = 64;  // 1 .. 64 (%QX0.0 .. %QX7.7)
    public int AnalogInputCount { get; set; } = 16;    // 0 .. 64 (%IW0 .. %IW63)
    public int AnalogOutputCount { get; set; } = 16;   // 0 .. 64 (%QW0 .. %QW63)

    // Real-world PLC electrical & execution characteristics
    public int InputFilterMs { get; set; } = 0;        // Optocoupler debounce filter delay (ms)
    public int OutputDelayMs { get; set; } = 0;        // Relay / transistor switching delay (ms)
    public int WatchdogTimeoutMs { get; set; } = 150;  // Max allowed single-scan time before PLC fault
    public int ScanCycleMs { get; set; } = 10;         // Target deterministic scan cycle period (ms)
    public byte ModbusUnitId { get; set; } = 1;        // Modbus Slave ID (1 .. 247)
    public bool EnforceIoBounds { get; set; } = true;  // Reject addresses outside configured I/O count

    [JsonIgnore]
    public string SummaryBadge =>
        $"{ProfileName} ({DigitalInputCount} DI / {DigitalOutputCount} DO / {AnalogInputCount} AI / {AnalogOutputCount} AO)";

    public PlcHardwareProfile Clone() => (PlcHardwareProfile)MemberwiseClone();

    public string FormatMaxDigitalInput() =>
        DigitalInputCount <= 0 ? "None" : $"%IX{(DigitalInputCount - 1) / 8}.{(DigitalInputCount - 1) % 8}";

    public string FormatMaxDigitalOutput() =>
        DigitalOutputCount <= 0 ? "None" : $"%QX{(DigitalOutputCount - 1) / 8}.{(DigitalOutputCount - 1) % 8}";

    public static List<PlcHardwareProfile> GetPresets() =>
    [
        new PlcHardwareProfile
        {
            ProfileName = "Factory I/O Full SoftPLC",
            DigitalInputCount = 64,
            DigitalOutputCount = 64,
            AnalogInputCount = 16,
            AnalogOutputCount = 16,
            InputFilterMs = 0,
            OutputDelayMs = 0,
            WatchdogTimeoutMs = 150,
            ScanCycleMs = 10,
            ModbusUnitId = 1,
            EnforceIoBounds = true
        },
        new PlcHardwareProfile
        {
            ProfileName = "Siemens S7-1200 CPU 1214C",
            DigitalInputCount = 14,
            DigitalOutputCount = 10,
            AnalogInputCount = 2,
            AnalogOutputCount = 0,
            InputFilterMs = 6,
            OutputDelayMs = 10,
            WatchdogTimeoutMs = 150,
            ScanCycleMs = 10,
            ModbusUnitId = 1,
            EnforceIoBounds = true
        },
        new PlcHardwareProfile
        {
            ProfileName = "Allen-Bradley Micro850",
            DigitalInputCount = 28,
            DigitalOutputCount = 20,
            AnalogInputCount = 0,
            AnalogOutputCount = 0,
            InputFilterMs = 8,
            OutputDelayMs = 10,
            WatchdogTimeoutMs = 200,
            ScanCycleMs = 10,
            ModbusUnitId = 1,
            EnforceIoBounds = true
        },
        new PlcHardwareProfile
        {
            ProfileName = "Schneider Modicon M221",
            DigitalInputCount = 14,
            DigitalOutputCount = 10,
            AnalogInputCount = 2,
            AnalogOutputCount = 0,
            InputFilterMs = 3,
            OutputDelayMs = 8,
            WatchdogTimeoutMs = 250,
            ScanCycleMs = 10,
            ModbusUnitId = 1,
            EnforceIoBounds = true
        },
        new PlcHardwareProfile
        {
            ProfileName = "Omron CP1E-N30",
            DigitalInputCount = 18,
            DigitalOutputCount = 12,
            AnalogInputCount = 0,
            AnalogOutputCount = 0,
            InputFilterMs = 10,
            OutputDelayMs = 12,
            WatchdogTimeoutMs = 100,
            ScanCycleMs = 10,
            ModbusUnitId = 1,
            EnforceIoBounds = true
        }
    ];
}

public sealed class ProjectDocument
{
    public int FormatVersion { get; set; } = 1;
    public string ProjectName { get; set; } = "UntitledFactory";
    public string SourceCode { get; set; } = string.Empty;
    public PlcHardwareProfile HardwareProfile { get; set; } = new();
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 502;
    public bool UseCoilsForInputs { get; set; }
    public Dictionary<string, string> DigitalInputTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> DigitalOutputTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> AnalogInputTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> AnalogOutputTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> AnalogInputDataTypes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> AnalogOutputDataTypes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}