using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace FactoryST;

public sealed class StCompletionData(string text, string insertText, string kindBadge, string description, double priority = 1.0) : ICompletionData
{
    public ImageSource? Image => null;
    public string Text { get; } = text;
    public string DescriptionText { get; } = description;
    public double Priority { get; } = priority;

    public object Content
    {
        get
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 1, 6, 1) };
            panel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(45, 55, 72)),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 1, 4, 1),
                Margin = new Thickness(0, 0, 8, 0),
                Child = new TextBlock
                {
                    Text = kindBadge,
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250))
                }
            });
            panel.Children.Add(new TextBlock
            {
                Text = Text,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 13,
                Foreground = Brushes.WhiteSmoke
            });
            return panel;
        }
    }

    public object Description => DescriptionText;

    public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
    {
        textArea.Document.Replace(completionSegment, insertText);
    }
}

public static class StLanguageAssets
{
    private static readonly string[] Keywords =
    [
        "PROGRAM", "END_PROGRAM", "FUNCTION", "END_FUNCTION", "FUNCTION_BLOCK", "END_FUNCTION_BLOCK",
        "VAR", "VAR_INPUT", "VAR_OUTPUT", "VAR_GLOBAL", "VAR_RETAIN", "RETAIN", "END_VAR", "ARRAY", "OF",
        "AT", "IF", "THEN", "ELSIF", "ELSE", "END_IF", "CASE", "OF", "END_CASE",
        "FOR", "TO", "BY", "DO", "END_FOR", "WHILE", "END_WHILE", "REPEAT", "UNTIL", "END_REPEAT",
        "EXIT", "RETURN", "AND", "OR", "XOR", "NOT", "MOD", "TRUE", "FALSE"
    ];

    private static readonly (string Name, string Desc)[] DataTypes =
    [
        ("BOOL", "Boolean digital bit (TRUE / FALSE)"),
        ("INT", "16-bit signed integer (-32768 .. 32767)"),
        ("DINT", "32-bit signed integer"),
        ("UINT", "16-bit unsigned integer (0 .. 65535)"),
        ("WORD", "16-bit bit-string / register"),
        ("REAL", "64-bit floating-point number"),
        ("TIME", "IEC duration literal (e.g. T#5s, T#250ms)")
    ];

    private static readonly (string Name, string Snippet, string Desc)[] FunctionBlocks =
    [
        ("TON", "TON", "On-Delay Timer (IN : BOOL, PT : TIME) -> Q, ET"),
        ("TOF", "TOF", "Off-Delay Timer (IN : BOOL, PT : TIME) -> Q, ET"),
        ("TP", "TP", "Pulse Timer (IN : BOOL, PT : TIME) -> Q, ET"),
        ("CTU", "CTU", "Up Counter (CU : BOOL, R : BOOL, PV : INT) -> Q, CV"),
        ("CTD", "CTD", "Down Counter (CD : BOOL, LD : BOOL, PV : INT) -> Q, CV"),
        ("R_TRIG", "R_TRIG", "Rising Edge Detector (CLK : BOOL) -> Q"),
        ("F_TRIG", "F_TRIG", "Falling Edge Detector (CLK : BOOL) -> Q"),
        ("RS", "RS", "Reset-Dominant Bistable Latch (SET, RESET1) -> Q1"),
        ("SR", "SR", "Set-Dominant Bistable Latch (SET1, RESET) -> Q1"),
        ("PID", "PID", "PID controller (SP, PV, KP, TI, TD, MAN, MAN_VAL) -> OUT")
    ];

    private static readonly (string Name, string Snippet, string Desc)[] BuiltinFunctions =
    [
        ("SCALE", "SCALE(", "SCALE(IN, IN_MIN, IN_MAX, OUT_MIN, OUT_MAX) -> Linear analog scaling (REAL)"),
        ("LIMIT", "LIMIT(", "LIMIT(MN, IN, MX) — Clamps IN between MN and MX"),
        ("SEL", "SEL(", "SEL(G, IN0, IN1) — Selects IN1 if G is TRUE, else IN0"),
        ("MIN", "MIN(", "MIN(IN1, IN2) — Returns the smaller value"),
        ("MAX", "MAX(", "MAX(IN1, IN2) — Returns the larger value"),
        ("ABS", "ABS(", "ABS(IN) — Absolute value"),
        ("SQRT", "SQRT(", "SQRT(IN) — Square root (REAL)"),
        ("SIN", "SIN(", "SIN(RAD) — Sine of angle in radians"),
        ("COS", "COS(", "COS(RAD) — Cosine of angle in radians"),
        ("INT_TO_REAL", "INT_TO_REAL(", "Converts INT/DINT to REAL"),
        ("REAL_TO_INT", "REAL_TO_INT(", "Rounds REAL to integer"),
        ("BOOL_TO_INT", "BOOL_TO_INT(", "Converts BOOL to 1 or 0"),
        ("INT_TO_BOOL", "INT_TO_BOOL(", "Converts non-zero integer to TRUE"),
        ("TIME_TO_DINT", "TIME_TO_DINT(", "Converts TIME to milliseconds (DINT)"),
        ("DINT_TO_TIME", "DINT_TO_TIME(", "Converts milliseconds (DINT) to TIME")
    ];

    public static readonly Dictionary<string, string> Signatures = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TON"] = "TON(IN := <BOOL>, PT := <TIME>)   |   Outputs: .Q (BOOL), .ET (TIME)",
        ["TOF"] = "TOF(IN := <BOOL>, PT := <TIME>)   |   Outputs: .Q (BOOL), .ET (TIME)",
        ["TP"] = "TP(IN := <BOOL>, PT := <TIME>)   |   Outputs: .Q (BOOL), .ET (TIME)",
        ["CTU"] = "CTU(CU := <BOOL>, R := <BOOL>, PV := <INT>)   |   Outputs: .Q (BOOL), .CV (INT)",
        ["CTD"] = "CTD(CD := <BOOL>, LD := <BOOL>, PV := <INT>)   |   Outputs: .Q (BOOL), .CV (INT)",
        ["R_TRIG"] = "R_TRIG(CLK := <BOOL>)   |   Outputs: .Q (BOOL)",
        ["F_TRIG"] = "F_TRIG(CLK := <BOOL>)   |   Outputs: .Q (BOOL)",
        ["RS"] = "RS(SET := <BOOL>, RESET1 := <BOOL>)   |   Outputs: .Q1 (BOOL)",
        ["SR"] = "SR(SET1 := <BOOL>, RESET := <BOOL>)   |   Outputs: .Q1 (BOOL)",
        ["PID"] = "PID(SP := <REAL>, PV := <REAL>, KP := <REAL>, TI := <TIME>, TD := <TIME>, MAN := <BOOL>, MAN_VAL := <REAL>)   |   Output: .OUT (REAL)",
        ["SCALE"] = "SCALE(IN, IN_MIN, IN_MAX, OUT_MIN, OUT_MAX) -> Scaled REAL value",
        ["LIMIT"] = "LIMIT(MN, IN, MX) -> Clamped value",
        ["SEL"] = "SEL(G, IN0, IN1) -> IN1 if G is TRUE else IN0",
        ["MIN"] = "MIN(IN1, IN2) -> Minimum of two numbers",
        ["MAX"] = "MAX(IN1, IN2) -> Maximum of two numbers",
        ["ABS"] = "ABS(IN) -> Absolute value"
    };

private static IHighlightingDefinition? _cachedHighlighting;
    private static List<StCompletionData>? _cachedStaticCompletions;

    public static void WarmUpCompletions()
    {
        _cachedStaticCompletions ??= GetGeneralCompletions([], []).ToList();
    }

public static IHighlightingDefinition LoadSyntaxHighlighting()
    {
        if (_cachedHighlighting != null)
            return _cachedHighlighting;

        const string xshd = """
        <?xml version="1.0"?>
        <SyntaxDefinition name="StructuredText" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
          <Color name="Comment" foreground="#5C6370" fontStyle="italic"/>
          <Color name="Keyword" foreground="#C678DD" fontWeight="bold"/>
          <Color name="Type" foreground="#E5C07B" fontWeight="bold"/>
          <Color name="FunctionBlock" foreground="#61AFEF" fontWeight="bold"/>
          <Color name="IoAddress" foreground="#56B6C2" fontWeight="bold"/>
          <Color name="Number" foreground="#D19A66"/>
          <Color name="TimeLiteral" foreground="#98C379"/>
          <Color name="BoolLiteral" foreground="#D19A66" fontWeight="bold"/>

          <RuleSet ignoreCase="true">
            <Span color="Comment" begin="//"/>
            <Span color="Comment" multiline="true" begin="\(\*" end="\*\)"/>

            <Rule color="IoAddress">%(IX|QX|IW|QW)\d+(\.\d+)?</Rule>
            <Rule color="TimeLiteral">\b(TIME|T)#\w+\b</Rule>
            <Rule color="Number">\b\d+(\.\d+)?\b</Rule>

            <Keywords color="BoolLiteral">
              <Word>TRUE</Word>
              <Word>FALSE</Word>
            </Keywords>

            <Keywords color="Keyword">
              <Word>PROGRAM</Word><Word>END_PROGRAM</Word>
              <Word>FUNCTION</Word><Word>END_FUNCTION</Word><Word>FUNCTION_BLOCK</Word><Word>END_FUNCTION_BLOCK</Word>
              <Word>VAR</Word><Word>VAR_INPUT</Word><Word>VAR_OUTPUT</Word><Word>VAR_GLOBAL</Word><Word>VAR_RETAIN</Word><Word>RETAIN</Word><Word>END_VAR</Word>
              <Word>AT</Word><Word>ARRAY</Word><Word>OF</Word>
              <Word>IF</Word><Word>THEN</Word><Word>ELSIF</Word><Word>ELSE</Word><Word>END_IF</Word>
              <Word>CASE</Word><Word>OF</Word><Word>END_CASE</Word>
              <Word>FOR</Word><Word>TO</Word><Word>BY</Word><Word>DO</Word><Word>END_FOR</Word>
              <Word>WHILE</Word><Word>END_WHILE</Word>
              <Word>REPEAT</Word><Word>UNTIL</Word><Word>END_REPEAT</Word>
              <Word>EXIT</Word><Word>RETURN</Word>
              <Word>AND</Word><Word>OR</Word><Word>XOR</Word><Word>NOT</Word><Word>MOD</Word>
            </Keywords>

            <Keywords color="Type">
              <Word>BOOL</Word><Word>INT</Word><Word>DINT</Word><Word>UINT</Word><Word>WORD</Word><Word>REAL</Word><Word>TIME</Word>
            </Keywords>

            <Keywords color="FunctionBlock">
              <Word>TON</Word><Word>TOF</Word><Word>TP</Word>
              <Word>CTU</Word><Word>CTD</Word>
              <Word>R_TRIG</Word><Word>F_TRIG</Word>
              <Word>RS</Word><Word>SR</Word><Word>PID</Word>
              <Word>SCALE</Word><Word>LIMIT</Word><Word>SEL</Word><Word>MIN</Word><Word>MAX</Word><Word>ABS</Word>
              <Word>SQRT</Word><Word>SIN</Word><Word>COS</Word>
              <Word>INT_TO_REAL</Word><Word>REAL_TO_INT</Word><Word>BOOL_TO_INT</Word><Word>INT_TO_BOOL</Word>
              <Word>TIME_TO_DINT</Word><Word>DINT_TO_TIME</Word>
            </Keywords>
          </RuleSet>
        </SyntaxDefinition>
        """;

        using var reader = new XmlTextReader(new StringReader(xshd));
        _cachedHighlighting = HighlightingLoader.Load(reader, HighlightingManager.Instance);
        return _cachedHighlighting;
    }

    public static IEnumerable<StCompletionData> GetMemberCompletions(string fbType) => fbType.ToUpperInvariant() switch
    {
        "TON" or "TOF" or "TP" =>
        [
            new("IN", "IN", "PIN", "BOOL — Timer start/enable input"),
            new("PT", "PT", "PIN", "TIME — Preset delay duration (e.g. T#3s)"),
            new("Q", "Q", "OUT", "BOOL — Timer output state"),
            new("ET", "ET", "OUT", "TIME — Elapsed time")
        ],
        "CTU" =>
        [
            new("CU", "CU", "PIN", "BOOL — Count Up rising-edge input"),
            new("R", "R", "PIN", "BOOL — Reset counter to 0"),
            new("PV", "PV", "PIN", "INT — Preset target value"),
            new("Q", "Q", "OUT", "BOOL — TRUE when CV >= PV"),
            new("CV", "CV", "OUT", "INT — Current counter value")
        ],
        "CTD" =>
        [
            new("CD", "CD", "PIN", "BOOL — Count Down rising-edge input"),
            new("LD", "LD", "PIN", "BOOL — Load PV into CV"),
            new("PV", "PV", "PIN", "INT — Preset starting value"),
            new("Q", "Q", "OUT", "BOOL — TRUE when CV <= 0"),
            new("CV", "CV", "OUT", "INT — Current counter value")
        ],
        "R_TRIG" or "F_TRIG" =>
        [
            new("CLK", "CLK", "PIN", "BOOL — Input signal to monitor for edge"),
            new("Q", "Q", "OUT", "BOOL — Single-scan pulse on edge")
        ],
        "RS" =>
        [
            new("SET", "SET", "PIN", "BOOL — Set input"),
            new("RESET1", "RESET1", "PIN", "BOOL — Dominant reset input"),
            new("Q1", "Q1", "OUT", "BOOL — Bistable output")
        ],
        "SR" =>
        [
            new("SET1", "SET1", "PIN", "BOOL — Dominant set input"),
            new("RESET", "RESET", "PIN", "BOOL — Reset input"),
            new("Q1", "Q1", "OUT", "BOOL — Bistable output")
        ],
        "PID" =>
        [
            new("SP", "SP", "PIN", "REAL — Setpoint"),
            new("PV", "PV", "PIN", "REAL — Process value"),
            new("KP", "KP", "PIN", "REAL — Proportional gain"),
            new("TI", "TI", "PIN", "TIME — Integral time"),
            new("TD", "TD", "PIN", "TIME — Derivative time"),
            new("MAN", "MAN", "PIN", "BOOL — Manual mode enable"),
            new("MAN_VAL", "MAN_VAL", "PIN", "REAL — Manual output value"),
            new("OUT", "OUT", "OUT", "REAL — Controller output")
        ],
        _ => []
    };

    public static IEnumerable<StCompletionData> GetGeneralCompletions(
        IEnumerable<DeclaredSymbol> declaredSymbols,
        IEnumerable<(string Address, string TagName)> customTags)
    {
        var items = new List<StCompletionData>();

        foreach (var sym in declaredSymbols)
        {
            string desc = sym.IoAddress != null
                ? $"{sym.Section} {sym.Name} AT {sym.IoAddress} : {sym.DataType}"
                : $"{sym.Section} {sym.Name} : {sym.DataType}";
            items.Add(new StCompletionData(sym.Name, sym.Name, "VAR", desc, 0.1));
        }

        foreach (var (addr, tagName) in customTags)
        {
            if (!string.IsNullOrWhiteSpace(tagName))
                items.Add(new StCompletionData(tagName, tagName, "TAG", $"Factory I/O Tag '{tagName}' -> {addr}", 0.2));
        }

        foreach (var fb in FunctionBlocks)
            items.Add(new StCompletionData(fb.Name, fb.Snippet, "FB", fb.Desc, 0.5));

        foreach (var fn in BuiltinFunctions)
            items.Add(new StCompletionData(fn.Name, fn.Snippet, "FN", fn.Desc, 0.6));

        foreach (var dt in DataTypes)
            items.Add(new StCompletionData(dt.Name, dt.Name, "TYPE", dt.Desc, 0.7));

        foreach (var kw in Keywords)
            items.Add(new StCompletionData(kw, kw, "KW", $"IEC 61131-3 Keyword '{kw}'", 0.9));

        items.Add(new StCompletionData("IF ... THEN ... END_IF", "IF  THEN\n\t\nEND_IF;", "SNIP", "Conditional IF block", 0.4));
        items.Add(new StCompletionData("CASE ... OF ... END_CASE", "CASE  OF\n\t0:\n\t\t;\nELSE\n\t;\nEND_CASE;", "SNIP", "Multi-branch CASE state machine", 0.4));
        items.Add(new StCompletionData("FOR ... TO ... DO", "FOR i := 0 TO 10 DO\n\t\nEND_FOR;", "SNIP", "Counted FOR loop", 0.4));
        items.Add(new StCompletionData("VAR_RETAIN ... END_VAR", "VAR_RETAIN\n\t\nEND_VAR", "SNIP", "Retentive variables preserved across warm restarts", 0.4));
        items.Add(new StCompletionData("ARRAY[min..max] OF <TYPE>", "ARRAY[0..7] OF BOOL", "SNIP", "One-dimensional array type; edit the bounds and element type", 0.4));

        return items;
    }

    public static IEnumerable<StCompletionData> GetDirectAddressCompletions(
        IEnumerable<(string Address, string TagName)> customTags,
        PlcHardwareProfile hardware)
    {
        var tagLookup = customTags.ToDictionary(t => t.Address, t => t.TagName, StringComparer.OrdinalIgnoreCase);
        var list = new List<StCompletionData>();

        for (int i = 0; i < hardware.DigitalInputCount; i++)
        {
            string ix = $"%IX{i / 8}.{i % 8}";
            tagLookup.TryGetValue(ix, out var ixTag);
            list.Add(new StCompletionData(ix, ix, "IN", string.IsNullOrWhiteSpace(ixTag) ? $"Digital Input {i}" : $"Digital Input {i} ({ixTag})"));
        }

        for (int i = 0; i < hardware.DigitalOutputCount; i++)
        {
            string qx = $"%QX{i / 8}.{i % 8}";
            tagLookup.TryGetValue(qx, out var qxTag);
            list.Add(new StCompletionData(qx, qx, "OUT", string.IsNullOrWhiteSpace(qxTag) ? $"Digital Output {i}" : $"Digital Output {i} ({qxTag})"));
        }

        for (int i = 0; i < hardware.AnalogInputCount; i++)
            list.Add(new StCompletionData($"%IW{i}", $"%IW{i}", "REG", $"Analog Input Register {i}"));

        for (int i = 0; i < hardware.AnalogOutputCount; i++)
            list.Add(new StCompletionData($"%QW{i}", $"%QW{i}", "REG", $"Analog Output Register {i}"));

        return list;
    }
}