#if MACCATALYST
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using NanoSky.Abstractions;
using NanoSky.Models;
using NanoSky.Services;
using DisplayInfo = NanoSky.Abstractions.DisplayInfo;

namespace NanoSky.Maui.Platforms.MacCatalyst;

/// <summary>
/// macOS (Mac Catalyst) platform adapter using built-in screencapture, osascript/System Events,
/// and AES-256-GCM key storage (0600 permissions). Requires macOS Screen Recording &amp; Accessibility permissions.
/// </summary>
public static class MacPlatformBundle
{
    public static NanoSky.Maui.Services.PlatformBundle Create()
    {
        var displays = new MacDisplayProvider();
        var capture = new MacScreenCapture(displays);
        var input = new MacDesktopInput();
        var a11y = new MacAccessibilityProvider();
        var secrets = new AesFileSecretProtector();
        var hooks = new MacDesktopHooks(input);
        return new NanoSky.Maui.Services.PlatformBundle(displays, capture, input, a11y, secrets, hooks);
    }

    internal sealed class MacDisplayProvider : IDisplayProvider
    {
        private static readonly DisplayInfo Primary = new(0, "Built-in / Primary Display", 0, 0, 1440, 900, true);
        public IReadOnlyList<DisplayInfo> GetDisplays() => [Primary];
        public DisplayInfo GetSelectedDisplay(int index) => Primary;
    }

    internal sealed class MacScreenCapture : IScreenCapture
    {
        private readonly IDisplayProvider _displays;
        public MacScreenCapture(IDisplayProvider displays) => _displays = displays;

        public CaptureResult Capture(SteeringSpeed speed, IReadOnlyList<IReadOnlyList<(int X, int Y)>>? strokes = null, bool drawGrid = false, int? maxLongEdge = null, long? jpegQuality = null, int displayIndex = 0)
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"nanosky_{Guid.NewGuid():N}.jpg");
            try
            {
                RunProcess("/usr/sbin/screencapture", "-x", "-t", "jpg", tmp);
                var bytes = File.Exists(tmp) ? File.ReadAllBytes(tmp) : Array.Empty<byte>();
                var d = _displays.GetSelectedDisplay(displayIndex);
                return new CaptureResult(bytes, "image/jpeg", d.Width, d.Height, d.Width, d.Height, d.X, d.Y);
            }
            catch { return new CaptureResult(Array.Empty<byte>(), "image/jpeg", 1, 1, 1, 1, 0, 0); }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
        }

        public (CaptureResult Shot, int OriginX, int OriginY) CaptureRegion(int x, int y, int w, int h, bool drawGrid, int displayIndex = 0)
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"nanosky_r_{Guid.NewGuid():N}.jpg");
            try
            {
                RunProcess("/usr/sbin/screencapture", "-x", "-t", "jpg", $"-R{x},{y},{w},{h}", tmp);
                var bytes = File.Exists(tmp) ? File.ReadAllBytes(tmp) : Array.Empty<byte>();
                return (new CaptureResult(bytes, "image/jpeg", w, h, w, h, x, y), x, y);
            }
            catch { return (Capture(SteeringSpeed.Default), x, y); }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CGPoint { public double X; public double Y; }

    private const string CoreGraphicsLib = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [DllImport(CoreGraphicsLib)] private static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint mouseType, CGPoint mouseCursorPosition, uint mouseButton);
    [DllImport(CoreGraphicsLib)] private static extern void CGEventSetIntegerValueField(IntPtr ev, uint field, long value);
    [DllImport(CoreGraphicsLib)] private static extern void CGEventPost(uint tap, IntPtr ev);
    [DllImport(CoreFoundationLib)] private static extern void CFRelease(IntPtr cf);

    internal sealed class MacDesktopInput : IDesktopInput
    {
        private int _lastX, _lastY;
        private static void PostMouse(uint evType, uint btn, double x, double y, long clickState = 1)
        {
            var ev = CGEventCreateMouseEvent(IntPtr.Zero, evType, new CGPoint { X = x, Y = y }, btn);
            if (ev == IntPtr.Zero) return;
            try
            {
                if (clickState > 0) CGEventSetIntegerValueField(ev, 1 /*kCGMouseEventClickState*/, clickState);
                CGEventPost(0 /*kCGHIDEventTap*/, ev);
            }
            finally { CFRelease(ev); }
        }

        public void MovePointer(int x, int y)
        {
            _lastX = x; _lastY = y;
            try { PostMouse(5 /*kCGEventMouseMoved*/, 0, x, y, 0); } catch { }
        }

        public void MoveAndClick(int x, int y)
        {
            MovePointer(x, y);
            Thread.Sleep(20);
            Click(right: false, count: 1);
        }

        public void Click(bool right, int count)
        {
            int clicks = Math.Max(1, count);
            try
            {
                uint dn = right ? 3u /*kCGEventRightMouseDown*/ : 1u /*kCGEventLeftMouseDown*/;
                uint up = right ? 4u /*kCGEventRightMouseUp*/ : 2u /*kCGEventLeftMouseUp*/;
                uint btn = right ? 1u : 0u;
                for (int i = 1; i <= clicks; i++)
                {
                    PostMouse(dn, btn, _lastX, _lastY, i);
                    Thread.Sleep(15);
                    PostMouse(up, btn, _lastX, _lastY, i);
                    if (i < clicks) Thread.Sleep(35);
                }
                return;
            }
            catch { }
            for (int i = 0; i < clicks; i++)
                RunOsascript($"tell application \"System Events\" to click at {{{_lastX}, {_lastY}}}");
        }

        public void Drag(int x1, int y1, int x2, int y2)
        {
            try
            {
                MovePointer(x1, y1);
                Thread.Sleep(25);
                PostMouse(1 /*kCGEventLeftMouseDown*/, 0, x1, y1, 1);
                Thread.Sleep(30);
                const int steps = 12;
                for (int i = 1; i <= steps; i++)
                {
                    double t = i / (double)steps;
                    PostMouse(6 /*kCGEventLeftMouseDragged*/, 0, x1 + (x2 - x1) * t, y1 + (y2 - y1) * t, 0);
                    Thread.Sleep(12);
                }
                PostMouse(2 /*kCGEventLeftMouseUp*/, 0, x2, y2, 1);
                _lastX = x2; _lastY = y2;
            }
            catch { }
        }

        public bool PressKeys(string? combo)
        {
            if (string.IsNullOrWhiteSpace(combo)) return false;
            var chords = combo.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (chords.Length == 0) return false;
            for (int c = 0; c < chords.Length; c++)
            {
                var parts = chords[c].Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                var key = parts[^1].ToLowerInvariant();
                var mods = new List<string>();
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    var l = parts[i].ToLowerInvariant();
                    if (l is "ctrl" or "control" or "cmd" or "command" or "meta") mods.Add("command down");
                    else if (l == "shift") mods.Add("shift down");
                    else if (l is "alt" or "option") mods.Add("option down");
                }
                var usingClause = mods.Count > 0 ? $" using {{{string.Join(", ", mods)}}}" : "";
                var action = key switch
                {
                    "return" or "enter" => "key code 36",
                    "tab" => "key code 48",
                    "esc" or "escape" => "key code 53",
                    "space" => "key code 49",
                    "delete" or "del" or "backspace" => "key code 51",
                    "home" => "key code 115",
                    "up" => "key code 126",
                    "down" => "key code 125",
                    "left" => "key code 123",
                    "right" => "key code 124",
                    _ => $"keystroke \"{EscapeAppleScript(key)}\""
                };
                RunOsascript($"tell application \"System Events\" to {action}{usingClause}");
                if (c < chords.Length - 1) Thread.Sleep(70);
            }
            return true;
        }

        public Task ScrollAsync(int x, int y, int deltaX, int deltaY, CancellationToken token)
        {
            int code = deltaY < 0 ? 121 /*Page Down*/ : 116 /*Page Up*/;
            if (deltaY != 0) RunOsascript($"tell application \"System Events\" to key code {code}");
            return Task.CompletedTask;
        }

        public void TypeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            var lines = normalized.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Length > 0)
                {
                    var segments = line.Split('\t');
                    for (int s = 0; s < segments.Length; s++)
                    {
                        if (segments[s].Length > 0)
                            RunOsascript($"tell application \"System Events\" to keystroke \"{EscapeAppleScript(segments[s])}\"");
                        if (s < segments.Length - 1)
                            RunOsascript("tell application \"System Events\" to key code 48");
                    }
                }
                if (i < lines.Length - 1)
                    RunOsascript("tell application \"System Events\" to key code 36");
            }
        }
    }

    internal sealed class MacAccessibilityProvider : IAccessibilityProvider
    {
        public Task<UiSnapshot> GetSnapshotAsync(int displayIndex, CancellationToken token)
        {
            var title = RunProcess("/usr/bin/osascript", "-e", "tell application \"System Events\" to get name of first application process whose frontmost is true")?.Trim() ?? "macOS";
            return Task.FromResult(new UiSnapshot(title, title, IntPtr.Zero, Array.Empty<UiElement>()));
        }
    }

    internal sealed class MacDesktopHooks : INativeDesktopHooks
    {
        private readonly IDesktopInput _input;
        public MacDesktopHooks(IDesktopInput input) => _input = input;
        public bool SupportsDesktopAutomation => true;
        public string PlatformName => "macOS";
        public byte[]? CaptureScreenSignature(int displayIndex) => null;
        public void OnIdleMemoryTrim() => GC.Collect(2, GCCollectionMode.Optimized, blocking: false);

        public string DescribeWindow(IntPtr hwnd)
        {
            var title = RunProcess("/usr/bin/osascript", "-e", "tell application \"System Events\" to get name of first application process whose frontmost is true")?.Trim();
            return string.IsNullOrWhiteSpace(title) ? "macOS" : $"“{title}”";
        }

        public Task<bool> NavigateBrowserAsync(string? siteOrUrl, string? tabMode, string? browser, CancellationToken ct)
        {
            var url = (siteOrUrl ?? "").Trim();
            if (string.IsNullOrWhiteSpace(url)) return Task.FromResult(false);
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                url = "https://" + url;
            return Task.FromResult(OpenFileInShell(url));
        }

        public Task<bool> LaunchAppOrStartMenuAsync(string name, CancellationToken ct)
        {
            var target = (name ?? "").Trim().ToLowerInvariant() switch
            {
                "notepad" or "editor" or "text editor" => "TextEdit",
                "calculator" or "calc" => "Calculator",
                "terminal" or "bash" or "cmd" => "Terminal",
                "files" or "explorer" or "finder" => "Finder",
                "chrome" or "browser" => "Google Chrome",
                "safari" => "Safari",
                "firefox" => "Firefox",
                _ => (name ?? "").Trim()
            };
            if (string.IsNullOrWhiteSpace(target)) return Task.FromResult(false);
            try
            {
                var psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add("-a");
                psi.ArgumentList.Add(target);
                Process.Start(psi);
                return Task.FromResult(true);
            }
            catch { return Task.FromResult(false); }
        }

        public int MinimizeWindows(string targetApp)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(targetApp))
                {
                    RunOsascript("tell application \"System Events\" to keystroke \"m\" using command down");
                    return 1;
                }
                var safe = EscapeAppleScript(targetApp);
                RunOsascript($"tell application \"System Events\" to set visible of process \"{safe}\" to false");
                return 1;
            }
            catch { return 0; }
        }

        public bool ClearActiveText()
        {
            _input.PressKeys("cmd+a");
            _input.PressKeys("backspace");
            return true;
        }

        public void PressBackspace() => _input.PressKeys("backspace");

        public bool SetClipboardText(string text)
        {
            try
            {
                var psi = new ProcessStartInfo("/usr/bin/pbcopy") { RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
                using var p = Process.Start(psi);
                if (p is null) return false;
                p.StandardInput.Write(text ?? "");
                p.StandardInput.Close();
                p.WaitForExit(1500);
                return p.ExitCode == 0;
            }
            catch { return false; }
        }

        public bool OpenFileInShell(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                var psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add(path);
                Process.Start(psi);
                return true;
            }
            catch { return false; }
        }

        public async Task<(bool Handled, bool Success, string Message)> TryLocalCommandAsync(string prompt, CancellationToken ct)
        {
            var p = (prompt ?? "").Trim();
            var lower = p.ToLowerInvariant();
            if (BrowserCommandParser.TryParseMultiTabClose(p, out var multiClose) && multiClose is not null)
            {
                var browserApp = MapMacAppName(multiClose.Browser ?? "chrome");
                var safeApp = EscapeAppleScript(browserApp);
                var running = RunProcess("/usr/bin/osascript", "-e", $"application \"{safeApp}\" is running")?.Trim();
                if (string.Equals(running, "false", StringComparison.OrdinalIgnoreCase))
                    return (true, false, $"No open {browserApp} window found.");

                RunOsascript($"tell application \"{safeApp}\" to activate");
                await Task.Delay(180, ct);
                if (IsOwnWindowFocused())
                    return (true, false, "Refused to close Nano tab/window.");

                int closed = 0;
                for (int i = 0; i < multiClose.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsOwnWindowFocused()) break;
                    if (multiClose.FromEnd)
                    {
                        _input.PressKeys("cmd+9");
                        await Task.Delay(95, ct);
                    }
                    else if (multiClose.FromStart)
                    {
                        _input.PressKeys("cmd+1");
                        await Task.Delay(95, ct);
                    }
                    if (IsOwnWindowFocused()) break;
                    _input.PressKeys("cmd+w");
                    closed++;
                    await Task.Delay(130, ct);
                }
                return (true, closed > 0, $"Closed {(multiClose.FromEnd ? "last " : multiClose.FromStart ? "first " : "")}{closed} tab{(closed == 1 ? "" : "s")} in {browserApp}.");
            }
            if (BrowserCommandParser.TryParseTabAction(p, out var ta) && ta is not null)
            {
                var combo = ta.Kind switch
                {
                    BrowserTabActionKind.CloseCurrentTab => "cmd+w",
                    BrowserTabActionKind.NewTab => "cmd+t",
                    BrowserTabActionKind.ReopenTab => "cmd+shift+t",
                    BrowserTabActionKind.ReloadTab => "cmd+r",
                    _ => ""
                };
                if (combo.Length > 0)
                {
                    if (!string.IsNullOrWhiteSpace(ta.Browser))
                    {
                        var browserApp = MapMacAppName(ta.Browser);
                        RunOsascript($"tell application \"{EscapeAppleScript(browserApp)}\" to activate");
                        await Task.Delay(150, ct);
                    }
                    else if (ta.Kind == BrowserTabActionKind.CloseCurrentTab)
                    {
                        foreach (var bApp in new[] { "Google Chrome", "Safari", "Microsoft Edge", "Firefox", "Brave Browser" })
                        {
                            var running = RunProcess("/usr/bin/osascript", "-e", $"application \"{bApp}\" is running")?.Trim();
                            if (string.Equals(running, "true", StringComparison.OrdinalIgnoreCase))
                            {
                                RunOsascript($"tell application \"{bApp}\" to activate");
                                await Task.Delay(150, ct);
                                break;
                            }
                        }
                    }
                    if (ta.Kind == BrowserTabActionKind.CloseCurrentTab && IsOwnWindowFocused())
                        return (true, false, "Refused to close Nano tab/window.");
                    _input.PressKeys(combo);
                    return (true, true, ta.Kind == BrowserTabActionKind.CloseCurrentTab ? "Closed the current tab." : $"Sent {combo}.");
                }
            }
            if (BrowserCommandParser.TryParsePageFind(p, out var pf) && pf is not null)
            {
                _input.PressKeys("cmd+f");
                _input.TypeText(pf.SearchPhrase);
                _input.PressKeys("return");
                return (true, true, $"Searched page for “{pf.SearchPhrase}”.");
            }
            if (lower is "minimize" or "minimize window" or "minimize current window")
            {
                MinimizeWindows("");
                return (true, true, "Minimized active window.");
            }
            if (lower is "backspace" or "press backspace")
            {
                PressBackspace();
                return (true, true, "Pressed Backspace.");
            }
            if (lower.StartsWith("type ") && p.Length > 5)
            {
                var txt = p[5..].Trim().Trim('"');
                _input.TypeText(txt);
                return (true, true, $"Typed “{txt}”.");
            }
            if (AppCommandParser.TryParseCloseApp(p, out var closeReq) && closeReq is not null)
            {
                if (closeReq.IsSelfTarget)
                    return (true, false, "Refusing to close Nano itself.");
                var target = MapMacAppName(closeReq.Target);
                if (string.IsNullOrEmpty(target))
                {
                    if (IsOwnWindowFocused())
                        return (true, false, "Refusing to close Nano itself.");
                    RunOsascript("tell application \"System Events\" to keystroke \"w\" using command down");
                    return (true, true, "Closed front window.");
                }
                var safe = EscapeAppleScript(target);
                if (closeReq.SingleWindow)
                    RunOsascript($"tell application \"{safe}\" to if (count of windows) > 0 then close front window");
                else
                    RunOsascript($"tell application \"{safe}\" to quit");
                return (true, true, closeReq.SingleWindow ? $"Closed {target} window." : $"Closed {target}.");
            }
            return (false, false, string.Empty);
        }

        public bool IsOwnWindowFocused()
        {
            var front = RunProcess("/usr/bin/osascript", "-e", "tell application \"System Events\" to get name of first application process whose frontmost is true")?.Trim();
            return AppCommandParser.IsSelfProcessOrTitle(front, front, 0, Environment.ProcessId);
        }

        public bool SwitchToWindow(string query) => SwitchToWindow(query, 1, false);

        public bool SwitchToWindow(string query, int ordinal, bool fromRight)
        {
            if (string.IsNullOrWhiteSpace(query)) return false;
            var target = MapMacAppName(query.Trim());
            if (AppCommandParser.IsSelfProcessOrTitle(target, target, 0, Environment.ProcessId)) return false;
            var safe = EscapeAppleScript(target);
            int ord = Math.Max(1, ordinal);
            if (ord > 1 || fromRight)
            {
                var idxExpr = fromRight ? $"(count of windows) - {ord - 1}" : $"{ord}";
                RunOsascript($"tell application \"{safe}\" to activate");
                RunOsascript($"tell application \"{safe}\" to try\nset wCount to count of windows\nif wCount > 0 then\nset idx to {idxExpr}\nif idx < 1 then set idx to 1\nif idx > wCount then set idx to wCount\nset index of window idx to 1\nend if\nend try");
                return true;
            }
            RunOsascript($"tell application \"{safe}\" to activate");
            return true;
        }

        public Task<(bool Success, string Message)> RestoreTaskbarWindowAsync(
            string? appQuery, int ordinal, bool fromRight, CancellationToken ct)
        {
            var label = string.IsNullOrWhiteSpace(appQuery) ? "active app" : appQuery.Trim();
            if (string.IsNullOrWhiteSpace(appQuery))
                return Task.FromResult((false, "Specify which Dock app window to restore."));
            bool ok = SwitchToWindow(label, ordinal, fromRight);
            return Task.FromResult((ok, ok
                ? $"Restored {label} (#{Math.Max(1, ordinal)} from {(fromRight ? "right" : "left")})."
                : $"Could not restore {label}."));
        }

        private string GetFrontmostAppName()
            => RunProcess("/usr/bin/osascript", "-e", "tell application \"System Events\" to get name of first application process whose frontmost is true")?.Trim() ?? "";

        private async Task GoToLineMacAsync(EditorShortcutProfile profile, int lineNumber, CancellationToken ct)
        {
            _input.PressKeys(profile.GoToLine);
            await Task.Delay(profile.EditorId is "vscode" or "sublime" ? 260 : 220, ct);
            _input.PressKeys("cmd+a");
            await Task.Delay(40, ct);
            _input.TypeText(profile.LineNumberPrefix + lineNumber.ToString());
            await Task.Delay(75, ct);
            _input.PressKeys("enter");
            await Task.Delay(190, ct);
        }

        public async Task<(bool Success, string Message)> InsertCodeAtLineAsync(
            string code, int? lineNumber, string? language, bool format, string? windowQuery, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(code))
                return (false, "No code provided to insert.");

            if (!string.IsNullOrWhiteSpace(windowQuery))
            {
                SwitchToWindow(windowQuery, 1, false);
                await Task.Delay(240, ct);
            }
            if (IsOwnWindowFocused())
                return (false, "Refused to paste code into Nano itself.");

            var front = GetFrontmostAppName();
            var profile = EditorShortcutProfile.Resolve(front, windowQuery ?? front, isMac: true);

            if (lineNumber is int ln && ln > 0)
            {
                await GoToLineMacAsync(profile, ln, ct);
                _input.PressKeys("cmd+left");
                await Task.Delay(40, ct);
                _input.PressKeys("cmd+left");
                await Task.Delay(40, ct);
                _input.PressKeys("enter");
                await Task.Delay(45, ct);
                _input.PressKeys("up");
                await Task.Delay(60, ct);
            }

            var normalized = CodeFormatter.NormalizeMultiLineCode(code, language);
            if (SetClipboardText(normalized))
            {
                await Task.Delay(65, ct);
                _input.PressKeys("cmd+v");
                await Task.Delay(140, ct);
            }
            else
            {
                _input.TypeText(normalized);
            }

            if (format && !string.IsNullOrWhiteSpace(profile.FormatDocument))
            {
                await Task.Delay(140, ct);
                _input.PressKeys(profile.FormatDocument);
                await Task.Delay(160, ct);
            }
            var where = lineNumber is int targetLn && targetLn > 0 ? $" at line {targetLn}" : "";
            return (true, $"Inserted formatted {(language ?? "code")}{where} in {profile.EditorId}.");
        }

        public async Task<(bool Success, string Message)> ReplaceCodeAtLineAsync(
            string code, int? lineNumber, int? endLineNumber, string? findText, string? language, bool format, string? windowQuery, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(code))
                return await DeleteCodeAtLineAsync(lineNumber, endLineNumber, findText, windowQuery, ct);

            if (!string.IsNullOrWhiteSpace(windowQuery))
            {
                SwitchToWindow(windowQuery, 1, false);
                await Task.Delay(240, ct);
            }
            if (IsOwnWindowFocused())
                return (false, "Refused to modify code inside Nano itself.");

            var front = GetFrontmostAppName();
            var profile = EditorShortcutProfile.Resolve(front, windowQuery ?? front, isMac: true);

            if (!string.IsNullOrWhiteSpace(findText) && !(lineNumber is int s1 && endLineNumber is int e1 && e1 > s1))
            {
                if (lineNumber is int startLn && startLn > 0)
                {
                    await GoToLineMacAsync(profile, startLn, ct);
                    _input.PressKeys("cmd+left");
                    await Task.Delay(40, ct);
                }
                if (SetClipboardText(findText))
                {
                    _input.PressKeys(profile.Find);
                    await Task.Delay(200, ct);
                    _input.PressKeys("cmd+a");
                    _input.PressKeys("cmd+v");
                    await Task.Delay(85, ct);
                    _input.PressKeys("enter");
                    await Task.Delay(140, ct);
                    _input.PressKeys("esc");
                    await Task.Delay(85, ct);
                }
            }
            else if (lineNumber is int ln && ln > 0)
            {
                await GoToLineMacAsync(profile, ln, ct);
                _input.PressKeys("cmd+left");
                await Task.Delay(40, ct);
                _input.PressKeys("cmd+left");
                await Task.Delay(40, ct);
                int extraLines = endLineNumber is int eln && eln > ln ? Math.Min(eln - ln, 120) : 0;
                for (int i = 0; i < extraLines; i++)
                {
                    _input.PressKeys("shift+down");
                    await Task.Delay(18, ct);
                }
                _input.PressKeys("cmd+shift+right");
                await Task.Delay(60, ct);
            }

            var normalized = CodeFormatter.NormalizeMultiLineCode(code, language);
            if (SetClipboardText(normalized))
            {
                await Task.Delay(65, ct);
                _input.PressKeys("cmd+v");
                await Task.Delay(140, ct);
            }
            else
            {
                _input.TypeText(normalized);
            }
            if (format && !string.IsNullOrWhiteSpace(profile.FormatDocument))
            {
                await Task.Delay(140, ct);
                _input.PressKeys(profile.FormatDocument);
                await Task.Delay(160, ct);
            }
            return (true, $"Replaced code{(lineNumber is int tln && tln > 0 ? $" at line {tln}" : "")} in {profile.EditorId}.");
        }

        public async Task<(bool Success, string Message)> DeleteCodeAtLineAsync(
            int? lineNumber, int? endLineNumber, string? findText, string? windowQuery, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(windowQuery))
            {
                SwitchToWindow(windowQuery, 1, false);
                await Task.Delay(240, ct);
            }
            if (IsOwnWindowFocused())
                return (false, "Refused to delete code inside Nano itself.");

            var front = GetFrontmostAppName();
            var profile = EditorShortcutProfile.Resolve(front, windowQuery ?? front, isMac: true);

            if (!string.IsNullOrWhiteSpace(findText) && !(lineNumber is int s1 && endLineNumber is int e1 && e1 > s1))
            {
                if (lineNumber is int startLn && startLn > 0)
                {
                    await GoToLineMacAsync(profile, startLn, ct);
                    _input.PressKeys("cmd+left");
                    await Task.Delay(40, ct);
                }
                if (!SetClipboardText(findText))
                    return (false, "Could not access clipboard to locate code to delete.");
                _input.PressKeys(profile.Find);
                await Task.Delay(200, ct);
                _input.PressKeys("cmd+a");
                _input.PressKeys("cmd+v");
                await Task.Delay(85, ct);
                _input.PressKeys("enter");
                await Task.Delay(140, ct);
                _input.PressKeys("esc");
                await Task.Delay(85, ct);
                _input.PressKeys("backspace");
                await Task.Delay(70, ct);
            }
            else if (lineNumber is int ln && ln > 0)
            {
                await GoToLineMacAsync(profile, ln, ct);
                int lineCount = endLineNumber is int eln && eln >= ln ? Math.Min(eln - ln + 1, 120) : 1;
                if (!string.IsNullOrWhiteSpace(profile.DeleteLine) && lineCount <= 15)
                {
                    for (int i = 0; i < lineCount; i++)
                    {
                        _input.PressKeys(profile.DeleteLine);
                        await Task.Delay(55, ct);
                    }
                }
                else
                {
                    _input.PressKeys("cmd+left");
                    await Task.Delay(40, ct);
                    _input.PressKeys("cmd+left");
                    for (int i = 0; i < lineCount - 1; i++)
                    {
                        _input.PressKeys("shift+down");
                        await Task.Delay(18, ct);
                    }
                    _input.PressKeys("cmd+shift+right");
                    await Task.Delay(50, ct);
                    _input.PressKeys("backspace");
                    await Task.Delay(45, ct);
                    _input.PressKeys("backspace");
                    await Task.Delay(60, ct);
                }
            }
            else if (!string.IsNullOrWhiteSpace(profile.DeleteLine))
            {
                _input.PressKeys(profile.DeleteLine);
                await Task.Delay(70, ct);
            }
            else
            {
                _input.PressKeys("cmd+left");
                _input.PressKeys("cmd+shift+right");
                _input.PressKeys("backspace");
                await Task.Delay(60, ct);
            }

            if (!string.IsNullOrWhiteSpace(profile.FormatDocument))
            {
                await Task.Delay(120, ct);
                _input.PressKeys(profile.FormatDocument);
                await Task.Delay(140, ct);
            }

            var where = lineNumber is int targetLn && targetLn > 0
                ? (endLineNumber is int te && te > targetLn ? $" lines {targetLn}-{te}" : $" line {targetLn}")
                : !string.IsNullOrWhiteSpace(findText) ? " matched code" : " current line";
            return (true, $"Deleted{where} in {profile.EditorId}.");
        }

        public async Task<(bool Handled, bool Success, string Message)> TryEditOpenNotepadAsync(
            string operation, string newText, string? findText, string? windowQuery, CancellationToken ct)
        {
            var running = RunProcess("/usr/bin/osascript", "-e", "tell application \"System Events\" to (name of processes) contains \"TextEdit\"")?.Trim();
            if (!string.Equals(running, "true", StringComparison.OrdinalIgnoreCase))
                return (false, false, string.Empty);

            SwitchToWindow("TextEdit", 1, false);
            await Task.Delay(200, ct);
            if (IsOwnWindowFocused())
                return (true, false, "Refused to edit text inside Nano itself.");

            var op = (operation ?? "append").Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
            if (op is "write" or "overwrite")
            {
                _input.PressKeys("cmd+a");
                await Task.Delay(60, ct);
                if (SetClipboardText(newText ?? "")) { await Task.Delay(50, ct); _input.PressKeys("cmd+v"); }
                else _input.TypeText(newText ?? "");
                return (true, true, "Updated content in open TextEdit document.");
            }
            if (op == "clear")
            {
                _input.PressKeys("cmd+a");
                await Task.Delay(50, ct);
                _input.PressKeys("backspace");
                return (true, true, "Cleared open TextEdit document.");
            }
            if (op is "append" or "add")
            {
                _input.PressKeys("cmd+down");
                await Task.Delay(60, ct);
                _input.PressKeys("enter");
                if (SetClipboardText(newText ?? "")) { await Task.Delay(50, ct); _input.PressKeys("cmd+v"); }
                else _input.TypeText(newText ?? "");
                return (true, true, "Appended content in open TextEdit document.");
            }
            if ((op == "replace" || op is "delete" or "remove") && !string.IsNullOrEmpty(findText ?? newText))
            {
                var target = !string.IsNullOrEmpty(findText) ? findText! : newText!;
                if (!SetClipboardText(target)) return (true, false, "Could not set clipboard to find text in TextEdit.");
                _input.PressKeys("cmd+f");
                await Task.Delay(180, ct);
                _input.PressKeys("cmd+a");
                _input.PressKeys("cmd+v");
                await Task.Delay(80, ct);
                _input.PressKeys("enter");
                await Task.Delay(130, ct);
                _input.PressKeys("esc");
                await Task.Delay(80, ct);
                if (op is "delete" or "remove")
                {
                    _input.PressKeys("backspace");
                    return (true, true, "Deleted text in open TextEdit document.");
                }
                if (SetClipboardText(newText ?? "")) { await Task.Delay(50, ct); _input.PressKeys("cmd+v"); }
                else _input.TypeText(newText ?? "");
                return (true, true, "Replaced text in open TextEdit document.");
            }
            return (false, false, string.Empty);
        }

        public async Task<(bool Handled, bool Success, string Message, string Content)> TryReadOpenNotepadAsync(
            string? windowQuery, CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            var running = RunProcess("/usr/bin/osascript", "-e", "tell application \"System Events\" to (name of processes) contains \"TextEdit\"")?.Trim();
            if (!string.Equals(running, "true", StringComparison.OrdinalIgnoreCase))
                return (false, false, string.Empty, string.Empty);
            var text = RunProcess("/usr/bin/osascript", "-e", "tell application \"TextEdit\" to if (count of documents) > 0 then get text of document 1") ?? string.Empty;
            return (true, true, "Read open TextEdit document.", text.Length > 12000 ? text[..12000] + "\n…[truncated]" : text);
        }

        public async Task<(bool Handled, bool Success, string Message)> SelectOrHighlightTextAsync(
            string mode, string? targetApp, string? findText, string? rangeOrRef, int? lineNumber, int? endLineNumber, string? color, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(targetApp))
            {
                SwitchToWindow(targetApp, 1, false);
                await Task.Delay(220, ct);
            }
            if (IsOwnWindowFocused())
                return (true, false, "Refused to select text inside Nano itself.");

            var front = GetFrontmostAppName();
            var profile = EditorShortcutProfile.Resolve(front, targetApp ?? front, isMac: true);
            string verb = mode.Equals("highlight", StringComparison.OrdinalIgnoreCase) ? "Highlighted" : "Selected";

            if (!string.IsNullOrWhiteSpace(findText) && findText.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                _input.PressKeys("cmd+a");
                await Task.Delay(70, ct);
                return (true, true, $"{verb} all text in {profile.EditorId}.");
            }
            if (!string.IsNullOrWhiteSpace(findText) && !(lineNumber is int s1 && endLineNumber is int e1 && e1 > s1))
            {
                if (lineNumber is int startLn && startLn > 0)
                {
                    await GoToLineMacAsync(profile, startLn, ct);
                    _input.PressKeys("cmd+left");
                    await Task.Delay(40, ct);
                }
                if (!SetClipboardText(findText))
                    return (true, false, "Could not access clipboard to select text.");
                _input.PressKeys(profile.Find);
                await Task.Delay(200, ct);
                _input.PressKeys("cmd+a");
                _input.PressKeys("cmd+v");
                await Task.Delay(85, ct);
                _input.PressKeys("enter");
                await Task.Delay(140, ct);
                _input.PressKeys("esc");
                await Task.Delay(80, ct);
                return (true, true, $"{verb} '{findText}' in {profile.EditorId}.");
            }
            if (lineNumber is int ln && ln > 0)
            {
                await GoToLineMacAsync(profile, ln, ct);
                _input.PressKeys("cmd+left");
                await Task.Delay(40, ct);
                _input.PressKeys("cmd+left");
                await Task.Delay(40, ct);
                int extraLines = endLineNumber is int el && el > ln ? Math.Min(el - ln, 120) : 0;
                for (int i = 0; i < extraLines; i++)
                {
                    _input.PressKeys("shift+down");
                    await Task.Delay(18, ct);
                }
                _input.PressKeys("cmd+shift+right");
                await Task.Delay(60, ct);
                return (true, true, extraLines > 0
                    ? $"{verb} lines {ln}-{ln + extraLines} in {profile.EditorId}."
                    : $"{verb} line {ln} in {profile.EditorId}.");
            }

            _input.PressKeys("cmd+a");
            await Task.Delay(70, ct);
            return (true, true, $"{verb} all text in {profile.EditorId}.");
        }

        private static string MapMacAppName(string name) => name.ToLowerInvariant() switch
        {
            "" => "",
            "chrome" or "google chrome" => "Google Chrome",
            "msedge" or "edge" => "Microsoft Edge",
            "firefox" => "Firefox",
            "safari" => "Safari",
            "brave" => "Brave Browser",
            "vscode" or "vs code" or "visual studio code" or "code" => "Visual Studio Code",
            "cursor" => "Cursor",
            "windsurf" => "Windsurf",
            "xcode" => "Xcode",
            "rider" => "Rider",
            "intellij" or "intellij idea" => "IntelliJ IDEA",
            "pycharm" => "PyCharm",
            "webstorm" => "WebStorm",
            "sublime" or "sublime text" => "Sublime Text",
            "word" or "microsoft word" or "winword" => "Microsoft Word",
            "excel" or "microsoft excel" => "Microsoft Excel",
            "notepad" or "editor" or "text editor" or "textedit" => "TextEdit",
            "calculatorapp" or "calculator" or "calc" => "Calculator",
            "explorer" or "finder" => "Finder",
            _ => name
        };
    }

    internal sealed class AesFileSecretProtector : ISecretProtector
    {
        private const string Prefix = "aes:";
        private static readonly string KeyPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NanoSky", ".key");

        public string Protect(string? plain)
        {
            if (string.IsNullOrEmpty(plain) || plain.StartsWith(Prefix, StringComparison.Ordinal)) return plain ?? "";
            try
            {
                var key = GetOrCreateKey();
                var nonce = RandomNumberGenerator.GetBytes(12);
                var data = Encoding.UTF8.GetBytes(plain);
                var cipher = new byte[data.Length];
                var tag = new byte[16];
                using var aes = new AesGcm(key, 16);
                aes.Encrypt(nonce, data, cipher, tag);
                var combined = new byte[12 + 16 + cipher.Length];
                Buffer.BlockCopy(nonce, 0, combined, 0, 12);
                Buffer.BlockCopy(tag, 0, combined, 12, 16);
                Buffer.BlockCopy(cipher, 0, combined, 28, cipher.Length);
                return Prefix + Convert.ToBase64String(combined);
            }
            catch { return plain; }
        }

        public string Unprotect(string? stored)
        {
            if (string.IsNullOrEmpty(stored) || !stored.StartsWith(Prefix, StringComparison.Ordinal)) return stored ?? "";
            try
            {
                var raw = Convert.FromBase64String(stored[Prefix.Length..]);
                if (raw.Length < 28) return "";
                var key = GetOrCreateKey();
                var nonce = raw.AsSpan(0, 12);
                var tag = raw.AsSpan(12, 16);
                var cipher = raw.AsSpan(28);
                var plain = new byte[cipher.Length];
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(nonce, cipher, tag, plain);
                return Encoding.UTF8.GetString(plain);
            }
            catch { return ""; }
        }

        private static byte[] GetOrCreateKey()
        {
            if (File.Exists(KeyPath)) return File.ReadAllBytes(KeyPath);
            Directory.CreateDirectory(Path.GetDirectoryName(KeyPath)!);
            var key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(KeyPath, key);
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(KeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            return key;
        }
    }

    private static string EscapeAppleScript(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static void RunOsascript(string script) => RunProcess("/usr/bin/osascript", "-e", script);

    private static string? RunProcess(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            return output;
        }
        catch { return null; }
    }
}
#endif
