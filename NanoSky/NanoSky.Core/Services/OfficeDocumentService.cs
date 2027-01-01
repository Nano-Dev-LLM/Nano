using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace NanoSky.Services;

public sealed record ExcelReadResult(
    bool Success,
    string Path,
    IReadOnlyList<string> SheetNames,
    string ActiveSheet,
    int TotalRows,
    int TotalCols,
    string MarkdownPreview,
    bool Truncated,
    string? Error = null);

/// <summary>
/// Cross-platform, zero-dependency OOXML Office service supporting Microsoft Excel (.xlsx/.xlsm)
/// read/update/append/create and Microsoft Word (.docx) creation & in-memory upload text extraction.
/// Uses ZipArchive + XDocument so it works identically on Windows, macOS, Linux, and Android.
/// </summary>
public static class OfficeDocumentService
{
    private static readonly XNamespace MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    private static readonly Regex CellRefRx = new(@"^\$?([A-Za-z]{1,3})\$?(\d{1,7})$", RegexOptions.Compiled);

    public static ExcelReadResult ReadExcel(string path, string? sheetName = null, int maxRows = 80, int maxCols = 26)
    {
        if (!DocumentEditorService.IsPathAllowed(path, out var full, out var err))
            return new ExcelReadResult(false, path, [], "", 0, 0, "", false, err);
        if (!File.Exists(full))
            return new ExcelReadResult(false, full, [], "", 0, 0, "", false, $"Excel file not found: {full}");

        try
        {
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return ReadExcelFromStream(fs, full, sheetName, maxRows, maxCols);
        }
        catch (Exception ex)
        {
            return new ExcelReadResult(false, full, [], "", 0, 0, "", false, $"Could not read Excel file: {ex.Message}");
        }
    }

    public static ExcelReadResult ReadExcelBytes(byte[] bytes, string displayName, string? sheetName = null, int maxRows = 60, int maxCols = 20)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return ReadExcelFromStream(ms, displayName, sheetName, maxRows, maxCols);
        }
        catch (Exception ex)
        {
            return new ExcelReadResult(false, displayName, [], "", 0, 0, "", false, ex.Message);
        }
    }

    public static string ExtractDocxTextFromBytes(byte[] bytes, int maxChars = 24000)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var entry = zip.GetEntry("word/document.xml");
        if (entry is null) return string.Empty;
        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        var sb = new StringBuilder();
        foreach (var p in doc.Descendants(WordNs + "p"))
        {
            var line = string.Concat(p.Descendants().Select(el =>
                el.Name == WordNs + "t" ? el.Value :
                el.Name == WordNs + "tab" ? "\t" :
                el.Name == WordNs + "br" ? "\n" : string.Empty));
            if (line.Length > 0) sb.AppendLine(line);
            if (sb.Length >= maxChars) break;
        }
        var text = sb.ToString().Trim();
        return text.Length > maxChars ? text[..maxChars] + "\n…[truncated]" : text;
    }

    private static ExcelReadResult ReadExcelFromStream(Stream stream, string label, string? wantedSheet, int maxRows, int maxCols)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var sheets = LoadSheetIndex(zip);
        if (sheets.Count == 0)
            return new ExcelReadResult(false, label, [], "", 0, 0, "", false, "No worksheets found in workbook.");

        var selected = string.IsNullOrWhiteSpace(wantedSheet)
            ? sheets[0]
            : sheets.FirstOrDefault(s => s.Name.Equals(wantedSheet.Trim(), StringComparison.OrdinalIgnoreCase))
              ?? sheets.FirstOrDefault(s => s.Name.Contains(wantedSheet.Trim(), StringComparison.OrdinalIgnoreCase))
              ?? sheets[0];

        var entry = zip.GetEntry(selected.EntryPath);
        if (entry is null)
            return new ExcelReadResult(false, label, sheets.Select(s => s.Name).ToList(), selected.Name, 0, 0, "", false, $"Worksheet XML missing: {selected.EntryPath}");

        var shared = LoadSharedStrings(zip);
        XDocument sheetDoc;
        using (var sr = entry.Open()) sheetDoc = XDocument.Load(sr);

        var grid = new SortedDictionary<int, SortedDictionary<int, string>>();
        int totalCols = 0;
        int lastRow = 0;

        foreach (var rowEl in sheetDoc.Descendants(MainNs + "row"))
        {
            int rIdx = int.TryParse(rowEl.Attribute("r")?.Value, out var pr) ? pr : lastRow + 1;
            lastRow = Math.Max(lastRow, rIdx);
            var rowMap = new SortedDictionary<int, string>();
            int seqCol = 1;
            foreach (var cEl in rowEl.Elements(MainNs + "c"))
            {
                var rAttr = cEl.Attribute("r")?.Value;
                int cIdx = seqCol;
                if (!string.IsNullOrEmpty(rAttr) && TryParseCellRef(rAttr, out var parsedCol, out _))
                    cIdx = parsedCol;
                seqCol = cIdx + 1;
                totalCols = Math.Max(totalCols, cIdx);
                var val = ReadCellDisplayValue(cEl, shared);
                if (val.Length > 0) rowMap[cIdx] = val;
            }
            if (rowMap.Count > 0) grid[rIdx] = rowMap;
        }

        int totalRows = grid.Count == 0 ? 0 : grid.Keys.Max();
        int shownCols = Math.Min(Math.Max(1, totalCols), Math.Max(1, maxCols));
        bool truncated = totalRows > maxRows || totalCols > maxCols;
        var sb = new StringBuilder();
        sb.AppendLine($"Sheet: {selected.Name} (all sheets: {string.Join(", ", sheets.Select(s => s.Name))})");

        if (grid.Count == 0)
        {
            sb.AppendLine("(empty sheet)");
            return new ExcelReadResult(true, label, sheets.Select(s => s.Name).ToList(), selected.Name, 0, 0, sb.ToString().TrimEnd(), false);
        }

        var colHeaders = Enumerable.Range(1, shownCols).Select(ColIndexToLetters).ToArray();
        sb.Append("| Row | ").Append(string.Join(" | ", colHeaders)).AppendLine(" |");
        sb.Append("| --- | ").Append(string.Join(" | ", colHeaders.Select(_ => "---"))).AppendLine(" |");

        foreach (var (rNum, cols) in grid.Take(maxRows))
        {
            sb.Append("| ").Append(rNum).Append(" | ");
            for (int c = 1; c <= shownCols; c++)
            {
                if (c > 1) sb.Append(" | ");
                if (cols.TryGetValue(c, out var v))
                    sb.Append(v.Replace("|", "\\|").Replace("\r", "").Replace("\n", " "));
            }
            sb.AppendLine(" |");
        }
        if (truncated) sb.AppendLine($"…[truncated: showing up to {maxRows} of {totalRows} rows and {shownCols} of {totalCols} cols]");

        return new ExcelReadResult(true, label, sheets.Select(s => s.Name).ToList(), selected.Name, totalRows, totalCols, sb.ToString().TrimEnd(), truncated);
    }

    public static DocumentEditResult ModifyExcel(
        string path,
        string? sheetName,
        IReadOnlyDictionary<string, string> cellUpdates,
        IReadOnlyList<string> appendRowValues)
    {
        if (!DocumentEditorService.IsPathAllowed(path, out var full, out var err))
            return new DocumentEditResult(false, path, err ?? "Blocked path.");
        if (!File.Exists(full))
            return new DocumentEditResult(false, full, $"Excel workbook not found: {full}");

        string? backup = null;
        try
        {
            backup = $"{full}.bak-{DateTime.UtcNow:yyyyMMddHHmmss}";
            File.Copy(full, backup, overwrite: true);

            byte[] originalBytes;
            using (var rf = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                originalBytes = new byte[rf.Length];
                _ = rf.Read(originalBytes, 0, originalBytes.Length);
            }

            using var ms = new MemoryStream();
            ms.Write(originalBytes, 0, originalBytes.Length);
            ms.Position = 0;

            int updatedCount = 0;
            string activeName;
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
            {
                var sheets = LoadSheetIndex(zip);
                if (sheets.Count == 0)
                    return new DocumentEditResult(false, full, "Workbook contains no worksheets.", backup);

                var selected = string.IsNullOrWhiteSpace(sheetName)
                    ? sheets[0]
                    : sheets.FirstOrDefault(s => s.Name.Equals(sheetName.Trim(), StringComparison.OrdinalIgnoreCase)) ?? sheets[0];
                activeName = selected.Name;

                var entry = zip.GetEntry(selected.EntryPath);
                if (entry is null)
                    return new DocumentEditResult(false, full, $"Worksheet XML missing: {selected.EntryPath}", backup);

                XDocument sheetDoc;
                using (var sr = entry.Open()) sheetDoc = XDocument.Load(sr);
                var wsRoot = sheetDoc.Root ?? throw new InvalidDataException("Invalid worksheet XML.");
                var sheetData = wsRoot.Element(MainNs + "sheetData");
                if (sheetData is null)
                {
                    sheetData = new XElement(MainNs + "sheetData");
                    wsRoot.Add(sheetData);
                }

                var sharedStrings = LoadSharedStrings(zip);
                bool wantAutoRowTotal = cellUpdates.TryGetValue("__AUTO_TOTAL_ROW__", out var autoRowArg);
                bool wantAutoColTotal = cellUpdates.TryGetValue("__AUTO_TOTAL_COL__", out var autoColArg);

                foreach (var (rawRef, value) in cellUpdates)
                {
                    if (rawRef.StartsWith("__AUTO_", StringComparison.Ordinal)) continue;
                    if (!TryParseCellRef(rawRef.Trim(), out int col, out int row)) continue;
                    SetCell(sheetData, col, row, value);
                    updatedCount++;
                }

                if (wantAutoRowTotal || wantAutoColTotal)
                {
                    var grid = new Dictionary<(int Row, int Col), string>();
                    int minRow = int.MaxValue, maxRow = 0, minCol = int.MaxValue, maxCol = 0;
                    foreach (var rowEl in sheetData.Elements(MainNs + "row"))
                    {
                        int rNum = int.TryParse(rowEl.Attribute("r")?.Value, out var pr) ? pr : 0;
                        if (rNum <= 0) continue;
                        foreach (var cEl in rowEl.Elements(MainNs + "c"))
                        {
                            var rAttr = cEl.Attribute("r")?.Value;
                            if (string.IsNullOrEmpty(rAttr) || !TryParseCellRef(rAttr, out int cNum, out _)) continue;
                            var disp = ReadCellDisplayValue(cEl, sharedStrings).Trim();
                            if (disp.Length == 0) continue;
                            grid[(rNum, cNum)] = disp;
                            if (rNum < minRow) minRow = rNum;
                            if (rNum > maxRow) maxRow = rNum;
                            if (cNum < minCol) minCol = cNum;
                            if (cNum > maxCol) maxCol = cNum;
                        }
                    }

                    bool IsNumText(string s) => double.TryParse(s.Trim('$', '€', '£', ' ', ','), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out _);

                    if (maxRow > 0 && maxCol > 0)
                    {
                        if (wantAutoRowTotal)
                        {
                            int targetRow = int.TryParse(autoRowArg, out var explicitRow) && explicitRow > 0 ? explicitRow : maxRow + 1;
                            int sumEndRow = Math.Max(minRow, targetRow - 1);
                            bool wroteAny = false;
                            for (int c = minCol; c <= maxCol; c++)
                            {
                                int firstNumRow = 0;
                                for (int r = minRow; r <= sumEndRow; r++)
                                {
                                    if (grid.TryGetValue((r, c), out var v) && IsNumText(v)) { firstNumRow = r; break; }
                                }
                                if (firstNumRow > 0)
                                {
                                    var colLet = ColIndexToLetters(c);
                                    SetCell(sheetData, c, targetRow, $"=SUM({colLet}{firstNumRow}:{colLet}{sumEndRow})");
                                    updatedCount++;
                                    wroteAny = true;
                                }
                            }
                            if (wroteAny && !grid.TryGetValue((targetRow, minCol), out _) &&
                                !Enumerable.Range(minRow, Math.Max(1, sumEndRow - minRow + 1)).Any(r => grid.TryGetValue((r, minCol), out var v) && IsNumText(v)))
                            {
                                SetCell(sheetData, minCol, targetRow, "Total");
                                updatedCount++;
                            }
                            if (wroteAny) maxRow = Math.Max(maxRow, targetRow);
                        }

                        if (wantAutoColTotal)
                        {
                            int targetCol = maxCol + 1;
                            int onlyRow = int.TryParse(autoColArg, out var er) && er > 0 ? er : 0;
                            bool headerCandidate = minRow < maxRow && Enumerable.Range(minCol, maxCol - minCol + 1)
                                .All(c => !grid.TryGetValue((minRow, c), out var v) || !IsNumText(v));
                            if (headerCandidate && onlyRow == 0)
                            {
                                SetCell(sheetData, targetCol, minRow, "Total");
                                updatedCount++;
                            }
                            int rStart = onlyRow > 0 ? onlyRow : (headerCandidate ? minRow + 1 : minRow);
                            int rEnd = onlyRow > 0 ? onlyRow : maxRow;
                            for (int r = rStart; r <= rEnd; r++)
                            {
                                int firstNumCol = 0, lastNumCol = 0;
                                for (int c = minCol; c <= maxCol; c++)
                                {
                                    if (grid.TryGetValue((r, c), out var v) && IsNumText(v))
                                    {
                                        if (firstNumCol == 0) firstNumCol = c;
                                        lastNumCol = c;
                                    }
                                }
                                if (firstNumCol > 0)
                                {
                                    SetCell(sheetData, targetCol, r, $"=SUM({ColIndexToLetters(firstNumCol)}{r}:{ColIndexToLetters(lastNumCol)}{r})");
                                    updatedCount++;
                                }
                            }
                        }
                    }
                }

                if (appendRowValues.Count > 0)
                {
                    int maxRow = sheetData.Elements(MainNs + "row")
                        .Select(r => int.TryParse(r.Attribute("r")?.Value, out var n) ? n : 0)
                        .DefaultIfEmpty(0).Max();
                    int nextRow = maxRow + 1;
                    for (int i = 0; i < appendRowValues.Count; i++)
                        SetCell(sheetData, i + 1, nextRow, appendRowValues[i]);
                    updatedCount += appendRowValues.Count;
                }

                UpdateDimensionRef(wsRoot, sheetData);
                entry.Delete();
                var newEntry = zip.CreateEntry(selected.EntryPath, CompressionLevel.Optimal);
                using var sw = newEntry.Open();
                sheetDoc.Save(sw);
            }

            try
            {
                using var wf = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None);
                ms.Position = 0;
                ms.CopyTo(wf);
            }
            catch (IOException)
            {
                return new DocumentEditResult(false, full, $"Excel workbook is open in another app: {Path.GetFileName(full)}.", backup, RequiresCloseApp: true);
            }

            return new DocumentEditResult(true, full, $"Updated {updatedCount} cell(s) in '{activeName}' of {Path.GetFileName(full)}.", backup);
        }
        catch (IOException)
        {
            return new DocumentEditResult(false, full, $"Excel workbook is locked by another app: {Path.GetFileName(full)}.", backup, RequiresCloseApp: true);
        }
        catch (Exception ex)
        {
            return new DocumentEditResult(false, full, $"Excel update failed: {ex.Message}", backup);
        }
    }

    public static DocumentEditResult CreateExcelFromContent(string path, string sheetName, string content)
    {
        var rows = ParseRowsFromContent(content);
        if (rows.Count == 0) rows.Add(["Item", "Value"]);
        return CreateExcelWorkbook(path, sheetName, rows);
    }

    public static DocumentEditResult CreateExcelWorkbook(string path, string sheetName, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        if (!DocumentEditorService.IsPathAllowed(path, out var full, out var err))
            return new DocumentEditResult(false, path, err ?? "Blocked path.");
        if (!full.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            full += ".xlsx";

        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var safeSheet = SanitizeSheetName(sheetName);

            using var fs = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

            WriteXml(zip, "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
                "</Types>");

            WriteXml(zip, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                "</Relationships>");

            WriteXml(zip, "xl/_rels/workbook.xml.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
                "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>" +
                "</Relationships>");

            var wbDoc = new XDocument(
                new XDeclaration("1.0", "UTF-8", "yes"),
                new XElement(MainNs + "workbook",
                    new XAttribute(XNamespace.Xmlns + "r", RelNs.NamespaceName),
                    new XElement(MainNs + "sheets",
                        new XElement(MainNs + "sheet",
                            new XAttribute("name", safeSheet),
                            new XAttribute("sheetId", "1"),
                            new XAttribute(RelNs + "id", "rId1")))));
            WriteDoc(zip, "xl/workbook.xml", wbDoc);

            WriteXml(zip, "xl/styles.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
                "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
                "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills>" +
                "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
                "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
                "<cellXfs count=\"2\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/><xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/></cellXfs>" +
                "</styleSheet>");

            var sheetData = new XElement(MainNs + "sheetData");
            for (int r = 0; r < rows.Count; r++)
            {
                var rowEl = new XElement(MainNs + "row", new XAttribute("r", r + 1));
                for (int c = 0; c < rows[r].Count; c++)
                {
                    var cell = BuildCellElement(c + 1, r + 1, rows[r][c]);
                    if (r == 0) cell.SetAttributeValue("s", "1");
                    rowEl.Add(cell);
                }
                sheetData.Add(rowEl);
            }

            var wsRoot = new XElement(MainNs + "worksheet", sheetData);
            UpdateDimensionRef(wsRoot, sheetData);
            WriteDoc(zip, "xl/worksheets/sheet1.xml", new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), wsRoot));

            return new DocumentEditResult(true, full, $"Created Excel workbook '{Path.GetFileName(full)}' ({rows.Count} row(s) on '{safeSheet}').");
        }
        catch (Exception ex)
        {
            return new DocumentEditResult(false, full, $"Failed to create Excel workbook: {ex.Message}");
        }
    }

    public static DocumentEditResult CreateWordDocument(string path, string? title, string content)
    {
        if (!DocumentEditorService.IsPathAllowed(path, out var full, out var err))
            return new DocumentEditResult(false, path, err ?? "Blocked path.");
        if (!full.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
            full += ".docx";

        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var body = new XElement(WordNs + "body");
            if (!string.IsNullOrWhiteSpace(title))
                body.Add(MakeWordParagraph(title.Trim(), bold: true, sizeHalfPts: 32));

            foreach (var rawLine in (content ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                var line = rawLine.TrimEnd();
                if (line.StartsWith("# ", StringComparison.Ordinal))
                    body.Add(MakeWordParagraph(line[2..].Trim(), bold: true, sizeHalfPts: 28));
                else if (line.StartsWith("## ", StringComparison.Ordinal))
                    body.Add(MakeWordParagraph(line[3..].Trim(), bold: true, sizeHalfPts: 24));
                else if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                    body.Add(MakeWordParagraph("• " + line[2..].Trim(), bold: false, sizeHalfPts: 22));
                else
                    body.Add(MakeWordParagraph(line, bold: false, sizeHalfPts: 22));
            }
            body.Add(new XElement(WordNs + "sectPr"));

            using var fs = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

            WriteXml(zip, "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
                "</Types>");

            WriteXml(zip, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/>" +
                "</Relationships>");

            var doc = new XDocument(
                new XDeclaration("1.0", "UTF-8", "yes"),
                new XElement(WordNs + "document", new XAttribute(XNamespace.Xmlns + "w", WordNs.NamespaceName), body));
            WriteDoc(zip, "word/document.xml", doc);

            return new DocumentEditResult(true, full, $"Created Word document '{Path.GetFileName(full)}'.");
        }
        catch (Exception ex)
        {
            return new DocumentEditResult(false, full, $"Failed to create Word document: {ex.Message}");
        }
    }

    public static Dictionary<string, string> ParseCellUpdates(JsonElement args, string key)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(key, out var el)) return result;

        try
        {
            JsonElement obj = el;
            using var parsed = el.ValueKind == JsonValueKind.String ? JsonDocument.Parse(string.IsNullOrWhiteSpace(el.GetString()) ? "{}" : el.GetString()!) : null;
            if (parsed is not null) obj = parsed.RootElement;
            if (obj.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in obj.EnumerateObject())
                {
                    result[p.Name.Trim()] = p.Value.ValueKind == JsonValueKind.String
                        ? p.Value.GetString() ?? ""
                        : p.Value.ValueKind == JsonValueKind.Null ? "" : p.Value.GetRawText();
                }
            }
        }
        catch { }
        return result;
    }

    public static List<string> ParseRowValues(JsonElement args, string key)
    {
        var result = new List<string>();
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(key, out var el)) return result;

        try
        {
            JsonElement arr = el;
            using var parsed = el.ValueKind == JsonValueKind.String ? JsonDocument.Parse(string.IsNullOrWhiteSpace(el.GetString()) ? "[]" : el.GetString()!) : null;
            if (parsed is not null) arr = parsed.RootElement;
            if (arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    result.Add(item.ValueKind == JsonValueKind.String
                        ? item.GetString() ?? ""
                        : item.ValueKind == JsonValueKind.Null ? "" : item.GetRawText());
                }
            }
        }
        catch { }
        return result;
    }

    public static bool TryParseCellRef(string raw, out int colIndex, out int rowIndex)
    {
        colIndex = 0;
        rowIndex = 0;
        var m = CellRefRx.Match(raw ?? "");
        if (!m.Success) return false;
        var letters = m.Groups[1].Value.ToUpperInvariant();
        int col = 0;
        foreach (var ch in letters)
            col = col * 26 + (ch - 'A' + 1);
        if (!int.TryParse(m.Groups[2].Value, out int row) || row < 1 || col < 1) return false;
        colIndex = col;
        rowIndex = row;
        return true;
    }

    public static string ColIndexToLetters(int colIndex)
    {
        var sb = new StringBuilder();
        int n = colIndex;
        while (n > 0)
        {
            n--;
            sb.Insert(0, (char)('A' + (n % 26)));
            n /= 26;
        }
        return sb.ToString();
    }

    private sealed record SheetEntry(string Name, string EntryPath);

    private static List<SheetEntry> LoadSheetIndex(ZipArchive zip)
    {
        var result = new List<SheetEntry>();
        var wbEntry = zip.GetEntry("xl/workbook.xml");
        if (wbEntry is null) return result;

        var relMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var relEntry = zip.GetEntry("xl/_rels/workbook.xml.rels");
        if (relEntry is not null)
        {
            using var rs = relEntry.Open();
            var rDoc = XDocument.Load(rs);
            foreach (var r in rDoc.Descendants(PkgRelNs + "Relationship"))
            {
                var id = r.Attribute("Id")?.Value;
                var target = r.Attribute("Target")?.Value;
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(target)) continue;
                var norm = target.Replace('\\', '/').TrimStart('/');
                if (!norm.StartsWith("xl/", StringComparison.OrdinalIgnoreCase))
                    norm = "xl/" + norm;
                relMap[id] = norm;
            }
        }

        using var ws = wbEntry.Open();
        var wbDoc = XDocument.Load(ws);
        int idx = 1;
        foreach (var sh in wbDoc.Descendants(MainNs + "sheet"))
        {
            var name = sh.Attribute("name")?.Value ?? $"Sheet{idx}";
            var rid = sh.Attribute(RelNs + "id")?.Value ?? "";
            var path = relMap.TryGetValue(rid, out var target) ? target : $"xl/worksheets/sheet{idx}.xml";
            result.Add(new SheetEntry(name, path));
            idx++;
        }
        return result;
    }

    private static List<string> LoadSharedStrings(ZipArchive zip)
    {
        var list = new List<string>();
        var entry = zip.GetEntry("xl/sharedStrings.xml");
        if (entry is null) return list;
        using var sr = entry.Open();
        var doc = XDocument.Load(sr);
        foreach (var si in doc.Descendants(MainNs + "si"))
            list.Add(string.Concat(si.Descendants(MainNs + "t").Select(t => t.Value)));
        return list;
    }

    private static string ReadCellDisplayValue(XElement cell, List<string> shared)
    {
        var t = cell.Attribute("t")?.Value;
        var f = cell.Element(MainNs + "f")?.Value;
        var v = cell.Element(MainNs + "v")?.Value ?? string.Empty;

        string val = t switch
        {
            "s" when int.TryParse(v, out var idx) && idx >= 0 && idx < shared.Count => shared[idx],
            "inlineStr" => string.Concat(cell.Descendants(MainNs + "t").Select(x => x.Value)),
            "b" => v == "1" ? "TRUE" : "FALSE",
            _ => v
        };

        if (!string.IsNullOrEmpty(f))
            return string.IsNullOrEmpty(val) ? $"={f}" : $"{val} (={f})";
        return val;
    }

    private static void SetCell(XElement sheetData, int col, int row, string rawValue)
    {
        var rowEl = sheetData.Elements(MainNs + "row")
            .FirstOrDefault(r => int.TryParse(r.Attribute("r")?.Value, out var n) && n == row);
        if (rowEl is null)
        {
            rowEl = new XElement(MainNs + "row", new XAttribute("r", row));
            var after = sheetData.Elements(MainNs + "row")
                .FirstOrDefault(r => int.TryParse(r.Attribute("r")?.Value, out var n) && n > row);
            if (after is not null) after.AddBeforeSelf(rowEl);
            else sheetData.Add(rowEl);
        }

        var cellRef = ColIndexToLetters(col) + row;
        var existing = rowEl.Elements(MainNs + "c")
            .FirstOrDefault(c => string.Equals(c.Attribute("r")?.Value, cellRef, StringComparison.OrdinalIgnoreCase));
        var styleAttr = existing?.Attribute("s")?.Value;
        var replacement = BuildCellElement(col, row, rawValue);
        if (!string.IsNullOrEmpty(styleAttr)) replacement.SetAttributeValue("s", styleAttr);

        if (existing is not null)
        {
            existing.ReplaceWith(replacement);
            return;
        }

        var insertBefore = rowEl.Elements(MainNs + "c")
            .FirstOrDefault(c => TryParseCellRef(c.Attribute("r")?.Value ?? "", out int ec, out _) && ec > col);
        if (insertBefore is not null) insertBefore.AddBeforeSelf(replacement);
        else rowEl.Add(replacement);
    }

    private static XElement BuildCellElement(int col, int row, string rawValue)
    {
        var cellRef = ColIndexToLetters(col) + row;
        var val = rawValue ?? string.Empty;
        var el = new XElement(MainNs + "c", new XAttribute("r", cellRef));
        if (val.Length == 0) return el;

        if (val.StartsWith('=') && val.Length > 1)
        {
            el.Add(new XElement(MainNs + "f", val[1..]));
            return el;
        }
        if (bool.TryParse(val, out var bVal) && (val.Equals("true", StringComparison.OrdinalIgnoreCase) || val.Equals("false", StringComparison.OrdinalIgnoreCase)))
        {
            el.SetAttributeValue("t", "b");
            el.Add(new XElement(MainNs + "v", bVal ? "1" : "0"));
            return el;
        }
        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            el.Add(new XElement(MainNs + "v", val));
            return el;
        }

        el.SetAttributeValue("t", "inlineStr");
        var tEl = new XElement(MainNs + "t", val);
        if (val.StartsWith(' ') || val.EndsWith(' '))
            tEl.SetAttributeValue(XNamespace.Xml + "space", "preserve");
        el.Add(new XElement(MainNs + "is", tEl));
        return el;
    }

    private static void UpdateDimensionRef(XElement wsRoot, XElement sheetData)
    {
        int maxR = 1, maxC = 1;
        foreach (var r in sheetData.Elements(MainNs + "row"))
        {
            if (int.TryParse(r.Attribute("r")?.Value, out var rn)) maxR = Math.Max(maxR, rn);
            foreach (var c in r.Elements(MainNs + "c"))
                if (TryParseCellRef(c.Attribute("r")?.Value ?? "", out var cn, out _)) maxC = Math.Max(maxC, cn);
        }
        var dimRef = $"A1:{ColIndexToLetters(maxC)}{maxR}";
        var dim = wsRoot.Element(MainNs + "dimension");
        if (dim is null) wsRoot.AddFirst(new XElement(MainNs + "dimension", new XAttribute("ref", dimRef)));
        else dim.SetAttributeValue("ref", dimRef);
    }

    private static List<IReadOnlyList<string>> ParseRowsFromContent(string content)
    {
        var raw = (content ?? "").Trim();
        var rows = new List<IReadOnlyList<string>>();
        if (raw.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in doc.RootElement.EnumerateArray())
                    {
                        if (r.ValueKind == JsonValueKind.Array)
                            rows.Add(r.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : c.GetRawText()).ToList());
                    }
                    if (rows.Count > 0) return rows;
                }
            }
            catch { }
        }

        foreach (var line in raw.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            rows.Add(SplitCsvLine(line));
        }
        return rows;
    }

    private static List<string> SplitCsvLine(string line)
    {
        var cols = new List<string>();
        var cur = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                else inQuotes = !inQuotes;
            }
            else if (ch == ',' && !inQuotes) { cols.Add(cur.ToString().Trim()); cur.Clear(); }
            else cur.Append(ch);
        }
        cols.Add(cur.ToString().Trim());
        return cols;
    }

    private static XElement MakeWordParagraph(string text, bool bold, int sizeHalfPts)
    {
        var rPr = new XElement(WordNs + "rPr",
            new XElement(WordNs + "sz", new XAttribute(WordNs + "val", sizeHalfPts)));
        if (bold) rPr.AddFirst(new XElement(WordNs + "b"));
        var tEl = new XElement(WordNs + "t", text);
        if (text.StartsWith(' ') || text.EndsWith(' '))
            tEl.SetAttributeValue(XNamespace.Xml + "space", "preserve");
        return new XElement(WordNs + "p", new XElement(WordNs + "r", rPr, tEl));
    }

    private static string SanitizeSheetName(string name)
    {
        var cleaned = Regex.Replace((name ?? "Sheet1").Trim(), @"[:\\/?*\[\]]", "_");
        if (cleaned.Length == 0) cleaned = "Sheet1";
        return cleaned.Length > 31 ? cleaned[..31] : cleaned;
    }

    private static void WriteXml(ZipArchive zip, string path, string xml)
    {
        var e = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var sw = new StreamWriter(e.Open(), new UTF8Encoding(false));
        sw.Write(xml);
    }

    private static void WriteDoc(ZipArchive zip, string path, XDocument doc)
    {
        var e = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var s = e.Open();
        doc.Save(s);
    }
}
