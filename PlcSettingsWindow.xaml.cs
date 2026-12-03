using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace FactoryST;

public partial class PlcSettingsWindow : Window
{
    private readonly List<PlcHardwareProfile> _presets;
    private bool _suppressPresetEvent;

    public PlcHardwareProfile ResultProfile { get; private set; }

    public PlcSettingsWindow(PlcHardwareProfile current)
    {
        InitializeComponent();
        ResultProfile = current.Clone();

        _presets = PlcHardwareProfile.GetPresets();
        _presets.Add(new PlcHardwareProfile { ProfileName = "Custom PLC" });

        _suppressPresetEvent = true;
        PresetCombo.ItemsSource = _presets.Select(p => p.ProfileName).ToList();
        int idx = _presets.FindIndex(p => p.ProfileName.Equals(current.ProfileName, StringComparison.OrdinalIgnoreCase));
        PresetCombo.SelectedIndex = idx >= 0 ? idx : _presets.Count - 1;
        LoadFieldsFromProfile(ResultProfile);
        _suppressPresetEvent = false;
    }

    private void LoadFieldsFromProfile(PlcHardwareProfile p)
    {
        DiCountBox.Text = p.DigitalInputCount.ToString();
        DoCountBox.Text = p.DigitalOutputCount.ToString();
        AiCountBox.Text = p.AnalogInputCount.ToString();
        AoCountBox.Text = p.AnalogOutputCount.ToString();
        EnforceBoundsCheck.IsChecked = p.EnforceIoBounds;

        InputFilterBox.Text = p.InputFilterMs.ToString();
        OutputDelayBox.Text = p.OutputDelayMs.ToString();
        ScanCycleBox.Text = p.ScanCycleMs.ToString();
        WatchdogBox.Text = p.WatchdogTimeoutMs.ToString();
        UnitIdBox.Text = p.ModbusUnitId.ToString();
        UpdateRangePreview();
    }

    private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPresetEvent || PresetCombo.SelectedIndex < 0) return;
        var chosen = _presets[PresetCombo.SelectedIndex];
        if (chosen.ProfileName == "Custom PLC") return;

        _suppressPresetEvent = true;
        LoadFieldsFromProfile(chosen);
        _suppressPresetEvent = false;
    }

    private void IoCount_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateRangePreview();
    }

    private void UpdateRangePreview()
    {
        int di = Math.Clamp(ParseOr(DiCountBox.Text, 16), 1, 64);
        int @do = Math.Clamp(ParseOr(DoCountBox.Text, 16), 1, 64);
        int ai = Math.Clamp(ParseOr(AiCountBox.Text, 4), 0, IoImage.MaxRegisterBuffer);
        int ao = Math.Clamp(ParseOr(AoCountBox.Text, 4), 0, IoImage.MaxRegisterBuffer);

        string diRange = $"%IX0.0..%IX{(di - 1) / 8}.{(di - 1) % 8}";
        string doRange = $"%QX0.0..%QX{(@do - 1) / 8}.{(@do - 1) % 8}";
        string aiRange = ai > 0 ? $"%IW0..{ai - 1}" : "No AI";
        string aoRange = ao > 0 ? $"%QW0..{ao - 1}" : "No AO";
        RangePreviewText.Text = $"{diRange}  |  {doRange}  |  {aiRange}  |  {aoRange}";
    }

    private void ApplyBtn_Click(object sender, RoutedEventArgs e)
    {
        int di = Math.Clamp(ParseOr(DiCountBox.Text, 64), 1, 64);
        int @do = Math.Clamp(ParseOr(DoCountBox.Text, 64), 1, 64);
        int ai = Math.Clamp(ParseOr(AiCountBox.Text, 16), 0, IoImage.MaxRegisterBuffer);
        int ao = Math.Clamp(ParseOr(AoCountBox.Text, 16), 0, IoImage.MaxRegisterBuffer);

        int filterMs = Math.Clamp(ParseOr(InputFilterBox.Text, 0), 0, 2000);
        int outDelayMs = Math.Clamp(ParseOr(OutputDelayBox.Text, 0), 0, 2000);
        int cycleMs = Math.Clamp(ParseOr(ScanCycleBox.Text, 10), 1, 1000);
        int watchdogMs = Math.Clamp(ParseOr(WatchdogBox.Text, 150), 10, 10000);
        byte unitId = (byte)Math.Clamp(ParseOr(UnitIdBox.Text, 1), 1, 247);

        string selectedName = PresetCombo.SelectedItem?.ToString() ?? "Custom PLC";
        var matchingPreset = _presets.FirstOrDefault(p =>
            p.ProfileName == selectedName &&
            p.DigitalInputCount == di &&
            p.DigitalOutputCount == @do &&
            p.AnalogInputCount == ai &&
            p.AnalogOutputCount == ao);

        ResultProfile = new PlcHardwareProfile
        {
            ProfileName = matchingPreset?.ProfileName ?? "Custom PLC",
            DigitalInputCount = di,
            DigitalOutputCount = @do,
            AnalogInputCount = ai,
            AnalogOutputCount = ao,
            InputFilterMs = filterMs,
            OutputDelayMs = outDelayMs,
            ScanCycleMs = cycleMs,
            WatchdogTimeoutMs = watchdogMs,
            ModbusUnitId = unitId,
            EnforceIoBounds = EnforceBoundsCheck.IsChecked == true
        };

        DialogResult = true;
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private static int ParseOr(string text, int fallback) =>
        int.TryParse(text.Trim(), out int v) ? v : fallback;
}