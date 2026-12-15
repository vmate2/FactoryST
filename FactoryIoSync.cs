using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FactoryST;

public sealed record SyncedIoPoint(string Address, string TagName, string DataType);

public static class FactoryIoSync
{
    private static readonly HashSet<string> ReservedKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "PROGRAM", "END_PROGRAM", "FUNCTION", "END_FUNCTION", "FUNCTION_BLOCK", "END_FUNCTION_BLOCK",
        "VAR", "VAR_INPUT", "VAR_OUTPUT", "VAR_GLOBAL", "END_VAR", "ARRAY", "OF",
        "AT", "IF", "THEN", "ELSIF", "ELSE", "END_IF", "CASE", "OF", "END_CASE",
        "FOR", "TO", "BY", "DO", "END_FOR", "WHILE", "END_WHILE", "REPEAT", "UNTIL", "END_REPEAT",
        "EXIT", "RETURN", "AND", "OR", "XOR", "NOT", "MOD", "TRUE", "FALSE",
        "BOOL", "INT", "DINT", "UINT", "WORD", "REAL", "TIME",
        "TON", "TOF", "TP", "CTU", "CTD", "R_TRIG", "F_TRIG", "RS", "SR", "PID"
    };

    public static string GetDefaultScenesDirectory()
    {
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string scenes = Path.Combine(docs, "Factory IO", "My Scenes");
        return Directory.Exists(scenes) ? scenes : docs;
    }

    public static string GetDefaultImportDirectory()
    {
        string factoryIo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Factory IO");
        return Directory.Exists(factoryIo) ? factoryIo : GetDefaultScenesDirectory();
    }

    public static string? GetLatestSceneFile()
    {
        string dir = GetDefaultScenesDirectory();
        if (!Directory.Exists(dir)) return null;

        return Directory.GetFiles(dir, "*.factoryio", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    /// <summary>
    /// Parses a Factory I/O .factoryio scene file and extracts mapped Modbus Inputs, Coils, and Registers.
    /// </summary>
    public static List<SyncedIoPoint> ImportFromSceneFile(string filePath)
    {
        ValidateFilePath(filePath);
        XDocument doc = LoadXmlDocument(filePath);
        var results = new Dictionary<string, SyncedIoPoint>(StringComparer.OrdinalIgnoreCase);

        // Pass 1: Build lookup of Point/Part IDs -> Human-readable device/point names
        var idToName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in doc.Descendants())
        {
            string? id = el.Attribute("Id")?.Value ?? el.Attribute("Key")?.Value ?? el.Attribute("Guid")?.Value;
            if (string.IsNullOrWhiteSpace(id)) continue;

            string? ownName = el.Attribute("Name")?.Value ?? el.Attribute("Tag")?.Value;
            string? parentName = el.Parent?.Attribute("Name")?.Value ?? el.Parent?.Parent?.Attribute("Name")?.Value;

            string? resolved = !string.IsNullOrWhiteSpace(ownName) && !ownName.Equals("Input", StringComparison.OrdinalIgnoreCase) && !ownName.Equals("Output", StringComparison.OrdinalIgnoreCase)
                ? ownName
                : (!string.IsNullOrWhiteSpace(parentName) ? $"{parentName}_{ownName}".TrimEnd('_') : ownName);

            if (!string.IsNullOrWhiteSpace(resolved))
                idToName[id] = resolved;
        }

        bool hasExplicitDriverMappings = ImportModbusDriverMappings(doc, idToName, results);

        // Pass 2: Extract Modbus driver point mappings
        foreach (var el in doc.Descendants())
        {
            if (hasExplicitDriverMappings && el.Attribute("Key") != null)
                continue;

            string localName = el.Name.LocalName;
            string? typeAttr = el.Attribute("Type")?.Value
                            ?? el.Attribute("Kind")?.Value
                            ?? el.Attribute("Area")?.Value
                            ?? el.Attribute("IoType")?.Value;

            string? indexAttr = el.Attribute("Index")?.Value
                             ?? el.Attribute("Address")?.Value
                             ?? el.Attribute("Bit")?.Value
                             ?? el.Attribute("Offset")?.Value;

            if (!int.TryParse(indexAttr, out int idx) || idx < 0)
                continue;

            string combinedKind = $"{localName}_{typeAttr}".ToUpperInvariant();
            string? stAddr = null;
            string dataType = "BOOL";

            if (combinedKind.Contains("INPUTREG") || combinedKind.Contains("INPUT_REG") || combinedKind.Contains("ANALOGIN"))
            {
                stAddr = $"%IW{idx}";
                dataType = "INT";
            }
            else if (combinedKind.Contains("HOLDING") || combinedKind.Contains("OUTPUTREG") || combinedKind.Contains("ANALOGOUT"))
            {
                stAddr = $"%QW{idx}";
                dataType = "INT";
            }
            else if (combinedKind.Contains("COIL") || combinedKind.Contains("DIGITALOUT"))
            {
                stAddr = $"%QX{idx / 8}.{idx % 8}";
                dataType = "BOOL";
            }
            else if (combinedKind.Contains("INPUT") || combinedKind.Contains("DISCRETE") || combinedKind.Contains("DIGITALIN"))
            {
                stAddr = $"%IX{idx / 8}.{idx % 8}";
                dataType = "BOOL";
            }

            if (stAddr == null) continue;

            // Resolve mapped target name
            string? targetId = el.Attribute("PointId")?.Value
                            ?? el.Attribute("TargetId")?.Value
                            ?? el.Attribute("Target")?.Value
                            ?? el.Attribute("Reference")?.Value
                            ?? (!string.IsNullOrWhiteSpace(el.Value) && !el.HasElements ? el.Value.Trim() : null);

            string? rawName = null;
            if (!string.IsNullOrWhiteSpace(targetId) && idToName.TryGetValue(targetId, out var lookedUp))
                rawName = lookedUp;
            else
                rawName = el.Attribute("Tag")?.Value ?? el.Attribute("Name")?.Value;

            if (string.IsNullOrWhiteSpace(rawName)) continue;

            string cleanName = MakeUniqueIdentifier(SanitizeStIdentifier(rawName), results.Values.Select(v => v.TagName));
            results[stAddr] = new SyncedIoPoint(stAddr, cleanName, dataType);
        }

        return results.Values.ToList();
    }

    public static List<SyncedIoPoint> ImportFromCsvFile(string filePath)
    {
        ValidateFilePath(filePath);
        string csv = File.ReadAllText(filePath);
        var records = ParseCsvRecords(csv);
        if (records.Count == 0)
            throw new InvalidDataException("The CSV file is empty.");

        string[] header = records[0].Fields.Select(field => field.Trim().TrimStart('\uFEFF')).ToArray();
        int nameColumn = FindColumn(header, "Name");
        int typeColumn = FindColumn(header, "Type");
        int dataTypeColumn = FindColumn(header, "Data Type");
        int addressColumn = FindColumn(header, "Address");
        if (nameColumn < 0 || typeColumn < 0 || dataTypeColumn < 0 || addressColumn < 0)
            throw new InvalidDataException("The CSV must contain Name, Type, Data Type, and Address columns.");

        var points = new Dictionary<string, SyncedIoPoint>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records.Skip(1))
        {
            if (record.Fields.All(string.IsNullOrWhiteSpace))
                continue;
            if (record.Fields.Length <= Math.Max(Math.Max(nameColumn, typeColumn), Math.Max(dataTypeColumn, addressColumn)))
                throw new InvalidDataException($"CSV row {record.Line} is missing one or more required fields.");

            string rawName = record.Fields[nameColumn].Trim();
            string direction = record.Fields[typeColumn].Trim();
            string dataType = record.Fields[dataTypeColumn].Trim().ToUpperInvariant();
            string rawAddress = record.Fields[addressColumn].Trim();
            if (string.IsNullOrWhiteSpace(rawName))
                throw new InvalidDataException($"CSV row {record.Line} has an empty Name.");

            var addressMatch = Regex.Match(rawAddress,
                @"^(Input Reg|Holding Reg|Input|Coil)\s+(\d+)$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!addressMatch.Success ||
                !int.TryParse(addressMatch.Groups[2].Value, out int index) ||
                index < 0)
            {
                throw new InvalidDataException($"CSV row {record.Line} has an unsupported Address '{rawAddress}'.");
            }

            string addressKind = addressMatch.Groups[1].Value;
            bool isDigital = addressKind.Equals("Input", StringComparison.OrdinalIgnoreCase) ||
                             addressKind.Equals("Coil", StringComparison.OrdinalIgnoreCase);
            bool isInput = addressKind.Equals("Input", StringComparison.OrdinalIgnoreCase) ||
                           addressKind.Equals("Input Reg", StringComparison.OrdinalIgnoreCase);
            bool directionIsInput = direction.Equals("Input", StringComparison.OrdinalIgnoreCase);
            if (!directionIsInput && !direction.Equals("Output", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"CSV row {record.Line} has an unsupported Type '{direction}'.");
            if (directionIsInput != isInput)
                throw new InvalidDataException($"CSV row {record.Line} Type '{direction}' does not match Address '{rawAddress}'.");

            if (isDigital && dataType != "BOOL")
                throw new InvalidDataException($"CSV row {record.Line} uses {dataType} for a digital address; expected Bool.");
            if (!isDigital && dataType is not ("INT" or "REAL"))
                throw new InvalidDataException($"CSV row {record.Line} uses unsupported register Data Type '{dataType}'.");

            int maxIndex = isDigital ? IoImage.MaxDigitalBuffer : IoImage.MaxRegisterBuffer;
            if (index >= maxIndex)
                throw new InvalidDataException($"CSV row {record.Line} Address '{rawAddress}' exceeds the {maxIndex}-point I/O buffer.");

            string area = isDigital
                ? (isInput ? "IX" : "QX")
                : (isInput ? "IW" : "QW");
            string address = isDigital
                ? $"%{area}{index / 8}.{index % 8}"
                : $"%{area}{index}";
            if (points.ContainsKey(address))
                throw new InvalidDataException($"CSV row {record.Line} duplicates I/O address '{rawAddress}' ({address}).");

            string cleanName = MakeUniqueIdentifier(SanitizeStIdentifier(rawName), points.Values.Select(point => point.TagName));
            points.Add(address, new SyncedIoPoint(address, cleanName, dataType));
        }

        return points.Values.ToList();
    }

    private static int FindColumn(IReadOnlyList<string> header, string name)
    {
        for (int i = 0; i < header.Count; i++)
        {
            if (header[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
    
        return -1;
    }

    private static List<(int Line, string[] Fields)> ParseCsvRecords(string csv)
    {
        var records = new List<(int Line, string[] Fields)>();
        var fields = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;
        bool hasContent = false;
        int line = 1;
        int recordLine = 1;

        for (int i = 0; i < csv.Length; i++)
        {
            char current = csv[i];
            if (inQuotes)
            {
                if (current == '"')
                {
                    if (i + 1 < csv.Length && csv[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(current);
                    if (current == '\n')
                        line++;
                }
                continue;
            }

            if (current == ',')
            {
                fields.Add(field.ToString());
                field.Clear();
                hasContent = true;
            }
            else if (current is '\r' or '\n')
            {
                fields.Add(field.ToString());
                field.Clear();
                if (hasContent || fields.Any(value => value.Length > 0))
                    records.Add((recordLine, fields.ToArray()));
                fields.Clear();
                hasContent = false;
                if (current == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n')
                    i++;
                line++;
                recordLine = line;
            }
            else if (current == '"' && field.Length == 0)
            {
                inQuotes = true;
            }
            else if (current == '"')
            {
                throw new InvalidDataException($"CSV row {line} contains an unexpected quote.");
            }
            else
            {
                field.Append(current);
                hasContent = true;
            }
        }

        if (inQuotes)
            throw new InvalidDataException($"CSV row {recordLine} has an unterminated quoted field.");
        if (hasContent || field.Length > 0 || fields.Count > 0)
        {
            fields.Add(field.ToString());
            records.Add((recordLine, fields.ToArray()));
        }

        return records;
    }

    private static bool ImportModbusDriverMappings(
        XDocument doc,
        IReadOnlyDictionary<string, string> idToName,
        IDictionary<string, SyncedIoPoint> results)
    {
        var driver = doc.Descendants().FirstOrDefault(el => el.Name.LocalName == "ModbusTCPServer");
        if (driver == null) return false;

        var offsetElement = driver.DescendantsAndSelf().FirstOrDefault(el => el.Name.LocalName == "PointIOOffset");
        var channelTypes = new[]
        {
            (Prefix: "BitInput", Area: "IX", Offset: "BitInputOffset"),
            (Prefix: "BitOutput", Area: "QX", Offset: "BitOutputOffset"),
            (Prefix: "NumericInput", Area: "IW", Offset: "NumericInputOffset"),
            (Prefix: "NumericOutput", Area: "QW", Offset: "NumericOutputOffset"),
            (Prefix: "InputRegister", Area: "IW", Offset: "NumericInputOffset"),
            (Prefix: "HoldingRegister", Area: "QW", Offset: "NumericOutputOffset")
        };
        bool foundMapping = false;
        foreach (var mapping in driver.Descendants())
        {
            string mappingName = mapping.Name.LocalName;
            var channelType = channelTypes.FirstOrDefault(type =>
                mappingName.StartsWith(type.Prefix, StringComparison.OrdinalIgnoreCase));
            if (channelType.Prefix == null)
                continue;

            string slotText = mappingName[channelType.Prefix.Length..];
            if (!int.TryParse(slotText, out int slot) || slot < 0)
                continue;
            string? pointKey = mapping.Attribute("PointIOKey")?.Value;
            if (string.IsNullOrWhiteSpace(pointKey))
                continue;
            if (!idToName.TryGetValue(pointKey, out string? rawName))
                throw new InvalidDataException($"Factory I/O channel '{mappingName}' references an unknown scene point key.");

            int offset = 0;
            string? offsetText = offsetElement?.Attribute(channelType.Offset)?.Value;
            if (!string.IsNullOrWhiteSpace(offsetText) && !int.TryParse(offsetText, out offset))
                throw new InvalidDataException($"Factory I/O has an invalid {channelType.Offset} value '{offsetText}'.");
            if (offset < 0)
                throw new InvalidDataException($"Factory I/O has a negative {channelType.Offset}.");
            int index = checked(offset + slot);
            int maxIndex = channelType.Area is "IX" or "QX" ? IoImage.MaxDigitalBuffer : IoImage.MaxRegisterBuffer;
            if (index >= maxIndex)
                throw new InvalidDataException($"Factory I/O channel '{mappingName}' resolves to index {index}, which exceeds the {maxIndex}-point I/O buffer.");
            string address = channelType.Area is "IX" or "QX"
                ? $"%{channelType.Area}{index / 8}.{index % 8}"
                : $"%{channelType.Area}{index}";
            string dataType = channelType.Area is "IX" or "QX" ? "BOOL" : "INT";
            if (results.ContainsKey(address))
                throw new InvalidDataException($"The Factory I/O scene maps more than one point to {address}.");

            string cleanName = MakeUniqueIdentifier(SanitizeStIdentifier(rawName), results.Values.Select(point => point.TagName));
            results.Add(address, new SyncedIoPoint(address, cleanName, dataType));
            foundMapping = true;
        }

        return foundMapping;
    }

    public static string SanitizeStIdentifier(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        bool lastUnderscore = false;

        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                lastUnderscore = false;
            }
            else if (!lastUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                lastUnderscore = true;
            }
        }

        string id = sb.ToString().Trim('_');
        if (string.IsNullOrEmpty(id)) id = "IO_Tag";
        if (char.IsDigit(id[0])) id = "_" + id;
        if (ReservedKeywords.Contains(id)) id += "_Tag";
        return id;
    }

    private static string MakeUniqueIdentifier(string baseName, IEnumerable<string> existing)
    {
        var set = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        if (!set.Contains(baseName)) return baseName;

        int suffix = 2;
        while (set.Contains($"{baseName}_{suffix}"))
            suffix++;
        return $"{baseName}_{suffix}";
    }

    /// <summary>
    /// Injects or updates AT %IX/%QX/%IW/%QW declarations inside the Structured Text VAR block.
    /// </summary>
    public static string SyncBindingsToSource(string source, IEnumerable<SyncedIoPoint> points)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(points);
        var suppliedPoints = points.ToList();
        if (suppliedPoints.Any(point => point is null))
            throw new ArgumentException("I/O bindings cannot contain null entries.", nameof(points));
        var pointList = ValidateBindings(suppliedPoints.Where(point => !string.IsNullOrWhiteSpace(point.TagName)));
        if (pointList.Count == 0) return source;

        string updated = source;

        // Ensure the program has a VAR ... END_VAR block; routine declarations may precede it.
        var programMatch = Regex.Match(updated, @"^\s*PROGRAM\s+[A-Za-z_][A-Za-z0-9_]*\s*\r?\n",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        int programEnd = programMatch.Success
            ? updated.IndexOf("END_PROGRAM", programMatch.Index + programMatch.Length, StringComparison.OrdinalIgnoreCase)
            : -1;
        int programBodyEnd = programEnd >= 0 ? programEnd : updated.Length;
        string programBody = programMatch.Success
            ? updated.Substring(programMatch.Index + programMatch.Length, programBodyEnd - programMatch.Index - programMatch.Length)
            : updated;
        if (!Regex.IsMatch(programBody, @"\bVAR(?:_INPUT|_OUTPUT|_GLOBAL|_RETAIN)?\b.*?\bEND_VAR\b",
                RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            if (programMatch.Success)
            {
                updated = updated.Insert(programMatch.Index + programMatch.Length, "VAR\nEND_VAR\n\n");
            }
            else
            {
                updated = "VAR\nEND_VAR\n\n" + updated;
            }
        }

        foreach (var pt in pointList)
        {
            string cleanTag = SanitizeStIdentifier(pt.TagName);
            string escapedAddr = Regex.Escape(pt.Address);

            // Check if this exact I/O address is already declared in VAR
            var existingAddrRegex = new Regex(
                $@"^([ \t]*)([A-Za-z_][A-Za-z0-9_]*)([ \t]+AT[ \t]+{escapedAddr}[ \t]*:[ \t]*)([A-Za-z_][A-Za-z0-9_]*)([ \t]*;)",
                RegexOptions.IgnoreCase | RegexOptions.Multiline);

            var m = existingAddrRegex.Match(updated);
            if (m.Success)
            {
                string oldName = m.Groups[2].Value;
                updated = existingAddrRegex.Replace(updated, $"$1{cleanTag}$3{pt.DataType}$5", 1);
                if (!oldName.Equals(cleanTag, StringComparison.OrdinalIgnoreCase))
                {
                    updated = Regex.Replace(updated, $@"\b{Regex.Escape(oldName)}\b", cleanTag);
                }
            }
            else
            {
                // Avoid duplicate variable name collision
                if (Regex.IsMatch(updated, $@"\b{Regex.Escape(cleanTag)}\b", RegexOptions.IgnoreCase))
                    continue;

                string declLine = $"    {cleanTag,-14} AT {pt.Address,-6} : {pt.DataType};\n";
                int endVarIndex = FindProgramEndVarIndex(updated);
                if (endVarIndex >= 0)
                {
                    updated = updated.Insert(endVarIndex, declLine);
                }
            }
        }

        return updated;
    }

    private static int FindProgramEndVarIndex(string source)
    {
        var programMatch = Regex.Match(source, @"^\s*PROGRAM\s+[A-Za-z_][A-Za-z0-9_]*\s*\r?\n",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        if (!programMatch.Success)
        {
            var anyEndVar = Regex.Match(source, @"^[ \t]*END_VAR\b", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            return anyEndVar.Success ? anyEndVar.Index : -1;
        }

        int programEnd = source.IndexOf("END_PROGRAM", programMatch.Index + programMatch.Length, StringComparison.OrdinalIgnoreCase);
        int bodyEnd = programEnd >= 0 ? programEnd : source.Length;
        string programBody = source.Substring(programMatch.Index + programMatch.Length, bodyEnd - programMatch.Index - programMatch.Length);
        var endVar = Regex.Match(programBody, @"^[ \t]*END_VAR\b", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        return endVar.Success ? programMatch.Index + programMatch.Length + endVar.Index : -1;
    }

    public static string InsertBindingsAtCursor(string source, int caretOffset, IEnumerable<SyncedIoPoint> points)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(points);
        var suppliedPoints = points.ToList();
        if (suppliedPoints.Any(point => point is null))
            throw new ArgumentException("I/O bindings cannot contain null entries.", nameof(points));
        var pointList = ValidateBindings(suppliedPoints.Where(point => !string.IsNullOrWhiteSpace(point.TagName)))
            .GroupBy(p => p.Address, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        if (pointList.Count == 0) return source;

        caretOffset = Math.Clamp(caretOffset, 0, source.Length);
        const RegexOptions blockOptions = RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Singleline;
        var programMatch = Regex.Match(source,
            @"^[ \t]*PROGRAM[ \t]+[A-Za-z_][A-Za-z0-9_]*[ \t]*(?:\r?\n|$)",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        int programBodyStart = programMatch.Success ? programMatch.Index + programMatch.Length : 0;
        var programEndMatch = programMatch.Success
            ? new Regex(@"^[ \t]*END_PROGRAM\b", RegexOptions.IgnoreCase | RegexOptions.Multiline)
                .Match(source, programBodyStart)
            : Match.Empty;
        int programBodyEnd = programEndMatch.Success ? programEndMatch.Index : source.Length;
        string programBody = source.Substring(programBodyStart, programBodyEnd - programBodyStart);
        var varBlockInProgram = Regex.Match(programBody,
            @"^[ \t]*VAR(?:_INPUT|_OUTPUT|_GLOBAL|_RETAIN)?\b(?<body>.*?)^[ \t]*END_VAR\b",
            blockOptions);
        var fallbackVarBlock = !programMatch.Success
            ? Regex.Match(source, @"\bVAR(?:_INPUT|_OUTPUT|_GLOBAL|_RETAIN)?\b(?<body>.*?)\bEND_VAR\b",
                RegexOptions.IgnoreCase | RegexOptions.Singleline)
            : Match.Empty;
        Match varBlock = programMatch.Success ? varBlockInProgram : fallbackVarBlock;
        int varBlockBodyOffset = programMatch.Success ? programBodyStart : 0;
        int varBodyStart = varBlock.Success
            ? varBlockBodyOffset + varBlock.Groups["body"].Index
            : -1;
        int varBodyEnd = varBlock.Success
            ? varBodyStart + varBlock.Groups["body"].Length
            : -1;
        bool insideVarBlock = varBlock.Success && caretOffset >= varBodyStart && caretOffset <= varBodyEnd;

        var existingNames = Regex.Matches(source, @"^[ \t]*([A-Za-z_][A-Za-z0-9_]*)\s*(?:AT\s+%(?:IX|QX|IW|QW)\d+(?:\.\d+)?)?\s*:",
                RegexOptions.IgnoreCase | RegexOptions.Multiline)
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var emittedNames = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
        var declarationLines = new List<string>();
        foreach (var point in pointList)
        {
            if (Regex.IsMatch(source, $@"\bAT\s+{Regex.Escape(point.Address)}\b", RegexOptions.IgnoreCase))
                continue;

            string cleanName = MakeUniqueIdentifier(SanitizeStIdentifier(point.TagName), emittedNames);
            emittedNames.Add(cleanName);
            declarationLines.Add($"    {cleanName,-14} AT {point.Address,-6} : {point.DataType};");
        }
        if (declarationLines.Count == 0) return source;

        string newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string declarations = string.Join(newline, declarationLines);

        if (insideVarBlock)
        {
            int insertOffset = source.LastIndexOf('\n', Math.Max(0, caretOffset - 1));
            insertOffset = insertOffset < varBodyStart ? varBodyStart : insertOffset + 1;
            return source.Insert(insertOffset, declarations + newline);
        }

        if (varBlock.Success)
        {
            int endVarOffset = varBlockBodyOffset + varBlock.Index + varBlock.Length - "END_VAR".Length;
            int endVarLineStart = source.LastIndexOf('\n', endVarOffset);
            int insertOffset = endVarLineStart < 0 ? endVarOffset : endVarLineStart + 1;
            return source.Insert(insertOffset, declarations + newline);
        }

        string block = $"VAR{newline}{declarations}{newline}END_VAR{newline}";
        int blockInsertOffset = programMatch.Success ? programBodyStart : caretOffset;
        return source.Insert(blockInsertOffset, block + newline);
    }

    private static XDocument LoadXmlDocument(string filePath)
    {
        byte[] header = new byte[4];
        using (var fs = File.OpenRead(filePath))
        {
            int read = fs.Read(header, 0, 4);
            if (read >= 2 && header[0] == 0x1F && header[1] == 0x8B)
            {
                fs.Position = 0;
                using var gz = new GZipStream(fs, CompressionMode.Decompress);
                return XDocument.Load(gz);
            }
            if (read >= 2 && header[0] == 0x50 && header[1] == 0x4B)
            {
                fs.Position = 0;
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                var entry = zip.Entries.FirstOrDefault(e =>
                    e.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
                    e.Name.EndsWith(".factoryio", StringComparison.OrdinalIgnoreCase)) ?? zip.Entries.First();
                using var entryStream = entry.Open();
                return XDocument.Load(entryStream);
            }
        }

        return XDocument.Load(filePath);
    }

    private static void ValidateFilePath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("A file path is required.", nameof(filePath));
    }

    private static List<SyncedIoPoint> ValidateBindings(IEnumerable<SyncedIoPoint> points)
    {
        var validated = new List<SyncedIoPoint>();
        foreach (var point in points)
        {
            if (string.IsNullOrWhiteSpace(point.Address))
                throw new ArgumentException($"I/O binding '{point.TagName}' is missing an address.", nameof(points));
            var match = Regex.Match(point.Address, @"^%(IX|QX|IW|QW)(\d+)(?:\.(\d+))?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success ||
                !int.TryParse(match.Groups[2].Value, out int index) ||
                (match.Groups[3].Success && !int.TryParse(match.Groups[3].Value, out _)))
            {
                throw new ArgumentException($"I/O binding '{point.TagName}' has invalid address '{point.Address}'.", nameof(points));
            }

            string area = match.Groups[1].Value.ToUpperInvariant();
            bool digital = area is "IX" or "QX";
            int bit = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
            long flatIndex = (long)index * 8 + bit;
            if (!digital && match.Groups[3].Success)
                throw new ArgumentException($"I/O register binding '{point.TagName}' cannot use a bit offset in '{point.Address}'.", nameof(points));
            if (digital
                ? bit > 7 || flatIndex >= IoImage.MaxDigitalBuffer
                : index >= IoImage.MaxRegisterBuffer)
            {
                throw new ArgumentException($"I/O binding '{point.TagName}' address '{point.Address}' is outside the supported I/O range.", nameof(points));
            }

            if (string.IsNullOrWhiteSpace(point.DataType))
                throw new ArgumentException($"I/O binding '{point.TagName}' is missing a data type.", nameof(points));
            string dataType = point.DataType.ToUpperInvariant();
            bool validType = digital
                ? dataType == "BOOL"
                : dataType is "INT" or "REAL";
            if (!validType)
            {
                string expected = digital ? "BOOL" : "INT or REAL";
                throw new ArgumentException($"I/O binding '{point.TagName}' uses data type '{point.DataType}' at {point.Address}; expected {expected}.", nameof(points));
            }

            validated.Add(point);
        }

        return validated;
    }
}