using System.Text.RegularExpressions;
using NanoSky.Models;

namespace NanoSky.Services;

public sealed record ActionValidationResult(bool Valid, string? Error = null);

/// <summary>
/// Strict schema & security validator per spec section 9.
/// Rejects unknown action types, out-of-bounds coordinates, oversized text payloads,
/// shell execution attempts, and actions targeting stale/cancelled tasks.
/// </summary>
public static class ActionValidator
{
    public const int MaxTextPayloadLength = 4000;
    public const int MaxCodePayloadLength = 20000;
    public const int MaxScrollDelta = 6000;

    private static readonly HashSet<string> AllowedActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "movepointer", "click", "doubleclick", "rightclick", "type", "selecttext", "highlighttext", "insertcode", "replacecode", "deletecode", "key",
        "scroll", "drag", "switchwindow", "openurl", "openapp",
        "finddocument", "readdocument", "modifydocument", "readexcel", "updateexcel", "createofficedocument", "invoketool", "message", "showform",
        "wait", "highlight", "box", "arrow", "annotate", "askuser", "requestapproval", "stop"
    };

    private static readonly Regex ShellInjectionRx = new(
        @"\b(powershell|pwsh|cmd\.exe|wscript|cscript|mshta|regsvr32|rundll32|certutil)\b.*[\/\-]|;\s*(rm|del|format|shutdown)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ActionValidationResult Validate(
        ScreenStep step,
        int virtualLeft,
        int virtualTop,
        int virtualWidth,
        int virtualHeight,
        string? activeTaskId = null)
    {
        var action = ActionNames.Normalize(step.Action);
        if (string.IsNullOrWhiteSpace(action) || !AllowedActions.Contains(action))
            return new(false, $"Unsupported or disallowed action type '{step.Action}'.");

        if (!string.IsNullOrEmpty(activeTaskId) && !string.IsNullOrEmpty(step.TaskId) &&
            !string.Equals(activeTaskId, step.TaskId, StringComparison.Ordinal))
            return new(false, "Action taskId does not match the active task.");

        int maxLen = action is "selecttext" or "highlighttext" or "insertcode" or "replacecode" or "deletecode" or "modifydocument" or "updateexcel" or "createofficedocument" or "invoketool" or "message" or "showform" ? MaxCodePayloadLength : MaxTextPayloadLength;
        if (step.Text is { Length: > 0 } txt && txt.Length > maxLen)
            return new(false, $"Text payload exceeds the {maxLen}-character safety limit.");

        int right = virtualLeft + Math.Max(1, virtualWidth);
        int bottom = virtualTop + Math.Max(1, virtualHeight);

        bool InBounds(int x, int y) => x >= virtualLeft && x <= right && y >= virtualTop && y <= bottom;

        if (action is "movepointer" or "click" or "doubleclick" or "rightclick" or "highlight" or "box" or "arrow" or "annotate")
        {
            bool hasCoords = step.X != 0 || step.Y != 0;
            bool hasRef = step.Id > 0 || !string.IsNullOrWhiteSpace(step.Target);
            if (!hasCoords && !hasRef && action is "movepointer" or "click" or "doubleclick" or "rightclick")
                return new(false, $"Action '{action}' requires a target control id, target name, or screen coordinates.");
            if (hasCoords && !InBounds(step.X, step.Y))
                return new(false, $"Coordinates ({step.X},{step.Y}) are outside valid display bounds.");
        }

        if (action == "drag")
        {
            if (!InBounds(step.X, step.Y) || !InBounds(step.X2, step.Y2))
                return new(false, $"Drag coordinates ({step.X},{step.Y})->({step.X2},{step.Y2}) are outside valid display bounds.");
            if (step.X == step.X2 && step.Y == step.Y2)
                return new(false, "Drag start and end coordinates cannot be identical.");
        }

        if (action == "scroll")
        {
            if (step.DeltaY == 0 && step.DeltaX == 0)
                return new(false, "Scroll action requires a non-zero vertical or horizontal delta.");
            if (Math.Abs(step.DeltaY) > MaxScrollDelta || Math.Abs(step.DeltaX) > MaxScrollDelta)
                return new(false, "Scroll delta exceeds safe bounds.");
        }

        if (action == "key" && !KeyCombo.TryParseSequence(step.Text, out _))
            return new(false, $"Invalid key combination '{step.Text}'.");

        if (action == "openurl")
        {
            var raw = step.Text ?? "";
            if (Launcher.NormalizeUrl(raw) is null && Launcher.KnownSite(raw) is null)
                return new(false, $"URL '{raw}' is not a valid http(s) URL or known site.");
        }

        if (action == "openapp")
        {
            var raw = (step.Text ?? step.Label ?? "").Trim();
            if (string.IsNullOrWhiteSpace(raw) || raw.Length > 80 || ShellInjectionRx.IsMatch(raw))
                return new(false, $"App target '{raw}' rejected by safety policy.");
        }

        if (action == "switchwindow" && string.IsNullOrWhiteSpace(step.WindowTitle ?? step.Text ?? step.Label))
            return new(false, "switch_window requires a target window or application name.");

        return new(true);
    }
}
