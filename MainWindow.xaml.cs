using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;
using Microsoft.Win32;

namespace FactoryST;

public partial class MainWindow : Window
{
    private const byte VirtualKeyF5 = 0x74;
    private const uint KeyboardKeyUp = 0x0002;
    private const int ShowWindowRestore = 9;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr windowHandle, int command);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);

    private readonly ModbusTcpClient _modbus = new();
    private readonly IoImage _io = new();
    private readonly object _runtimeLock = new();

    private PlcHardwareProfile _hardwareProfile = new();
    private StRuntimeProgram? _activeProgram;
    private Dictionary<string, StValue> _retainedSnapshot = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _plcCts;
    private Task? _plcTask;
    private FileSystemWatcher? _sceneWatcher;

    private CompletionWindow? _completionWindow;
    private readonly ToolTip _hoverTooltip = new();
    private readonly DispatcherTimer _uiRefreshTimer;
    private readonly DispatcherTimer _liveCompileTimer;
    private readonly DispatcherTimer _factoryIoSyncTimer;
    private readonly SearchHighlightRenderer _searchRenderer;
    private readonly OccurrenceHighlightRenderer _occurrenceRenderer;
    private readonly ActiveBranchRenderer _activeBranchRenderer;
    private readonly CompileErrorRenderer _compileErrorRenderer;
    private readonly VariableStateColorizer _variableStateColorizer = new();
    private readonly List<TrendSample> _trendSamples = [];
    private readonly List<DiagEntry> _compileDiagnosticEntries = [];

    private List<(int Offset, int Length)> _findMatches = [];
    private int _currentMatchIndex = -1;

    private string? _currentFilePath;
    private bool _isDirty;
    private bool _suppressDirtyTracking;
    private bool _factoryIoSyncBusy;
    private bool _factoryIoReady;
    private string? _lastFactoryIoSyncError;

    private double _lastLogicMs;
    private double _lastModbusMs;
    private string? _lastRuntimeError;
    private bool _bottomPanelCollapsed;

    public ObservableCollection<DigitalIoRow> DigitalRows { get; } = [];
    public ObservableCollection<AnalogIoRow> AnalogRows { get; } = [];
    public ObservableCollection<WatchRow> WatchRows { get; } = [];

    public MainWindow()
    {
        InitializeComponent();

        _factoryIoSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _factoryIoSyncTimer.Tick += FactoryIoSyncTimer_Tick;

        _liveCompileTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _liveCompileTimer.Tick += (_, _) => RunLiveCompileCheck();

        CodeEditor.SyntaxHighlighting = StLanguageAssets.LoadSyntaxHighlighting();
        CodeEditor.Options.ConvertTabsToSpaces = true;
        CodeEditor.Options.IndentationSize = 4;

        _searchRenderer = new SearchHighlightRenderer();
        _occurrenceRenderer = new OccurrenceHighlightRenderer();
        _activeBranchRenderer = new ActiveBranchRenderer();
        _compileErrorRenderer = new CompileErrorRenderer();
        CodeEditor.TextArea.TextView.LineTransformers.Add(_variableStateColorizer);
        CodeEditor.TextArea.TextView.BackgroundRenderers.Add(_searchRenderer);
        CodeEditor.TextArea.TextView.BackgroundRenderers.Add(_occurrenceRenderer);
        CodeEditor.TextArea.TextView.BackgroundRenderers.Add(_activeBranchRenderer);
        CodeEditor.TextArea.TextView.BackgroundRenderers.Add(_compileErrorRenderer);

        CodeEditor.TextArea.TextEntering += TextArea_TextEntering;
        CodeEditor.TextArea.TextEntered += TextArea_TextEntered;
        CodeEditor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            UpdateStatusBar();
            UpdateOccurrenceHighlights();
        };
        CodeEditor.TextArea.SelectionChanged += (_, _) => UpdateOccurrenceHighlights();
        CodeEditor.MouseHover += CodeEditor_MouseHover;
        CodeEditor.MouseHoverStopped += (_, _) => _hoverTooltip.IsOpen = false;

        TrendCanvas.SizeChanged += (_, _) => DrawTrend();

        for (int i = 0; i < IoImage.MaxDigitalBuffer; i++)
            DigitalRows.Add(new DigitalIoRow(i));
        for (int i = 0; i < IoImage.MaxRegisterBuffer; i++)
            AnalogRows.Add(new AnalogIoRow(i));

        DigitalIoList.ItemsSource = DigitalRows;
        AnalogIoList.ItemsSource = AnalogRows;
        WatchGrid.ItemsSource = WatchRows;
        for (int i = 0; i < IoImage.MaxRegisterBuffer; i++)
        {
            TrendIwIndexBox.Items.Add(i);
            TrendQwIndexBox.Items.Add(i);
        }
        for (int i = 0; i < IoImage.MaxDigitalBuffer; i++)
        {
            TrendIxIndexBox.Items.Add(i);
            TrendQxIndexBox.Items.Add(i);
        }
        TrendIwIndexBox.SelectedIndex = TrendQwIndexBox.SelectedIndex = 0;
        TrendIxIndexBox.SelectedIndex = TrendQxIndexBox.SelectedIndex = 0;

        ApplyHardwareProfile(_hardwareProfile, logChange: false);
        LoadExample(1);
        SetCleanState(null);

        _uiRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _uiRefreshTimer.Tick += (_, _) => RefreshLiveUi();
        _uiRefreshTimer.Start();
        _factoryIoSyncTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _liveCompileTimer.Stop();
        _uiRefreshTimer.Stop();
        _factoryIoSyncTimer.Stop();
        _sceneWatcher?.Dispose();
        StopPlcLoop();
        _modbus.Dispose();
        base.OnClosed(e);
    }

    #region Project Save / Load System

    private void CodeEditor_TextChanged(object? sender, EventArgs e)
    {
        if (!_suppressDirtyTracking && !_isDirty)
        {
            _isDirty = true;
            UpdateWindowTitle();
        }
        if (FindBar.Visibility == Visibility.Visible)
            PerformSearch(jumpToNearest: false);
        UpdateOccurrenceHighlights();
        EditorCheckStatus.Text = "Live syntax check: checking...";
        EditorCheckStatus.Foreground = new SolidColorBrush(Color.FromRgb(229, 192, 123));
        _compileErrorRenderer.Errors.Clear();
        CodeEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        _liveCompileTimer.Stop();
        _liveCompileTimer.Start();
    }

    private void RunLiveCompileCheck()
    {
        _liveCompileTimer.Stop();

        var (_, diagnostics) = StCompiler.Compile(CodeEditor.Text, _hardwareProfile);
        UpdateCompileErrorMarkers(diagnostics);
        ShowCompileDiagnostics(diagnostics);

        int errorCount = diagnostics.Count(diagnostic => diagnostic.Severity == CompileDiagnosticSeverity.Error);
        int warningCount = diagnostics.Count(diagnostic => diagnostic.Severity == CompileDiagnosticSeverity.Warning);
        EditorCheckStatus.Text = errorCount == 0
            ? warningCount == 0 ? "Live check: no issues" : $"Live check: {warningCount} warning(s)"
            : $"Live check: {errorCount} error(s), {warningCount} warning(s)";
        EditorCheckStatus.Foreground = errorCount > 0
            ? new SolidColorBrush(Color.FromRgb(252, 165, 165))
            : warningCount > 0
                ? new SolidColorBrush(Color.FromRgb(229, 192, 123))
                : new SolidColorBrush(Color.FromRgb(134, 239, 172));
    }

    private void UpdateCompileErrorMarkers(IEnumerable<CompileDiagnostic> diagnostics)
    {
        _compileErrorRenderer.Errors.Clear();
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Line < 1 || diagnostic.Line > CodeEditor.Document.LineCount)
                continue;

            var line = CodeEditor.Document.GetLineByNumber(diagnostic.Line);
            int startOffset = line.Offset + Math.Clamp(diagnostic.Column - 1, 0, line.Length);
            int length = Math.Min(diagnostic.Length, CodeEditor.Document.TextLength - startOffset);
            if (length <= 0)
            {
                int endOffset = startOffset;
                while (endOffset > 0 && char.IsWhiteSpace(CodeEditor.Document.GetCharAt(endOffset - 1)))
                    endOffset--;
                if (endOffset == 0)
                    continue;

                int tokenStart = endOffset - 1;
                if (IsIdentChar(CodeEditor.Document.GetCharAt(tokenStart)))
                {
                    while (tokenStart > 0 && IsIdentChar(CodeEditor.Document.GetCharAt(tokenStart - 1)))
                        tokenStart--;
                }
                length = endOffset - tokenStart;
                startOffset = tokenStart;
            }

            _compileErrorRenderer.Errors.Add(new CompileErrorMarker(
                startOffset,
                length,
                diagnostic.Line,
                diagnostic.Column,
                diagnostic.Message,
                diagnostic.Severity));
        }

        CodeEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
    }

    private void ShowCompileDiagnostics(IReadOnlyCollection<CompileDiagnostic> diagnostics)
    {
        foreach (var previous in _compileDiagnosticEntries)
            DiagnosticsList.Items.Remove(previous);
        _compileDiagnosticEntries.Clear();

        foreach (var diagnostic in diagnostics
                     .OrderByDescending(item => item.Severity)
                     .ThenByDescending(item => item.Line)
                     .ThenByDescending(item => item.Column))
        {
            string severity = diagnostic.Severity == CompileDiagnosticSeverity.Error ? "Error" : "Warning";
            var entry = new DiagEntry(
                diagnostic.Line,
                diagnostic.Column,
                $"[{severity}] (Ln {diagnostic.Line}, Col {diagnostic.Column}): {diagnostic.Message}",
                diagnostic.Severity);
            _compileDiagnosticEntries.Add(entry);
            DiagnosticsList.Items.Insert(0, entry);
        }
    }

    private void SetCleanState(string? filePath)
    {
        _currentFilePath = filePath;
        _isDirty = false;
        UpdateWindowTitle();
    }

    private void UpdateWindowTitle()
    {
        string name = string.IsNullOrEmpty(_currentFilePath) ? "UntitledFactory.fstproj" : Path.GetFileName(_currentFilePath);
        string dirtyMark = _isDirty ? "*" : "";
        Title = $"{name}{dirtyMark} — FactoryST Studio";
    }

    private bool ConfirmDiscardUnsaved()
    {
        if (!_isDirty) return true;
        var res = MessageBox.Show(
            "You have unsaved changes in your Structured Text project.\n\nDo you want to save before continuing?",
            "Unsaved Changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);

        if (res == MessageBoxResult.Cancel) return false;
        if (res == MessageBoxResult.Yes) return SaveProject(forceSaveAs: false);
        return true;
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!ConfirmDiscardUnsaved())
            e.Cancel = true;
    }

    private void NewProjectBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardUnsaved()) return;
        StopPlcLoop();

        foreach (var r in DigitalRows) { r.InTag = ""; r.OutTag = ""; }
        foreach (var a in AnalogRows) { a.IwTag = ""; a.QwTag = ""; a.IwDataType = "INT"; a.QwDataType = "INT"; }

        _suppressDirtyTracking = true;
        CodeEditor.Text = """
            PROGRAM Main
            VAR
                Start_Btn AT %IX0.0 : BOOL;
                Motor_Out AT %QX0.0 : BOOL;
            END_VAR

            Motor_Out := Start_Btn;

            END_PROGRAM
            """;
        _suppressDirtyTracking = false;
        SetCleanState(null);
        LogDiag(0, 0, "Created new project.");
    }

private void OpenProjectBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardUnsaved()) return;

        var dlg = new OpenFileDialog
        {
            Title = "Open FactoryST Project or Structured Text File",
            Filter = "FactoryST Project (*.fstproj)|*.fstproj|Structured Text (*.st;*.scl)|*.st;*.scl|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
            LoadProjectFromFile(dlg.FileName);
    }

    public void LoadProjectFromFile(string filePath)
    {
        try
        {
            StopPlcLoop();
            string ext = Path.GetExtension(filePath).ToLowerInvariant();

            if (ext == ".fstproj")
            {
                string json = File.ReadAllText(filePath);
                var proj = JsonSerializer.Deserialize<ProjectDocument>(json)
                           ?? throw new InvalidDataException("Invalid .fstproj file format.");

                ApplyHardwareProfile(proj.HardwareProfile ?? new PlcHardwareProfile(), logChange: false);
                HostBox.Text = proj.Host;
                PortBox.Text = proj.Port.ToString();
                UseCoilsForInputsCheck.IsChecked = proj.UseCoilsForInputs;

                foreach (var r in DigitalRows)
                {
                    r.InTag = proj.DigitalInputTags.TryGetValue(r.InAddr, out var it) ? it : "";
                    r.OutTag = proj.DigitalOutputTags.TryGetValue(r.OutAddr, out var ot) ? ot : "";
                }
                foreach (var a in AnalogRows)
                {
                    a.IwTag = proj.AnalogInputTags.TryGetValue(a.IwAddr, out var iwt) ? iwt : "";
                    a.QwTag = proj.AnalogOutputTags.TryGetValue(a.QwAddr, out var qwt) ? qwt : "";
                    a.IwDataType = proj.AnalogInputDataTypes != null && proj.AnalogInputDataTypes.TryGetValue(a.IwAddr, out var iwtType) ? iwtType : "INT";
                    a.QwDataType = proj.AnalogOutputDataTypes != null && proj.AnalogOutputDataTypes.TryGetValue(a.QwAddr, out var qwtType) ? qwtType : "INT";
                }

                _suppressDirtyTracking = true;
                CodeEditor.Text = proj.SourceCode;
                _suppressDirtyTracking = false;
            }
            else
            {
                _suppressDirtyTracking = true;
                CodeEditor.Text = File.ReadAllText(filePath);
                _suppressDirtyTracking = false;
            }

            SetCleanState(filePath);
            LogDiag(0, 0, $"Loaded '{Path.GetFileName(filePath)}'.");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to open file:\n{ex.Message}", "Open Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveProjectBtn_Click(object sender, RoutedEventArgs e) => SaveProject(forceSaveAs: false);
    private void SaveProjectAsBtn_Click(object sender, RoutedEventArgs e) => SaveProject(forceSaveAs: true);

    private bool SaveProject(bool forceSaveAs)
    {
        string? targetPath = _currentFilePath;
        if (forceSaveAs || string.IsNullOrEmpty(targetPath))
        {
            var dlg = new SaveFileDialog
            {
                Title = "Save FactoryST Project",
                FileName = string.IsNullOrEmpty(targetPath) ? "FactoryProject.fstproj" : Path.GetFileName(targetPath),
                Filter = "FactoryST Project (*.fstproj)|*.fstproj|Structured Text Source (*.st)|*.st"
            };
            if (dlg.ShowDialog() != true) return false;
            targetPath = dlg.FileName;
        }

        try
        {
            string ext = Path.GetExtension(targetPath).ToLowerInvariant();
            if (ext == ".st" || ext == ".scl")
            {
                File.WriteAllText(targetPath, CodeEditor.Text);
            }
            else
            {
                var doc = new ProjectDocument
                {
                    ProjectName = Path.GetFileNameWithoutExtension(targetPath),
                    SourceCode = CodeEditor.Text,
                    HardwareProfile = _hardwareProfile.Clone(),
                    Host = HostBox.Text.Trim(),
                    Port = int.TryParse(PortBox.Text.Trim(), out int p) ? p : 502,
                    UseCoilsForInputs = UseCoilsForInputsCheck.IsChecked == true
                };

                foreach (var r in DigitalRows)
                {
                    if (!string.IsNullOrWhiteSpace(r.InTag)) doc.DigitalInputTags[r.InAddr] = r.InTag.Trim();
                    if (!string.IsNullOrWhiteSpace(r.OutTag)) doc.DigitalOutputTags[r.OutAddr] = r.OutTag.Trim();
                }
                foreach (var a in AnalogRows)
                {
                    if (!string.IsNullOrWhiteSpace(a.IwTag))
                    {
                        doc.AnalogInputTags[a.IwAddr] = a.IwTag.Trim();
                        doc.AnalogInputDataTypes[a.IwAddr] = a.IwDataType;
                    }
                    if (!string.IsNullOrWhiteSpace(a.QwTag))
                    {
                        doc.AnalogOutputTags[a.QwAddr] = a.QwTag.Trim();
                        doc.AnalogOutputDataTypes[a.QwAddr] = a.QwDataType;
                    }
                }

                var options = new JsonSerializerOptions { WriteIndented = true };
                File.WriteAllText(targetPath, JsonSerializer.Serialize(doc, options));
            }

            SetCleanState(targetPath);
            LogDiag(0, 0, $"Saved '{Path.GetFileName(targetPath)}'.");
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to save file:\n{ex.Message}", "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    #endregion

    #region Find & Replace (Ctrl+F / Ctrl+H)

    private void OpenFindBtn_Click(object sender, RoutedEventArgs e) => OpenFindBar(showReplace: false);

    private void OpenFindBar(bool showReplace)
    {
        FindBar.Visibility = Visibility.Visible;
        ReplaceRow.Visibility = showReplace ? Visibility.Visible : Visibility.Collapsed;

        string selected = CodeEditor.SelectedText;
        if (!string.IsNullOrEmpty(selected) && !selected.Contains('\n'))
            FindTextBox.Text = selected;

        FindTextBox.Focus();
        FindTextBox.SelectAll();
        PerformSearch(jumpToNearest: false);
    }

    private void CloseFindBtn_Click(object sender, RoutedEventArgs e)
    {
        FindBar.Visibility = Visibility.Collapsed;
        _findMatches.Clear();
        _searchRenderer.Matches.Clear();
        CodeEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        CodeEditor.Focus();
    }

    private void FindTextBox_TextChanged(object sender, TextChangedEventArgs e) => PerformSearch(jumpToNearest: true);
    private void FindOption_Changed(object sender, RoutedEventArgs e) => PerformSearch(jumpToNearest: true);

    private void FindTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            NavigateMatch((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CloseFindBtn_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void ReplaceTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ReplaceOneBtn_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CloseFindBtn_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void FindNextBtn_Click(object sender, RoutedEventArgs e) => NavigateMatch(1);
    private void FindPrevBtn_Click(object sender, RoutedEventArgs e) => NavigateMatch(-1);

    private void PerformSearch(bool jumpToNearest)
    {
        _findMatches.Clear();
        _searchRenderer.Matches.Clear();

        string query = FindTextBox.Text;
        if (string.IsNullOrEmpty(query))
        {
            FindCountText.Text = "0/0";
            CodeEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
            return;
        }

        string text = CodeEditor.Text;
        StringComparison comp = MatchCaseToggle.IsChecked == true
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        bool wholeWord = WholeWordToggle.IsChecked == true;

        int pos = 0;
        while (pos <= text.Length - query.Length)
        {
            int found = text.IndexOf(query, pos, comp);
            if (found < 0) break;

            bool valid = true;
            if (wholeWord)
            {
                bool leftOk = found == 0 || !IsIdentChar(text[found - 1]);
                bool rightOk = (found + query.Length) >= text.Length || !IsIdentChar(text[found + query.Length]);
                valid = leftOk && rightOk;
            }

            if (valid)
            {
                _findMatches.Add((found, query.Length));
                _searchRenderer.Matches.Add(new TextSegment { StartOffset = found, Length = query.Length });
            }

            pos = found + Math.Max(1, query.Length);
        }

        CodeEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);

        if (_findMatches.Count == 0)
        {
            _currentMatchIndex = -1;
            FindCountText.Text = "0/0";
            return;
        }

        if (jumpToNearest)
        {
            int caret = CodeEditor.CaretOffset;
            int idx = _findMatches.FindIndex(m => m.Offset >= caret);
            _currentMatchIndex = idx >= 0 ? idx : 0;
            HighlightCurrentMatch();
        }
        else
        {
            _currentMatchIndex = Math.Clamp(_currentMatchIndex, 0, _findMatches.Count - 1);
            FindCountText.Text = $"{_currentMatchIndex + 1}/{_findMatches.Count}";
        }
    }

    private void NavigateMatch(int delta)
    {
        if (_findMatches.Count == 0) return;
        _currentMatchIndex = (_currentMatchIndex + delta + _findMatches.Count) % _findMatches.Count;
        HighlightCurrentMatch();
    }

    private void HighlightCurrentMatch()
    {
        if (_currentMatchIndex < 0 || _currentMatchIndex >= _findMatches.Count) return;
        var (offset, len) = _findMatches[_currentMatchIndex];
        CodeEditor.Select(offset, len);
        var loc = CodeEditor.Document.GetLocation(offset);
        CodeEditor.ScrollTo(loc.Line, loc.Column);
        FindCountText.Text = $"{_currentMatchIndex + 1}/{_findMatches.Count}";
    }

    private void ReplaceOneBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_findMatches.Count == 0) return;
        if (_currentMatchIndex < 0 || _currentMatchIndex >= _findMatches.Count)
            _currentMatchIndex = 0;

        var (offset, len) = _findMatches[_currentMatchIndex];
        string replacement = ReplaceTextBox.Text ?? string.Empty;
        CodeEditor.Document.Replace(offset, len, replacement);
        CodeEditor.CaretOffset = offset + replacement.Length;
        PerformSearch(jumpToNearest: true);
    }

    private void ReplaceAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_findMatches.Count == 0) return;
        string replacement = ReplaceTextBox.Text ?? string.Empty;
        int count = _findMatches.Count;

        CodeEditor.Document.BeginUpdate();
        try
        {
            for (int i = _findMatches.Count - 1; i >= 0; i--)
            {
                var (offset, len) = _findMatches[i];
                CodeEditor.Document.Replace(offset, len, replacement);
            }
        }
        finally
        {
            CodeEditor.Document.EndUpdate();
        }

        PerformSearch(jumpToNearest: false);
        LogDiag(0, 0, $"Replaced {count} occurrence(s).");
    }

    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private void UpdateOccurrenceHighlights()
    {
        _occurrenceRenderer.Matches.Clear();

        string text = CodeEditor.Text;
        string word = CodeEditor.SelectedText;
        if (word.Length > 0)
        {
            int selectionStart = CodeEditor.SelectionStart;
            int selectionEnd = selectionStart + word.Length;
            if (!IsIdentifier(word)
                || (selectionStart > 0 && IsIdentChar(text[selectionStart - 1]))
                || (selectionEnd < text.Length && IsIdentChar(text[selectionEnd])))
            {
                word = string.Empty;
            }
        }

        if (word.Length > 0)
        {
            int offset = 0;
            while (offset <= text.Length - word.Length)
            {
                int found = text.IndexOf(word, offset, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                    break;

                bool leftBoundary = found == 0 || !IsIdentChar(text[found - 1]);
                int end = found + word.Length;
                bool rightBoundary = end == text.Length || !IsIdentChar(text[end]);
                if (leftBoundary && rightBoundary)
                    _occurrenceRenderer.Matches.Add(new TextSegment { StartOffset = found, Length = word.Length });

                offset = found + word.Length;
            }
        }

        CodeEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
    }

    private static bool IsIdentifier(string text) =>
        text.Length > 0 && (char.IsLetter(text[0]) || text[0] == '_') && text.All(IsIdentChar);

    private void ToggleCommentSelection()
    {
        var doc = CodeEditor.Document;
        int startLine = doc.GetLineByOffset(CodeEditor.SelectionStart).LineNumber;
        int endLine = doc.GetLineByOffset(CodeEditor.SelectionStart + CodeEditor.SelectionLength).LineNumber;

        doc.BeginUpdate();
        try
        {
            for (int ln = startLine; ln <= endLine; ln++)
            {
                var line = doc.GetLineByNumber(ln);
                string text = doc.GetText(line);
                int firstNonSpace = 0;
                while (firstNonSpace < text.Length && char.IsWhiteSpace(text[firstNonSpace]))
                    firstNonSpace++;

                if (firstNonSpace < text.Length && text[firstNonSpace..].StartsWith("//"))
                {
                    int removeLen = text[firstNonSpace..].StartsWith("// ") ? 3 : 2;
                    doc.Remove(line.Offset + firstNonSpace, removeLen);
                }
                else
                {
                    doc.Insert(line.Offset + firstNonSpace, "// ");
                }
            }
        }
        finally
        {
            doc.EndUpdate();
        }
    }

    #endregion

    #region Real-World PLC Hardware Configuration

    private void PlcConfigBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new PlcSettingsWindow(_hardwareProfile) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            ApplyHardwareProfile(dlg.ResultProfile, logChange: true);
            _isDirty = true;
            UpdateWindowTitle();
        }
    }

    private void ApplyHardwareProfile(PlcHardwareProfile profile, bool logChange)
    {
        _hardwareProfile = profile;
        PlcHardwareBadge.Text = profile.SummaryBadge;
        ScanCycleBox.Text = profile.ScanCycleMs.ToString();

        // Update visible I/O rows in the right-hand hardware panel
        int maxDigitalRows = Math.Max(profile.DigitalInputCount, profile.DigitalOutputCount);
        for (int i = 0; i < DigitalRows.Count; i++)
        {
            DigitalRows[i].RowVisibility = i < maxDigitalRows ? Visibility.Visible : Visibility.Collapsed;
            DigitalRows[i].InVisibility = i < profile.DigitalInputCount ? Visibility.Visible : Visibility.Collapsed;
            DigitalRows[i].OutVisibility = i < profile.DigitalOutputCount ? Visibility.Visible : Visibility.Collapsed;
        }

        int maxAnalogRows = Math.Max(profile.AnalogInputCount, profile.AnalogOutputCount);
        for (int i = 0; i < AnalogRows.Count; i++)
        {
            AnalogRows[i].RowVisibility = i < maxAnalogRows ? Visibility.Visible : Visibility.Collapsed;
            AnalogRows[i].IwVisibility = i < profile.AnalogInputCount ? Visibility.Visible : Visibility.Collapsed;
            AnalogRows[i].QwVisibility = i < profile.AnalogOutputCount ? Visibility.Visible : Visibility.Collapsed;
        }

        if (logChange)
        {
            LogDiag(0, 0, $"PLC Hardware set to '{profile.ProfileName}' (DI:{profile.DigitalInputCount}, DO:{profile.DigitalOutputCount}, AI:{profile.AnalogInputCount}, AO:{profile.AnalogOutputCount}, Filter:{profile.InputFilterMs}ms, Watchdog:{profile.WatchdogTimeoutMs}ms).");
        }
    }

    #endregion

    #region Built-in Examples

    private void ExamplesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ExamplesCombo.SelectedIndex <= 0) return;
        int chosen = ExamplesCombo.SelectedIndex;
        ExamplesCombo.SelectedIndex = 0;

        if (!ConfirmDiscardUnsaved()) return;
        StopPlcLoop();
        LoadExample(chosen);
        SetCleanState(null);
    }

    private void LoadExample(int index)
    {
        foreach (var r in DigitalRows) { r.InTag = ""; r.OutTag = ""; }
        foreach (var a in AnalogRows) { a.IwTag = ""; a.QwTag = ""; a.IwDataType = "INT"; a.QwDataType = "INT"; }

        _suppressDirtyTracking = true;
        switch (index)
        {
            case 2: // Traffic Light State Machine
                DigitalRows[0].InTag = "Start_Cycle";
                DigitalRows[1].InTag = "Emergency_Stop";
                DigitalRows[0].OutTag = "Red_Light";
                DigitalRows[1].OutTag = "Yellow_Light";
                DigitalRows[2].OutTag = "Green_Light";

                CodeEditor.Text = """
                    PROGRAM TrafficLightSequencer
                    VAR
                        Start_Cycle    AT %IX0.0 : BOOL;
                        Emergency_Stop AT %IX0.1 : BOOL;

                        Red_Light      AT %QX0.0 : BOOL;
                        Yellow_Light   AT %QX0.1 : BOOL;
                        Green_Light    AT %QX0.2 : BOOL;

                        Step_State     : INT := 0;
                        Step_Timer     : TON;
                    END_VAR

                    IF Emergency_Stop THEN
                        Step_State := 0;
                    END_IF;

                    CASE Step_State OF
                        0: (* Idle / Red *)
                            Red_Light := TRUE; Yellow_Light := FALSE; Green_Light := FALSE;
                            Step_Timer(IN := Start_Cycle, PT := T#3s);
                            IF Step_Timer.Q THEN
                                Step_Timer(IN := FALSE, PT := T#3s);
                                Step_State := 1;
                            END_IF;

                        1: (* Red + Yellow *)
                            Red_Light := TRUE; Yellow_Light := TRUE; Green_Light := FALSE;
                            Step_Timer(IN := TRUE, PT := T#1s500ms);
                            IF Step_Timer.Q THEN
                                Step_Timer(IN := FALSE, PT := T#1s500ms);
                                Step_State := 2;
                            END_IF;

                        2: (* Green *)
                            Red_Light := FALSE; Yellow_Light := FALSE; Green_Light := TRUE;
                            Step_Timer(IN := TRUE, PT := T#4s);
                            IF Step_Timer.Q THEN
                                Step_Timer(IN := FALSE, PT := T#4s);
                                Step_State := 3;
                            END_IF;

                        3: (* Yellow *)
                            Red_Light := FALSE; Yellow_Light := TRUE; Green_Light := FALSE;
                            Step_Timer(IN := TRUE, PT := T#1s500ms);
                            IF Step_Timer.Q THEN
                                Step_Timer(IN := FALSE, PT := T#1s500ms);
                                Step_State := 0;
                            END_IF;
                    END_CASE;

                    END_PROGRAM
                    """;
                break;

            case 3: // Analog Tank Level Control
                DigitalRows[0].InTag = "Auto_Mode";
                DigitalRows[0].OutTag = "Fill_Valve";
                DigitalRows[1].OutTag = "Discharge_Valve";
                AnalogRows[0].IwTag = "Level_Sensor";
                AnalogRows[0].QwTag = "Level_Percent";

                CodeEditor.Text = """
                    PROGRAM TankLevelControl
                    VAR
                        Auto_Mode       AT %IX0.0 : BOOL;
                        Level_Sensor    AT %IW0   : INT;

                        Fill_Valve      AT %QX0.0 : BOOL;
                        Discharge_Valve AT %QX0.1 : BOOL;
                        Level_Percent   AT %QW0   : INT;

                        Level_Pct_Real  : REAL;
                    END_VAR

                    (* Scale raw Factory I/O analog register (0..1000) to 0.0..100.0% *)
                    Level_Pct_Real := SCALE(INT_TO_REAL(Level_Sensor), 0.0, 1000.0, 0.0, 100.0);
                    Level_Percent  := REAL_TO_INT(Level_Pct_Real);

                    IF Auto_Mode THEN
                        (* Hysteresis control: fill below 30%, stop at 80% *)
                        IF Level_Pct_Real < 30.0 THEN
                            Fill_Valve := TRUE;
                        ELSIF Level_Pct_Real >= 80.0 THEN
                            Fill_Valve := FALSE;
                        END_IF;
                        Discharge_Valve := Level_Pct_Real > 85.0;
                    ELSE
                        Fill_Valve := FALSE;
                        Discharge_Valve := FALSE;
                    END_IF;

                    END_PROGRAM
                    """;
                break;

            case 4: // Edge-Triggered Diverter Sorter
                DigitalRows[0].InTag = "Run_Enable";
                DigitalRows[1].InTag = "Metal_Sensor";
                DigitalRows[0].OutTag = "Main_Conveyor";
                DigitalRows[1].OutTag = "Pusher_Arm";

                CodeEditor.Text = """
                    PROGRAM DiverterSorter
                    VAR
                        Run_Enable    AT %IX0.0 : BOOL;
                        Metal_Sensor  AT %IX0.1 : BOOL;

                        Main_Conveyor AT %QX0.0 : BOOL;
                        Pusher_Arm    AT %QX0.1 : BOOL;

                        Metal_Edge    : R_TRIG;
                        Push_Pulse    : TP;
                    END_VAR
                    VAR_RETAIN
                        Sorted_Total  : DINT := 0;
                    END_VAR

                    Main_Conveyor := Run_Enable;

                    (* Fire a 600ms pusher pulse on rising edge of Metal_Sensor *)
                    Metal_Edge(CLK := Metal_Sensor AND Run_Enable);
                    Push_Pulse(IN := Metal_Edge.Q, PT := T#600ms);
                    Pusher_Arm := Push_Pulse.Q;

                    IF Metal_Edge.Q THEN
                        Sorted_Total := Sorted_Total + 1;
                    END_IF;

                    END_PROGRAM
                    """;
                break;

            default: // 1: Conveyor + Batch Counter
                DigitalRows[0].InTag = "Start_Btn";
                DigitalRows[1].InTag = "Stop_Btn";
                DigitalRows[2].InTag = "Part_Sensor";
                DigitalRows[0].OutTag = "Conveyor_1";
                DigitalRows[1].OutTag = "Start_Light";
                DigitalRows[2].OutTag = "Stop_Light";
                AnalogRows[0].QwTag = "Batch_Disp";

                CodeEditor.Text = """
                    PROGRAM FactoryControl
                    VAR
                        (* Direct bindings to Factory I/O Modbus TCP Server *)
                        Start_Btn   AT %IX0.0 : BOOL;
                        Stop_Btn    AT %IX0.1 : BOOL;
                        Part_Sensor AT %IX0.2 : BOOL;

                        Conveyor_1  AT %QX0.0 : BOOL;
                        Start_Light AT %QX0.1 : BOOL;
                        Stop_Light  AT %QX0.2 : BOOL;
                        Batch_Disp  AT %QW0   : INT;

                        (* Internal logic & IEC Function Blocks *)
                        System_Run  : BOOL := FALSE;
                        Start_Delay : TON;
                        Part_Edge   : R_TRIG;
                        Part_Count  : CTU;
                    END_VAR
                    VAR_RETAIN
                        Total_Parts : DINT := 0;
                    END_VAR

                    (* Latching Start / Stop circuit *)
                    IF Start_Btn THEN
                        System_Run := TRUE;
                    ELSIF Stop_Btn THEN
                        System_Run := FALSE;
                    END_IF;

                    (* 1.5s startup delay before energizing conveyor *)
                    Start_Delay(IN := System_Run, PT := T#1s500ms);
                    Conveyor_1 := Start_Delay.Q;

                    (* Indicator lights *)
                    Start_Light := System_Run;
                    Stop_Light  := NOT System_Run;

                    (* Count parts passing the sensor *)
                    Part_Edge(CLK := Part_Sensor);
                    Part_Count(CU := Part_Edge.Q, R := NOT System_Run, PV := 10);
                    Batch_Disp := Part_Count.CV;

                    IF Part_Edge.Q THEN
                        Total_Parts := Total_Parts + 1;
                    END_IF;

                    END_PROGRAM
                    """;
                break;
        }
        _suppressDirtyTracking = false;
    }

    #endregion

    #region IntelliSense & Autocomplete

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool altGr = Keyboard.IsKeyDown(Key.RightAlt) &&
                     (Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl));
        bool ctrl = !altGr && (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (e.Key == Key.F5 && !shift)
        {
            RunBtn_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.F5 && shift)
        {
            StopBtn_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.S && !shift)
        {
            SaveProjectBtn_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.S && shift)
        {
            SaveProjectAsBtn_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.O)
        {
            OpenProjectBtn_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.N)
        {
            NewProjectBtn_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.F)
        {
            OpenFindBar(showReplace: false);
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.H)
        {
            OpenFindBar(showReplace: true);
            e.Handled = true;
        }
        else if (e.Key == Key.F3)
        {
            NavigateMatch(shift ? -1 : 1);
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.OemQuestion)
        {
            ToggleCommentSelection();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.Space)
        {
            ShowCompletionPopup(forceAll: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SignatureBanner.Visibility = Visibility.Collapsed;
            if (FindBar.Visibility == Visibility.Visible)
                CloseFindBtn_Click(this, new RoutedEventArgs());
        }
    }

    private void TextArea_TextEntering(object sender, TextCompositionEventArgs e)
    {
        if (e.Text.Length > 0 && _completionWindow != null)
        {
            char ch = e.Text[0];
            if (!char.IsLetterOrDigit(ch) && ch != '_' && ch != '%')
            {
                _completionWindow.CompletionList.RequestInsertion(e);
            }
        }
    }

    private void TextArea_TextEntered(object sender, TextCompositionEventArgs e)
    {
        if (e.Text == ".")
        {
            ShowMemberCompletion();
            return;
        }
        if (e.Text == "%")
        {
            ShowDirectAddressCompletion();
            return;
        }
        if (e.Text == "(")
        {
            ShowSignatureHint();
            return;
        }
        if (e.Text == ")")
        {
            SignatureBanner.Visibility = Visibility.Collapsed;
            return;
        }

        if (e.Text.Length == 1 && (char.IsLetter(e.Text[0]) || e.Text[0] == '_'))
        {
            if (_completionWindow == null)
                ShowCompletionPopup(forceAll: false);
        }
    }

    private void ShowMemberCompletion()
    {
        int caret = CodeEditor.CaretOffset;
        string prefix = GetWordBeforeOffset(caret - 1);
        if (string.IsNullOrEmpty(prefix)) return;

        var symbols = StCompiler.ExtractDeclaredSymbols(CodeEditor.Text);
        var match = symbols.FirstOrDefault(s => s.Name.Equals(prefix, StringComparison.OrdinalIgnoreCase));
        if (match == null) return;

        var members = StLanguageAssets.GetMemberCompletions(match.DataType).ToList();
        if (members.Count == 0) return;

        OpenCompletionWindow(caret, members);
    }

    private void ShowDirectAddressCompletion()
    {
        int caret = CodeEditor.CaretOffset;
        var tags = GetCustomTagMappings();
        var items = StLanguageAssets.GetDirectAddressCompletions(tags, _hardwareProfile).ToList();
        OpenCompletionWindow(caret - 1, items);
    }

    private void ShowCompletionPopup(bool forceAll)
    {
        int caret = CodeEditor.CaretOffset;
        int start = caret;
        while (start > 0 && (char.IsLetterOrDigit(CodeEditor.Document.GetCharAt(start - 1)) || CodeEditor.Document.GetCharAt(start - 1) == '_'))
            start--;

        int typedLen = caret - start;
        if (!forceAll && typedLen < 1) return;

        var symbols = StCompiler.ExtractDeclaredSymbols(CodeEditor.Text);
        var tags = GetCustomTagMappings();
        var items = StLanguageAssets.GetGeneralCompletions(symbols, tags).ToList();

        OpenCompletionWindow(start, items);
    }

    private void OpenCompletionWindow(int startOffset, List<StCompletionData> items)
    {
        if (items.Count == 0) return;

        _completionWindow?.Close();

        var bgDark = new SolidColorBrush(Color.FromRgb(33, 37, 43));
        var bgHover = new SolidColorBrush(Color.FromRgb(44, 49, 58));
        var bgSelected = new SolidColorBrush(Color.FromRgb(29, 78, 216));
        var fgLight = new SolidColorBrush(Color.FromRgb(230, 233, 239));
        var borderBlue = new SolidColorBrush(Color.FromRgb(59, 130, 246));

        _completionWindow = new CompletionWindow(CodeEditor.TextArea)
        {
            StartOffset = startOffset,
            Width = 380,
            Background = bgDark,
            Foreground = fgLight,
            BorderBrush = borderBlue,
            BorderThickness = new Thickness(1)
        };

        var listBox = _completionWindow.CompletionList.ListBox;
        _completionWindow.CompletionList.Background = bgDark;
        _completionWindow.CompletionList.Foreground = fgLight;
        listBox.Background = bgDark;
        listBox.Foreground = fgLight;
        listBox.BorderThickness = new Thickness(0);

        var itemStyle = new Style(typeof(ListBoxItem));
        itemStyle.Setters.Add(new Setter(BackgroundProperty, Brushes.Transparent));
        itemStyle.Setters.Add(new Setter(ForegroundProperty, fgLight));
        itemStyle.Setters.Add(new Setter(PaddingProperty, new Thickness(4, 2, 4, 2)));

        var template = new ControlTemplate(typeof(ListBoxItem));
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.Name = "ItemBorder";
        borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var contentFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        borderFactory.AppendChild(contentFactory);
        template.VisualTree = borderFactory;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, bgHover, "ItemBorder"));
        template.Triggers.Add(hoverTrigger);

        var selectedTrigger = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selectedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, bgSelected, "ItemBorder"));
        selectedTrigger.Setters.Add(new Setter(ForegroundProperty, Brushes.White));
        template.Triggers.Add(selectedTrigger);

        itemStyle.Setters.Add(new Setter(TemplateProperty, template));
        listBox.ItemContainerStyle = itemStyle;

        var data = _completionWindow.CompletionList.CompletionData;
        foreach (var item in items)
            data.Add(item);

        _completionWindow.Closed += (_, _) => _completionWindow = null;
        _completionWindow.Show();
    }

    private void ShowSignatureHint()
    {
        int caret = CodeEditor.CaretOffset;
        string callee = GetWordBeforeOffset(caret - 1);
        if (string.IsNullOrEmpty(callee)) return;

        string lookupKey = callee;
        var symbols = StCompiler.ExtractDeclaredSymbols(CodeEditor.Text);
        var inst = symbols.FirstOrDefault(s => s.Name.Equals(callee, StringComparison.OrdinalIgnoreCase));
        if (inst != null)
            lookupKey = inst.DataType;

        if (StLanguageAssets.Signatures.TryGetValue(lookupKey, out var sig))
        {
            SignatureText.Text = sig;
            SignatureBanner.Visibility = Visibility.Visible;
        }
    }

    private string GetWordBeforeOffset(int offset)
    {
        int end = offset;
        int start = end;
        while (start > 0 && (char.IsLetterOrDigit(CodeEditor.Document.GetCharAt(start - 1)) || CodeEditor.Document.GetCharAt(start - 1) == '_'))
            start--;
        return end > start ? CodeEditor.Document.GetText(start, end - start) : string.Empty;
    }

    private void CodeEditor_MouseHover(object sender, MouseEventArgs e)
    {
        var pos = CodeEditor.GetPositionFromPoint(e.GetPosition(CodeEditor));
        if (pos == null) return;

        int offset = CodeEditor.Document.GetOffset(pos.Value.Line, pos.Value.Column);
        var compileError = _compileErrorRenderer.Errors.FirstOrDefault(error =>
            offset >= error.StartOffset && offset <= error.StartOffset + error.Length);
        if (compileError != null)
        {
            string category = compileError.Severity == CompileDiagnosticSeverity.Warning ? "Warning" : "Error";
            _hoverTooltip.Content =
                $"{category} (Ln {compileError.Line}, Col {compileError.Column}): {compileError.Message}";
            _hoverTooltip.IsOpen = true;
            return;
        }

        string word = GetIdentifierAtOffset(offset);
        if (string.IsNullOrEmpty(word)) return;

        lock (_runtimeLock)
        {
            if (_activeProgram != null)
            {
                string displayName = word;
                StValue? value = null;
                if (!_activeProgram.Variables.TryGetValue(word, out value))
                {
                    var documentLine = CodeEditor.Document.GetLineByNumber(pos.Value.Line);
                    string lineText = CodeEditor.Document.GetText(documentLine);
                    var memberMatch = Regex.Match(lineText,
                        $@"\b(?<instance>[A-Za-z_][A-Za-z0-9_]*)\s*\.\s*{Regex.Escape(word)}\b",
                        RegexOptions.IgnoreCase);
                    if (memberMatch.Success &&
                        _activeProgram.Variables.TryGetValue(memberMatch.Groups["instance"].Value, out var instance) &&
                        instance.Members != null &&
                        instance.Members.TryGetValue(word, out var member))
                    {
                        displayName = $"{memberMatch.Groups["instance"].Value}.{word}";
                        value = member;
                    }
                }

                if (value != null)
                {
                    string retainTag = value.IsRetain ? " [RETAIN]" : "";
                    _hoverTooltip.Content = $"{displayName} : {value.Type.ToString().ToUpperInvariant()}{retainTag} = {value.FormatDisplay()}";
                    _hoverTooltip.IsOpen = true;
                }
            }
        }
    }

    private string GetIdentifierAtOffset(int offset)
    {
        var doc = CodeEditor.Document;
        if (offset < 0 || offset >= doc.TextLength) return string.Empty;
        int start = offset, end = offset;
        while (start > 0 && (char.IsLetterOrDigit(doc.GetCharAt(start - 1)) || doc.GetCharAt(start - 1) == '_'))
            start--;
        while (end < doc.TextLength && (char.IsLetterOrDigit(doc.GetCharAt(end)) || doc.GetCharAt(end) == '_'))
            end++;
        return end > start ? doc.GetText(start, end - start) : string.Empty;
    }

    private IEnumerable<(string Address, string TagName)> GetCustomTagMappings()
    {
        foreach (var r in DigitalRows)
        {
            if (!string.IsNullOrWhiteSpace(r.InTag)) yield return (r.InAddr, r.InTag.Trim());
            if (!string.IsNullOrWhiteSpace(r.OutTag)) yield return (r.OutAddr, r.OutTag.Trim());
        }
        foreach (var r in AnalogRows)
        {
            if (!string.IsNullOrWhiteSpace(r.IwTag)) yield return (r.IwAddr, r.IwTag.Trim());
            if (!string.IsNullOrWhiteSpace(r.QwTag)) yield return (r.QwAddr, r.QwTag.Trim());
        }
    }

    #endregion

    #region Factory I/O Scene Sync

    private void ImportSceneBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Factory I/O Scene or Tag CSV",
            InitialDirectory = FactoryIoSync.GetDefaultImportDirectory(),
            Filter = "Factory I/O Scene (*.factoryio)|*.factoryio|Factory I/O Tags (*.csv)|*.csv|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
            ApplyFactoryIoFile(dlg.FileName, autoInjectCode: true);
    }

    private void AutoWatchSceneCheck_Changed(object sender, RoutedEventArgs e)
    {
        _sceneWatcher?.Dispose();
        _sceneWatcher = null;

        if (AutoWatchSceneCheck.IsChecked != true) return;

        string dir = FactoryIoSync.GetDefaultScenesDirectory();
        if (!Directory.Exists(dir))
        {
            LogDiag(0, 0, "Factory I/O 'My Scenes' folder not found yet. Save a scene in Factory I/O first.");
            AutoWatchSceneCheck.IsChecked = false;
            return;
        }

        _sceneWatcher = new FileSystemWatcher(dir, "*.factoryio")
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName
        };
        _sceneWatcher.Changed += OnSceneFileSaved;
        _sceneWatcher.Created += OnSceneFileSaved;
        _sceneWatcher.EnableRaisingEvents = true;

        string? latest = FactoryIoSync.GetLatestSceneFile();
        if (latest != null)
            ApplyFactoryIoFile(latest, autoInjectCode: true);

        LogDiag(0, 0, $"Watching '{dir}' — saving in Factory I/O (Ctrl+S) will auto-sync I/O tags.");
    }

    private void OnSceneFileSaved(object sender, FileSystemEventArgs e)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(250);
            ApplyFactoryIoFile(e.FullPath, autoInjectCode: true);
        });
    }

    private void ApplyFactoryIoFile(string filePath, bool autoInjectCode)
    {
        try
        {
            string extension = Path.GetExtension(filePath);
            var points = extension.Equals(".csv", StringComparison.OrdinalIgnoreCase)
                ? FactoryIoSync.ImportFromCsvFile(filePath)
                : FactoryIoSync.ImportFromSceneFile(filePath);
            if (points.Count == 0)
            {
                LogDiag(0, 0, $"No mapped I/O points found in '{Path.GetFileName(filePath)}'.");
                return;
            }

            if (_hardwareProfile.ProfileName.Equals("Factory I/O Full SoftPLC", StringComparison.OrdinalIgnoreCase))
            {
                int requiredAnalogInputs = GetRequiredRegisterCount(points, "%IW");
                int requiredAnalogOutputs = GetRequiredRegisterCount(points, "%QW");
                if (requiredAnalogInputs > _hardwareProfile.AnalogInputCount ||
                    requiredAnalogOutputs > _hardwareProfile.AnalogOutputCount)
                {
                    var expandedProfile = _hardwareProfile.Clone();
                    expandedProfile.ProfileName = "Custom PLC";
                    expandedProfile.AnalogInputCount = Math.Max(expandedProfile.AnalogInputCount, requiredAnalogInputs);
                    expandedProfile.AnalogOutputCount = Math.Max(expandedProfile.AnalogOutputCount, requiredAnalogOutputs);
                    ApplyHardwareProfile(expandedProfile, logChange: true);
                    _isDirty = true;
                    UpdateWindowTitle();
                }
            }

            foreach (var pt in points)
            {
                if (pt.Address.StartsWith("%IX", StringComparison.OrdinalIgnoreCase))
                {
                    var row = DigitalRows.FirstOrDefault(r => r.InAddr.Equals(pt.Address, StringComparison.OrdinalIgnoreCase));
                    if (row != null) row.InTag = pt.TagName;
                }
                else if (pt.Address.StartsWith("%QX", StringComparison.OrdinalIgnoreCase))
                {
                    var row = DigitalRows.FirstOrDefault(r => r.OutAddr.Equals(pt.Address, StringComparison.OrdinalIgnoreCase));
                    if (row != null) row.OutTag = pt.TagName;
                }
                else if (pt.Address.StartsWith("%IW", StringComparison.OrdinalIgnoreCase))
                {
                    var row = AnalogRows.FirstOrDefault(r => r.IwAddr.Equals(pt.Address, StringComparison.OrdinalIgnoreCase));
                    if (row != null)
                    {
                        row.IwTag = pt.TagName;
                        row.IwDataType = pt.DataType;
                    }
                }
                else if (pt.Address.StartsWith("%QW", StringComparison.OrdinalIgnoreCase))
                {
                    var row = AnalogRows.FirstOrDefault(r => r.QwAddr.Equals(pt.Address, StringComparison.OrdinalIgnoreCase));
                    if (row != null)
                    {
                        row.QwTag = pt.TagName;
                        row.QwDataType = pt.DataType;
                    }
                }
            }

            if (autoInjectCode && ImportSceneCodeCheck.IsChecked == true)
            {
                CodeEditor.Text = ImportAtCaretCheck.IsChecked == true
                    ? FactoryIoSync.InsertBindingsAtCursor(CodeEditor.Text, CodeEditor.CaretOffset, points)
                    : FactoryIoSync.SyncBindingsToSource(CodeEditor.Text, points);
            }

            int digitalInputs = points.Count(point => point.Address.StartsWith("%IX", StringComparison.OrdinalIgnoreCase));
            int digitalOutputs = points.Count(point => point.Address.StartsWith("%QX", StringComparison.OrdinalIgnoreCase));
            int analogInputs = points.Count(point => point.Address.StartsWith("%IW", StringComparison.OrdinalIgnoreCase));
            int analogOutputs = points.Count(point => point.Address.StartsWith("%QW", StringComparison.OrdinalIgnoreCase));
            LogDiag(0, 0,
                $"Imported {points.Count} mapped point(s) from '{Path.GetFileName(filePath)}' " +
                $"(DI:{digitalInputs}, DO:{digitalOutputs}, AI:{analogInputs}, AO:{analogOutputs}).");
            _isDirty = true;
            UpdateWindowTitle();
        }
        catch (Exception ex)
        {
            LogDiag(0, 0, $"I/O import error: {ex.Message}");
        }
    }

    private static int GetRequiredRegisterCount(IEnumerable<SyncedIoPoint> points, string addressPrefix)
    {
        int requiredCount = 0;
        foreach (var point in points)
        {
            if (point.Address.StartsWith(addressPrefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(point.Address.Substring(addressPrefix.Length), out int index))
            {
                requiredCount = Math.Max(requiredCount, index + 1);
            }
        }

        return requiredCount;
    }

    private void SyncAllTagsBtn_Click(object sender, RoutedEventArgs e)
    {
        var points = new List<SyncedIoPoint>();
        for (int i = 0; i < _hardwareProfile.DigitalInputCount; i++)
        {
            if (!string.IsNullOrWhiteSpace(DigitalRows[i].InTag))
                points.Add(new SyncedIoPoint(DigitalRows[i].InAddr, DigitalRows[i].InTag.Trim(), "BOOL"));
        }
        for (int i = 0; i < _hardwareProfile.DigitalOutputCount; i++)
        {
            if (!string.IsNullOrWhiteSpace(DigitalRows[i].OutTag))
                points.Add(new SyncedIoPoint(DigitalRows[i].OutAddr, DigitalRows[i].OutTag.Trim(), "BOOL"));
        }
        for (int i = 0; i < _hardwareProfile.AnalogInputCount; i++)
        {
            if (!string.IsNullOrWhiteSpace(AnalogRows[i].IwTag))
                points.Add(new SyncedIoPoint(AnalogRows[i].IwAddr, AnalogRows[i].IwTag.Trim(), AnalogRows[i].IwDataType));
        }
        for (int i = 0; i < _hardwareProfile.AnalogOutputCount; i++)
        {
            if (!string.IsNullOrWhiteSpace(AnalogRows[i].QwTag))
                points.Add(new SyncedIoPoint(AnalogRows[i].QwAddr, AnalogRows[i].QwTag.Trim(), AnalogRows[i].QwDataType));
        }

        CodeEditor.Text = FactoryIoSync.SyncBindingsToSource(CodeEditor.Text, points);
        LogDiag(0, 0, $"Synced {points.Count} I/O tag(s) into VAR declarations.");
    }

    private void AddSingleInTag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DigitalIoRow row } && !string.IsNullOrWhiteSpace(row.InTag))
        {
            CodeEditor.Text = FactoryIoSync.SyncBindingsToSource(CodeEditor.Text, [new SyncedIoPoint(row.InAddr, row.InTag.Trim(), "BOOL")]);
            LogDiag(0, 0, $"Added {row.InTag.Trim()} AT {row.InAddr} to VAR block.");
        }
    }

    private void AddSingleOutTag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DigitalIoRow row } && !string.IsNullOrWhiteSpace(row.OutTag))
        {
            CodeEditor.Text = FactoryIoSync.SyncBindingsToSource(CodeEditor.Text, [new SyncedIoPoint(row.OutAddr, row.OutTag.Trim(), "BOOL")]);
            LogDiag(0, 0, $"Added {row.OutTag.Trim()} AT {row.OutAddr} to VAR block.");
        }
    }

    #endregion

    #region Factory I/O Connection & PLC Execution Loop

    private async void FactoryIoSyncTimer_Tick(object? sender, EventArgs e)
    {
        if (AutoPlcSyncCheck.IsChecked != true || _factoryIoSyncBusy)
            return;

        _factoryIoSyncBusy = true;
        bool wasReady = _factoryIoReady;
        try
        {
            bool wasConnected = _modbus.IsConnected;
            if (!wasConnected)
            {
                if (!int.TryParse(PortBox.Text.Trim(), out int port))
                    throw new InvalidOperationException("Invalid TCP port number.");

                await _modbus.ConnectAsync(HostBox.Text.Trim(), port, timeoutMs: 1000);
                MarkFactoryIoAvailable();
                return;
            }
            else if (!_factoryIoReady)
            {
                MarkFactoryIoAvailable();
                return;
            }
            else if (IsPlcLoopRunning())
            {
                return;
            }

            byte unitId = _hardwareProfile.ModbusUnitId;
            bool useCoils = UseCoilsForInputsCheck.IsChecked == true;
            await Task.Run(() => _modbus.ReadDigitalInputs(unitId, 0, 1, useCoils));
            MarkFactoryIoAvailable();
        }
        catch (Exception ex)
        {
            _modbus.Disconnect();
            _factoryIoReady = false;
            UpdateConnectionVisuals(false);
            if (wasReady)
                HandleFactoryIoUnavailable(ex.Message, wasReady);
            else if (_lastFactoryIoSyncError != ex.Message)
            {
                _lastFactoryIoSyncError = ex.Message;
                LogDiag(0, 0, $"Auto PLC is waiting for Factory I/O: {ex.Message}");
            }
        }
        finally
        {
            _factoryIoSyncBusy = false;
        }
    }

    private void AutoPlcSyncCheck_Changed(object sender, RoutedEventArgs e)
    {
        _factoryIoReady = false;
        _lastFactoryIoSyncError = null;
        if (IsLoaded)
            UpdateConnectionVisuals(_modbus.IsConnected);
    }

    private bool IsPlcLoopRunning() => _plcTask != null && !_plcTask.IsCompleted;

    private async Task<bool> IsFactoryIoConnectedForControlAsync()
    {
        for (int attempt = 0; _factoryIoSyncBusy && attempt < 20; attempt++)
            await Task.Delay(50);

        try
        {
            if (!_modbus.IsConnected)
            {
                if (!int.TryParse(PortBox.Text.Trim(), out int port))
                    return false;
                await _modbus.ConnectAsync(HostBox.Text.Trim(), port, timeoutMs: 1000);
            }

            byte unitId = _hardwareProfile.ModbusUnitId;
            bool useCoils = UseCoilsForInputsCheck.IsChecked == true;
            await Task.Run(() => _modbus.ReadDigitalInputs(unitId, 0, 1, useCoils));
            _factoryIoReady = true;
            UpdateConnectionVisuals(true);
            return true;
        }
        catch (Exception ex)
        {
            _modbus.Disconnect();
            _factoryIoReady = false;
            UpdateConnectionVisuals(false);
            if (_lastFactoryIoSyncError != ex.Message)
            {
                _lastFactoryIoSyncError = ex.Message;
                LogDiag(0, 0, $"Factory I/O is not connected: {ex.Message}");
            }
            return false;
        }
    }

    private async Task ToggleFactoryIoRunModeAsync(string action)
    {
        Process[] processes = Process.GetProcessesByName("Factory IO");
        IntPtr[] windows;
        try
        {
            windows = processes
                .Select(process => process.MainWindowHandle)
                .Where(handle => handle != IntPtr.Zero)
                .Distinct()
                .ToArray();
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }

        if (windows.Length != 1)
        {
            LogDiag(0, 0, windows.Length == 0
                ? $"Could not {action} Factory I/O: its main window was not found."
                : $"Could not {action} Factory I/O: multiple main windows were found.");
            return;
        }

        IntPtr targetWindow = windows[0];
        IntPtr previousWindow = GetForegroundWindow();
        try
        {
            ShowWindow(targetWindow, ShowWindowRestore);
            if (!SetForegroundWindow(targetWindow))
                throw new InvalidOperationException("Windows did not allow Factory I/O to receive focus.");

            await Task.Delay(150);
            if (GetForegroundWindow() != targetWindow)
                throw new InvalidOperationException("Factory I/O did not become the foreground window.");

            keybd_event(VirtualKeyF5, 0, 0, UIntPtr.Zero);
            keybd_event(VirtualKeyF5, 0, KeyboardKeyUp, UIntPtr.Zero);
            LogDiag(0, 0, $"Sent F5 to Factory I/O to {action} its scene.");
        }
        catch (Exception ex)
        {
            LogDiag(0, 0, $"Could not {action} Factory I/O: {ex.Message}");
        }
        finally
        {
            if (previousWindow != IntPtr.Zero && previousWindow != targetWindow)
                SetForegroundWindow(previousWindow);
        }
    }

    private void MarkFactoryIoAvailable()
    {
        _lastFactoryIoSyncError = null;
        UpdateConnectionVisuals(true);
        if (_factoryIoReady)
            return;

        _factoryIoReady = true;
        if (AutoPlcSyncCheck.IsChecked == true && !IsPlcLoopRunning())
        {
            LogDiag(0, 0, "Factory I/O Modbus server is available. Starting the PLC automatically.");
            RunBtn_Click(this, new RoutedEventArgs());
        }
    }

    private void HandleFactoryIoUnavailable(string reason, bool wasReady)
    {
        _factoryIoReady = false;
        UpdateConnectionVisuals(false);
        if (!wasReady || AutoPlcSyncCheck.IsChecked != true)
            return;

        LogDiag(0, 0, $"Factory I/O stopped responding: {reason}");
        if (IsPlcLoopRunning())
        {
            StopPlcLoop();
            LogDiag(0, 0, "PLC stopped automatically; RETAIN values were preserved.");
        }
    }

    private async void ConnectBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_modbus.IsConnected)
        {
            bool wasReady = _factoryIoReady;
            AutoPlcSyncCheck.IsChecked = false;
            _modbus.Disconnect();
            _factoryIoReady = false;
            UpdateConnectionVisuals(false);
            if (wasReady && IsPlcLoopRunning())
            {
                StopPlcLoop();
                LogDiag(0, 0, "PLC stopped after manual Factory I/O disconnect.");
            }
            LogDiag(0, 0, "Disconnected from Factory I/O.");
            return;
        }

        string host = HostBox.Text.Trim();
        if (!int.TryParse(PortBox.Text.Trim(), out int port))
        {
            MessageBox.Show("Invalid TCP port number.", "Connection Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ConnectBtn.IsEnabled = false;
        ConnectBtn.Content = "Connecting...";

        try
        {
            await _modbus.ConnectAsync(host, port, timeoutMs: 2500);
            if (AutoPlcSyncCheck.IsChecked == true)
                MarkFactoryIoAvailable();
            else
                UpdateConnectionVisuals(true);
            LogDiag(0, 0, $"Connected to Factory I/O Modbus TCP Server at {host}:{port} (Unit ID {_hardwareProfile.ModbusUnitId}).");
        }
        catch (Exception ex)
        {
            UpdateConnectionVisuals(false);
            LogDiag(0, 0, $"Connection failed: {ex.Message}");
            MessageBox.Show(
                $"Could not connect to Factory I/O at {host}:{port}.\n\n" +
                "Make sure Factory I/O is open and:\n" +
                "1. Go to File -> Drivers (or press F4)\n" +
                "2. Select 'Modbus TCP/IP Server' from the Driver dropdown\n" +
                "3. Verify Port is 502 and press Play in Factory I/O.\n\n" +
                $"Details: {ex.Message}",
                "Factory I/O Connection", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            ConnectBtn.IsEnabled = true;
        }
    }

    private void UpdateConnectionVisuals(bool connected)
    {
        ConnectionLed.Fill = new SolidColorBrush(connected ? Color.FromRgb(34, 197, 94) : Color.FromRgb(239, 68, 68));
        ConnectBtn.Content = connected ? "Disconnect" : "Connect";
        IoModeBadge.Text = connected
            ? "LIVE FACTORY I/O"
            : AutoPlcSyncCheck.IsChecked == true ? "WAITING FOR FACTORY I/O" : "SIMULATION MODE";
        IoModeBadge.Foreground = new SolidColorBrush(connected ? Color.FromRgb(34, 197, 94) : Color.FromRgb(245, 158, 11));
    }

    private async void RunBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!CompileCurrentSource(out var program) || program == null)
            return;

        if (AutoPlcSyncCheck.IsChecked == true && !_modbus.IsConnected)
        {
            bool factoryIoConnected = await IsFactoryIoConnectedForControlAsync();
            if (!factoryIoConnected)
                await ToggleFactoryIoRunModeAsync("start");
        }

        StopPlcLoop();

        int cycleMs = _hardwareProfile.ScanCycleMs;
        if (int.TryParse(ScanCycleBox.Text.Trim(), out int parsed) && parsed >= 1 && parsed <= 1000)
            cycleMs = parsed;

        bool useCoilsForInputs = UseCoilsForInputsCheck.IsChecked == true;

        lock (_runtimeLock)
        {
            program.RestoreRetainVariables(_retainedSnapshot);
            _activeProgram = program;
            _lastRuntimeError = null;
        }

        _plcCts = new CancellationTokenSource();
        var token = _plcCts.Token;

        _plcTask = Task.Factory.StartNew(
            () => PlcScanWorker(cycleMs, useCoilsForInputs, token),
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        RunBtn.IsEnabled = false;
        StopBtn.IsEnabled = true;
        StatusPlcText.Text = $"PLC: RUNNING ({program.ProgramName} @ {cycleMs}ms | {_hardwareProfile.ProfileName})";
        LogDiag(0, 0, $"Compiled '{program.ProgramName}' ({program.Variables.Count} vars, {program.IoBindings.Count} I/O bindings). PLC started.");
    }

    private void StepBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_plcTask != null && !_plcTask.IsCompleted) return;

        if (_activeProgram == null)
        {
            if (!CompileCurrentSource(out var prog) || prog == null) return;
            lock (_runtimeLock)
            {
                prog.RestoreRetainVariables(_retainedSnapshot);
                _activeProgram = prog;
            }
        }

        ExecuteSingleScanCycle(deltaMs: 10, useCoilsForInputs: UseCoilsForInputsCheck.IsChecked == true);
        RefreshLiveUi();
        LogDiag(0, 0, "Executed single PLC scan cycle (10 ms delta).");
    }

    private async void StopBtn_Click(object sender, RoutedEventArgs e)
    {
        bool stopFactoryIo = AutoPlcSyncCheck.IsChecked == true &&
                             _factoryIoReady &&
                             _modbus.IsConnected;
        StopPlcLoop();
        LogDiag(0, 0, "PLC stopped. Outputs cleared (VAR_RETAIN values preserved).");
        if (stopFactoryIo)
            await ToggleFactoryIoRunModeAsync("stop");
    }

    private void ColdResetBtn_Click(object sender, RoutedEventArgs e)
    {
        lock (_runtimeLock)
        {
            _retainedSnapshot.Clear();
            if (_activeProgram != null)
            {
                foreach (var (k, v) in _activeProgram.Variables.ToList())
                {
                    bool retain = v.IsRetain;
                    _activeProgram.Variables[k] = new StValue(v.Type) { IsRetain = retain };
                }
            }
        }
        RefreshLiveUi();
        LogDiag(0, 0, "Cold Reset executed: all VAR_RETAIN memory and function blocks cleared.");
    }

    private void StopPlcLoop()
    {
        if (_plcCts != null)
        {
            _plcCts.Cancel();
            try { _plcTask?.Wait(300); } catch { }
            _plcCts.Dispose();
            _plcCts = null;
            _plcTask = null;
        }

        lock (_runtimeLock)
        {
            if (_activeProgram != null)
                _retainedSnapshot = new Dictionary<string, StValue>(_activeProgram.Variables, StringComparer.OrdinalIgnoreCase);

            Array.Clear(_io.LogicDigitalOutputs);
            Array.Clear(_io.DigitalOutputs);
            Array.Clear(_io.OutputRegisters);
            _io.UpdatePhysicalFilters(0, 0, 0); // Keeps forced outputs if explicitly forced

            if (_modbus.IsConnected)
            {
                try
                {
                    _modbus.WriteMultipleCoils(_hardwareProfile.ModbusUnitId, 0, _io.DigitalOutputs.AsSpan(0, _hardwareProfile.DigitalOutputCount));
                    if (_hardwareProfile.AnalogOutputCount > 0)
                        _modbus.WriteMultipleRegisters(_hardwareProfile.ModbusUnitId, 0, _io.OutputRegisters.AsSpan(0, _hardwareProfile.AnalogOutputCount));
                }
                catch { }
            }
        }

        RunBtn.IsEnabled = true;
        StopBtn.IsEnabled = false;
        StatusPlcText.Text = "PLC: STOPPED";
    }

    private void PlcScanWorker(int targetCycleMs, bool useCoilsForInputs, CancellationToken token)
    {
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
        var sw = Stopwatch.StartNew();
        long prevTicks = sw.ElapsedTicks;

        while (!token.IsCancellationRequested)
        {
            long cycleStartTicks = sw.ElapsedTicks;
            long deltaMs = Math.Max(1, (cycleStartTicks - prevTicks) * 1000 / Stopwatch.Frequency);
            prevTicks = cycleStartTicks;

            ExecuteSingleScanCycle(deltaMs, useCoilsForInputs);

            double elapsedMs = (sw.ElapsedTicks - cycleStartTicks) * 1000.0 / Stopwatch.Frequency;
            double remainingMs = targetCycleMs - elapsedMs;
            if (remainingMs > 2.0)
                Thread.Sleep((int)(remainingMs - 1.5));

            while (!token.IsCancellationRequested &&
                   ((sw.ElapsedTicks - cycleStartTicks) * 1000.0 / Stopwatch.Frequency) < targetCycleMs)
            {
                Thread.SpinWait(20);
            }
        }
    }

    private void ExecuteSingleScanCycle(long deltaMs, bool useCoilsForInputs)
    {
        var sw = Stopwatch.StartNew();
        byte unitId = _hardwareProfile.ModbusUnitId;

        lock (_runtimeLock)
        {
            if (_activeProgram == null) return;

            // 1. Read inputs from Factory I/O if connected
            if (_modbus.IsConnected)
            {
                try
                {
                    long t0 = sw.ElapsedTicks;
                    var din = _modbus.ReadDigitalInputs(unitId, 0, (ushort)_hardwareProfile.DigitalInputCount, useCoilsForInputs);
                    Array.Copy(din, _io.RawDigitalInputs, din.Length);

                    if (_hardwareProfile.AnalogInputCount > 0)
                    {
                        var ain = _modbus.ReadInputRegisters(unitId, 0, (ushort)_hardwareProfile.AnalogInputCount);
                        Array.Copy(ain, _io.InputRegisters, ain.Length);
                    }
                    _lastModbusMs = (sw.ElapsedTicks - t0) * 1000.0 / Stopwatch.Frequency;
                    _factoryIoReady = true;
                }
                catch (Exception ex)
                {
                    bool wasReady = _factoryIoReady;
                    _modbus.Disconnect();
                    _factoryIoReady = false;
                    _lastRuntimeError = $"Modbus read error: {ex.Message}";
                    Dispatcher.BeginInvoke(() => HandleFactoryIoUnavailable(ex.Message, wasReady));
                }
            }

            // 2. Run Structured Text logic scan + Watchdog check
            try
            {
                long tLogic = sw.ElapsedTicks;
                _activeProgram.ExecuteScan(_io, deltaMs, _hardwareProfile.InputFilterMs, _hardwareProfile.OutputDelayMs);
                _lastLogicMs = (sw.ElapsedTicks - tLogic) * 1000.0 / Stopwatch.Frequency;

                if (_lastLogicMs > _hardwareProfile.WatchdogTimeoutMs)
                {
                    _lastRuntimeError = $"[WATCHDOG FAULT] Scan time ({_lastLogicMs:0.0} ms) exceeded PLC watchdog limit ({_hardwareProfile.WatchdogTimeoutMs} ms). PLC halted.";
                    Dispatcher.BeginInvoke(StopPlcLoop);
                    return;
                }
            }
            catch (StRuntimeException ex)
            {
                _lastRuntimeError = $"Runtime Error (Ln {ex.Line}, Col {ex.Column}): {ex.Message}";
                Dispatcher.BeginInvoke(StopPlcLoop);
                return;
            }

            // 3. Write outputs back to Factory I/O if connected
            if (_modbus.IsConnected)
            {
                try
                {
                    long t0 = sw.ElapsedTicks;
                    _modbus.WriteMultipleCoils(unitId, 0, _io.DigitalOutputs.AsSpan(0, _hardwareProfile.DigitalOutputCount));
                    if (_hardwareProfile.AnalogOutputCount > 0)
                        _modbus.WriteMultipleRegisters(unitId, 0, _io.OutputRegisters.AsSpan(0, _hardwareProfile.AnalogOutputCount));
                    _lastModbusMs += (sw.ElapsedTicks - t0) * 1000.0 / Stopwatch.Frequency;
                }
                catch (Exception ex)
                {
                    bool wasReady = _factoryIoReady;
                    _modbus.Disconnect();
                    _factoryIoReady = false;
                    _lastRuntimeError = $"Modbus write error: {ex.Message}";
                    Dispatcher.BeginInvoke(() => HandleFactoryIoUnavailable(ex.Message, wasReady));
                }
            }
        }
    }

    private bool CompileCurrentSource(out StRuntimeProgram? program)
    {
        _liveCompileTimer.Stop();
        var (compiled, diagnostics) = StCompiler.Compile(CodeEditor.Text, _hardwareProfile);
        UpdateCompileErrorMarkers(diagnostics);
        ShowCompileDiagnostics(diagnostics);

        int errorCount = diagnostics.Count(diagnostic => diagnostic.Severity == CompileDiagnosticSeverity.Error);
        int warningCount = diagnostics.Count(diagnostic => diagnostic.Severity == CompileDiagnosticSeverity.Warning);
        if (errorCount > 0 || compiled == null)
        {
            EditorCheckStatus.Text = $"Compile failed: {errorCount} error(s), {warningCount} warning(s)";
            EditorCheckStatus.Foreground = new SolidColorBrush(Color.FromRgb(252, 165, 165));
            program = null;
            return false;
        }

        EditorCheckStatus.Text = warningCount > 0
            ? $"Compile passed with {warningCount} warning(s)"
            : "Compile passed";
        EditorCheckStatus.Foreground = warningCount > 0
            ? new SolidColorBrush(Color.FromRgb(229, 192, 123))
            : new SolidColorBrush(Color.FromRgb(134, 239, 172));
        program = compiled;
        return true;
    }

    #endregion

    #region UI Updates & I/O Controls

    private void RefreshLiveUi()
    {
        bool variableStatesChanged;
        lock (_runtimeLock)
        {
            variableStatesChanged = _variableStateColorizer.Update(_activeProgram?.Variables);

            for (int i = 0; i < DigitalRows.Count; i++)
            {
                DigitalRows[i].UpdateStates(_io.DigitalInputs[i], _io.DigitalOutputs[i], _io.OutputForceModes[i]);
            }

            for (int i = 0; i < AnalogRows.Count; i++)
            {
                AnalogRows[i].QwValue = _io.OutputRegisters[i].ToString();
                if (_modbus.IsConnected)
                    AnalogRows[i].IwValue = _io.InputRegisters[i].ToString();
            }

            long nowMs = Environment.TickCount64;
            _trendSamples.Add(new TrendSample(nowMs, (short[])_io.InputRegisters.Clone(),
                (short[])_io.OutputRegisters.Clone(), (bool[])_io.DigitalInputs.Clone(),
                (bool[])_io.DigitalOutputs.Clone()));
            _trendSamples.RemoveAll(sample => nowMs - sample.TimestampMs > 30_000);

            if (_activeProgram != null)
            {
                int idx = 0;
                foreach (var (name, val) in _activeProgram.Variables)
                {
                    string typeStr = val.IsRetain
                        ? $"{val.Type.ToString().ToUpperInvariant()} [R]"
                        : val.Type.ToString().ToUpperInvariant();
                    string valStr = val.FormatDisplay();

                    if (idx < WatchRows.Count)
                    {
                        WatchRows[idx].Name = name;
                        WatchRows[idx].Type = typeStr;
                        WatchRows[idx].Value = valStr;
                    }
                    else
                    {
                        WatchRows.Add(new WatchRow { Name = name, Type = typeStr, Value = valStr });
                    }
                    idx++;
                }
                while (WatchRows.Count > idx)
                    WatchRows.RemoveAt(WatchRows.Count - 1);
            }

            if (_lastRuntimeError != null)
            {
                LogDiag(0, 0, _lastRuntimeError);
                _lastRuntimeError = null;
            }
        }

        _activeBranchRenderer.Line = _plcTask != null && !_plcTask.IsCompleted
            ? _activeProgram?.ActiveLine ?? 0
            : 0;
        if (variableStatesChanged)
            CodeEditor.TextArea.TextView.Redraw();
        CodeEditor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        DrawTrend();
        UpdateStatusBar();
    }

    private void DrawTrend()
    {
        if (TrendCanvas == null) return;
        TrendCanvas.Children.Clear();
        double width = TrendCanvas.ActualWidth;
        double height = TrendCanvas.ActualHeight;
        if (width < 2 || height < 2) return;

        int windowSeconds = TrendWindowBox.SelectedItem is ComboBoxItem selected &&
                            int.TryParse(selected.Content?.ToString()?.Split(' ')[0], out int selectedSeconds)
            ? selectedSeconds
            : 20;
        long nowMs = Environment.TickCount64;
        long windowMs = windowSeconds * 1000L;
        var samples = _trendSamples.Where(sample => nowMs - sample.TimestampMs <= windowMs).ToList();
        if (samples.Count < 2) return;

        bool showIw = TrendIwCheck.IsChecked == true;
        bool showQw = TrendQwCheck.IsChecked == true;
        int iwIndex = Math.Clamp(TrendIwIndexBox.SelectedIndex, 0, IoImage.MaxRegisterBuffer - 1);
        int qwIndex = Math.Clamp(TrendQwIndexBox.SelectedIndex, 0, IoImage.MaxRegisterBuffer - 1);
        int ixIndex = Math.Clamp(TrendIxIndexBox.SelectedIndex, 0, IoImage.MaxDigitalBuffer - 1);
        int qxIndex = Math.Clamp(TrendQxIndexBox.SelectedIndex, 0, IoImage.MaxDigitalBuffer - 1);
        double analogMin = double.PositiveInfinity;
        double analogMax = double.NegativeInfinity;
        foreach (var sample in samples)
        {
            if (showIw)
            {
                analogMin = Math.Min(analogMin, sample.InputRegisters[iwIndex]);
                analogMax = Math.Max(analogMax, sample.InputRegisters[iwIndex]);
            }
            if (showQw)
            {
                analogMin = Math.Min(analogMin, sample.OutputRegisters[qwIndex]);
                analogMax = Math.Max(analogMax, sample.OutputRegisters[qwIndex]);
            }
        }
        if (!double.IsFinite(analogMin) || !double.IsFinite(analogMax))
        {
            analogMin = 0;
            analogMax = 1;
        }
        if (Math.Abs(analogMax - analogMin) < double.Epsilon)
        {
            analogMin -= 1;
            analogMax += 1;
        }

        for (int i = 1; i <= 3; i++)
        {
            double y = height * i / 4;
            TrendCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = 0, X2 = width, Y1 = y, Y2 = y,
                Stroke = new SolidColorBrush(Color.FromRgb(55, 62, 72)),
                StrokeThickness = 1
            });
        }

        void AddSeries(Func<TrendSample, double> selector, Color color, bool digital = false)
        {
            var line = new System.Windows.Shapes.Polyline
            {
                Stroke = new SolidColorBrush(color),
                StrokeThickness = 1.6
            };
            foreach (var sample in samples)
            {
                double x = width * (sample.TimestampMs - (nowMs - windowMs)) / windowMs;
                double y;
                if (digital)
                {
                    y = selector(sample) > 0.5 ? height * 0.12 : height * 0.23;
                }
                else
                {
                    double ratio = (selector(sample) - analogMin) / (analogMax - analogMin);
                    y = height * (0.92 - ratio * 0.57);
                }
                line.Points.Add(new Point(x, y));
            }
            TrendCanvas.Children.Add(line);
        }

        if (showIw) AddSeries(sample => sample.InputRegisters[iwIndex], Color.FromRgb(86, 182, 194));
        if (showQw) AddSeries(sample => sample.OutputRegisters[qwIndex], Color.FromRgb(229, 192, 123));
        if (TrendIxCheck.IsChecked == true)
            AddSeries(sample => sample.DigitalInputs[ixIndex] ? 1 : 0, Color.FromRgb(152, 195, 121), digital: true);
        if (TrendQxCheck.IsChecked == true)
            AddSeries(sample => sample.DigitalOutputs[qxIndex] ? 1 : 0, Color.FromRgb(224, 108, 117), digital: true);
    }

    private void ToggleBottomPanel_Click(object sender, RoutedEventArgs e)
    {
        _bottomPanelCollapsed = !_bottomPanelCollapsed;
        BottomPanelRow.Height = _bottomPanelCollapsed ? new GridLength(0) : new GridLength(190);
        ShowBottomPanelBtn.Visibility = _bottomPanelCollapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateStatusBar()
    {
        var loc = CodeEditor.TextArea.Caret.Location;
        string rttStr = _modbus.IsConnected ? $"{_lastModbusMs:0.00} ms" : "Offline";
        StatusPerfText.Text = $"Logic: {_lastLogicMs:0.000} ms | Modbus RTT: {rttStr} | Caret: Ln {loc.Line}, Col {loc.Column}";
    }

    private void ToggleInputBit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is int bitIndex)
        {
            lock (_runtimeLock)
            {
                bool next = !_io.RawDigitalInputs[bitIndex];
                _io.RawDigitalInputs[bitIndex] = next;
                if (_hardwareProfile.InputFilterMs == 0)
                    _io.DigitalInputs[bitIndex] = next;
                DigitalRows[bitIndex].UpdateStates(_io.DigitalInputs[bitIndex], _io.DigitalOutputs[bitIndex], _io.OutputForceModes[bitIndex]);
            }
        }
    }

    private void CycleOutputForce_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is int bitIndex)
        {
            lock (_runtimeLock)
            {
                var nextMode = _io.OutputForceModes[bitIndex] switch
                {
                    OutputForceMode.Auto => OutputForceMode.ForceOn,
                    OutputForceMode.ForceOn => OutputForceMode.ForceOff,
                    _ => OutputForceMode.Auto
                };
                _io.OutputForceModes[bitIndex] = nextMode;
                _io.UpdatePhysicalFilters(0, _hardwareProfile.InputFilterMs, _hardwareProfile.OutputDelayMs);
                DigitalRows[bitIndex].UpdateStates(_io.DigitalInputs[bitIndex], _io.DigitalOutputs[bitIndex], nextMode);
            }
        }
    }

    private void AnalogInput_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && tb.Tag is int regIdx && short.TryParse(tb.Text.Trim(), out short val))
        {
            lock (_runtimeLock)
            {
                _io.InputRegisters[regIdx] = val;
            }
        }
    }

    private void LogDiag(int line, int col, string text)
    {
        DiagnosticsList.Items.Insert(0, new DiagEntry(line, col, $"[{DateTime.Now:HH:mm:ss}] {text}"));
    }

    private void DiagnosticsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DiagnosticsList.SelectedItem is DiagEntry entry && entry.Line > 0)
        {
            CodeEditor.Focus();
            CodeEditor.TextArea.Caret.Location = new TextLocation(entry.Line, Math.Max(1, entry.Column));
            CodeEditor.ScrollToLine(entry.Line);
            if (entry.Severity is { } severity)
            {
                var marker = _compileErrorRenderer.Errors.FirstOrDefault(error =>
                    error.Line == entry.Line && error.Column == entry.Column && error.Severity == severity);
                if (marker != null)
                    CodeEditor.Select(marker.StartOffset, marker.Length);
            }
        }
    }

    private void HelpBtn_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(
            "Quick Setup in Factory I/O:\n\n" +
            "1. Open your scene in Factory I/O and press F4 (or File -> Drivers).\n" +
            "2. Select 'Modbus TCP/IP Server' from the Driver list.\n" +
            "3. Open CONFIGURATION in Factory I/O and set Digital Inputs/Outputs & Analog counts to match your PLC Hardware Config.\n" +
            "4. Press Play in Factory I/O, click 'Connect' in FactoryST Studio, and press F5!\n\n" +
            "Shortcuts:\n" +
            "• Ctrl+S / Ctrl+O / Ctrl+N — Save / Open / New Project\n" +
            "• Ctrl+F / Ctrl+H — Find / Replace\n" +
            "• Ctrl+/ — Comment / Uncomment lines\n" +
            "• Ctrl+Space — IntelliSense",
            "Factory I/O Connection & Shortcuts", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    #endregion
}

/// <summary>
/// Highlights all Find matches directly inside AvalonEdit's text canvas.
/// </summary>
public sealed class SearchHighlightRenderer : IBackgroundRenderer
{
    private static readonly SolidColorBrush HighlightBrush = new(Color.FromArgb(95, 245, 158, 11));
    private static readonly Pen HighlightPen = new(new SolidColorBrush(Color.FromArgb(180, 245, 158, 11)), 1);

    public TextSegmentCollection<TextSegment> Matches { get; } = [];
    public KnownLayer Layer => KnownLayer.Selection;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (Matches.Count == 0 || !textView.VisualLinesValid) return;

        var viewStart = textView.VisualLines.First().FirstDocumentLine.Offset;
        var viewEnd = textView.VisualLines.Last().LastDocumentLine.EndOffset;

        foreach (var seg in Matches.FindOverlappingSegments(viewStart, viewEnd - viewStart))
        {
            var geoBuilder = new BackgroundGeometryBuilder { AlignToWholePixels = true, CornerRadius = 2 };
            geoBuilder.AddSegment(textView, seg);
            var geometry = geoBuilder.CreateGeometry();
            if (geometry != null)
                drawingContext.DrawGeometry(HighlightBrush, HighlightPen, geometry);
        }
    }
}

public sealed class OccurrenceHighlightRenderer : IBackgroundRenderer
{
    private static readonly SolidColorBrush HighlightBrush = new(Color.FromArgb(65, 59, 130, 246));
    private static readonly Pen HighlightPen = new(new SolidColorBrush(Color.FromArgb(110, 147, 197, 253)), 1);

    public TextSegmentCollection<TextSegment> Matches { get; } = [];
    public KnownLayer Layer => KnownLayer.Background;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (Matches.Count == 0 || !textView.VisualLinesValid) return;

        int viewStart = textView.VisualLines.First().FirstDocumentLine.Offset;
        int viewEnd = textView.VisualLines.Last().LastDocumentLine.EndOffset;

        foreach (var segment in Matches.FindOverlappingSegments(viewStart, viewEnd - viewStart))
        {
            var geometryBuilder = new BackgroundGeometryBuilder { AlignToWholePixels = true, CornerRadius = 2 };
            geometryBuilder.AddSegment(textView, segment);
            var geometry = geometryBuilder.CreateGeometry();
            if (geometry != null)
                drawingContext.DrawGeometry(HighlightBrush, HighlightPen, geometry);
        }
    }
}

public sealed class ActiveBranchRenderer : IBackgroundRenderer
{
    private static readonly SolidColorBrush ActiveBrush = new(Color.FromArgb(42, 34, 197, 94));
    private static readonly Pen ActivePen = new(new SolidColorBrush(Color.FromArgb(150, 34, 197, 94)), 1);

    public int Line { get; set; }
    public KnownLayer Layer => KnownLayer.Background;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (Line <= 0 || !textView.VisualLinesValid || Line > textView.Document.LineCount) return;

        var documentLine = textView.Document.GetLineByNumber(Line);
        var segment = new TextSegment { StartOffset = documentLine.Offset, Length = Math.Max(1, documentLine.Length) };
        var geometryBuilder = new BackgroundGeometryBuilder { AlignToWholePixels = true };
        geometryBuilder.AddSegment(textView, segment);
        var geometry = geometryBuilder.CreateGeometry();
        if (geometry != null)
            drawingContext.DrawGeometry(ActiveBrush, ActivePen, geometry);
    }
}

public sealed class VariableStateColorizer : DocumentColorizingTransformer
{
    private static readonly SolidColorBrush ActiveBrush = new(Color.FromRgb(134, 239, 172));
    private static readonly SolidColorBrush InactiveBrush = new(Color.FromRgb(252, 165, 165));
    private Dictionary<string, bool> _values = new(StringComparer.OrdinalIgnoreCase);

    public bool Update(IReadOnlyDictionary<string, StValue>? variables)
    {
        var updated = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (variables != null)
        {
            foreach (var (name, value) in variables)
            {
                if (TryGetActiveState(value, out bool isActive))
                    updated[name] = isActive;
            }
        }

        bool changed = _values.Count != updated.Count ||
            _values.Any(pair => !updated.TryGetValue(pair.Key, out bool value) || value != pair.Value);
        _values = updated;
        return changed;
    }

    private static bool TryGetActiveState(StValue value, out bool isActive)
    {
        if (value.Type == StDataType.Bool)
        {
            isActive = value.BoolVal;
            return true;
        }

        string? outputName = value.Type switch
        {
            StDataType.Ton or StDataType.Tof or StDataType.Tp or
                StDataType.Ctu or StDataType.Ctd or StDataType.RTrig or StDataType.FTrig => "Q",
            StDataType.Rs or StDataType.Sr => "Q1",
            _ => null
        };
        if (outputName != null &&
            value.Members?.TryGetValue(outputName, out var output) == true &&
            output.Type == StDataType.Bool)
        {
            isActive = output.BoolVal;
            return true;
        }

        isActive = false;
        return false;
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        string text = CurrentContext.Document.GetText(line);
        foreach (Match match in Regex.Matches(text, @"\b[A-Za-z_][A-Za-z0-9_]*\b"))
        {
            if (!_values.TryGetValue(match.Value, out bool isActive))
                continue;

            var brush = isActive ? ActiveBrush : InactiveBrush;
            ChangeLinePart(line.Offset + match.Index, line.Offset + match.Index + match.Length,
                element => element.TextRunProperties.SetForegroundBrush(brush));
        }
    }
}

public sealed class CompileErrorRenderer : IBackgroundRenderer
{
    private static readonly Pen ErrorPen = new(new SolidColorBrush(Color.FromRgb(239, 68, 68)), 1.4);
    private static readonly Pen WarningPen = new(new SolidColorBrush(Color.FromRgb(229, 192, 123)), 1.4);

    public List<CompileErrorMarker> Errors { get; } = [];
    public KnownLayer Layer => KnownLayer.Selection;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (Errors.Count == 0 || !textView.VisualLinesValid) return;

        int viewStart = textView.VisualLines.First().FirstDocumentLine.Offset;
        int viewEnd = textView.VisualLines.Last().LastDocumentLine.EndOffset;
        foreach (var error in Errors.Where(error =>
                     error.StartOffset < viewEnd && error.StartOffset + error.Length > viewStart))
        {
            var geometryBuilder = new BackgroundGeometryBuilder { AlignToWholePixels = true };
            geometryBuilder.AddSegment(textView, new TextSegment
            {
                StartOffset = error.StartOffset,
                Length = error.Length
            });
            var textGeometry = geometryBuilder.CreateGeometry();
            if (textGeometry == null) continue;

            Rect bounds = textGeometry.Bounds;
            double left = bounds.Left;
            double right = Math.Max(bounds.Right, left + 4);
            double baseline = bounds.Bottom - 1;
            var squiggle = new StreamGeometry();
            using (var context = squiggle.Open())
            {
                context.BeginFigure(new Point(left, baseline), false, false);
                bool raised = false;
                for (double x = left + 2; x < right; x += 2)
                {
                    context.LineTo(new Point(x, baseline + (raised ? -1.5 : 1.5)), true, false);
                    raised = !raised;
                }
                context.LineTo(new Point(right, baseline + (raised ? -1.5 : 1.5)), true, false);
            }
            squiggle.Freeze();
            drawingContext.DrawGeometry(null,
                error.Severity == CompileDiagnosticSeverity.Warning ? WarningPen : ErrorPen,
                squiggle);
        }
    }
}

public sealed record CompileErrorMarker(
    int StartOffset,
    int Length,
    int Line,
    int Column,
    string Message,
    CompileDiagnosticSeverity Severity);

public sealed record TrendSample(long TimestampMs, short[] InputRegisters, short[] OutputRegisters, bool[] DigitalInputs, bool[] DigitalOutputs);

public sealed record DiagEntry(int Line, int Column, string Display, CompileDiagnosticSeverity? Severity = null)
{
    public override string ToString() => Display;
}

public sealed class DigitalIoRow : INotifyPropertyChanged
{
    private static readonly SolidColorBrush OnBrush = new(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush OffBrush = new(Color.FromRgb(44, 49, 58));
    private static readonly SolidColorBrush AutoForceBrush = new(Color.FromRgb(55, 65, 81));
    private static readonly SolidColorBrush ForceOnBrush = new(Color.FromRgb(217, 119, 6));
    private static readonly SolidColorBrush ForceOffBrush = new(Color.FromRgb(185, 28, 28));

    private SolidColorBrush _inColor = OffBrush;
    private SolidColorBrush _outColor = OffBrush;
    private SolidColorBrush _forceBg = AutoForceBrush;
    private string _forceBadge = "A";
    private string _inTag = "";
    private string _outTag = "";
    private Visibility _rowVisibility = Visibility.Visible;
    private Visibility _inVisibility = Visibility.Visible;
    private Visibility _outVisibility = Visibility.Visible;

    public DigitalIoRow(int bitIndex)
    {
        BitIndex = bitIndex;
        InAddr = $"%IX{bitIndex / 8}.{bitIndex % 8}";
        OutAddr = $"%QX{bitIndex / 8}.{bitIndex % 8}";
    }

    public int BitIndex { get; }
    public string InAddr { get; }
    public string OutAddr { get; }

    public string InTag { get => _inTag; set { _inTag = value; OnPropertyChanged(); } }
    public string OutTag { get => _outTag; set { _outTag = value; OnPropertyChanged(); } }
    public SolidColorBrush InColor { get => _inColor; private set { if (_inColor != value) { _inColor = value; OnPropertyChanged(); } } }
    public SolidColorBrush OutColor { get => _outColor; private set { if (_outColor != value) { _outColor = value; OnPropertyChanged(); } } }
    public SolidColorBrush ForceBg { get => _forceBg; private set { if (_forceBg != value) { _forceBg = value; OnPropertyChanged(); } } }
    public string ForceBadge { get => _forceBadge; private set { if (_forceBadge != value) { _forceBadge = value; OnPropertyChanged(); } } }
    public Visibility RowVisibility { get => _rowVisibility; set { if (_rowVisibility != value) { _rowVisibility = value; OnPropertyChanged(); } } }
    public Visibility InVisibility { get => _inVisibility; set { if (_inVisibility != value) { _inVisibility = value; OnPropertyChanged(); } } }
    public Visibility OutVisibility { get => _outVisibility; set { if (_outVisibility != value) { _outVisibility = value; OnPropertyChanged(); } } }

    public void UpdateStates(bool inState, bool outState, OutputForceMode forceMode)
    {
        InColor = inState ? OnBrush : OffBrush;
        OutColor = outState ? OnBrush : OffBrush;

        switch (forceMode)
        {
            case OutputForceMode.ForceOn:
                ForceBadge = "1";
                ForceBg = ForceOnBrush;
                break;
            case OutputForceMode.ForceOff:
                ForceBadge = "0";
                ForceBg = ForceOffBrush;
                break;
            default:
                ForceBadge = "A";
                ForceBg = AutoForceBrush;
                break;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class AnalogIoRow : INotifyPropertyChanged
{
    private string _iwValue = "0";
    private string _qwValue = "0";
    private string _iwTag = "";
    private string _qwTag = "";
    private string _iwDataType = "INT";
    private string _qwDataType = "INT";
    private Visibility _rowVisibility = Visibility.Visible;
    private Visibility _iwVisibility = Visibility.Visible;
    private Visibility _qwVisibility = Visibility.Visible;

    public AnalogIoRow(int regIndex)
    {
        RegIndex = regIndex;
        IwAddr = $"%IW{regIndex}";
        QwAddr = $"%QW{regIndex}";
    }

    public int RegIndex { get; }
    public string IwAddr { get; }
    public string QwAddr { get; }

    public string IwValue { get => _iwValue; set { if (_iwValue != value) { _iwValue = value; OnPropertyChanged(); } } }
    public string QwValue { get => _qwValue; set { if (_qwValue != value) { _qwValue = value; OnPropertyChanged(); } } }
    public string IwTag { get => _iwTag; set { _iwTag = value; OnPropertyChanged(); } }
    public string QwTag { get => _qwTag; set { _qwTag = value; OnPropertyChanged(); } }
    public string IwDataType { get => _iwDataType; set { _iwDataType = value; OnPropertyChanged(); } }
    public string QwDataType { get => _qwDataType; set { _qwDataType = value; OnPropertyChanged(); } }
    public Visibility RowVisibility { get => _rowVisibility; set { if (_rowVisibility != value) { _rowVisibility = value; OnPropertyChanged(); } } }
    public Visibility IwVisibility { get => _iwVisibility; set { if (_iwVisibility != value) { _iwVisibility = value; OnPropertyChanged(); } } }
    public Visibility QwVisibility { get => _qwVisibility; set { if (_qwVisibility != value) { _qwVisibility = value; OnPropertyChanged(); } } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class WatchRow : INotifyPropertyChanged
{
    private string _name = "";
    private string _type = "";
    private string _value = "";

    public string Name { get => _name; set { if (_name != value) { _name = value; OnPropertyChanged(); } } }
    public string Type { get => _type; set { if (_type != value) { _type = value; OnPropertyChanged(); } } }
    public string Value { get => _value; set { if (_value != value) { _value = value; OnPropertyChanged(); } } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}