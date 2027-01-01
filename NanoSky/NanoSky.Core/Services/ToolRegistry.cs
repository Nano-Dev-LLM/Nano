using System.Collections.Concurrent;
using System.Text.Json;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>Parameter specification for a registered Nano tool.</summary>
public sealed record ToolParameter(
    string Name,
    string Type,
    string Description,
    bool Required = false,
    IReadOnlyList<string>? EnumValues = null);

/// <summary>Runtime context supplied when invoking any tool from Chat or Streaming mode.</summary>
public sealed record ToolExecutionContext(
    LlmSettings Settings,
    string ActiveWindowTitle,
    bool IsLiveMode,
    INativeDesktopHooks Hooks,
    Func<string, string, string, string, CancellationToken, Task<bool>>? ConfirmAsync,
    CancellationToken CancellationToken);

/// <summary>Uniform result returned by every tool execution.</summary>
public sealed record ToolResult(
    bool Ok,
    object? Data = null,
    string? Message = null,
    string? Error = null)
{
    public object ToWireObject() => Ok
        ? new { ok = true, message = Message, data = Data }
        : new { ok = false, error = Error ?? Message ?? "Tool failed.", data = Data };
}

/// <summary>
/// Standard interface for registering custom tools shared by both Chat mode and Streaming mode.
/// Register implementations via <see cref="ToolRegistry.Register"/> or <see cref="NanoSkyShellController.RegisterTool"/>.
/// </summary>
public interface INanoTool
{
    string Name { get; }
    string Description { get; }
    IReadOnlyList<ToolParameter> Parameters { get; }
    string RiskHint => "low";
    Task<ToolResult> ExecuteAsync(JsonElement args, ToolExecutionContext context);
}

/// <summary>
/// Thread-safe registry that exposes <see cref="INanoTool"/> definitions across Gemini, OpenAI,
/// Anthropic, and Ollama protocols with O(1) lookup.
/// </summary>
public sealed class ToolRegistry
{
    private readonly ConcurrentDictionary<string, INanoTool> _items = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _items.Count;
    public IReadOnlyList<INanoTool> All => _items.Values.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public void Register(INanoTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var key = CanonicalName(tool.Name);
        if (key.Length == 0) throw new ArgumentException("Tool name cannot be empty.", nameof(tool));
        _items[key] = tool;
    }

    public bool Unregister(string name) => !string.IsNullOrWhiteSpace(name) && _items.TryRemove(CanonicalName(name), out _);

    public bool TryGet(string? name, out INanoTool? tool)
    {
        tool = null;
        return !string.IsNullOrWhiteSpace(name) && _items.TryGetValue(CanonicalName(name), out tool);
    }

    public bool Contains(string? name) => !string.IsNullOrWhiteSpace(name) && _items.ContainsKey(CanonicalName(name));

    public async Task<(bool Found, ToolResult Result)> TryExecuteAsync(string? name, JsonElement args, ToolExecutionContext ctx)
    {
        if (!TryGet(name, out var tool) || tool is null)
            return (false, new ToolResult(false, Error: $"Unknown tool '{name}'."));
        try
        {
            return (true, await tool.ExecuteAsync(args, ctx));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (true, new ToolResult(false, Error: $"{tool.Name}: {ex.Message}")); }
    }

    public IReadOnlyList<McpToolDefinition> ToSchemaDefinitions() =>
        All.Select(t => new McpToolDefinition(
            "registry",
            "Tool",
            t.Name,
            CanonicalName(t.Name),
            t.Description,
            JsonSerializer.Serialize(BuildSchema(t, lowerTypes: true)),
            ConfirmCalls: t.RiskHint.Equals("high", StringComparison.OrdinalIgnoreCase) ||
                          t.RiskHint.Equals("critical", StringComparison.OrdinalIgnoreCase))).ToList();

    public object[] BuildGeminiDeclarations() =>
        All.Select(t => (object)new Dictionary<string, object>
        {
            ["name"] = CanonicalName(t.Name),
            ["description"] = t.Description,
            ["parameters"] = BuildSchema(t, lowerTypes: false)
        }).ToArray();

    public object[] BuildOpenAiTools() =>
        All.Select(t => (object)new Dictionary<string, object>
        {
            ["type"] = "function",
            ["function"] = new Dictionary<string, object>
            {
                ["name"] = CanonicalName(t.Name),
                ["description"] = t.Description,
                ["parameters"] = BuildSchema(t, lowerTypes: true)
            }
        }).ToArray();

    public object[] BuildOpenAiRealtimeTools() =>
        All.Select(t => (object)new Dictionary<string, object>
        {
            ["type"] = "function",
            ["name"] = CanonicalName(t.Name),
            ["description"] = t.Description,
            ["parameters"] = BuildSchema(t, lowerTypes: true)
        }).ToArray();

    public object[] BuildAnthropicTools() =>
        All.Select(t => (object)new Dictionary<string, object>
        {
            ["name"] = CanonicalName(t.Name),
            ["description"] = t.Description,
            ["input_schema"] = BuildSchema(t, lowerTypes: true)
        }).ToArray();

    public string FormatForChatPrompt()
    {
        var list = All;
        if (list.Count == 0) return string.Empty;
        return string.Join("\n", list.Select(t =>
        {
            var sig = string.Join(", ", t.Parameters.Select(p => $"{p.Name}:{p.Type.ToLowerInvariant()}{(p.Required ? "*" : "")}"));
            return $"- {CanonicalName(t.Name)}({sig}): {t.Description}";
        }));
    }

    public static ToolRegistry CreateDefault()
    {
        var r = new ToolRegistry();
        r.Register(new ReadExcelTool());
        r.Register(new UpdateExcelTool());
        r.Register(new CreateOfficeDocumentTool());
        return r;
    }

    private static string CanonicalName(string raw)
    {
        var s = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return new string(s.Select(ch => char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_').ToArray()).Trim('_');
    }

    private static Dictionary<string, object> BuildSchema(INanoTool tool, bool lowerTypes)
    {
        var props = new Dictionary<string, object>(tool.Parameters.Count);
        var req = new List<string>();
        foreach (var p in tool.Parameters)
        {
            var d = new Dictionary<string, object>
            {
                ["type"] = lowerTypes ? p.Type.ToLowerInvariant() : p.Type.ToUpperInvariant(),
                ["description"] = p.Description
            };
            if (p.EnumValues is { Count: > 0 }) d["enum"] = p.EnumValues.ToArray();
            props[p.Name] = d;
            if (p.Required) req.Add(p.Name);
        }
        return new Dictionary<string, object>
        {
            ["type"] = lowerTypes ? "object" : "OBJECT",
            ["properties"] = props,
            ["required"] = req.ToArray()
        };
    }
}

public sealed class ReadExcelTool : INanoTool
{
    public string Name => "read_excel";
    public string Description => "Read worksheets, active cell, selection, cells, formulas, and a Markdown preview from an open Microsoft Excel workbook (pass path='active' or 'excel') or an .xlsx/.xlsm file on disk.";
    public IReadOnlyList<ToolParameter> Parameters { get; } =
    [
        new("path", "string", "Full path to the .xlsx/.xlsm file, or 'active'/'excel' to read the currently open Microsoft Excel workbook.", Required: true),
        new("sheet", "string", "Optional sheet name."),
        new("max_rows", "integer", "Max rows to return (default 80).")
    ];

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolExecutionContext ctx)
    {
        var path = (ToolArgs.Str(args, "path") ?? string.Empty).Trim();
        var sheet = ToolArgs.Str(args, "sheet");
        int maxRows = Math.Clamp(ToolArgs.Int(args, "max_rows", 80), 1, 300);

        // Try live COM Excel reader first whenever targeting active/open workbook or when the file is open in Excel!
        var live = ctx.Hooks.TryReadOpenExcelWorkbook(path, sheet, maxRows, 26);
        if (live.Handled)
        {
            if (live.Success)
            {
                return Task.FromResult(new ToolResult(true,
                    new
                    {
                        path = string.IsNullOrWhiteSpace(path) ? "active" : path,
                        live = true,
                        activeSheet = live.ActiveSheet,
                        activeCell = live.ActiveCell,
                        selection = live.Selection,
                        usedRange = live.UsedRange,
                        table = live.MarkdownPreview
                    },
                    live.Message));
            }
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return Task.FromResult(new ToolResult(false, Error: live.Message));
        }

        if (string.IsNullOrWhiteSpace(path) || path.Equals("active", StringComparison.OrdinalIgnoreCase) || path.Equals("excel", StringComparison.OrdinalIgnoreCase) || path.Equals("current", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new ToolResult(false, Error: "No open Microsoft Excel workbook was found to read. Open Excel or pass a full .xlsx file path."));

        var res = OfficeDocumentService.ReadExcel(path, sheet, maxRows);
        return Task.FromResult(res.Success
            ? new ToolResult(true, new { path = res.Path, sheets = res.SheetNames, activeSheet = res.ActiveSheet, rows = res.TotalRows, cols = res.TotalCols, table = res.MarkdownPreview, truncated = res.Truncated }, $"Read {res.ActiveSheet} ({res.TotalRows}x{res.TotalCols}).")
            : new ToolResult(false, Error: res.Error));
    }
}

public sealed class UpdateExcelTool : INanoTool
{
    public string Name => "update_excel";
    public string Description => "Update cells, append a row, or enter a Total row/column (=SUM(...)) in an open Microsoft Excel workbook (path='active'/'excel') or .xlsx file; creates a .bak backup when editing on disk.";
    public string RiskHint => "moderate";
    public IReadOnlyList<ToolParameter> Parameters { get; } =
    [
        new("path", "string", "Full path to the .xlsx file, or 'active'/'excel' to edit the open Excel workbook.", Required: true),
        new("sheet", "string", "Optional sheet name."),
        new("cells_json", "string", "JSON object mapping cell refs (e.g. {\"B6\":\"=SUM(B2:B5)\"}) to values/formulas (use \"\" to clear a cell)."),
        new("append_row_json", "string", "JSON array of values/formulas to append as the next row (e.g. [\"Total\",\"=SUM(B2:B5)\"])."),
        new("total_mode", "string", "Optional helper: 'row' (adds a Total row at the bottom summing numeric columns), 'column' (adds row totals to the right of each numeric row), or 'both'.")
    ];

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolExecutionContext ctx)
    {
        var path = (ToolArgs.Str(args, "path") ?? string.Empty).Trim();
        var sheet = ToolArgs.Str(args, "sheet");
        var cells = OfficeDocumentService.ParseCellUpdates(args, "cells_json");
        if (cells.Count == 0) cells = OfficeDocumentService.ParseCellUpdates(args, "cells");

        // Accept single-cell shorthand: {"cell":"B6","value":"=SUM(B2:B5)"} or {"cell":"B6","formula":"=SUM(B2:B5)"}
        var singleCell = ToolArgs.Str(args, "cell").Trim();
        if (cells.Count == 0 && OfficeDocumentService.TryParseCellRef(singleCell, out _, out _))
        {
            var singleVal = ToolArgs.Str(args, "formula");
            if (string.IsNullOrEmpty(singleVal)) singleVal = ToolArgs.Str(args, "value");
            cells[singleCell.ToUpperInvariant()] = singleVal;
        }

        var row = OfficeDocumentService.ParseRowValues(args, "append_row_json");
        if (row.Count == 0) row = OfficeDocumentService.ParseRowValues(args, "append_row");
        if (row.Count == 0) row = OfficeDocumentService.ParseRowValues(args, "row");

        var totalMode = (ToolArgs.Str(args, "total_mode") ?? ToolArgs.Str(args, "operation")).Trim().ToLowerInvariant();
        var rowIdxRaw = ToolArgs.Str(args, "row_index").Trim();
        if (cells.Count == 0 && row.Count == 0 && !string.IsNullOrWhiteSpace(totalMode))
        {
            if (totalMode is "row" or "total_row" or "add_total_row" or "bottom" or "auto")
                cells["__AUTO_TOTAL_ROW__"] = rowIdxRaw;
            else if (totalMode is "column" or "col" or "row_total" or "add_row_total" or "right")
                cells["__AUTO_TOTAL_COL__"] = rowIdxRaw;
            else if (totalMode is "both")
            {
                cells["__AUTO_TOTAL_ROW__"] = rowIdxRaw;
                cells["__AUTO_TOTAL_COL__"] = rowIdxRaw;
            }
        }

        if (cells.Count == 0 && row.Count == 0)
            return new ToolResult(false, Error: "Provide cells_json, append_row_json, cell+value, or total_mode ('row'|'column').");

        bool hasClear = cells.Any(kv => !kv.Key.StartsWith("__AUTO_", StringComparison.Ordinal) && string.IsNullOrEmpty(kv.Value));
        if (hasClear && ctx.Settings.ConfirmRisky && ctx.ConfirmAsync is not null)
        {
            var label = string.IsNullOrWhiteSpace(path) ? "active Excel workbook" : Path.GetFileName(path);
            var approved = await ctx.ConfirmAsync("Confirm Excel Cell Clear", $"Clear cell values in '{label}'", path, "update_excel", ctx.CancellationToken);
            if (!approved) return new ToolResult(false, Error: "User declined clearing cells.");
        }

        // 1. If targeting the active/open workbook (empty, 'active', 'excel', 'current', or not on disk),
        //    OR if Excel already has that workbook open, edit live directly inside Microsoft Excel first!
        bool targetActive = string.IsNullOrWhiteSpace(path)
            || path.Equals("active", StringComparison.OrdinalIgnoreCase)
            || path.Equals("current", StringComparison.OrdinalIgnoreCase)
            || path.Equals("excel", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(path);
        var liveFirst = ctx.Hooks.TryEditOpenExcelWorkbook(path, sheet, cells, row);
        if (liveFirst.Handled)
        {
            return liveFirst.Success
                ? new ToolResult(true, new { path = string.IsNullOrWhiteSpace(path) ? "active" : path, live = true }, liveFirst.Message)
                : new ToolResult(false, Error: liveFirst.Message);
        }
        if (targetActive && !File.Exists(path))
            return new ToolResult(false, Error: $"Could not find '{path}' on disk or open in Microsoft Excel.");

        var edit = OfficeDocumentService.ModifyExcel(path, sheet, cells, row);
        if (!edit.Success && edit.RequiresCloseApp)
        {
            var live = ctx.Hooks.TryEditOpenExcelWorkbook(path, sheet, cells, row);
            if (live.Handled) edit = new DocumentEditResult(live.Success, path, live.Message, edit.BackupPath);
        }
        return edit.Success
            ? new ToolResult(true, new { path = edit.Path, backup = edit.BackupPath }, edit.Message)
            : new ToolResult(false, new { locked = edit.RequiresCloseApp }, Error: edit.Message);
    }
}

public sealed class CreateOfficeDocumentTool : INanoTool
{
    public string Name => "create_office_document";
    public string Description => "Create a new Word (.docx) or Excel (.xlsx) file with structured content or rows.";
    public IReadOnlyList<ToolParameter> Parameters { get; } =
    [
        new("path", "string", "Output path ending in .docx or .xlsx.", Required: true),
        new("title", "string", "Word title or Excel sheet name."),
        new("content", "string", "Markdown/text for .docx, or CSV/JSON rows for .xlsx.", Required: true)
    ];

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolExecutionContext ctx)
    {
        var path = ToolArgs.Str(args, "path");
        var title = ToolArgs.Str(args, "title");
        var content = ToolArgs.Str(args, "content");
        var edit = Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
            ? OfficeDocumentService.CreateExcelFromContent(path, string.IsNullOrWhiteSpace(title) ? "Sheet1" : title, content)
            : OfficeDocumentService.CreateWordDocument(path, title, content);
        return Task.FromResult(edit.Success
            ? new ToolResult(true, new { path = edit.Path }, edit.Message)
            : new ToolResult(false, Error: edit.Message));
    }
}

internal static class ToolArgs
{
    public static string Str(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var el)) return string.Empty;
        return el.ValueKind == JsonValueKind.String ? el.GetString() ?? string.Empty : el.GetRawText();
    }

    public static int Int(JsonElement obj, string key, int fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var el)) return fallback;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)) return n;
        return el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var p) ? p : fallback;
    }
}
