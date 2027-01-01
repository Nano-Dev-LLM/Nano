using System.Text.Json;

namespace NanoSky.Models;

public enum JsToastKind
{
    Info,
    Success,
    Warning,
    Error,
    Progress
}

public sealed record JsToastMessage(
    string Id,
    string Title,
    string Message,
    JsToastKind Kind = JsToastKind.Info,
    int DurationMs = 4200,
    bool ShowStopButton = false,
    string? StepBadge = null);

public sealed record JsConfirmRequest(
    string RequestId,
    string Title,
    string ActionDescription,
    string TargetApplication,
    string TargetControl,
    string RiskLabel,
    bool Reversible,
    IReadOnlyList<string> Reasons,
    string? RecipientOrDestination = null,
    string? DataAffected = null,
    int TimeoutSeconds = 60,
    bool AllowModify = true);

public sealed record JsConfirmResult(
    string RequestId,
    bool Approved,
    bool TimedOut = false,
    string? ModifiedInstruction = null);

public sealed record JsFormField(
    string Name,
    string Label,
    string Type = "text",
    string Value = "",
    string Placeholder = "",
    IReadOnlyList<string>? Options = null,
    bool Required = false);

public sealed record JsInputRequest(
    string RequestId,
    string Title,
    string Prompt,
    string Placeholder = "Type your response…",
    string DefaultValue = "",
    IReadOnlyList<string>? QuickChoices = null,
    bool IsSensitive = false,
    string SubmitLabel = "Continue",
    string CancelLabel = "Cancel",
    IReadOnlyList<JsFormField>? Fields = null,
    string? Html = null);

public sealed record JsInputResult(
    string RequestId,
    bool Submitted,
    string Value = "",
    IReadOnlyDictionary<string, string>? FormValues = null);

public sealed record JsSpeakRequest(
    string Id,
    string Text,
    string CultureTag,
    string Gender,
    string[] PreferredVoices,
    double Rate,
    double Volume,
    double Pitch);

/// <summary>Pure JSON serializer/parser for C# <-> JavaScript WebView2 bridge messages.</summary>
public static class JsBridgeCodec
{
    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static string SerializeToast(JsToastMessage msg) =>
        JsonSerializer.Serialize(new
        {
            type = "toast",
            id = msg.Id,
            title = msg.Title,
            message = msg.Message,
            kind = msg.Kind.ToString().ToLowerInvariant(),
            durationMs = msg.DurationMs,
            showStop = msg.ShowStopButton,
            stepBadge = msg.StepBadge ?? ""
        }, Opts);

    public static string SerializeConfirmRequest(JsConfirmRequest req) =>
        JsonSerializer.Serialize(new
        {
            type = "confirm",
            requestId = req.RequestId,
            title = req.Title,
            actionDescription = req.ActionDescription,
            targetApplication = req.TargetApplication,
            targetControl = req.TargetControl,
            risk = req.RiskLabel,
            reversible = req.Reversible,
            reasons = req.Reasons,
            recipient = req.RecipientOrDestination ?? "",
            dataAffected = req.DataAffected ?? "",
            timeoutSeconds = req.TimeoutSeconds,
            allowModify = req.AllowModify
        }, Opts);

    public static string SerializeInputRequest(JsInputRequest req) =>
        JsonSerializer.Serialize(new
        {
            type = "input",
            requestId = req.RequestId,
            title = req.Title,
            prompt = req.Prompt,
            placeholder = req.Placeholder,
            defaultValue = req.DefaultValue,
            choices = req.QuickChoices ?? Array.Empty<string>(),
            sensitive = req.IsSensitive,
            submitLabel = req.SubmitLabel,
            cancelLabel = req.CancelLabel,
            fields = (req.Fields ?? Array.Empty<JsFormField>()).Select(f => new
            {
                name = f.Name,
                label = f.Label,
                type = f.Type,
                value = f.Value ?? "",
                placeholder = f.Placeholder ?? "",
                options = f.Options ?? Array.Empty<string>(),
                required = f.Required
            }).ToArray(),
            html = string.IsNullOrWhiteSpace(req.Html) ? "" : NanoSky.Services.HtmlContentSanitizer.Sanitize(req.Html)
        }, Opts);

    public static string SerializeSpeakRequest(JsSpeakRequest req) =>
        JsonSerializer.Serialize(new
        {
            type = "speak",
            id = req.Id,
            text = req.Text,
            lang = req.CultureTag,
            gender = req.Gender,
            preferredVoices = req.PreferredVoices,
            rate = Math.Clamp(req.Rate, 0.5, 2.0),
            volume = Math.Clamp(req.Volume, 0.0, 1.0),
            pitch = Math.Clamp(req.Pitch, 0.5, 1.8)
        }, Opts);

    public static string SerializeAnnotation(string id, string title, string message, int x, int y, int width, int height, int durationMs = 8000) =>
        JsonSerializer.Serialize(new
        {
            type = "annotation",
            requestId = id,
            title = string.IsNullOrWhiteSpace(title) ? "Annotation" : title,
            message = message ?? "",
            x,
            y,
            width,
            height,
            durationMs
        }, Opts);

    public static string SerializeMessageBox(
        string id,
        string title,
        string message,
        JsToastKind kind = JsToastKind.Info,
        int durationMs = 0,
        string? html = null,
        string? contentFormat = null)
    {
        var safeHtml = string.IsNullOrWhiteSpace(html) ? "" : NanoSky.Services.HtmlContentSanitizer.Sanitize(html);
        var fmt = !string.IsNullOrWhiteSpace(safeHtml) ? "html" : (contentFormat ?? "text").ToLowerInvariant();
        return JsonSerializer.Serialize(new
        {
            type = "message",
            requestId = id,
            title = string.IsNullOrWhiteSpace(title) ? "Nano" : title,
            message = message ?? "",
            html = safeHtml,
            format = fmt,
            kind = kind.ToString().ToLowerInvariant(),
            durationMs
        }, Opts);
    }

    public static bool TryParseConfirmResult(string json, out JsConfirmResult? result)
    {
        result = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!r.TryGetProperty("type", out var t) || !string.Equals(t.GetString(), "confirm_result", StringComparison.OrdinalIgnoreCase))
                return false;
            var id = r.TryGetProperty("requestId", out var idEl) ? idEl.GetString() ?? "" : "";
            bool approved = r.TryGetProperty("approved", out var aEl) && aEl.ValueKind == JsonValueKind.True;
            bool timedOut = r.TryGetProperty("timedOut", out var toEl) && toEl.ValueKind == JsonValueKind.True;
            var mod = r.TryGetProperty("modifiedInstruction", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() : null;
            result = new JsConfirmResult(id, approved, timedOut, string.IsNullOrWhiteSpace(mod) ? null : mod.Trim());
            return true;
        }
        catch { return false; }
    }

    public static bool TryParseInputResult(string json, out JsInputResult? result)
    {
        result = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!r.TryGetProperty("type", out var t) || !string.Equals(t.GetString(), "input_result", StringComparison.OrdinalIgnoreCase))
                return false;
            var id = r.TryGetProperty("requestId", out var idEl) ? idEl.GetString() ?? "" : "";
            bool submitted = r.TryGetProperty("submitted", out var sEl) && sEl.ValueKind == JsonValueKind.True;
            var val = r.TryGetProperty("value", out var vEl) && vEl.ValueKind == JsonValueKind.String ? vEl.GetString() ?? "" : "";

            Dictionary<string, string>? formVals = null;
            if (r.TryGetProperty("formValues", out var fvEl) && fvEl.ValueKind == JsonValueKind.Object)
            {
                formVals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in fvEl.EnumerateObject())
                {
                    formVals[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString() ?? "",
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        JsonValueKind.Null or JsonValueKind.Undefined => "",
                        _ => prop.Value.GetRawText()
                    };
                }
                if (string.IsNullOrWhiteSpace(val) && formVals.Count > 0)
                    val = string.Join("; ", formVals.Select(kv => $"{kv.Key}={kv.Value}"));
            }

            result = new JsInputResult(id, submitted, val.Trim(), formVals);
            return true;
        }
        catch { return false; }
    }

    public static IReadOnlyList<JsFormField> ParseFormFields(JsonElement el)
    {
        var list = new List<JsFormField>();
        JsonElement arr = el;
        JsonDocument? parsed = null;
        try
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                var raw = el.GetString();
                if (string.IsNullOrWhiteSpace(raw)) return list;
                parsed = JsonDocument.Parse(raw);
                arr = parsed.RootElement;
            }
            if (arr.ValueKind != JsonValueKind.Array) return list;

            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string G(string k, string fb = "") =>
                    item.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? fb) : fb;
                var name = G("name").Trim();
                var label = G("label", name).Trim();
                if (name.Length == 0 && label.Length == 0) continue;
                if (name.Length == 0) name = label.ToLowerInvariant().Replace(' ', '_');
                if (label.Length == 0) label = name;

                var type = G("type", "text").Trim().ToLowerInvariant();
                if (type is not ("text" or "textarea" or "number" or "email" or "date" or "password" or "select" or "checkbox" or "radio"))
                    type = "text";

                List<string>? opts = null;
                if (item.TryGetProperty("options", out var oe) && oe.ValueKind == JsonValueKind.Array)
                {
                    opts = oe.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString() ?? "")
                        .Where(x => x.Length > 0)
                        .ToList();
                }
                bool req = item.TryGetProperty("required", out var re) && re.ValueKind == JsonValueKind.True;
                list.Add(new JsFormField(name, label, type, G("value"), G("placeholder"), opts, req));
            }
        }
        catch { }
        finally { parsed?.Dispose(); }
        return list;
    }
}
