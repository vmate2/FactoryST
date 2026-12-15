using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace FactoryST;

public enum OutputForceMode
{
    Auto = 0,
    ForceOn = 1,
    ForceOff = 2
}

public sealed class IoImage
{
    public const int MaxDigitalBuffer = 64;
    public const int MaxRegisterBuffer = 64;

    // Raw physical inputs from Modbus/UI vs filtered PLC process image
    public bool[] RawDigitalInputs { get; } = new bool[MaxDigitalBuffer];
    public bool[] DigitalInputs { get; } = new bool[MaxDigitalBuffer];

    // Logic outputs vs physical outputs (after Force & relay delay)
    public bool[] LogicDigitalOutputs { get; } = new bool[MaxDigitalBuffer];
    public bool[] DigitalOutputs { get; } = new bool[MaxDigitalBuffer];
    public OutputForceMode[] OutputForceModes { get; } = new OutputForceMode[MaxDigitalBuffer];

    public short[] InputRegisters { get; } = new short[MaxRegisterBuffer];
    public short[] OutputRegisters { get; } = new short[MaxRegisterBuffer];

    private readonly long[] _inputPendingMs = new long[MaxDigitalBuffer];
    private readonly long[] _outputPendingMs = new long[MaxDigitalBuffer];

    public void UpdatePhysicalFilters(long deltaMs, int inputFilterMs, int outputDelayMs)
    {
        // 1. Simulate physical optocoupler input debounce filter
        for (int i = 0; i < MaxDigitalBuffer; i++)
        {
            if (inputFilterMs <= 0 || RawDigitalInputs[i] == DigitalInputs[i])
            {
                DigitalInputs[i] = RawDigitalInputs[i];
                _inputPendingMs[i] = 0;
            }
            else
            {
                _inputPendingMs[i] += deltaMs;
                if (_inputPendingMs[i] >= inputFilterMs)
                {
                    DigitalInputs[i] = RawDigitalInputs[i];
                    _inputPendingMs[i] = 0;
                }
            }
        }

        // 2. Apply Force Overrides + Simulate physical relay switching delay
        for (int i = 0; i < MaxDigitalBuffer; i++)
        {
            bool desired = OutputForceModes[i] switch
            {
                OutputForceMode.ForceOn => true,
                OutputForceMode.ForceOff => false,
                _ => LogicDigitalOutputs[i]
            };

            if (outputDelayMs <= 0 || desired == DigitalOutputs[i] || OutputForceModes[i] != OutputForceMode.Auto)
            {
                DigitalOutputs[i] = desired;
                _outputPendingMs[i] = 0;
            }
            else
            {
                _outputPendingMs[i] += deltaMs;
                if (_outputPendingMs[i] >= outputDelayMs)
                {
                    DigitalOutputs[i] = desired;
                    _outputPendingMs[i] = 0;
                }
            }
        }
    }

    public bool GetDigitalInput(int byteIdx, int bitIdx)
    {
        int idx = byteIdx * 8 + bitIdx;
        return (uint)idx < MaxDigitalBuffer && DigitalInputs[idx];
    }

    public void SetRawDigitalInput(int byteIdx, int bitIdx, bool val)
    {
        int idx = byteIdx * 8 + bitIdx;
        if ((uint)idx < MaxDigitalBuffer)
        {
            RawDigitalInputs[idx] = val;
            DigitalInputs[idx] = val;
        }
    }

    public bool GetDigitalOutput(int byteIdx, int bitIdx)
    {
        int idx = byteIdx * 8 + bitIdx;
        return (uint)idx < MaxDigitalBuffer && DigitalOutputs[idx];
    }

    public void SetDigitalOutput(int byteIdx, int bitIdx, bool val)
    {
        int idx = byteIdx * 8 + bitIdx;
        if ((uint)idx < MaxDigitalBuffer)
            LogicDigitalOutputs[idx] = val;
    }

    public short GetInputRegister(int index) =>
        (uint)index < MaxRegisterBuffer ? InputRegisters[index] : (short)0;

    public short GetOutputRegister(int index) =>
        (uint)index < MaxRegisterBuffer ? OutputRegisters[index] : (short)0;

    public void SetOutputRegister(int index, short val)
    {
        if ((uint)index < MaxRegisterBuffer) OutputRegisters[index] = val;
    }
}

public enum CompileDiagnosticSeverity
{
    Error,
    Warning
}

public sealed record CompileDiagnostic(
    int Line,
    int Column,
    int Length,
    CompileDiagnosticSeverity Severity,
    string Message);

public sealed record DeclaredSymbol(string Name, string DataType, string? IoAddress, string Section);

public readonly record struct DirectAddress(string Area, int Index, int Bit)
{
    public int FlatBitIndex => Index * 8 + Bit;
    public override string ToString() =>
        Area is "IX" or "QX" ? $"%{Area}{Index}.{Bit}" : $"%{Area}{Index}";
}

public enum StDataType
{
    Bool, Int, DInt, UInt, Word, Real, Time,
    Ton, Tof, Tp, Ctu, Ctd, RTrig, FTrig, Rs, Sr, Pid, UserDefined, Array
}

public sealed class StValue
{
    public StDataType Type { get; }
    public bool IsRetain { get; set; }
    public bool BoolVal;
    public long IntVal;
    public double RealVal;
    public Dictionary<string, StValue>? Members;

    public bool PrevClk;
    public bool TimingActive;
    public long AccumulatedMs;
    public double Integral;
    public double PreviousError;
    public string? CustomTypeName;
    public List<StValue>? Elements;
    public int ArrayLowerBound;
    public StDataType ArrayElementType;

    public StValue(StDataType type)
    {
        Type = type;
        InitializeFunctionBlockMembers();
    }

    private void InitializeFunctionBlockMembers()
    {
        switch (Type)
        {
            case StDataType.Ton:
            case StDataType.Tof:
            case StDataType.Tp:
                Members = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["IN"] = new(StDataType.Bool),
                    ["PT"] = new(StDataType.Time),
                    ["Q"] = new(StDataType.Bool),
                    ["ET"] = new(StDataType.Time)
                };
                break;
            case StDataType.Ctu:
                Members = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["CU"] = new(StDataType.Bool),
                    ["R"] = new(StDataType.Bool),
                    ["PV"] = new(StDataType.Int),
                    ["Q"] = new(StDataType.Bool),
                    ["CV"] = new(StDataType.Int)
                };
                break;
            case StDataType.Ctd:
                Members = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["CD"] = new(StDataType.Bool),
                    ["LD"] = new(StDataType.Bool),
                    ["PV"] = new(StDataType.Int),
                    ["Q"] = new(StDataType.Bool),
                    ["CV"] = new(StDataType.Int)
                };
                break;
            case StDataType.RTrig:
            case StDataType.FTrig:
                Members = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["CLK"] = new(StDataType.Bool),
                    ["Q"] = new(StDataType.Bool)
                };
                break;
            case StDataType.Rs:
                Members = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["SET"] = new(StDataType.Bool),
                    ["RESET1"] = new(StDataType.Bool),
                    ["Q1"] = new(StDataType.Bool)
                };
                break;
            case StDataType.Sr:
                Members = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["SET1"] = new(StDataType.Bool),
                    ["RESET"] = new(StDataType.Bool),
                    ["Q1"] = new(StDataType.Bool)
                };
                break;
            case StDataType.Pid:
                Members = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["SP"] = new(StDataType.Real),
                    ["PV"] = new(StDataType.Real),
                    ["KP"] = new(StDataType.Real),
                    ["TI"] = new(StDataType.Time),
                    ["TD"] = new(StDataType.Time),
                    ["MAN"] = new(StDataType.Bool),
                    ["MAN_VAL"] = new(StDataType.Real),
                    ["OUT"] = new(StDataType.Real)
                };
                break;
        }
    }

    public bool AsBool() => Type switch
    {
        StDataType.Bool => BoolVal,
        StDataType.Real => Math.Abs(RealVal) > double.Epsilon,
        _ => IntVal != 0
    };

    public long AsLong() => Type switch
    {
        StDataType.Bool => BoolVal ? 1 : 0,
        StDataType.Real => (long)Math.Round(RealVal),
        _ => IntVal
    };

    public double AsDouble() => Type switch
    {
        StDataType.Bool => BoolVal ? 1.0 : 0.0,
        StDataType.Real => RealVal,
        _ => IntVal
    };

    public void AssignFrom(StValue src)
    {
        switch (Type)
        {
            case StDataType.Bool:
                BoolVal = src.AsBool();
                break;
            case StDataType.Int:
                IntVal = (short)src.AsLong();
                break;
            case StDataType.UInt:
            case StDataType.Word:
                IntVal = (ushort)src.AsLong();
                break;
            case StDataType.DInt:
            case StDataType.Time:
                IntVal = src.AsLong();
                break;
            case StDataType.Real:
                RealVal = src.AsDouble();
                break;
        }
    }

    public void CopyRetainStateFrom(StValue old)
    {
        if (Type != old.Type) return;
        BoolVal = old.BoolVal;
        IntVal = old.IntVal;
        RealVal = old.RealVal;
        PrevClk = old.PrevClk;
        TimingActive = old.TimingActive;
        AccumulatedMs = old.AccumulatedMs;
        Integral = old.Integral;
        PreviousError = old.PreviousError;

        if (Members != null && old.Members != null)
        {
            foreach (var (k, v) in old.Members)
            {
                if (Members.TryGetValue(k, out var target))
                    target.CopyRetainStateFrom(v);
            }
        }
        if (Elements != null && old.Elements != null)
        {
            for (int i = 0; i < Math.Min(Elements.Count, old.Elements.Count); i++)
                Elements[i].CopyRetainStateFrom(old.Elements[i]);
        }
    }

    public StValue CloneDefault()
    {
        var clone = new StValue(Type)
        {
            IsRetain = IsRetain,
            CustomTypeName = CustomTypeName
        };
        if (Members != null)
        {
            clone.Members = new Dictionary<string, StValue>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, member) in Members)
                clone.Members[name] = member.CloneDefault();
        }
        if (Elements != null)
        {
            clone.ArrayLowerBound = ArrayLowerBound;
            clone.ArrayElementType = ArrayElementType;
            clone.Elements = Elements.Select(element => element.CloneDefault()).ToList();
        }
        return clone;
    }

    public StValue CloneInitialized()
    {
        var clone = CloneDefault();
        clone.CopyRetainStateFrom(this);
        return clone;
    }

    public string FormatDisplay() => Type switch
    {
        StDataType.Bool => BoolVal ? "TRUE" : "FALSE",
        StDataType.Real => RealVal.ToString("0.###", CultureInfo.InvariantCulture),
        StDataType.Time => $"T#{IntVal}ms",
        StDataType.Array => $"ARRAY[{ArrayLowerBound}..{ArrayLowerBound + (Elements?.Count ?? 0) - 1}]",
        StDataType.Ton or StDataType.Tof or StDataType.Tp =>
            $"Q={(Members!["Q"].BoolVal ? "TRUE" : "FALSE")}, ET={Members["ET"].IntVal}ms",
        StDataType.Ctu or StDataType.Ctd =>
            $"Q={(Members!["Q"].BoolVal ? "TRUE" : "FALSE")}, CV={Members["CV"].IntVal}",
        StDataType.RTrig or StDataType.FTrig =>
            $"Q={(Members!["Q"].BoolVal ? "TRUE" : "FALSE")}",
        StDataType.Rs or StDataType.Sr =>
            $"Q1={(Members!["Q1"].BoolVal ? "TRUE" : "FALSE")}",
        StDataType.Pid =>
            $"OUT={Members!["OUT"].RealVal.ToString("0.###", CultureInfo.InvariantCulture)}",
        _ => IntVal.ToString(CultureInfo.InvariantCulture)
    };
}

public sealed class StRuntimeProgram
{
    public string ProgramName { get; init; } = "Main";
    public Dictionary<string, StValue> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(string VarName, DirectAddress Address)> IoBindings { get; } = [];
    public List<StStmt> Statements { get; } = [];
    public Dictionary<string, StRoutineDefinition> FunctionBlocks { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, StRoutineDefinition> Functions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int ActiveLine { get; private set; }

    public void RestoreRetainVariables(Dictionary<string, StValue> previousVars)
    {
        foreach (var (name, val) in Variables)
        {
            if (val.IsRetain && previousVars.TryGetValue(name, out var prev) && prev.IsRetain)
            {
                val.CopyRetainStateFrom(prev);
            }
        }
    }

    public void ExecuteScan(IoImage io, long deltaMs, int inputFilterMs = 0, int outputDelayMs = 0)
    {
        // 1. Update input debounce filters & output relay delays/forces
        io.UpdatePhysicalFilters(deltaMs, inputFilterMs, outputDelayMs);

        // 2. Sync mapped inputs (%IX / %IW) into bound variables
        foreach (var (varName, addr) in IoBindings)
        {
            if (!Variables.TryGetValue(varName, out var v)) continue;
            if (addr.Area == "IX")
                v.BoolVal = io.GetDigitalInput(addr.Index, addr.Bit);
            else if (addr.Area == "IW")
            {
                short registerValue = io.GetInputRegister(addr.Index);
                if (v.Type == StDataType.Real)
                    v.RealVal = registerValue;
                else
                    v.IntVal = registerValue;
            }
        }

        // 3. Execute AST statements
        var ctx = new ExecContext(this, io, deltaMs);
        ActiveLine = 0;
        foreach (var stmt in Statements)
        {
            stmt.Execute(ctx);
            if (ctx.ActiveLine > 0) ActiveLine = ctx.ActiveLine;
            if (ctx.ReturnRequested) break;
        }

        // 4. Sync bound variables back to logic outputs (%QX / %QW)
        foreach (var (varName, addr) in IoBindings)
        {
            if (!Variables.TryGetValue(varName, out var v)) continue;
            if (addr.Area == "QX")
                io.SetDigitalOutput(addr.Index, addr.Bit, v.AsBool());
            else if (addr.Area == "QW")
            {
                short registerValue = v.Type == StDataType.Real
                    ? (short)Math.Clamp((long)Math.Round(v.AsDouble()), short.MinValue, short.MaxValue)
                    : (short)v.AsLong();
                io.SetOutputRegister(addr.Index, registerValue);
            }
        }

        // 5. Immediately apply zero-delay / forced outputs so Modbus write sees fresh states
        io.UpdatePhysicalFilters(0, inputFilterMs, outputDelayMs);
    }
}

public sealed class StRoutineDefinition(string name, bool isFunction, StDataType? returnType)
{
    public string Name { get; } = name;
    public bool IsFunction { get; } = isFunction;
    public StDataType? ReturnType { get; } = returnType;
    public Dictionary<string, StValue> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Inputs { get; } = [];
    public List<StStmt> Statements { get; } = [];
}

public sealed class ExecContext(StRuntimeProgram program, IoImage io, long deltaMs)
{
    public StRuntimeProgram Program { get; } = program;
    public IoImage Io { get; } = io;
    public long DeltaMs { get; } = deltaMs;
    public bool ExitRequested { get; set; }
    public bool ReturnRequested { get; set; }
    public int ActiveLine { get; set; }
    public Dictionary<string, StValue>? Locals { get; init; }

    public bool TryGetVariable(string name, out StValue value) =>
        (Locals != null && Locals.TryGetValue(name, out value!)) ||
        Program.Variables.TryGetValue(name, out value!);
}

#region AST Nodes

public abstract class StExpr
{
    public abstract StValue Evaluate(ExecContext ctx);

    public virtual StDataType? InferType(IReadOnlyDictionary<string, StValue> variables) => null;
}

public sealed class LiteralExpr(StValue value) : StExpr
{
    public StValue Value => value;
    public override StDataType? InferType(IReadOnlyDictionary<string, StValue> variables) => value.Type;
    public override StValue Evaluate(ExecContext ctx) => value;
}

public sealed class DirectAddressExpr(DirectAddress addr) : StExpr
{
    public override StDataType? InferType(IReadOnlyDictionary<string, StValue> variables) =>
        addr.Area is "IX" or "QX" ? StDataType.Bool : StDataType.Int;

    public override StValue Evaluate(ExecContext ctx)
    {
        if (addr.Area is "IX" or "QX")
        {
            return new StValue(StDataType.Bool)
            {
                BoolVal = addr.Area == "IX"
                    ? ctx.Io.GetDigitalInput(addr.Index, addr.Bit)
                    : ctx.Io.GetDigitalOutput(addr.Index, addr.Bit)
            };
        }

        return new StValue(StDataType.Int)
        {
            IntVal = addr.Area == "IW"
                ? ctx.Io.GetInputRegister(addr.Index)
                : ctx.Io.GetOutputRegister(addr.Index)
        };
    }
}

public sealed class VarAccessExpr(string name, string? member, StExpr? indexExpr, int line, int col) : StExpr
{
    public override StDataType? InferType(IReadOnlyDictionary<string, StValue> variables)
    {
        if (!variables.TryGetValue(name, out var value))
            return null;
        if (member != null)
            return value.Members != null && value.Members.TryGetValue(member, out var memberValue)
                ? memberValue.Type
                : null;
        return indexExpr != null && value.Type == StDataType.Array ? value.ArrayElementType : value.Type;
    }

    public override StValue Evaluate(ExecContext ctx)
    {
        if (!ctx.TryGetVariable(name, out var v))
            throw new StRuntimeException(line, col, $"Undefined variable '{name}'.");

        if (indexExpr != null)
        {
            if (v.Elements == null)
                throw new StRuntimeException(line, col, $"'{name}' is not an ARRAY.");
            long elementIndex = indexExpr.Evaluate(ctx).AsLong() - v.ArrayLowerBound;
            if (elementIndex < 0 || elementIndex >= v.Elements.Count)
                throw new StRuntimeException(line, col, $"Array index for '{name}' is outside its declared bounds.");
            return v.Elements[(int)elementIndex];
        }

        if (member == null) return v;

        if (v.Members == null || !v.Members.TryGetValue(member, out var m))
            throw new StRuntimeException(line, col, $"'{name}' has no member '{member}'.");

        return m;
    }
}

public sealed class UnaryExpr(string op, StExpr operand) : StExpr
{
    public string Operator => op;
    public StExpr Operand => operand;

    public override StDataType? InferType(IReadOnlyDictionary<string, StValue> variables) =>
        op == "NOT" ? StDataType.Bool : operand.InferType(variables);

    public override StValue Evaluate(ExecContext ctx)
    {
        var v = operand.Evaluate(ctx);
        if (op == "NOT")
            return new StValue(StDataType.Bool) { BoolVal = !v.AsBool() };
        if (op == "-")
        {
            if (v.Type == StDataType.Real)
                return new StValue(StDataType.Real) { RealVal = -v.AsDouble() };
            return new StValue(StDataType.DInt) { IntVal = -v.AsLong() };
        }
        return v;
    }
}

public sealed class BinaryExpr(string op, StExpr left, StExpr right) : StExpr
{
    public override StDataType? InferType(IReadOnlyDictionary<string, StValue> variables)
    {
        if (op is "AND" or "OR" or "XOR" or "=" or "<>" or "<" or "<=" or ">" or ">=")
            return StDataType.Bool;

        var leftType = left.InferType(variables);
        var rightType = right.InferType(variables);
        if (leftType == StDataType.Real || rightType == StDataType.Real)
            return StDataType.Real;
        if (leftType == StDataType.Time || rightType == StDataType.Time)
            return StDataType.Time;
        return leftType.HasValue && rightType.HasValue ? StDataType.DInt : null;
    }

    public override StValue Evaluate(ExecContext ctx)
    {
        var l = left.Evaluate(ctx);
        var r = right.Evaluate(ctx);

        switch (op)
        {
            case "AND": return new StValue(StDataType.Bool) { BoolVal = l.AsBool() && r.AsBool() };
            case "OR":  return new StValue(StDataType.Bool) { BoolVal = l.AsBool() || r.AsBool() };
            case "XOR": return new StValue(StDataType.Bool) { BoolVal = l.AsBool() ^ r.AsBool() };
            case "=":   return new StValue(StDataType.Bool) { BoolVal = Compare(l, r) == 0 };
            case "<>":  return new StValue(StDataType.Bool) { BoolVal = Compare(l, r) != 0 };
            case "<":   return new StValue(StDataType.Bool) { BoolVal = Compare(l, r) < 0 };
            case "<=":  return new StValue(StDataType.Bool) { BoolVal = Compare(l, r) <= 0 };
            case ">":   return new StValue(StDataType.Bool) { BoolVal = Compare(l, r) > 0 };
            case ">=":  return new StValue(StDataType.Bool) { BoolVal = Compare(l, r) >= 0 };
        }

        bool isReal = l.Type == StDataType.Real || r.Type == StDataType.Real;
        bool isTime = l.Type == StDataType.Time || r.Type == StDataType.Time;

        if (isReal)
        {
            double a = l.AsDouble(), b = r.AsDouble();
            double res = op switch
            {
                "+" => a + b,
                "-" => a - b,
                "*" => a * b,
                "/" => Math.Abs(b) < double.Epsilon ? 0.0 : a / b,
                "MOD" => Math.Abs(b) < double.Epsilon ? 0.0 : a % b,
                _ => 0.0
            };
            return new StValue(StDataType.Real) { RealVal = res };
        }
        else
        {
            long a = l.AsLong(), b = r.AsLong();
            long res = op switch
            {
                "+" => a + b,
                "-" => a - b,
                "*" => a * b,
                "/" => b == 0 ? 0 : a / b,
                "MOD" => b == 0 ? 0 : a % b,
                _ => 0
            };
            return new StValue(isTime ? StDataType.Time : StDataType.DInt) { IntVal = res };
        }
    }

    private static int Compare(StValue l, StValue r)
    {
        if (l.Type == StDataType.Bool && r.Type == StDataType.Bool)
            return l.BoolVal.CompareTo(r.BoolVal);
        if (l.Type == StDataType.Real || r.Type == StDataType.Real)
            return l.AsDouble().CompareTo(r.AsDouble());
        return l.AsLong().CompareTo(r.AsLong());
    }
}

public sealed class FuncCallExpr(string funcName, List<StExpr> args, int line, int col) : StExpr
{
    public override StDataType? InferType(IReadOnlyDictionary<string, StValue> variables) =>
        funcName.ToUpperInvariant() switch
        {
            "SQRT" or "SIN" or "COS" or "SCALE" or "INT_TO_REAL" or "DINT_TO_REAL" => StDataType.Real,
            "REAL_TO_INT" => StDataType.Int,
            "REAL_TO_DINT" or "TIME_TO_DINT" => StDataType.DInt,
            "BOOL_TO_INT" => StDataType.Int,
            "INT_TO_BOOL" => StDataType.Bool,
            "DINT_TO_TIME" => StDataType.Time,
            "ABS" when args.Count > 0 => args[0].InferType(variables),
            "MIN" or "MAX" or "LIMIT" when args.Any(argument => argument.InferType(variables) == StDataType.Real) => StDataType.Real,
            "MIN" or "MAX" or "LIMIT" => StDataType.DInt,
            "SEL" when args.Count > 2 => args[2].InferType(variables),
            _ => null
        };

    public override StValue Evaluate(ExecContext ctx)
    {
        string fn = funcName.ToUpperInvariant();
        var vals = args.Select(a => a.Evaluate(ctx)).ToList();

        if (ctx.Program.Functions.TryGetValue(fn, out var function))
        {
            if (vals.Count != function.Inputs.Count)
                throw new StRuntimeException(line, col,
                    $"Function '{funcName}' expects {function.Inputs.Count} argument(s), received {vals.Count}.");

            var locals = function.Variables.ToDictionary(pair => pair.Key, pair => pair.Value.CloneInitialized(),
                StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < vals.Count; i++)
                locals[function.Inputs[i]].AssignFrom(vals[i]);

            var functionContext = new ExecContext(ctx.Program, ctx.Io, ctx.DeltaMs) { Locals = locals };
            foreach (var statement in function.Statements)
            {
                statement.Execute(functionContext);
                if (functionContext.ReturnRequested) break;
            }
            if (!locals.TryGetValue(function.Name, out var returnValue))
                throw new StRuntimeException(line, col, $"Function '{funcName}' has no return variable.");
            return returnValue;
        }

        return fn switch
        {
            "ABS" when vals.Count >= 1 => vals[0].Type == StDataType.Real
                ? new StValue(StDataType.Real) { RealVal = Math.Abs(vals[0].AsDouble()) }
                : new StValue(StDataType.DInt) { IntVal = Math.Abs(vals[0].AsLong()) },
            "SQRT" when vals.Count >= 1 =>
                new StValue(StDataType.Real) { RealVal = Math.Sqrt(Math.Max(0, vals[0].AsDouble())) },
            "SIN" when vals.Count >= 1 =>
                new StValue(StDataType.Real) { RealVal = Math.Sin(vals[0].AsDouble()) },
            "COS" when vals.Count >= 1 =>
                new StValue(StDataType.Real) { RealVal = Math.Cos(vals[0].AsDouble()) },
            "MIN" when vals.Count >= 2 => vals[0].Type == StDataType.Real || vals[1].Type == StDataType.Real
                ? new StValue(StDataType.Real) { RealVal = Math.Min(vals[0].AsDouble(), vals[1].AsDouble()) }
                : new StValue(StDataType.DInt) { IntVal = Math.Min(vals[0].AsLong(), vals[1].AsLong()) },
            "MAX" when vals.Count >= 2 => vals[0].Type == StDataType.Real || vals[1].Type == StDataType.Real
                ? new StValue(StDataType.Real) { RealVal = Math.Max(vals[0].AsDouble(), vals[1].AsDouble()) }
                : new StValue(StDataType.DInt) { IntVal = Math.Max(vals[0].AsLong(), vals[1].AsLong()) },
            "LIMIT" when vals.Count >= 3 => vals[1].Type == StDataType.Real
                ? new StValue(StDataType.Real) { RealVal = Math.Clamp(vals[1].AsDouble(), vals[0].AsDouble(), vals[2].AsDouble()) }
                : new StValue(StDataType.DInt) { IntVal = Math.Clamp(vals[1].AsLong(), vals[0].AsLong(), vals[2].AsLong()) },
            "SCALE" when vals.Count >= 5 => ScaleValue(vals[0].AsDouble(), vals[1].AsDouble(), vals[2].AsDouble(), vals[3].AsDouble(), vals[4].AsDouble()),
            "SEL" when vals.Count >= 3 => vals[0].AsBool() ? vals[2] : vals[1],
            "INT_TO_REAL" or "DINT_TO_REAL" when vals.Count >= 1 =>
                new StValue(StDataType.Real) { RealVal = vals[0].AsDouble() },
            "REAL_TO_INT" or "REAL_TO_DINT" when vals.Count >= 1 =>
                new StValue(StDataType.DInt) { IntVal = (long)Math.Round(vals[0].AsDouble()) },
            "BOOL_TO_INT" when vals.Count >= 1 =>
                new StValue(StDataType.Int) { IntVal = vals[0].AsBool() ? 1 : 0 },
            "INT_TO_BOOL" when vals.Count >= 1 =>
                new StValue(StDataType.Bool) { BoolVal = vals[0].AsLong() != 0 },
            "TIME_TO_DINT" when vals.Count >= 1 =>
                new StValue(StDataType.DInt) { IntVal = vals[0].AsLong() },
            "DINT_TO_TIME" when vals.Count >= 1 =>
                new StValue(StDataType.Time) { IntVal = vals[0].AsLong() },
            _ => throw new StRuntimeException(line, col, $"Unknown function or invalid argument count for '{funcName}'.")
        };
    }

    private static StValue ScaleValue(double input, double inMin, double inMax, double outMin, double outMax)
    {
        double span = inMax - inMin;
        double ratio = Math.Abs(span) < double.Epsilon ? 0.0 : (input - inMin) / span;
        return new StValue(StDataType.Real) { RealVal = outMin + ratio * (outMax - outMin) };
    }
}

public abstract class StStmt
{
    public abstract void Execute(ExecContext ctx);
}

public sealed class AssignStmt(string? varName, string? member, StExpr? indexExpr, DirectAddress? directAddr, StExpr expr, int line, int col) : StStmt
{
    public override void Execute(ExecContext ctx)
    {
        var val = expr.Evaluate(ctx);

        if (directAddr is { } addr)
        {
            if (addr.Area == "QX")
                ctx.Io.SetDigitalOutput(addr.Index, addr.Bit, val.AsBool());
            else if (addr.Area == "QW")
                ctx.Io.SetOutputRegister(addr.Index, (short)val.AsLong());
            else if (addr.Area == "IX")
                ctx.Io.SetRawDigitalInput(addr.Index, addr.Bit, val.AsBool());
            return;
        }

        if (varName == null || !ctx.TryGetVariable(varName, out var target))
            throw new StRuntimeException(line, col, $"Undefined variable '{varName}'.");

        if (member != null)
        {
            if (target.Members == null || !target.Members.TryGetValue(member, out var m))
                throw new StRuntimeException(line, col, $"'{varName}' has no member '{member}'.");
            m.AssignFrom(val);
        }
        else if (indexExpr != null)
        {
            if (target.Elements == null)
                throw new StRuntimeException(line, col, $"'{varName}' is not an ARRAY.");
            long elementIndex = indexExpr.Evaluate(ctx).AsLong() - target.ArrayLowerBound;
            if (elementIndex < 0 || elementIndex >= target.Elements.Count)
                throw new StRuntimeException(line, col, $"Array index for '{varName}' is outside its declared bounds.");
            target.Elements[(int)elementIndex].AssignFrom(val);
        }
        else
        {
            target.AssignFrom(val);
        }
    }
}

public sealed class FbCallStmt(string instanceName, List<(string? Param, StExpr Value)> args, int line, int col) : StStmt
{
    public override void Execute(ExecContext ctx)
    {
        if (!ctx.TryGetVariable(instanceName, out var fb) || fb.Members == null)
            throw new StRuntimeException(line, col, $"'{instanceName}' is not a valid Function Block instance.");

        List<string> memberKeys = fb.Type == StDataType.UserDefined && fb.CustomTypeName != null &&
                                  ctx.Program.FunctionBlocks.TryGetValue(fb.CustomTypeName, out var userBlock)
            ? userBlock.Inputs
            : fb.Members.Keys.ToList();
        for (int i = 0; i < args.Count; i++)
        {
            var (paramName, expr) = args[i];
            var evaluated = expr.Evaluate(ctx);

            if (!string.IsNullOrEmpty(paramName))
            {
                if (!fb.Members.TryGetValue(paramName, out var targetPin))
                    throw new StRuntimeException(line, col, $"Function block '{instanceName}' has no input '{paramName}'.");
                targetPin.AssignFrom(evaluated);
            }
            else if (i < memberKeys.Count)
            {
                fb.Members[memberKeys[i]].AssignFrom(evaluated);
            }
        }

        if (fb.Type == StDataType.UserDefined)
        {
            if (fb.CustomTypeName == null || !ctx.Program.FunctionBlocks.TryGetValue(fb.CustomTypeName, out var definition))
                throw new StRuntimeException(line, col, $"Function block type '{fb.CustomTypeName}' is not defined.");

            var blockContext = new ExecContext(ctx.Program, ctx.Io, ctx.DeltaMs) { Locals = fb.Members };
            foreach (var statement in definition.Statements)
            {
                statement.Execute(blockContext);
                if (blockContext.ReturnRequested) break;
            }
            return;
        }

        switch (fb.Type)
        {
            case StDataType.Ton:
            {
                bool input = fb.Members["IN"].AsBool();
                long pt = Math.Max(0, fb.Members["PT"].AsLong());
                if (!input)
                {
                    fb.AccumulatedMs = 0;
                    fb.Members["ET"].IntVal = 0;
                    fb.Members["Q"].BoolVal = false;
                }
                else
                {
                    fb.AccumulatedMs = Math.Min(pt, fb.AccumulatedMs + ctx.DeltaMs);
                    fb.Members["ET"].IntVal = fb.AccumulatedMs;
                    fb.Members["Q"].BoolVal = fb.AccumulatedMs >= pt;
                }
                break;
            }
            case StDataType.Tof:
            {
                bool input = fb.Members["IN"].AsBool();
                long pt = Math.Max(0, fb.Members["PT"].AsLong());
                if (input)
                {
                    fb.AccumulatedMs = 0;
                    fb.Members["ET"].IntVal = 0;
                    fb.Members["Q"].BoolVal = true;
                }
                else if (fb.Members["Q"].BoolVal)
                {
                    fb.AccumulatedMs = Math.Min(pt, fb.AccumulatedMs + ctx.DeltaMs);
                    fb.Members["ET"].IntVal = fb.AccumulatedMs;
                    if (fb.AccumulatedMs >= pt)
                        fb.Members["Q"].BoolVal = false;
                }
                break;
            }
            case StDataType.Tp:
            {
                bool input = fb.Members["IN"].AsBool();
                long pt = Math.Max(0, fb.Members["PT"].AsLong());
                if (input && !fb.PrevClk && !fb.TimingActive)
                {
                    fb.TimingActive = true;
                    fb.AccumulatedMs = 0;
                }
                if (fb.TimingActive)
                {
                    fb.AccumulatedMs += ctx.DeltaMs;
                    if (fb.AccumulatedMs >= pt)
                    {
                        fb.TimingActive = false;
                        fb.Members["Q"].BoolVal = false;
                        fb.Members["ET"].IntVal = input ? pt : 0;
                    }
                    else
                    {
                        fb.Members["Q"].BoolVal = true;
                        fb.Members["ET"].IntVal = fb.AccumulatedMs;
                    }
                }
                else if (!input)
                {
                    fb.Members["ET"].IntVal = 0;
                }
                fb.PrevClk = input;
                break;
            }
            case StDataType.Ctu:
            {
                bool cu = fb.Members["CU"].AsBool();
                bool reset = fb.Members["R"].AsBool();
                long pv = fb.Members["PV"].AsLong();
                if (reset)
                    fb.Members["CV"].IntVal = 0;
                else if (cu && !fb.PrevClk)
                    fb.Members["CV"].IntVal++;
                fb.Members["Q"].BoolVal = fb.Members["CV"].IntVal >= pv;
                fb.PrevClk = cu;
                break;
            }
            case StDataType.Ctd:
            {
                bool cd = fb.Members["CD"].AsBool();
                bool load = fb.Members["LD"].AsBool();
                long pv = fb.Members["PV"].AsLong();
                if (load)
                    fb.Members["CV"].IntVal = pv;
                else if (cd && !fb.PrevClk)
                    fb.Members["CV"].IntVal--;
                fb.Members["Q"].BoolVal = fb.Members["CV"].IntVal <= 0;
                fb.PrevClk = cd;
                break;
            }
            case StDataType.RTrig:
            {
                bool clk = fb.Members["CLK"].AsBool();
                fb.Members["Q"].BoolVal = clk && !fb.PrevClk;
                fb.PrevClk = clk;
                break;
            }
            case StDataType.FTrig:
            {
                bool clk = fb.Members["CLK"].AsBool();
                fb.Members["Q"].BoolVal = !clk && fb.PrevClk;
                fb.PrevClk = clk;
                break;
            }
            case StDataType.Rs:
            {
                bool set = fb.Members["SET"].AsBool();
                bool reset1 = fb.Members["RESET1"].AsBool();
                if (reset1) fb.Members["Q1"].BoolVal = false;
                else if (set) fb.Members["Q1"].BoolVal = true;
                break;
            }
            case StDataType.Sr:
            {
                bool set1 = fb.Members["SET1"].AsBool();
                bool reset = fb.Members["RESET"].AsBool();
                if (set1) fb.Members["Q1"].BoolVal = true;
                else if (reset) fb.Members["Q1"].BoolVal = false;
                break;
            }
            case StDataType.Pid:
            {
                double sp = fb.Members["SP"].AsDouble();
                double pv = fb.Members["PV"].AsDouble();
                double kp = fb.Members["KP"].AsDouble();
                double error = sp - pv;
                double dtSeconds = Math.Max(0, ctx.DeltaMs) / 1000.0;
                double tiSeconds = fb.Members["TI"].AsLong() / 1000.0;
                double tdSeconds = fb.Members["TD"].AsLong() / 1000.0;

                if (fb.Members["MAN"].AsBool())
                {
                    fb.Members["OUT"].RealVal = fb.Members["MAN_VAL"].AsDouble();
                    fb.Integral = fb.Members["MAN_VAL"].AsDouble() - kp * error;
                }
                else
                {
                    if (tiSeconds > 0)
                        fb.Integral += kp * error * dtSeconds / tiSeconds;

                    double derivative = dtSeconds > 0 && tdSeconds > 0
                        ? kp * tdSeconds * (error - fb.PreviousError) / dtSeconds
                        : 0;
                    fb.Members["OUT"].RealVal = kp * error + fb.Integral + derivative;
                }

                fb.PreviousError = error;
                break;
            }
        }
    }
}

public sealed class IfStmt(
    List<(StExpr Condition, List<StStmt> Body, int Line)> branches,
    List<StStmt>? elseBody,
    int elseLine) : StStmt
{
    public override void Execute(ExecContext ctx)
    {
        foreach (var (cond, body, line) in branches)
        {
            if (cond.Evaluate(ctx).AsBool())
            {
                ctx.ActiveLine = line;
                foreach (var s in body)
                {
                    s.Execute(ctx);
                    if (ctx.ExitRequested || ctx.ReturnRequested) return;
                }
                return;
            }
        }

        if (elseBody != null)
        {
            ctx.ActiveLine = elseLine;
            foreach (var s in elseBody)
            {
                s.Execute(ctx);
                if (ctx.ExitRequested || ctx.ReturnRequested) return;
            }
        }
    }
}

public sealed class CaseStmt(
    StExpr selector,
    List<(List<long> Labels, List<StStmt> Body, int Line)> cases,
    List<StStmt>? elseBody,
    int elseLine) : StStmt
{
    public override void Execute(ExecContext ctx)
    {
        long val = selector.Evaluate(ctx).AsLong();
        foreach (var (labels, body, line) in cases)
        {
            if (labels.Contains(val))
            {
                ctx.ActiveLine = line;
                foreach (var s in body)
                {
                    s.Execute(ctx);
                    if (ctx.ExitRequested || ctx.ReturnRequested) return;
                }
                return;
            }
        }

        if (elseBody != null)
        {
            ctx.ActiveLine = elseLine;
            foreach (var s in elseBody)
            {
                s.Execute(ctx);
                if (ctx.ExitRequested || ctx.ReturnRequested) return;
            }
        }
    }
}

public sealed class ForStmt(string varName, StExpr startExpr, StExpr endExpr, StExpr? stepExpr, List<StStmt> body, int line, int col) : StStmt
{
    public override void Execute(ExecContext ctx)
    {
        if (!ctx.Program.Variables.TryGetValue(varName, out var loopVar))
            throw new StRuntimeException(line, col, $"Undefined loop variable '{varName}'.");

        long start = startExpr.Evaluate(ctx).AsLong();
        long end = endExpr.Evaluate(ctx).AsLong();
        long step = stepExpr?.Evaluate(ctx).AsLong() ?? 1;
        if (step == 0) return;

        int guard = 0;
        for (long i = start; step > 0 ? i <= end : i >= end; i += step)
        {
            if (++guard > 100_000)
                throw new StRuntimeException(line, col, "FOR loop exceeded 100,000 iterations safety limit.");

            loopVar.IntVal = i;
            foreach (var s in body)
            {
                s.Execute(ctx);
                if (ctx.ExitRequested || ctx.ReturnRequested) break;
            }
            if (ctx.ExitRequested) { ctx.ExitRequested = false; break; }
            if (ctx.ReturnRequested) break;
        }
    }
}

public sealed class WhileStmt(StExpr condition, List<StStmt> body, int line, int col) : StStmt
{
    public override void Execute(ExecContext ctx)
    {
        int guard = 0;
        while (condition.Evaluate(ctx).AsBool())
        {
            if (++guard > 100_000)
                throw new StRuntimeException(line, col, "WHILE loop exceeded 100,000 iterations safety limit.");

            foreach (var s in body)
            {
                s.Execute(ctx);
                if (ctx.ExitRequested || ctx.ReturnRequested) break;
            }
            if (ctx.ExitRequested) { ctx.ExitRequested = false; break; }
            if (ctx.ReturnRequested) break;
        }
    }
}

public sealed class RepeatStmt(List<StStmt> body, StExpr untilCondition, int line, int col) : StStmt
{
    public override void Execute(ExecContext ctx)
    {
        int guard = 0;
        do
        {
            if (++guard > 100_000)
                throw new StRuntimeException(line, col, "REPEAT loop exceeded 100,000 iterations safety limit.");

            foreach (var s in body)
            {
                s.Execute(ctx);
                if (ctx.ExitRequested || ctx.ReturnRequested) break;
            }
            if (ctx.ExitRequested) { ctx.ExitRequested = false; break; }
            if (ctx.ReturnRequested) break;
        } while (!untilCondition.Evaluate(ctx).AsBool());
    }
}

public sealed class ControlFlowStmt(bool isReturn) : StStmt
{
    public override void Execute(ExecContext ctx)
    {
        if (isReturn) ctx.ReturnRequested = true;
        else ctx.ExitRequested = true;
    }
}

#endregion

public sealed class StRuntimeException(int line, int column, string message, int length = 1) : Exception(message)
{
    public int Line { get; } = line;
    public int Column { get; } = column;
    public int Length { get; } = Math.Max(1, length);
}

#region Lexer & Parser

public enum TokenKind
{
    Identifier, IntLiteral, RealLiteral, TimeLiteral, DirectAddress,
    Assign, NotEqual, LessEqual, GreaterEqual, Equal, Less, Greater,
    Plus, Minus, Star, Slash, LParen, RParen, LBracket, RBracket, Comma, Semi, Colon, Dot, Range,
    Eof
}

public readonly record struct Token(TokenKind Kind, string Text, int Line, int Column, long IntVal = 0, double RealVal = 0, DirectAddress? Address = null);

public static class StCompiler
{
    private static readonly Regex DirectAddrRegex = new(@"^%(IX|QX|IW|QW)(\d+)(?:\.(\d+))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TimeRegex = new(@"^(?:TIME|T)#(?:(\d+)h)?(?:(\d+)m(?!s))?(?:(\d+)s)?(?:(\d+)ms)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<DeclaredSymbol> ExtractDeclaredSymbols(string source)
    {
        var list = new List<DeclaredSymbol>();
        var varBlockRegex = new Regex(@"\b(VAR(?:_INPUT|_OUTPUT|_GLOBAL|_RETAIN)?)\b(.*?)\bEND_VAR\b", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var declLineRegex = new Regex(
            @"^\s*([A-Za-z_][A-Za-z0-9_,\s]*?)(?:\s+AT\s+(%(?:IX|QX|IW|QW)\d+(?:\.\d+)?))?\s*:\s*(ARRAY\s*\[\s*-?\d+\s*\.\.\s*-?\d+\s*\]\s+OF\s+[A-Za-z_][A-Za-z0-9_]*|[A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);

        foreach (Match block in varBlockRegex.Matches(source))
        {
            string section = block.Groups[1].Value.ToUpperInvariant();
            string body = block.Groups[2].Value;
            foreach (Match m in declLineRegex.Matches(body))
            {
                string namesRaw = m.Groups[1].Value;
                string? addr = m.Groups[2].Success ? m.Groups[2].Value.ToUpperInvariant() : null;
                string type = Regex.Replace(m.Groups[3].Value.ToUpperInvariant(), @"\s+", " ");

                foreach (var n in namesRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (Regex.IsMatch(n, @"^[A-Za-z_][A-Za-z0-9_]*$"))
                        list.Add(new DeclaredSymbol(n, type, addr, section));
                }
            }
        }
        return list;
    }
    /// <summary>
    /// Pre-compiles regexes and JIT-warms the lexer/parser during the startup splash screen.
    /// </summary>
    public static void WarmUp()
    {
        const string probe = """
            PROGRAM _WarmUp
            VAR
                x AT %IX0.0 : BOOL;
                y AT %QX0.0 : BOOL;
                t : TON;
            END_VAR
            t(IN := x, PT := T#10ms);
            y := t.Q;
            END_PROGRAM
            """;
        ExtractDeclaredSymbols(probe);
        Compile(probe);
    }

    public static (StRuntimeProgram? Program, List<CompileDiagnostic> Diagnostics) Compile(string source, PlcHardwareProfile? hardware = null)
    {
        var diagnostics = new List<CompileDiagnostic>();
        List<Token> tokens;
        try
        {
            tokens = Tokenize(source, hardware);
        }
        catch (StRuntimeException ex)
        {
            diagnostics.Add(new CompileDiagnostic(ex.Line, ex.Column, ex.Length, CompileDiagnosticSeverity.Error, ex.Message));
            return (null, diagnostics);
        }

        try
        {
            var parser = new Parser(tokens, diagnostics);
            var program = parser.ParseProgram();
            return (program, diagnostics);
        }
        catch (StRuntimeException ex)
        {
            diagnostics.Add(new CompileDiagnostic(ex.Line, ex.Column, ex.Length, CompileDiagnosticSeverity.Error, ex.Message));
            return (null, diagnostics);
        }
    }

    private static List<Token> Tokenize(string src, PlcHardwareProfile? hardware)
    {
        var tokens = new List<Token>();
        int i = 0, line = 1, col = 1;

        while (i < src.Length)
        {
            char c = src[i];

            if (c == '\r') { i++; continue; }
            if (c == '\n') { i++; line++; col = 1; continue; }
            if (char.IsWhiteSpace(c)) { i++; col++; continue; }

            if (c == '/' && i + 1 < src.Length && src[i + 1] == '/')
            {
                while (i < src.Length && src[i] != '\n') { i++; col++; }
                continue;
            }

            if (c == '(' && i + 1 < src.Length && src[i + 1] == '*')
            {
                int start = i;
                int startLine = line, startCol = col;
                i += 2; col += 2;
                bool closed = false;
                while (i < src.Length)
                {
                    if (src[i] == '*' && i + 1 < src.Length && src[i + 1] == ')')
                    {
                        i += 2; col += 2;
                        closed = true;
                        break;
                    }
                    if (src[i] == '\n') { line++; col = 1; i++; }
                    else { i++; col++; }
                }
                if (!closed)
                    throw new StRuntimeException(startLine, startCol, "Unterminated (* ... *) comment.", Math.Max(1, i - start));
                continue;
            }

            if (c == '%')
            {
                int start = i, startCol = col;
                i++; col++;
                while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] == '.'))
                {
                    i++; col++;
                }
                string raw = src[start..i];
                var m = DirectAddrRegex.Match(raw);
                if (!m.Success)
                    throw new StRuntimeException(line, startCol, $"Invalid direct address '{raw}'. Expected format like %IX0.0, %QX0.0, %IW0, or %QW0.", raw.Length);

                string area = m.Groups[1].Value.ToUpperInvariant();
                if (!int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int idx) ||
                    (m.Groups[3].Success && !int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                    throw new StRuntimeException(line, startCol, $"Direct address '{raw}' exceeds the supported address range.", raw.Length);
                int bit = m.Groups[3].Success
                    ? int.Parse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture)
                    : 0;

                if (area is "IX" or "QX" && bit > 7)
                    throw new StRuntimeException(line, startCol, $"Invalid bit offset '.{bit}' in '{raw}'. Bit index must be 0..7.", raw.Length);

                var addr = new DirectAddress(area, idx, bit);
                ValidateHardwareBounds(addr, hardware, line, startCol, raw.Length);

                tokens.Add(new Token(TokenKind.DirectAddress, raw, line, startCol, Address: addr));
                continue;
            }

            if ((c is 'T' or 't') && (src[i..].StartsWith("T#", StringComparison.OrdinalIgnoreCase) || src[i..].StartsWith("TIME#", StringComparison.OrdinalIgnoreCase)))
            {
                int start = i, startCol = col;
                while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] == '#'))
                {
                    i++; col++;
                }
                string raw = src[start..i];
                var m = TimeRegex.Match(raw);
                if (!m.Success)
                    throw new StRuntimeException(line, startCol, $"Invalid TIME literal '{raw}'. Example: T#5s or T#250ms.", raw.Length);

                long ms;
                try
                {
                    ms = checked(
                        ParseTimeComponent(m, 1, 3_600_000) +
                        ParseTimeComponent(m, 2, 60_000) +
                        ParseTimeComponent(m, 3, 1_000) +
                        ParseTimeComponent(m, 4, 1));
                }
                catch (OverflowException)
                {
                    throw new StRuntimeException(line, startCol, $"TIME literal '{raw}' exceeds the supported duration range.", raw.Length);
                }

                tokens.Add(new Token(TokenKind.TimeLiteral, raw, line, startCol, IntVal: ms));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i, startCol = col;
                while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] == '_'))
                {
                    i++; col++;
                }
                tokens.Add(new Token(TokenKind.Identifier, src[start..i], line, startCol));
                continue;
            }

            if (char.IsDigit(c))
            {
                int start = i, startCol = col;
                bool isReal = false;
                while (i < src.Length && (char.IsDigit(src[i]) || src[i] == '.'))
                {
                    if (src[i] == '.')
                    {
                        if (i + 1 < src.Length && src[i + 1] == '.') break;
                        if (isReal) break;
                        isReal = true;
                    }
                    i++; col++;
                }
                string raw = src[start..i];
                if (isReal)
                {
                    if (!double.TryParse(raw, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double dv) ||
                        !double.IsFinite(dv))
                        throw new StRuntimeException(line, startCol, $"REAL literal '{raw}' is outside the supported numeric range.", raw.Length);
                    tokens.Add(new Token(TokenKind.RealLiteral, raw, line, startCol, RealVal: dv));
                }
                else
                {
                    if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long iv))
                        throw new StRuntimeException(line, startCol, $"Integer literal '{raw}' is outside the supported numeric range.", raw.Length);
                    tokens.Add(new Token(TokenKind.IntLiteral, raw, line, startCol, IntVal: iv));
                }
                continue;
            }

            if (i + 1 < src.Length)
            {
                string two = src.Substring(i, 2);
                TokenKind? twoKind = two switch
                {
                    ".." => TokenKind.Range,
                    ":=" => TokenKind.Assign,
                    "<>" => TokenKind.NotEqual,
                    "<=" => TokenKind.LessEqual,
                    ">=" => TokenKind.GreaterEqual,
                    _ => null
                };
                if (twoKind is { } tk)
                {
                    tokens.Add(new Token(tk, two, line, col));
                    i += 2; col += 2;
                    continue;
                }
            }

            TokenKind? oneKind = c switch
            {
                '=' => TokenKind.Equal,
                '<' => TokenKind.Less,
                '>' => TokenKind.Greater,
                '+' => TokenKind.Plus,
                '-' => TokenKind.Minus,
                '*' => TokenKind.Star,
                '/' => TokenKind.Slash,
                '(' => TokenKind.LParen,
                ')' => TokenKind.RParen,
                '[' => TokenKind.LBracket,
                ']' => TokenKind.RBracket,
                ',' => TokenKind.Comma,
                ';' => TokenKind.Semi,
                ':' => TokenKind.Colon,
                '.' => TokenKind.Dot,
                _ => null
            };

            if (oneKind is { } ok)
            {
                tokens.Add(new Token(ok, c.ToString(), line, col));
                i++; col++;
                continue;
            }

            throw new StRuntimeException(line, col, $"Unexpected character '{c}'.", 1);
        }

        tokens.Add(new Token(TokenKind.Eof, "", line, col));
        return tokens;
    }

    private static void ValidateHardwareBounds(DirectAddress addr, PlcHardwareProfile? hw, int line, int col, int length)
    {
        if (hw == null || !hw.EnforceIoBounds) return;

        switch (addr.Area)
        {
            case "IX" when addr.FlatBitIndex >= hw.DigitalInputCount:
                throw new StRuntimeException(line, col,
                    $"Hardware Error: {addr} exceeds {hw.ProfileName} limit of {hw.DigitalInputCount} digital inputs (%IX0.0 .. {hw.FormatMaxDigitalInput()}).",
                    length);
            case "QX" when addr.FlatBitIndex >= hw.DigitalOutputCount:
                throw new StRuntimeException(line, col,
                    $"Hardware Error: {addr} exceeds {hw.ProfileName} limit of {hw.DigitalOutputCount} digital outputs (%QX0.0 .. {hw.FormatMaxDigitalOutput()}).",
                    length);
            case "IW" when addr.Index >= hw.AnalogInputCount:
                throw new StRuntimeException(line, col,
                    $"Hardware Error: {addr} exceeds {hw.ProfileName} limit of {hw.AnalogInputCount} analog inputs.",
                    length);
            case "QW" when addr.Index >= hw.AnalogOutputCount:
                throw new StRuntimeException(line, col,
                    $"Hardware Error: {addr} exceeds {hw.ProfileName} limit of {hw.AnalogOutputCount} analog outputs.",
                    length);
        }
    }

    private static long ParseTimeComponent(Match match, int groupIndex, long multiplier)
    {
        if (!match.Groups[groupIndex].Success)
            return 0;
        if (!long.TryParse(match.Groups[groupIndex].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long value))
            throw new OverflowException();
        return checked(value * multiplier);
    }

    private sealed class Parser(List<Token> tokens, List<CompileDiagnostic> diagnostics)
    {
        private int _pos;
        private readonly Dictionary<string, StRoutineDefinition> _functionBlocks = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, StRoutineDefinition> _functions = new(StringComparer.OrdinalIgnoreCase);
        private IReadOnlyDictionary<string, StValue> _scopeVariables = new Dictionary<string, StValue>(StringComparer.OrdinalIgnoreCase);

        private Token Current => _pos < tokens.Count ? tokens[_pos] : tokens[^1];
        private Token Peek(int offset = 1) => (_pos + offset) < tokens.Count ? tokens[_pos + offset] : tokens[^1];

        private bool IsKeyword(string kw) =>
            Current.Kind == TokenKind.Identifier && Current.Text.Equals(kw, StringComparison.OrdinalIgnoreCase);

        private bool MatchKeyword(string kw)
        {
            if (!IsKeyword(kw)) return false;
            _pos++;
            return true;
        }

        private void ExpectKeyword(string kw)
        {
            if (!MatchKeyword(kw))
                throw new StRuntimeException(Current.Line, Current.Column,
                    $"Expected '{kw}' to complete this construct, but found '{DisplayToken(Current)}'.", Math.Max(1, Current.Text.Length));
        }

        private Token Expect(TokenKind kind, string expectedDesc)
        {
            if (Current.Kind != kind)
                throw new StRuntimeException(Current.Line, Current.Column,
                    $"Expected {expectedDesc}, but found '{DisplayToken(Current)}'.", Math.Max(1, Current.Text.Length));
            var t = Current;
            _pos++;
            return t;
        }

        private static string DisplayToken(Token token) => token.Kind == TokenKind.Eof ? "end of file" : token.Text;

        public StRuntimeProgram ParseProgram()
        {
            while (IsKeyword("FUNCTION_BLOCK") || IsKeyword("FUNCTION"))
                ParseRoutineDefinition();

            string progName = "Main";
            bool hasProgramHeader = false;

            if (MatchKeyword("PROGRAM"))
            {
                hasProgramHeader = true;
                progName = Expect(TokenKind.Identifier, "program name").Text;
            }

            var program = new StRuntimeProgram { ProgramName = progName };
            foreach (var (name, definition) in _functionBlocks)
                program.FunctionBlocks.Add(name, definition);
            foreach (var (name, definition) in _functions)
                program.Functions.Add(name, definition);

            _scopeVariables = program.Variables;
            while (IsKeyword("VAR") || IsKeyword("VAR_INPUT") || IsKeyword("VAR_OUTPUT") || IsKeyword("VAR_GLOBAL") || IsKeyword("VAR_RETAIN"))
            {
                bool isRetain = IsKeyword("VAR_RETAIN");
                _pos++;
                if (MatchKeyword("RETAIN")) isRetain = true;

                while (!IsKeyword("END_VAR") && Current.Kind != TokenKind.Eof)
                {
                    ParseVarDeclaration(program, isRetain);
                }
                ExpectKeyword("END_VAR");
            }

            while (Current.Kind != TokenKind.Eof && !IsKeyword("END_PROGRAM"))
            {
                program.Statements.Add(ParseStatement());
            }

            if (hasProgramHeader)
                ExpectKeyword("END_PROGRAM");

            return program;
        }

        private void ParseRoutineDefinition()
        {
            bool isFunction = IsKeyword("FUNCTION");
            _pos++;
            var nameToken = Expect(TokenKind.Identifier, isFunction ? "function name" : "function block name");
            StDataType? returnType = null;
            if (isFunction)
            {
                Expect(TokenKind.Colon, "':'");
                returnType = ParseDataType(Expect(TokenKind.Identifier, "function return type"));
            }

            var routine = new StRoutineDefinition(nameToken.Text, isFunction, returnType);
            var variables = new StRuntimeProgram();
            _scopeVariables = variables.Variables;
            while (IsKeyword("VAR") || IsKeyword("VAR_INPUT") || IsKeyword("VAR_OUTPUT") ||
                   IsKeyword("VAR_GLOBAL") || IsKeyword("VAR_RETAIN"))
            {
                bool isInput = IsKeyword("VAR_INPUT");
                bool isRetain = IsKeyword("VAR_RETAIN");
                _pos++;
                if (MatchKeyword("RETAIN")) isRetain = true;

                while (!IsKeyword("END_VAR") && Current.Kind != TokenKind.Eof)
                {
                    var previousNames = new HashSet<string>(variables.Variables.Keys, StringComparer.OrdinalIgnoreCase);
                    ParseVarDeclaration(variables, isRetain);
                    if (isInput)
                        routine.Inputs.AddRange(variables.Variables.Keys.Where(variableName => !previousNames.Contains(variableName)));
                }
                ExpectKeyword("END_VAR");
            }

            foreach (var (variableName, value) in variables.Variables)
                routine.Variables.Add(variableName, value);

            if (isFunction && !routine.Variables.ContainsKey(routine.Name))
                routine.Variables.Add(routine.Name, new StValue(returnType!.Value));

            _scopeVariables = routine.Variables;
            string endKeyword = isFunction ? "END_FUNCTION" : "END_FUNCTION_BLOCK";
            while (Current.Kind != TokenKind.Eof && !IsKeyword(endKeyword))
                routine.Statements.Add(ParseStatement());
            ExpectKeyword(endKeyword);

            var destination = isFunction ? _functions : _functionBlocks;
            if (!destination.TryAdd(routine.Name, routine))
                throw new StRuntimeException(nameToken.Line, nameToken.Column,
                    $"Duplicate routine definition '{routine.Name}'.", nameToken.Text.Length);
        }

        private void ParseVarDeclaration(StRuntimeProgram program, bool isRetain)
        {
            var names = new List<Token> { Expect(TokenKind.Identifier, "variable name") };
            while (Current.Kind == TokenKind.Comma)
            {
                _pos++;
                names.Add(Expect(TokenKind.Identifier, "variable name"));
            }

            DirectAddress? boundAddr = null;
            if (MatchKeyword("AT"))
            {
                var addrTok = Expect(TokenKind.DirectAddress, "I/O address (%IX0.0, %QX0.0, %IW0, %QW0)");
                boundAddr = addrTok.Address;
            }

            Expect(TokenKind.Colon, "':'");
            var typeTok = Expect(TokenKind.Identifier, "data type");
            StDataType dataType;
            int arrayLowerBound = 0;
            int arrayUpperBound = -1;
            StDataType arrayElementType = StDataType.Bool;
            if (typeTok.Text.Equals("ARRAY", StringComparison.OrdinalIgnoreCase))
            {
                Expect(TokenKind.LBracket, "'['");
                long lowerBound = ParseArrayBound();
                Expect(TokenKind.Range, "'..'");
                long upperBound = ParseArrayBound();
                Expect(TokenKind.RBracket, "']'");
                ExpectKeyword("OF");
                arrayElementType = ParseDataType(Expect(TokenKind.Identifier, "array element type"));
                if (lowerBound < int.MinValue || lowerBound > int.MaxValue ||
                    upperBound < int.MinValue || upperBound > int.MaxValue ||
                    upperBound < lowerBound || upperBound - lowerBound >= 65_536)
                    throw new StRuntimeException(typeTok.Line, typeTok.Column,
                        "ARRAY bounds must be ordered and contain at most 65,536 elements.", typeTok.Text.Length);
                arrayLowerBound = (int)lowerBound;
                arrayUpperBound = (int)upperBound;
                dataType = StDataType.Array;
            }
            else
            {
                dataType = _functionBlocks.ContainsKey(typeTok.Text)
                    ? StDataType.UserDefined
                    : ParseDataType(typeTok);
            }

            StExpr? initExpr = null;
            if (Current.Kind == TokenKind.Assign)
            {
                _pos++;
                initExpr = ParseExpression();
            }

            Expect(TokenKind.Semi, "';'");

            var dummyCtx = new ExecContext(program, new IoImage(), 0);
            if (initExpr != null)
                WarnTypeMismatch(names[0], dataType, initExpr.InferType(_scopeVariables), "initializer", initExpr);

            foreach (var n in names)
            {
                if (program.Variables.ContainsKey(n.Text))
                    throw new StRuntimeException(n.Line, n.Column, $"Duplicate variable declaration '{n.Text}'.", n.Text.Length);

                StValue val;
                if (dataType == StDataType.UserDefined)
                {
                    var definition = _functionBlocks[typeTok.Text];
                    val = new StValue(dataType)
                    {
                        CustomTypeName = definition.Name,
                                Members = definition.Variables.ToDictionary(pair => pair.Key, pair => pair.Value.CloneInitialized(),
                            StringComparer.OrdinalIgnoreCase)
                    };
                }
                else
                {
                    val = new StValue(dataType);
                    if (dataType == StDataType.Array)
                    {
                        val.ArrayLowerBound = arrayLowerBound;
                        val.ArrayElementType = arrayElementType;
                        val.Elements = Enumerable.Range(0, arrayUpperBound - arrayLowerBound + 1)
                            .Select(_ => new StValue(arrayElementType))
                            .ToList();
                    }
                }
                val.IsRetain = isRetain;
                if (initExpr != null)
                    val.AssignFrom(initExpr.Evaluate(dummyCtx));

                program.Variables[n.Text] = val.CloneInitialized();
                if (boundAddr is { } ba)
                    program.IoBindings.Add((n.Text, ba));
            }
        }

        private long ParseArrayBound()
        {
            bool negative = Current.Kind == TokenKind.Minus;
            if (negative) _pos++;
            var literal = Expect(TokenKind.IntLiteral, "integer ARRAY bound");
            return negative ? -literal.IntVal : literal.IntVal;
        }

        private static StDataType ParseDataType(Token tok) => tok.Text.ToUpperInvariant() switch
        {
            "BOOL" => StDataType.Bool,
            "INT" => StDataType.Int,
            "DINT" => StDataType.DInt,
            "UINT" => StDataType.UInt,
            "WORD" => StDataType.Word,
            "REAL" => StDataType.Real,
            "TIME" => StDataType.Time,
            "TON" => StDataType.Ton,
            "TOF" => StDataType.Tof,
            "TP" => StDataType.Tp,
            "CTU" => StDataType.Ctu,
            "CTD" => StDataType.Ctd,
            "R_TRIG" => StDataType.RTrig,
            "F_TRIG" => StDataType.FTrig,
            "RS" => StDataType.Rs,
            "SR" => StDataType.Sr,
            "PID" => StDataType.Pid,
            _ => throw new StRuntimeException(tok.Line, tok.Column, $"Unknown type '{tok.Text}'.", tok.Text.Length)
        };

        private StStmt ParseStatement()
        {
            if (IsKeyword("VAR") || IsKeyword("VAR_INPUT") || IsKeyword("VAR_OUTPUT") ||
                IsKeyword("VAR_GLOBAL") || IsKeyword("VAR_RETAIN"))
            {
                throw new StRuntimeException(Current.Line, Current.Column,
                    "Variable declarations belong in a VAR...END_VAR block before executable statements.",
                    Current.Text.Length);
            }

            if (IsKeyword("IF")) return ParseIf();
            if (IsKeyword("CASE")) return ParseCase();
            if (IsKeyword("FOR")) return ParseFor();
            if (IsKeyword("WHILE")) return ParseWhile();
            if (IsKeyword("REPEAT")) return ParseRepeat();

            if (MatchKeyword("EXIT"))
            {
                Expect(TokenKind.Semi, "';'");
                return new ControlFlowStmt(false);
            }
            if (MatchKeyword("RETURN"))
            {
                Expect(TokenKind.Semi, "';'");
                return new ControlFlowStmt(true);
            }

            if (Current.Kind == TokenKind.DirectAddress)
            {
                var addrTok = Current;
                _pos++;
                Expect(TokenKind.Assign, "':='");
                var rhs = ParseExpression();
                Expect(TokenKind.Semi, "';'");
                var targetType = addrTok.Address!.Value.Area is "IX" or "QX" ? StDataType.Bool : StDataType.Int;
                WarnTypeMismatch(addrTok, targetType, rhs.InferType(_scopeVariables),
                    $"direct address '{addrTok.Text}'", rhs);
                return new AssignStmt(null, null, null, addrTok.Address, rhs, addrTok.Line, addrTok.Column);
            }

            var idTok = Expect(TokenKind.Identifier, "statement");
            if (Current.Kind != TokenKind.LParen &&
                !_scopeVariables.ContainsKey(idTok.Text) &&
                IsFunctionBlockTypeName(idTok.Text))
            {
                throw new StRuntimeException(idTok.Line, idTok.Column,
                    $"'{idTok.Text}' is a Function Block type, not an instance. Declare an instance in a VAR...END_VAR block, then call that instance.",
                    idTok.Text.Length);
            }

            if (Current.Kind == TokenKind.LParen)
            {
                if (!_scopeVariables.TryGetValue(idTok.Text, out var functionBlock) || functionBlock.Members == null)
                {
                    throw new StRuntimeException(idTok.Line, idTok.Column,
                        $"'{idTok.Text}' is not a declared Function Block instance. Declare it in a VAR...END_VAR block using a supported function-block type, such as RS or TON.",
                        idTok.Text.Length);
                }

                _pos++;
                var args = new List<(string?, StExpr)>();
                if (Current.Kind != TokenKind.RParen)
                {
                    while (true)
                    {
                        string? paramName = null;
                        StValue? parameterTarget = null;
                        Token? parameterToken = null;
                        if (Current.Kind == TokenKind.Identifier && Peek().Kind == TokenKind.Assign)
                        {
                            parameterToken = Current;
                            paramName = Current.Text;
                            if (!functionBlock.Members.TryGetValue(paramName, out parameterTarget))
                            {
                                throw new StRuntimeException(Current.Line, Current.Column,
                                    $"Function Block '{idTok.Text}' has no pin named '{paramName}'. Check the pin names for its declared type.",
                                    Current.Text.Length);
                            }
                            _pos += 2;
                        }
                        var argument = ParseExpression();
                        if (parameterTarget != null && parameterToken is { } pinToken)
                            WarnTypeMismatch(pinToken, parameterTarget.Type, argument.InferType(_scopeVariables),
                                $"input '{paramName}' of '{idTok.Text}'", argument);
                        args.Add((paramName, argument));
                        if (Current.Kind == TokenKind.Comma) _pos++;
                        else break;
                    }
                }
                Expect(TokenKind.RParen, "')'");
                Expect(TokenKind.Semi, "';'");
                return new FbCallStmt(idTok.Text, args, idTok.Line, idTok.Column);
            }

            StExpr? indexExpr = null;
            if (Current.Kind == TokenKind.LBracket)
            {
                _pos++;
                indexExpr = ParseExpression();
                Expect(TokenKind.RBracket, "']'");
            }

            string? member = null;
            if (Current.Kind == TokenKind.Dot)
            {
                _pos++;
                member = Expect(TokenKind.Identifier, "member name").Text;
            }

            Expect(TokenKind.Assign, "':='");
            var expr = ParseExpression();
            Expect(TokenKind.Semi, "';'");
            if (!_scopeVariables.TryGetValue(idTok.Text, out var target))
            {
                throw new StRuntimeException(idTok.Line, idTok.Column,
                    $"Undefined variable '{idTok.Text}'. Declare it in a VAR...END_VAR block before assigning to it.",
                    idTok.Text.Length);
            }

            if (member != null)
            {
                if (target.Members == null || !target.Members.TryGetValue(member, out var memberTarget))
                {
                    throw new StRuntimeException(idTok.Line, idTok.Column,
                        $"'{idTok.Text}' has no member '{member}'. Check the declared type and member name.",
                        idTok.Text.Length);
                }
                WarnTypeMismatch(idTok, memberTarget.Type, expr.InferType(_scopeVariables),
                    $"member '{idTok.Text}.{member}'", expr);
            }
            else if (indexExpr != null)
            {
                if (target.Type != StDataType.Array)
                {
                    throw new StRuntimeException(idTok.Line, idTok.Column,
                        $"'{idTok.Text}' is not an ARRAY and cannot be indexed.",
                        idTok.Text.Length);
                }
                WarnTypeMismatch(idTok, target.ArrayElementType, expr.InferType(_scopeVariables),
                    $"element of '{idTok.Text}'", expr);
            }
            else
            {
                WarnTypeMismatch(idTok, target.Type, expr.InferType(_scopeVariables),
                    $"variable '{idTok.Text}'", expr);
            }

            return new AssignStmt(idTok.Text, member, indexExpr, null, expr, idTok.Line, idTok.Column);
        }

        private void WarnTypeMismatch(
            Token location,
            StDataType targetType,
            StDataType? sourceType,
            string context,
            StExpr? expression = null)
        {
            if (sourceType == null || !IsTypeMismatch(targetType, sourceType.Value, expression))
                return;

            diagnostics.Add(new CompileDiagnostic(
                location.Line,
                location.Column,
                Math.Max(1, location.Text.Length),
                CompileDiagnosticSeverity.Warning,
                $"Type mismatch: {context} expects {targetType}, but the expression is {sourceType.Value}. The implicit conversion may change or discard the value."));
        }

        private static bool IsTypeMismatch(StDataType target, StDataType source, StExpr? expression)
        {
            if (target == source)
                return false;

            bool targetBoolean = target == StDataType.Bool;
            bool sourceBoolean = source == StDataType.Bool;
            if (targetBoolean != sourceBoolean)
                return true;

            bool targetTime = target == StDataType.Time;
            bool sourceTime = source == StDataType.Time;
            if (targetTime != sourceTime)
                return true;

            bool targetNumeric = target is StDataType.Int or StDataType.DInt or StDataType.UInt or StDataType.Word or StDataType.Real;
            bool sourceNumeric = source is StDataType.Int or StDataType.DInt or StDataType.UInt or StDataType.Word or StDataType.Real;
            if (targetNumeric && sourceNumeric)
            {
                if (source == StDataType.DInt &&
                    target is StDataType.Int or StDataType.UInt or StDataType.Word &&
                    TryGetIntegerConstant(expression, out long constant) &&
                    IsIntegerValueInRange(target, constant))
                    return false;

                return source == StDataType.Real && target != StDataType.Real ||
                       (target is StDataType.Int or StDataType.UInt or StDataType.Word) && source == StDataType.DInt;
            }

            return true;
        }

        private static bool TryGetIntegerConstant(StExpr? expression, out long value)
        {
            if (expression is LiteralExpr { Value.Type: not StDataType.Real } literal)
            {
                value = literal.Value.AsLong();
                return true;
            }
            if (expression is UnaryExpr { Operator: "-" } unary &&
                TryGetIntegerConstant(unary.Operand, out long operand))
            {
                value = -operand;
                return true;
            }

            value = 0;
            return false;
        }

        private static bool IsIntegerValueInRange(StDataType target, long value) => target switch
        {
            StDataType.Int => value is >= short.MinValue and <= short.MaxValue,
            StDataType.UInt or StDataType.Word => value is >= ushort.MinValue and <= ushort.MaxValue,
            _ => true
        };

        private IfStmt ParseIf()
        {
            var branches = new List<(StExpr, List<StStmt>, int)>();
            int branchLine = Current.Line;
            ExpectKeyword("IF");

            var conditionToken = Current;
            var cond = ParseExpression();
            WarnTypeMismatch(conditionToken, StDataType.Bool, cond.InferType(_scopeVariables), "IF condition", cond);
            ExpectKeyword("THEN");
            var body = ParseBlockUntil("ELSIF", "ELSE", "END_IF");
            branches.Add((cond, body, branchLine));

            while (IsKeyword("ELSIF"))
            {
                branchLine = Current.Line;
                _pos++;
                conditionToken = Current;
                var c = ParseExpression();
                WarnTypeMismatch(conditionToken, StDataType.Bool, c.InferType(_scopeVariables), "ELSIF condition", c);
                ExpectKeyword("THEN");
                var b = ParseBlockUntil("ELSIF", "ELSE", "END_IF");
                branches.Add((c, b, branchLine));
            }

            List<StStmt>? elseBody = null;
            int elseLine = 0;
            if (IsKeyword("ELSE"))
            {
                elseLine = Current.Line;
                _pos++;
                elseBody = ParseBlockUntil("END_IF");
            }

            ExpectKeyword("END_IF");
            Expect(TokenKind.Semi, "';'");
            return new IfStmt(branches, elseBody, elseLine);
        }

        private CaseStmt ParseCase()
        {
            ExpectKeyword("CASE");
            var selectorToken = Current;
            var selector = ParseExpression();
            WarnTypeMismatch(selectorToken, StDataType.DInt, selector.InferType(_scopeVariables), "CASE selector", selector);
            ExpectKeyword("OF");

            var cases = new List<(List<long>, List<StStmt>, int)>();
            List<StStmt>? elseBody = null;

            while (!IsKeyword("ELSE") && !IsKeyword("END_CASE") && Current.Kind != TokenKind.Eof)
            {
                int branchLine = Current.Line;
                var labels = new List<long> { ParseSignedInt() };
                while (Current.Kind == TokenKind.Comma)
                {
                    _pos++;
                    labels.Add(ParseSignedInt());
                }
                Expect(TokenKind.Colon, "':'");

                var body = new List<StStmt>();
                while (!IsKeyword("ELSE") && !IsKeyword("END_CASE") && Current.Kind != TokenKind.Eof && !IsNextCaseLabel())
                {
                    body.Add(ParseStatement());
                }
                cases.Add((labels, body, branchLine));
            }

            int elseLine = 0;
            if (IsKeyword("ELSE"))
            {
                elseLine = Current.Line;
                _pos++;
                elseBody = ParseBlockUntil("END_CASE");
            }

            ExpectKeyword("END_CASE");
            Expect(TokenKind.Semi, "';'");
            return new CaseStmt(selector, cases, elseBody, elseLine);
        }

        private bool IsNextCaseLabel()
        {
            int look = 0;
            if (Peek(look).Kind == TokenKind.Minus) look++;
            if (Peek(look).Kind != TokenKind.IntLiteral) return false;
            look++;
            while (Peek(look).Kind == TokenKind.Comma)
            {
                look++;
                if (Peek(look).Kind == TokenKind.Minus) look++;
                if (Peek(look).Kind != TokenKind.IntLiteral) return false;
                look++;
            }
            return Peek(look).Kind == TokenKind.Colon;
        }

        private long ParseSignedInt()
        {
            bool neg = Current.Kind == TokenKind.Minus;
            if (neg) _pos++;
            var lit = Expect(TokenKind.IntLiteral, "integer case label");
            return neg ? -lit.IntVal : lit.IntVal;
        }

        private ForStmt ParseFor()
        {
            var forTok = Current;
            ExpectKeyword("FOR");
            var loopVariable = Expect(TokenKind.Identifier, "loop variable");
            string varName = loopVariable.Text;
            if (!_scopeVariables.TryGetValue(varName, out var loopValue))
            {
                throw new StRuntimeException(loopVariable.Line, loopVariable.Column,
                    $"Undefined FOR loop variable '{varName}'. Declare it in a VAR...END_VAR block before the loop.",
                    loopVariable.Text.Length);
            }
            WarnTypeMismatch(loopVariable, StDataType.DInt, loopValue.Type, $"FOR loop variable '{varName}'");
            Expect(TokenKind.Assign, "':='");
            var start = ParseExpression();
            ExpectKeyword("TO");
            var end = ParseExpression();
            StExpr? step = MatchKeyword("BY") ? ParseExpression() : null;
            ExpectKeyword("DO");
            var body = ParseBlockUntil("END_FOR");
            ExpectKeyword("END_FOR");
            Expect(TokenKind.Semi, "';'");
            return new ForStmt(varName, start, end, step, body, forTok.Line, forTok.Column);
        }

        private WhileStmt ParseWhile()
        {
            var tok = Current;
            ExpectKeyword("WHILE");
            var conditionToken = Current;
            var cond = ParseExpression();
            WarnTypeMismatch(conditionToken, StDataType.Bool, cond.InferType(_scopeVariables), "WHILE condition", cond);
            ExpectKeyword("DO");
            var body = ParseBlockUntil("END_WHILE");
            ExpectKeyword("END_WHILE");
            Expect(TokenKind.Semi, "';'");
            return new WhileStmt(cond, body, tok.Line, tok.Column);
        }

        private RepeatStmt ParseRepeat()
        {
            var tok = Current;
            ExpectKeyword("REPEAT");
            var body = ParseBlockUntil("UNTIL");
            ExpectKeyword("UNTIL");
            var conditionToken = Current;
            var cond = ParseExpression();
            WarnTypeMismatch(conditionToken, StDataType.Bool, cond.InferType(_scopeVariables), "UNTIL condition", cond);
            ExpectKeyword("END_REPEAT");
            Expect(TokenKind.Semi, "';'");
            return new RepeatStmt(body, cond, tok.Line, tok.Column);
        }

        private List<StStmt> ParseBlockUntil(params string[] stopKeywords)
        {
            var stmts = new List<StStmt>();
            while (Current.Kind != TokenKind.Eof && !stopKeywords.Any(IsKeyword))
            {
                stmts.Add(ParseStatement());
            }
            return stmts;
        }

        private StExpr ParseExpression() => ParseOr();

        private StExpr ParseOr()
        {
            var left = ParseXor();
            while (MatchKeyword("OR"))
                left = new BinaryExpr("OR", left, ParseXor());
            return left;
        }

        private StExpr ParseXor()
        {
            var left = ParseAnd();
            while (MatchKeyword("XOR"))
                left = new BinaryExpr("XOR", left, ParseAnd());
            return left;
        }

        private StExpr ParseAnd()
        {
            var left = ParseComparison();
            while (MatchKeyword("AND"))
                left = new BinaryExpr("AND", left, ParseComparison());
            return left;
        }

        private StExpr ParseComparison()
        {
            var left = ParseAdditive();
            while (Current.Kind is TokenKind.Equal or TokenKind.NotEqual or TokenKind.Less or TokenKind.LessEqual or TokenKind.Greater or TokenKind.GreaterEqual)
            {
                string op = Current.Text;
                _pos++;
                left = new BinaryExpr(op, left, ParseAdditive());
            }
            return left;
        }

        private StExpr ParseAdditive()
        {
            var left = ParseMultiplicative();
            while (Current.Kind is TokenKind.Plus or TokenKind.Minus)
            {
                string op = Current.Text;
                _pos++;
                left = new BinaryExpr(op, left, ParseMultiplicative());
            }
            return left;
        }

        private StExpr ParseMultiplicative()
        {
            var left = ParseUnary();
            while (Current.Kind is TokenKind.Star or TokenKind.Slash || IsKeyword("MOD"))
            {
                string op = Current.Text.ToUpperInvariant();
                _pos++;
                left = new BinaryExpr(op, left, ParseUnary());
            }
            return left;
        }

        private StExpr ParseUnary()
        {
            if (MatchKeyword("NOT")) return new UnaryExpr("NOT", ParseUnary());
            if (Current.Kind == TokenKind.Minus) { _pos++; return new UnaryExpr("-", ParseUnary()); }
            if (Current.Kind == TokenKind.Plus) { _pos++; return ParseUnary(); }
            return ParsePrimary();
        }

        private StExpr ParsePrimary()
        {
            var tok = Current;

            if (MatchKeyword("TRUE"))
                return new LiteralExpr(new StValue(StDataType.Bool) { BoolVal = true });
            if (MatchKeyword("FALSE"))
                return new LiteralExpr(new StValue(StDataType.Bool) { BoolVal = false });

            if (tok.Kind == TokenKind.IntLiteral)
            {
                _pos++;
                return new LiteralExpr(new StValue(StDataType.DInt) { IntVal = tok.IntVal });
            }
            if (tok.Kind == TokenKind.RealLiteral)
            {
                _pos++;
                return new LiteralExpr(new StValue(StDataType.Real) { RealVal = tok.RealVal });
            }
            if (tok.Kind == TokenKind.TimeLiteral)
            {
                _pos++;
                return new LiteralExpr(new StValue(StDataType.Time) { IntVal = tok.IntVal });
            }
            if (tok.Kind == TokenKind.DirectAddress && tok.Address is { } addr)
            {
                _pos++;
                return new DirectAddressExpr(addr);
            }
            if (tok.Kind == TokenKind.LParen)
            {
                _pos++;
                var inner = ParseExpression();
                Expect(TokenKind.RParen, "')'");
                return inner;
            }
            if (tok.Kind == TokenKind.Identifier)
            {
                _pos++;
                if (Current.Kind == TokenKind.LParen)
                {
                    _pos++;
                    var args = new List<StExpr>();
                    if (Current.Kind != TokenKind.RParen)
                    {
                        while (true)
                        {
                            args.Add(ParseExpression());
                            if (Current.Kind == TokenKind.Comma) _pos++;
                            else break;
                        }
                    }
                    Expect(TokenKind.RParen, "')'");
                    if (!_functions.ContainsKey(tok.Text) && !IsBuiltInFunction(tok.Text))
                    {
                        throw new StRuntimeException(tok.Line, tok.Column,
                            $"Unknown function '{tok.Text}'. Check the function name or declare it with a FUNCTION block.",
                            tok.Text.Length);
                    }
                    return new FuncCallExpr(tok.Text, args, tok.Line, tok.Column);
                }

                if (!_scopeVariables.TryGetValue(tok.Text, out var variable))
                {
                    string message = IsFunctionBlockTypeName(tok.Text)
                        ? $"'{tok.Text}' is a Function Block type, not a variable. Declare an instance in a VAR...END_VAR block before using it."
                        : $"Undefined variable '{tok.Text}'. Declare it in a VAR...END_VAR block before using it.";
                    throw new StRuntimeException(tok.Line, tok.Column,
                        message,
                        tok.Text.Length);
                }

                StExpr? indexExpr = null;
                if (Current.Kind == TokenKind.LBracket)
                {
                    if (variable.Type != StDataType.Array)
                    {
                        throw new StRuntimeException(tok.Line, tok.Column,
                            $"'{tok.Text}' is not an ARRAY and cannot be indexed.",
                            tok.Text.Length);
                    }
                    _pos++;
                    indexExpr = ParseExpression();
                    Expect(TokenKind.RBracket, "']'");
                }
                else if (variable.Type == StDataType.Array)
                {
                    throw new StRuntimeException(tok.Line, tok.Column,
                        $"ARRAY '{tok.Text}' must be accessed with an index.",
                        tok.Text.Length);
                }

                string? member = null;
                if (Current.Kind == TokenKind.Dot)
                {
                    _pos++;
                    var memberToken = Expect(TokenKind.Identifier, "member name");
                    member = memberToken.Text;
                    if (variable.Members == null || !variable.Members.ContainsKey(member))
                    {
                        throw new StRuntimeException(memberToken.Line, memberToken.Column,
                            $"'{tok.Text}' has no member '{member}'. Check the declared type and member name.",
                            memberToken.Text.Length);
                    }
                }
                return new VarAccessExpr(tok.Text, member, indexExpr, tok.Line, tok.Column);
            }

            throw new StRuntimeException(tok.Line, tok.Column,
                $"Expected an expression (variable, literal, or parenthesized expression), but found '{DisplayToken(tok)}'.",
                Math.Max(1, tok.Text.Length));
        }

        private static bool IsBuiltInFunction(string name) => name.ToUpperInvariant() is
            "ABS" or "SQRT" or "SIN" or "COS" or "MIN" or "MAX" or "LIMIT" or "SCALE" or "SEL" or
            "INT_TO_REAL" or "DINT_TO_REAL" or "REAL_TO_INT" or "REAL_TO_DINT" or "BOOL_TO_INT" or
            "INT_TO_BOOL" or "TIME_TO_DINT" or "DINT_TO_TIME";

        private bool IsFunctionBlockTypeName(string name) =>
            _functionBlocks.ContainsKey(name) || name.ToUpperInvariant() is
                "TON" or "TOF" or "TP" or "CTU" or "CTD" or "R_TRIG" or "F_TRIG" or "RS" or "SR" or "PID";
    }
}

#endregion