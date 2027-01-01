using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NanoSky.Abstractions;
using NanoSky.Models;
using NanoSky.Services;
using DisplayInfo = NanoSky.Abstractions.DisplayInfo;

namespace NanoSky.Linux;

public sealed record LinuxBundle(
    IDisplayProvider Displays,
    IScreenCapture Capture,
    IDesktopInput Input,
    IAccessibilityProvider Accessibility,
    ISecretProtector SecretProtector,
    LinuxPlatformBundle.LinuxDesktopHooks Hooks,
    IMicCapture Mic,
    ILiveAudioPlayer AudioPlayer);

/// <summary>
/// Native Linux desktop adapter for NanoSky (X11/Wayland-aware).
/// Uses xrandr for displays, scrot/import/gnome-screenshot for screen capture,
/// xdotool for mouse/keyboard/window control, xclip/xsel/wl-copy for clipboard,
/// xdg-open for browser/files, optional arecord/aplay for voice, and AES-256-GCM 0600 secret storage.
/// </summary>
public static class LinuxPlatformBundle
{
    public static LinuxBundle Create()
    {
        var displays = new LinuxDisplayProvider();
        var capture = new LinuxScreenCapture(displays);
        var input = new LinuxDesktopInput();
        var a11y = new LinuxAccessibilityProvider();
        var secrets = new AesFileSecretProtector();
        var hooks = new LinuxDesktopHooks(input);
        var mic = new LinuxMicCapture();
        var audio = new LinuxLiveAudioPlayer();
        return new LinuxBundle(displays, capture, input, a11y, secrets, hooks, mic, audio);
    }

    internal static bool HasCommand(string name)
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) return true;
            }
        }
        catch { }
        return false;
    }

    internal static bool HasDisplayServer =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    internal sealed class LinuxDisplayProvider : IDisplayProvider
    {
        private static readonly Regex XrandrLine = new(
            @"^(?<name>\S+)\s+connected\s+(?<primary>primary\s+)?(?<w>\d+)x(?<h>\d+)\+(?<x>-?\d+)\+(?<y>-?\d+)",
            RegexOptions.Compiled | RegexOptions.Multiline);

        public IReadOnlyList<DisplayInfo> GetDisplays()
        {
            if (HasDisplayServer && HasCommand("xrandr"))
            {
                var raw = RunProcess("xrandr", "--query");
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var list = new List<DisplayInfo>();
                    int idx = 0;
                    foreach (Match m in XrandrLine.Matches(raw))
                    {
                        var name = m.Groups["name"].Value;
                        bool primary = m.Groups["primary"].Success;
                        int w = int.TryParse(m.Groups["w"].Value, out var pw) ? pw : 1280;
                        int h = int.TryParse(m.Groups["h"].Value, out var ph) ? ph : 720;
                        int x = int.TryParse(m.Groups["x"].Value, out var px) ? px : 0;
                        int y = int.TryParse(m.Groups["y"].Value, out var py) ? py : 0;
                        list.Add(new DisplayInfo(idx++, primary ? $"{name} (Primary, {w}×{h})" : $"{name} ({w}×{h})", x, y, w, h, primary));
                    }
                    if (list.Count > 0) return list;
                }
            }
            return [new DisplayInfo(0, "Primary Display (1280×720)", 0, 0, 1280, 720, true)];
        }

        public DisplayInfo GetSelectedDisplay(int index)
        {
            var all = GetDisplays();
            if (index >= 0 && index < all.Count) return all[index];
            return all.FirstOrDefault(d => d.IsPrimary) ?? all[0];
        }
    }

    internal sealed class LinuxScreenCapture : IScreenCapture
    {
        private readonly IDisplayProvider _displays;
        public LinuxScreenCapture(IDisplayProvider displays) => _displays = displays;

        public CaptureResult Capture(SteeringSpeed speed, IReadOnlyList<IReadOnlyList<(int X, int Y)>>? strokes = null, bool drawGrid = false, int? maxLongEdge = null, long? jpegQuality = null, int displayIndex = 0)
        {
            var d = _displays.GetSelectedDisplay(displayIndex);
            var tmp = Path.Combine(Path.GetTempPath(), $"nanosky_{Guid.NewGuid():N}.png");
            try
            {
                if (!CaptureToFile(tmp, null))
                    return new CaptureResult(Array.Empty<byte>(), "image/png", d.Width, d.Height, d.Width, d.Height, d.X, d.Y);

                var bytes = File.Exists(tmp) ? File.ReadAllBytes(tmp) : Array.Empty<byte>();
                return new CaptureResult(bytes, "image/png", d.Width, d.Height, d.Width, d.Height, d.X, d.Y);
            }
            catch
            {
                return new CaptureResult(Array.Empty<byte>(), "image/png", d.Width, d.Height, d.Width, d.Height, d.X, d.Y);
            }
            finally { TryDelete(tmp); }
        }

        public (CaptureResult Shot, int OriginX, int OriginY) CaptureRegion(int x, int y, int w, int h, bool drawGrid, int displayIndex = 0)
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"nanosky_r_{Guid.NewGuid():N}.png");
            try
            {
                int rw = Math.Max(16, w);
                int rh = Math.Max(16, h);
                if (!CaptureToFile(tmp, (x, y, rw, rh)))
                    return (Capture(SteeringSpeed.Default, displayIndex: displayIndex), x, y);

                var bytes = File.Exists(tmp) ? File.ReadAllBytes(tmp) : Array.Empty<byte>();
                return (new CaptureResult(bytes, "image/png", rw, rh, rw, rh, x, y), x, y);
            }
            catch { return (Capture(SteeringSpeed.Default, displayIndex: displayIndex), x, y); }
            finally { TryDelete(tmp); }
        }

        private static bool CaptureToFile(string outPath, (int X, int Y, int W, int H)? region)
        {
            if (!HasDisplayServer) return false;
            if (HasCommand("scrot"))
            {
                if (region is { } r)
                    RunProcess("scrot", "-a", $"{r.X},{r.Y},{r.W},{r.H}", "-o", outPath);
                else
                    RunProcess("scrot", "-o", outPath);
                return File.Exists(outPath) && new FileInfo(outPath).Length > 0;
            }
            if (HasCommand("import"))
            {
                if (region is { } r)
                    RunProcess("import", "-window", "root", "-crop", $"{r.W}x{r.H}+{r.X}+{r.Y}", outPath);
                else
                    RunProcess("import", "-window", "root", outPath);
                return File.Exists(outPath) && new FileInfo(outPath).Length > 0;
            }
            if (HasCommand("gnome-screenshot"))
            {
                RunProcess("gnome-screenshot", "-f", outPath);
                return File.Exists(outPath) && new FileInfo(outPath).Length > 0;
            }
            return false;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    internal sealed class LinuxDesktopInput : IDesktopInput
    {
        private int _lastX, _lastY;
        private readonly bool _hasXdotool = HasCommand("xdotool");

        public (int X, int Y) LastPointer => (_lastX, _lastY);

        public void MovePointer(int x, int y)
        {
            _lastX = x; _lastY = y;
            if (_hasXdotool && HasDisplayServer)
                RunProcess("xdotool", "mousemove", "--sync", x.ToString(), y.ToString());
        }

        public void MoveAndClick(int x, int y)
        {
            MovePointer(x, y);
            Click(right: false, count: 1);
        }

        public void Click(bool right, int count)
        {
            if (!_hasXdotool || !HasDisplayServer) return;
            var btn = right ? "3" : "1";
            var reps = Math.Clamp(count, 1, 3);
            RunProcess("xdotool", "mousemove", "--sync", _lastX.ToString(), _lastY.ToString(),
                "click", "--repeat", reps.ToString(), "--delay", "40", btn);
        }

        public void Drag(int x1, int y1, int x2, int y2)
        {
            if (!_hasXdotool || !HasDisplayServer) return;
            var args = new List<string> { "mousemove", "--sync", x1.ToString(), y1.ToString(), "mousedown", "1" };
            const int steps = 10;
            for (int i = 1; i <= steps; i++)
            {
                double t = i / (double)steps;
                int ix = (int)Math.Round(x1 + (x2 - x1) * t);
                int iy = (int)Math.Round(y1 + (y2 - y1) * t);
                args.Add("mousemove");
                args.Add("--sync");
                args.Add(ix.ToString());
                args.Add(iy.ToString());
            }
            args.Add("mouseup");
            args.Add("1");
            RunProcess("xdotool", args.ToArray());
            _lastX = x2; _lastY = y2;
        }

        public bool PressKeys(string? combo)
        {
            if (string.IsNullOrWhiteSpace(combo) || !_hasXdotool || !HasDisplayServer) return false;
            var chords = combo.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (chords.Length == 0) return false;
            bool any = false;
            for (int c = 0; c < chords.Length; c++)
            {
                var mapped = MapKeyCombo(chords[c]);
                if (string.IsNullOrWhiteSpace(mapped)) continue;
                RunProcess("xdotool", "key", "--clearmodifiers", mapped);
                any = true;
                if (c < chords.Length - 1) Thread.Sleep(70);
            }
            return any;
        }

        public async Task ScrollAsync(int x, int y, int deltaX, int deltaY, CancellationToken token)
        {
            if (!_hasXdotool || !HasDisplayServer) return;
            MovePointer(x, y);
            int vSteps = Math.Clamp(Math.Abs(deltaY) / 120, deltaY == 0 ? 0 : 1, 15);
            int hSteps = Math.Clamp(Math.Abs(deltaX) / 120, deltaX == 0 ? 0 : 1, 10);
            var vBtn = deltaY < 0 ? "5" : "4";
            var hBtn = deltaX < 0 ? "6" : "7";

            for (int i = 0; i < vSteps; i++)
            {
                token.ThrowIfCancellationRequested();
                RunProcess("xdotool", "click", vBtn);
                await Task.Delay(25, token);
            }
            for (int i = 0; i < hSteps; i++)
            {
                token.ThrowIfCancellationRequested();
                RunProcess("xdotool", "click", hBtn);
                await Task.Delay(25, token);
            }
        }

        public void TypeText(string text)
        {
            if (string.IsNullOrEmpty(text) || !_hasXdotool || !HasDisplayServer) return;
            RunProcess("xdotool", "type", "--clearmodifiers", "--delay", "10", text);
        }

        private static string MapKeyCombo(string combo)
        {
            var parts = combo.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var mapped = new List<string>();
            foreach (var p in parts)
            {
                var k = p.ToLowerInvariant() switch
                {
                    "ctrl" or "control" => "ctrl",
                    "alt" or "option" => "alt",
                    "shift" => "shift",
                    "win" or "meta" or "super" or "cmd" or "command" => "super",
                    "enter" or "return" => "Return",
                    "esc" or "escape" => "Escape",
                    "tab" => "Tab",
                    "space" => "space",
                    "backspace" or "bs" => "BackSpace",
                    "delete" or "del" => "Delete",
                    "up" => "Up",
                    "down" => "Down",
                    "left" => "Left",
                    "right" => "Right",
                    "home" => "Home",
                    "end" => "End",
                    "pageup" or "pgup" => "Prior",
                    "pagedown" or "pgdn" => "Next",
                    _ when p.Length == 1 => p.ToLowerInvariant(),
                    _ when Regex.IsMatch(p, "^[fF]([1-9]|1[0-2])$") => "F" + p[1..],
                    _ => p
                };
                mapped.Add(k);
            }
            return string.Join("+", mapped);
        }
    }

    internal sealed class LinuxAccessibilityProvider : IAccessibilityProvider
    {
        public Task<UiSnapshot> GetSnapshotAsync(int displayIndex, CancellationToken token)
        {
            if (!HasDisplayServer || !HasCommand("xdotool"))
                return Task.FromResult(new UiSnapshot("Linux Desktop", "NanoSky", IntPtr.Zero, Array.Empty<UiElement>()));

            var wid = RunProcess("xdotool", "getactivewindow")?.Trim() ?? "";
            var title = wid.Length > 0 ? (RunProcess("xdotool", "getwindowname", wid)?.Trim() ?? "Linux") : "Linux";
            var procName = "unknown";
            if (wid.Length > 0)
            {
                var pid = RunProcess("xdotool", "getwindowpid", wid)?.Trim();
                if (!string.IsNullOrWhiteSpace(pid) && File.Exists($"/proc/{pid}/comm"))
                {
                    try { procName = File.ReadAllText($"/proc/{pid}/comm").Trim(); } catch { }
                }
            }
            IntPtr.TryParse(wid, out var numWid);
            return Task.FromResult(new UiSnapshot(title, procName, new IntPtr(numWid), Array.Empty<UiElement>()));
        }
    }

    public sealed class LinuxDesktopHooks : INativeDesktopHooks
    {
        private readonly LinuxDesktopInput _input;
        private readonly bool _hasXdotool = HasCommand("xdotool");

        internal LinuxDesktopHooks(LinuxDesktopInput input) => _input = input;

        public bool SupportsDesktopAutomation => HasDisplayServer && _hasXdotool;
        public string PlatformName => "Linux";

        public byte[]? CaptureScreenSignature(int displayIndex) => null;
        public void OnIdleMemoryTrim() => GC.Collect(2, GCCollectionMode.Optimized, blocking: false);

        public (int X, int Y) GetCursorPosition()
        {
            if (!_hasXdotool || !HasDisplayServer) return _input.LastPointer;
            var raw = RunProcess("xdotool", "getmouselocation", "--shell");
            if (string.IsNullOrWhiteSpace(raw)) return _input.LastPointer;
            int x = 0, y = 0;
            foreach (var line in raw.Split('\n'))
            {
                if (line.StartsWith("X=") && int.TryParse(line[2..].Trim(), out var px)) x = px;
                if (line.StartsWith("Y=") && int.TryParse(line[2..].Trim(), out var py)) y = py;
            }
            return (x, y);
        }

        public void SetCursorPosition(int x, int y) => _input.MovePointer(x, y);

        public string DescribeWindow(IntPtr hwnd)
        {
            if (hwnd != IntPtr.Zero && _hasXdotool && HasDisplayServer)
            {
                var name = RunProcess("xdotool", "getwindowname", hwnd.ToInt64().ToString())?.Trim();
                if (!string.IsNullOrWhiteSpace(name)) return $"“{name}”";
            }
            return "Linux Desktop";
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
            var lower = (name ?? "").Trim().ToLowerInvariant();
            string[] candidates = lower switch
            {
                "notepad" or "editor" or "text editor" => ["gedit", "gnome-text-editor", "kate", "mousepad"],
                "calculator" or "calc" => ["gnome-calculator", "kcalc", "galculator"],
                "terminal" or "bash" or "cmd" => ["gnome-terminal", "konsole", "xfce4-terminal", "xterm"],
                "files" or "explorer" => ["nautilus", "dolphin", "thunar"],
                "chrome" or "browser" => ["google-chrome", "chromium", "chromium-browser", "firefox"],
                "firefox" => ["firefox"],
                _ => [lower]
            };
            foreach (var c in candidates)
            {
                if (HasCommand(c))
                {
                    StartDetached(c);
                    return Task.FromResult(true);
                }
            }
            return Task.FromResult(false);
        }

        public int MinimizeWindows(string targetApp)
        {
            if (!_hasXdotool || !HasDisplayServer) return 0;
            if (string.IsNullOrWhiteSpace(targetApp))
            {
                RunProcess("xdotool", "getactivewindow", "windowminimize");
                return 1;
            }
            var ids = RunProcess("xdotool", "search", "--name", targetApp)?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (ids is null || ids.Length == 0) return 0;
            int count = 0;
            foreach (var id in ids.Take(5))
            {
                RunProcess("xdotool", "windowminimize", id);
                count++;
            }
            return count;
        }

        public bool ClearActiveText()
        {
            if (!_hasXdotool || !HasDisplayServer) return false;
            _input.PressKeys("ctrl+a");
            _input.PressKeys("backspace");
            return true;
        }

        public void PressBackspace() => _input.PressKeys("backspace");

        public bool SetClipboardText(string text)
        {
            try
            {
                if (HasCommand("xclip")) return WriteStdin("xclip", text, "-selection", "clipboard");
                if (HasCommand("xsel")) return WriteStdin("xsel", text, "--clipboard", "--input");
                if (HasCommand("wl-copy")) return WriteStdin("wl-copy", text);
            }
            catch { }
            return false;
        }

        public bool OpenFileInShell(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                if (HasCommand("xdg-open"))
                {
                    StartDetached("xdg-open", path);
                    return true;
                }
            }
            catch { }
            return false;
        }

        private string? _cachedHostWid;

        public bool IsOwnWindowFocused()
        {
            if (!_hasXdotool || !HasDisplayServer) return false;
            var active = RunProcess("xdotool", "getactivewindow")?.Trim();
            if (string.IsNullOrWhiteSpace(active)) return false;
            var host = FindHostWindowId();
            if (host is not null && active == host) return true;
            var title = RunProcess("xdotool", "getwindowname", active)?.Trim();
            return AppCommandParser.IsSelfProcessOrTitle(null, title, 0, Environment.ProcessId);
        }

        public bool SwitchToWindow(string query) => SwitchToWindow(query, 1, false);

        public bool SwitchToWindow(string query, int ordinal, bool fromRight)
        {
            if (!_hasXdotool || !HasDisplayServer || string.IsNullOrWhiteSpace(query)) return false;
            var matches = ListMatchingWindows(query);
            if (matches.Count == 0) return false;
            var ordered = matches.OrderBy(m => m.X).ThenBy(m => m.Title, StringComparer.OrdinalIgnoreCase).ToList();
            if (fromRight) ordered.Reverse();
            int idx = Math.Clamp(Math.Max(1, ordinal) - 1, 0, ordered.Count - 1);
            var wid = ordered[idx].Wid;
            RunProcess("xdotool", "windowmap", wid);
            RunProcess("xdotool", "windowactivate", wid);
            RunProcess("xdotool", "windowraise", wid);
            return true;
        }

        public Task<(bool Success, string Message)> RestoreTaskbarWindowAsync(
            string? appQuery, int ordinal, bool fromRight, CancellationToken ct)
        {
            if (!_hasXdotool || !HasDisplayServer)
                return Task.FromResult((false, "Window control requires an active X11 display and xdotool."));
            var label = string.IsNullOrWhiteSpace(appQuery) ? "window" : appQuery.Trim();
            var matches = ListMatchingWindows(appQuery);
            if (matches.Count == 0)
                return Task.FromResult((false, $"No open windows matched “{label}”."));
            var ordered = matches.OrderBy(m => m.X).ThenBy(m => m.Title, StringComparer.OrdinalIgnoreCase).ToList();
            if (fromRight) ordered.Reverse();
            int ord = Math.Max(1, ordinal);
            int idx = Math.Clamp(ord - 1, 0, ordered.Count - 1);
            var target = ordered[idx];
            RunProcess("xdotool", "windowmap", target.Wid);
            RunProcess("xdotool", "windowactivate", target.Wid);
            RunProcess("xdotool", "windowraise", target.Wid);
            return Task.FromResult((true, $"Restored {label} (#{ord} from {(fromRight ? "right" : "left")}: “{target.Title}”)."));
        }

        private (string ClassName, string Title) GetActiveWindowMeta()
        {
            if (!_hasXdotool || !HasDisplayServer) return ("", "");
            var active = RunProcess("xdotool", "getactivewindow")?.Trim();
            if (string.IsNullOrWhiteSpace(active)) return ("", "");
            var title = RunProcess("xdotool", "getwindowname", active)?.Trim() ?? "";
            var cls = RunProcess("xdotool", "getwindowclassname", active)?.Trim() ?? "";
            return (cls, title);
        }

        private async Task GoToLineLinuxAsync(EditorShortcutProfile profile, int lineNumber, CancellationToken ct)
        {
            _input.PressKeys(profile.GoToLine);
            await Task.Delay(profile.EditorId is "vscode" or "sublime" ? 260 : 220, ct);
            _input.PressKeys("ctrl+a");
            await Task.Delay(40, ct);
            _input.TypeText(profile.LineNumberPrefix + lineNumber.ToString());
            await Task.Delay(75, ct);
            _input.PressKeys("enter");
            await Task.Delay(190, ct);
        }

        public async Task<(bool Success, string Message)> InsertCodeAtLineAsync(
            string code, int? lineNumber, string? language, bool format, string? windowQuery, CancellationToken ct)
        {
            if (!_hasXdotool || !HasDisplayServer)
                return (false, "Code insertion requires an active X11 display and xdotool.");
            if (string.IsNullOrWhiteSpace(code))
                return (false, "No code provided to insert.");

            if (!string.IsNullOrWhiteSpace(windowQuery))
            {
                SwitchToWindow(windowQuery, 1, false);
                await Task.Delay(240, ct);
            }
            if (IsOwnWindowFocused())
                return (false, "Refused to paste code into Nano itself.");

            var (cls, title) = GetActiveWindowMeta();
            var profile = EditorShortcutProfile.Resolve(cls, string.IsNullOrEmpty(title) ? windowQuery : title, isMac: false);

            if (lineNumber is int ln && ln > 0)
            {
                await GoToLineLinuxAsync(profile, ln, ct);
                _input.PressKeys("home");
                await Task.Delay(40, ct);
                _input.PressKeys("home");
                await Task.Delay(40, ct);
                _input.PressKeys("enter");
                await Task.Delay(45, ct);
                _input.PressKeys("up");
                await Task.Delay(60, ct);
            }

            var normalized = CodeFormatter.NormalizeMultiLineCode(code, language);
            if (SetClipboardText(normalized))
            {
                await Task.Delay(70, ct);
                _input.PressKeys("ctrl+v");
                await Task.Delay(150, ct);
            }
            else
            {
                _input.TypeText(normalized);
            }

            if (format && !string.IsNullOrWhiteSpace(profile.FormatDocument))
            {
                await Task.Delay(140, ct);
                _input.PressKeys(profile.FormatDocument);
                await Task.Delay(150, ct);
            }
            var where = lineNumber is int targetLn && targetLn > 0 ? $" at line {targetLn}" : "";
            return (true, $"Inserted formatted {(language ?? "code")}{where} in {profile.EditorId}.");
        }

        public async Task<(bool Success, string Message)> ReplaceCodeAtLineAsync(
            string code, int? lineNumber, int? endLineNumber, string? findText, string? language, bool format, string? windowQuery, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(code))
                return await DeleteCodeAtLineAsync(lineNumber, endLineNumber, findText, windowQuery, ct);

            if (!_hasXdotool || !HasDisplayServer)
                return (false, "Code replacement requires an active X11 display and xdotool.");

            if (!string.IsNullOrWhiteSpace(windowQuery))
            {
                SwitchToWindow(windowQuery, 1, false);
                await Task.Delay(240, ct);
            }
            if (IsOwnWindowFocused())
                return (false, "Refused to modify code inside Nano itself.");

            var (cls, title) = GetActiveWindowMeta();
            var profile = EditorShortcutProfile.Resolve(cls, string.IsNullOrEmpty(title) ? windowQuery : title, isMac: false);

            if (!string.IsNullOrWhiteSpace(findText) && !(lineNumber is int s1 && endLineNumber is int e1 && e1 > s1))
            {
                if (lineNumber is int startLn && startLn > 0)
                {
                    await GoToLineLinuxAsync(profile, startLn, ct);
                    _input.PressKeys("home");
                    await Task.Delay(40, ct);
                }
                if (SetClipboardText(findText))
                {
                    _input.PressKeys(profile.Find);
                    await Task.Delay(200, ct);
                    _input.PressKeys("ctrl+a");
                    _input.PressKeys("ctrl+v");
                    await Task.Delay(85, ct);
                    _input.PressKeys("enter");
                    await Task.Delay(140, ct);
                    _input.PressKeys("esc");
                    await Task.Delay(85, ct);
                }
            }
            else if (lineNumber is int ln && ln > 0)
            {
                await GoToLineLinuxAsync(profile, ln, ct);
                _input.PressKeys("home");
                await Task.Delay(40, ct);
                _input.PressKeys("home");
                await Task.Delay(40, ct);
                int extraLines = endLineNumber is int eln && eln > ln ? Math.Min(eln - ln, 120) : 0;
                for (int i = 0; i < extraLines; i++)
                {
                    _input.PressKeys("shift+down");
                    await Task.Delay(18, ct);
                }
                _input.PressKeys("shift+end");
                await Task.Delay(60, ct);
            }

            var normalized = CodeFormatter.NormalizeMultiLineCode(code, language);
            if (SetClipboardText(normalized))
            {
                await Task.Delay(70, ct);
                _input.PressKeys("ctrl+v");
                await Task.Delay(150, ct);
            }
            else
            {
                _input.TypeText(normalized);
            }
            if (format && !string.IsNullOrWhiteSpace(profile.FormatDocument))
            {
                await Task.Delay(140, ct);
                _input.PressKeys(profile.FormatDocument);
                await Task.Delay(150, ct);
            }
            return (true, $"Replaced code{(lineNumber is int tln && tln > 0 ? $" at line {tln}" : "")} in {profile.EditorId}.");
        }

        public async Task<(bool Success, string Message)> DeleteCodeAtLineAsync(
            int? lineNumber, int? endLineNumber, string? findText, string? windowQuery, CancellationToken ct)
        {
            if (!_hasXdotool || !HasDisplayServer)
                return (false, "Code deletion requires an active X11 display and xdotool.");

            if (!string.IsNullOrWhiteSpace(windowQuery))
            {
                SwitchToWindow(windowQuery, 1, false);
                await Task.Delay(240, ct);
            }
            if (IsOwnWindowFocused())
                return (false, "Refused to delete code inside Nano itself.");

            var (cls, title) = GetActiveWindowMeta();
            var profile = EditorShortcutProfile.Resolve(cls, string.IsNullOrEmpty(title) ? windowQuery : title, isMac: false);

            if (!string.IsNullOrWhiteSpace(findText) && !(lineNumber is int s1 && endLineNumber is int e1 && e1 > s1))
            {
                if (lineNumber is int startLn && startLn > 0)
                {
                    await GoToLineLinuxAsync(profile, startLn, ct);
                    _input.PressKeys("home");
                    await Task.Delay(40, ct);
                }
                if (!SetClipboardText(findText))
                    return (false, "Could not access clipboard to locate code to delete.");
                _input.PressKeys(profile.Find);
                await Task.Delay(200, ct);
                _input.PressKeys("ctrl+a");
                _input.PressKeys("ctrl+v");
                await Task.Delay(85, ct);
                _input.PressKeys("enter");
                await Task.Delay(140, ct);
                _input.PressKeys("esc");
                await Task.Delay(85, ct);
                _input.PressKeys("delete");
                await Task.Delay(70, ct);
            }
            else if (lineNumber is int ln && ln > 0)
            {
                await GoToLineLinuxAsync(profile, ln, ct);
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
                    _input.PressKeys("home");
                    await Task.Delay(40, ct);
                    _input.PressKeys("home");
                    for (int i = 0; i < lineCount - 1; i++)
                    {
                        _input.PressKeys("shift+down");
                        await Task.Delay(18, ct);
                    }
                    _input.PressKeys("shift+end");
                    await Task.Delay(50, ct);
                    _input.PressKeys("delete");
                    await Task.Delay(45, ct);
                    _input.PressKeys("delete");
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
                _input.PressKeys("home");
                _input.PressKeys("home");
                _input.PressKeys("shift+end");
                _input.PressKeys("delete");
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
            if (!_hasXdotool || !HasDisplayServer)
                return (false, false, string.Empty);

            string[] candidates = !string.IsNullOrWhiteSpace(windowQuery)
                ? new[] { windowQuery!, "gedit", "kate", "mousepad", "xed", "pluma", "notepad" }
                : new[] { "gedit", "kate", "mousepad", "xed", "pluma", "notepad" };

            bool focused = false;
            foreach (var q in candidates)
            {
                if (SwitchToWindow(q, 1, false)) { focused = true; break; }
            }
            if (!focused) return (false, false, string.Empty);

            await Task.Delay(200, ct);
            if (IsOwnWindowFocused())
                return (true, false, "Refused to edit text inside Nano itself.");

            var op = (operation ?? "append").Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
            if (op is "write" or "overwrite")
            {
                _input.PressKeys("ctrl+a");
                await Task.Delay(60, ct);
                if (SetClipboardText(newText ?? "")) { await Task.Delay(60, ct); _input.PressKeys("ctrl+v"); }
                else _input.TypeText(newText ?? "");
                return (true, true, "Updated content in open text editor window.");
            }
            if (op == "clear")
            {
                ClearActiveText();
                return (true, true, "Cleared open text editor window.");
            }
            if (op is "append" or "add")
            {
                _input.PressKeys("ctrl+end");
                await Task.Delay(60, ct);
                _input.PressKeys("enter");
                if (SetClipboardText(newText ?? "")) { await Task.Delay(60, ct); _input.PressKeys("ctrl+v"); }
                else _input.TypeText(newText ?? "");
                return (true, true, "Appended content in open text editor window.");
            }
            if ((op == "replace" || op is "delete" or "remove") && !string.IsNullOrEmpty(findText ?? newText))
            {
                var target = !string.IsNullOrEmpty(findText) ? findText! : newText!;
                if (!SetClipboardText(target)) return (true, false, "Could not set clipboard to find text in editor.");
                _input.PressKeys("ctrl+f");
                await Task.Delay(180, ct);
                _input.PressKeys("ctrl+a");
                _input.PressKeys("ctrl+v");
                await Task.Delay(80, ct);
                _input.PressKeys("enter");
                await Task.Delay(130, ct);
                _input.PressKeys("esc");
                await Task.Delay(80, ct);
                if (op is "delete" or "remove")
                {
                    _input.PressKeys("delete");
                    return (true, true, "Deleted text in open text editor window.");
                }
                if (SetClipboardText(newText ?? "")) { await Task.Delay(60, ct); _input.PressKeys("ctrl+v"); }
                else _input.TypeText(newText ?? "");
                return (true, true, "Replaced text in open text editor window.");
            }
            return (false, false, string.Empty);
        }

        public async Task<(bool Handled, bool Success, string Message)> SelectOrHighlightTextAsync(
            string mode, string? targetApp, string? findText, string? rangeOrRef, int? lineNumber, int? endLineNumber, string? color, CancellationToken ct)
        {
            if (!_hasXdotool || !HasDisplayServer)
                return (true, false, "Selecting/highlighting text on Linux requires an active X11 display and xdotool.");

            if (!string.IsNullOrWhiteSpace(targetApp))
            {
                SwitchToWindow(targetApp, 1, false);
                await Task.Delay(220, ct);
            }
            if (IsOwnWindowFocused())
                return (true, false, "Refused to select text inside Nano itself.");

            var (cls, title) = GetActiveWindowMeta();
            var profile = EditorShortcutProfile.Resolve(cls, string.IsNullOrEmpty(title) ? targetApp : title, isMac: false);
            string verb = mode.Equals("highlight", StringComparison.OrdinalIgnoreCase) ? "Highlighted" : "Selected";

            if (!string.IsNullOrWhiteSpace(findText) && findText.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                _input.PressKeys("ctrl+a");
                await Task.Delay(70, ct);
                return (true, true, $"{verb} all text in {profile.EditorId}.");
            }
            if (!string.IsNullOrWhiteSpace(findText) && !(lineNumber is int s1 && endLineNumber is int e1 && e1 > s1))
            {
                if (lineNumber is int startLn && startLn > 0)
                {
                    await GoToLineLinuxAsync(profile, startLn, ct);
                    _input.PressKeys("home");
                    await Task.Delay(40, ct);
                }
                if (!SetClipboardText(findText))
                    return (true, false, "Could not access clipboard to select text.");
                _input.PressKeys(profile.Find);
                await Task.Delay(200, ct);
                _input.PressKeys("ctrl+a");
                _input.PressKeys("ctrl+v");
                await Task.Delay(85, ct);
                _input.PressKeys("enter");
                await Task.Delay(140, ct);
                _input.PressKeys("esc");
                await Task.Delay(80, ct);
                return (true, true, $"{verb} '{findText}' in {profile.EditorId}.");
            }
            if (lineNumber is int ln && ln > 0)
            {
                await GoToLineLinuxAsync(profile, ln, ct);
                _input.PressKeys("home");
                await Task.Delay(40, ct);
                _input.PressKeys("home");
                await Task.Delay(40, ct);
                int extraLines = endLineNumber is int el && el > ln ? Math.Min(el - ln, 120) : 0;
                for (int i = 0; i < extraLines; i++)
                {
                    _input.PressKeys("shift+down");
                    await Task.Delay(18, ct);
                }
                _input.PressKeys("shift+end");
                await Task.Delay(60, ct);
                return (true, true, extraLines > 0
                    ? $"{verb} lines {ln}-{ln + extraLines} in {profile.EditorId}."
                    : $"{verb} line {ln} in {profile.EditorId}.");
            }

            _input.PressKeys("ctrl+a");
            await Task.Delay(70, ct);
            return (true, true, $"{verb} all text in {profile.EditorId}.");
        }

        private List<(string Wid, string Title, int X)> ListMatchingWindows(string? query)
        {
            var hostWid = FindHostWindowId();
            var norm = (query ?? "").Trim().ToLowerInvariant();
            var results = new List<(string Wid, string Title, int X)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            if (HasCommand("wmctrl"))
            {
                var raw = RunProcess("wmctrl", "-lxG");
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var parts = Regex.Split(line, @"\s+", RegexOptions.None);
                        if (parts.Length < 8) continue;
                        if (!ulong.TryParse(parts[0].Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out var decId))
                            continue;
                        var wid = decId.ToString();
                        if (wid == hostWid) continue;
                        int x = int.TryParse(parts[2], out var px) ? px : 0;
                        var wmCls = parts[6];
                        var title = string.Join(' ', parts.Skip(8));
                        if (AppCommandParser.IsSelfProcessOrTitle(wmCls, title, 0, Environment.ProcessId)) continue;
                        if (norm.Length > 0 &&
                            !wmCls.Contains(norm, StringComparison.OrdinalIgnoreCase) &&
                            !title.Contains(norm, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (seen.Add(wid)) results.Add((wid, title, x));
                    }
                    if (results.Count > 0) return results;
                }
            }

            var candidateIds = new HashSet<string>(StringComparer.Ordinal);
            if (norm.Length > 0)
            {
                foreach (var flag in new[] { "--class", "--name" })
                {
                    var found = RunProcess("xdotool", "search", flag, norm);
                    if (string.IsNullOrWhiteSpace(found)) continue;
                    foreach (var id in found.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        candidateIds.Add(id);
                }
            }
            else
            {
                var found = RunProcess("xdotool", "search", "--onlyvisible", "--name", ".");
                if (!string.IsNullOrWhiteSpace(found))
                    foreach (var id in found.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        candidateIds.Add(id);
            }

            foreach (var wid in candidateIds)
            {
                if (wid == hostWid || !seen.Add(wid)) continue;
                var title = RunProcess("xdotool", "getwindowname", wid)?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(title) || AppCommandParser.IsSelfProcessOrTitle(null, title, 0, Environment.ProcessId)) continue;
                var pos = GetWindowPosition(wid);
                results.Add((wid, title, pos?.X ?? 0));
            }
            return results;
        }

        public async Task<(bool Handled, bool Success, string Message)> TryLocalCommandAsync(string prompt, CancellationToken ct)
        {
            if (!SupportsDesktopAutomation) return (false, false, string.Empty);
            var p = (prompt ?? "").Trim();
            var lower = p.ToLowerInvariant();

            if (BrowserCommandParser.TryParseMultiTabClose(p, out var multiClose) && multiClose is not null)
            {
                var targetWid = FindBrowserWindowId(multiClose.Browser);
                if (targetWid is null)
                    return (true, false, $"No open {multiClose.Browser ?? "browser"} window found.");

                RunProcess("xdotool", "windowmap", targetWid);
                RunProcess("xdotool", "windowactivate", targetWid);
                RunProcess("xdotool", "windowraise", targetWid);
                await Task.Delay(160, ct);
                if (IsOwnWindowFocused())
                    return (true, false, "Refused to close Nano tab/window.");

                int closed = 0;
                for (int i = 0; i < multiClose.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var titleNow = RunProcess("xdotool", "getwindowname", targetWid);
                    if (string.IsNullOrWhiteSpace(titleNow)) break;

                    var activeNow = RunProcess("xdotool", "getactivewindow")?.Trim();
                    if (activeNow != targetWid)
                    {
                        RunProcess("xdotool", "windowactivate", targetWid);
                        await Task.Delay(110, ct);
                    }
                    if (IsOwnWindowFocused()) break;

                    if (multiClose.FromEnd)
                    {
                        _input.PressKeys("ctrl+9");
                        await Task.Delay(95, ct);
                    }
                    else if (multiClose.FromStart)
                    {
                        _input.PressKeys("ctrl+1");
                        await Task.Delay(95, ct);
                    }

                    if (IsOwnWindowFocused()) break;
                    _input.PressKeys("ctrl+w");
                    closed++;
                    await Task.Delay(130, ct);
                }

                return (true, closed > 0, closed > 0
                    ? $"Closed {(multiClose.FromEnd ? "last " : multiClose.FromStart ? "first " : "")}{closed} tab{(closed == 1 ? "" : "s")} in {multiClose.Browser ?? "browser"}."
                    : "Could not close browser tabs.");
            }

            if (BrowserCommandParser.TryParseTabAction(p, out var ta) && ta is not null)
            {
                var combo = ta.Kind switch
                {
                    BrowserTabActionKind.CloseCurrentTab => "ctrl+w",
                    BrowserTabActionKind.NewTab => "ctrl+t",
                    BrowserTabActionKind.ReopenTab => "ctrl+shift+t",
                    BrowserTabActionKind.ReloadTab => "ctrl+r",
                    BrowserTabActionKind.NextTab => "ctrl+Tab",
                    BrowserTabActionKind.PreviousTab => "ctrl+shift+Tab",
                    BrowserTabActionKind.Back => "alt+Left",
                    BrowserTabActionKind.Forward => "alt+Right",
                    _ => ""
                };
                if (combo.Length > 0)
                {
                    var targetWid = FindBrowserWindowId(ta.Browser);
                    if (ta.Browser is not null && targetWid is null)
                        return (true, false, $"No open {ta.Browser} window found.");
                    if (targetWid is not null)
                    {
                        RunProcess("xdotool", "windowmap", targetWid);
                        RunProcess("xdotool", "windowactivate", targetWid);
                        RunProcess("xdotool", "windowraise", targetWid);
                        await Task.Delay(140, ct);
                    }
                    if (ta.Kind == BrowserTabActionKind.CloseCurrentTab && IsOwnWindowFocused())
                        return (true, false, "Refused to close Nano tab/window.");
                    _input.PressKeys(combo);
                    return (true, true, ta.Kind == BrowserTabActionKind.CloseCurrentTab ? "Closed the current tab." : $"Sent {combo}.");
                }
            }
            if (BrowserCommandParser.TryParsePageFind(p, out var pf) && pf is not null)
            {
                _input.PressKeys("ctrl+f");
                _input.TypeText(pf.SearchPhrase);
                _input.PressKeys("enter");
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

                var hostWid = FindHostWindowId();
                var target = closeReq.Target;
                if (string.IsNullOrEmpty(target))
                {
                    var active = RunProcess("xdotool", "getactivewindow")?.Trim();
                    if (string.IsNullOrWhiteSpace(active) || active == hostWid)
                        return (true, false, "No non-Nano active window to close.");
                    var activeTitle = RunProcess("xdotool", "getwindowname", active)?.Trim();
                    if (AppCommandParser.IsSelfProcessOrTitle(null, activeTitle, 0, Environment.ProcessId))
                        return (true, false, "Refusing to close Nano itself.");
                    RunProcess("xdotool", "windowclose", active);
                    return (true, true, "Closed the active window.");
                }

                // Never pkill chrome (would kill NanoSky's own Chromium --app window!).
                // Search visible windows by title/class and skip hostWid + any window titled "NanoSky".
                var candidates = new HashSet<string>(StringComparer.Ordinal);
                foreach (var flag in new[] { "--class", "--name" })
                {
                    var found = RunProcess("xdotool", "search", "--onlyvisible", flag, target);
                    if (string.IsNullOrWhiteSpace(found)) continue;
                    foreach (var wid in found.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        candidates.Add(wid);
                }

                int closed = 0;
                foreach (var wid in candidates.Reverse())
                {
                    if (wid == hostWid) continue;
                    var title = RunProcess("xdotool", "getwindowname", wid)?.Trim();
                    if (AppCommandParser.IsSelfProcessOrTitle(null, title, 0, Environment.ProcessId)) continue;
                    RunProcess("xdotool", "windowclose", wid);
                    closed++;
                    if (closeReq.SingleWindow) break;
                }
                return (true, closed > 0, closed > 0
                    ? (closeReq.SingleWindow ? $"Closed {target} window." : $"Closed {target}.")
                    : $"No open window matched {target}.");
            }
            return (false, false, string.Empty);
        }

        private string? FindBrowserWindowId(string? browser)
        {
            if (!_hasXdotool || !HasDisplayServer) return null;
            var hostWid = FindHostWindowId();
            var targets = string.IsNullOrWhiteSpace(browser)
                ? new[] { "chrome", "chromium", "firefox", "brave", "edge", "opera", "vivaldi" }
                : (browser.ToLowerInvariant() switch
                {
                    "chrome" => new[] { "chrome", "chromium" },
                    "edge" => new[] { "msedge", "edge" },
                    var b => new[] { b }
                });

            var active = RunProcess("xdotool", "getactivewindow")?.Trim();
            foreach (bool onlyVisible in new[] { true, false })
            {
                foreach (var t in targets)
                {
                    var found = onlyVisible
                        ? (RunProcess("xdotool", "search", "--onlyvisible", "--class", t) ?? "")
                        : (RunProcess("xdotool", "search", "--class", t) ?? "");
                    var list = found.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (active is not null && list.Contains(active, StringComparer.Ordinal) && active != hostWid)
                    {
                        var atitle = RunProcess("xdotool", "getwindowname", active)?.Trim();
                        if (!AppCommandParser.IsSelfProcessOrTitle(null, atitle, 0, Environment.ProcessId))
                            return active;
                    }
                    foreach (var wid in list.Reverse())
                    {
                        if (wid == hostWid) continue;
                        var title = RunProcess("xdotool", "getwindowname", wid)?.Trim();
                        if (AppCommandParser.IsSelfProcessOrTitle(null, title, 0, Environment.ProcessId)) continue;
                        if (!string.IsNullOrWhiteSpace(title)) return wid;
                    }
                }
            }
            return null;
        }

        // Helpers to control the NanoSky Linux floating UI & flyout windows via X11 xdotool / _MOTIF_WM_HINTS
        public (int X, int Y)? BeginHostDrag()
        {
            _cachedHostWid = FindHostWindowId();
            return _cachedHostWid is null ? null : GetWindowPosition(_cachedHostWid);
        }

        public (int X, int Y)? GetWindowPosition(string wid)
        {
            if (!_hasXdotool || !HasDisplayServer || string.IsNullOrWhiteSpace(wid)) return null;
            var geom = RunProcess("xdotool", "getwindowgeometry", "--shell", wid);
            if (string.IsNullOrWhiteSpace(geom)) return null;
            int x = 0, y = 0;
            bool gotX = false, gotY = false;
            foreach (var line in geom.Split('\n'))
            {
                if (line.StartsWith("X=") && int.TryParse(line[2..].Trim(), out var px)) { x = px; gotX = true; }
                if (line.StartsWith("Y=") && int.TryParse(line[2..].Trim(), out var py)) { y = py; gotY = true; }
            }
            return (gotX && gotY) ? (x, y) : null;
        }

        public void MoveWindowById(string? wid, int x, int y)
        {
            if (!string.IsNullOrWhiteSpace(wid) && _hasXdotool && HasDisplayServer)
                RunProcess("xdotool", "windowmove", wid, x.ToString(), y.ToString());
        }

        public void ResizeWindowById(string? wid, int w, int h)
        {
            if (!string.IsNullOrWhiteSpace(wid) && _hasXdotool && HasDisplayServer)
                RunProcess("xdotool", "windowsize", wid, Math.Clamp(w, 280, 800).ToString(), Math.Clamp(h, 70, 600).ToString());
        }

        public void MoveHostWindow(int x, int y)
        {
            var wid = _cachedHostWid ?? FindHostWindowId();
            if (wid is not null) RunProcess("xdotool", "windowmove", wid, x.ToString(), y.ToString());
        }

        public void ResizeHostWindow(int w, int h)
        {
            var wid = _cachedHostWid ?? FindHostWindowId();
            if (wid is not null) RunProcess("xdotool", "windowsize", wid, Math.Clamp(w, 340, 800).ToString(), Math.Clamp(h, 70, 600).ToString());
        }

        public void MinimizeHostWindow()
        {
            var wid = FindHostWindowId();
            if (wid is not null) RunProcess("xdotool", "windowminimize", wid);
        }

        public void RestoreHostWindow()
        {
            var wid = _cachedHostWid ?? FindHostWindowId();
            if (wid is not null)
            {
                RunProcess("xdotool", "windowactivate", wid);
                RunProcess("xdotool", "windowsize", wid, "380", "74");
            }
        }

        public void CloseWindowById(string wid)
        {
            if (!string.IsNullOrWhiteSpace(wid) && _hasXdotool && HasDisplayServer)
                RunProcess("xdotool", "windowclose", wid);
        }

        public string? FindNewestFlyoutWindowId()
        {
            if (!_hasXdotool || !HasDisplayServer) return null;
            var byTitle = RunProcess("xdotool", "search", "--onlyvisible", "--name", "^NanoSky Flyout$");
            if (!string.IsNullOrWhiteSpace(byTitle))
                return byTitle.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
            var ids = RunProcess("xdotool", "search", "--onlyvisible", "--class", "NanoSkyFlyout");
            if (string.IsNullOrWhiteSpace(ids)) return null;
            return ids.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        }

        public async Task<string?> ConfigureFramelessWindowAsync(string wmClass, bool isFlyout, int flyW, int flyH)
        {
            if (!_hasXdotool || !HasDisplayServer) return null;
            string? wid = null;
            var hostWid = isFlyout ? FindHostWindowId() : null;
            for (int i = 0; i < 20; i++)
            {
                var found = isFlyout
                    ? (RunProcess("xdotool", "search", "--onlyvisible", "--name", "^NanoSky Flyout$")
                       ?? RunProcess("xdotool", "search", "--onlyvisible", "--class", wmClass))
                    : RunProcess("xdotool", "search", "--onlyvisible", "--class", wmClass);
                if (!string.IsNullOrWhiteSpace(found))
                {
                    var cand = found.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .LastOrDefault(id => id != hostWid);
                    if (!string.IsNullOrEmpty(cand)) { wid = cand; break; }
                }
                await Task.Delay(120);
            }
            if (string.IsNullOrEmpty(wid)) return null;

            StripWindowDecorations(wid, isFlyout ? 0.985 : 0.96);
            if (HasCommand("wmctrl"))
                RunProcess("wmctrl", "-i", "-r", wid, "-b", "add,above");
            RunProcess("xdotool", "windowraise", wid);

            if (isFlyout)
            {
                int cw = Math.Clamp(flyW, 268, 900);
                int ch = Math.Clamp(flyH, 226, 735);
                RunProcess("xdotool", "windowsize", wid, cw.ToString(), ch.ToString());
                hostWid ??= FindHostWindowId();
                var hp = hostWid is not null ? GetWindowPosition(hostWid) : null;
                if (hp is { } pos)
                {
                    int nx = Math.Max(8, pos.X + (380 - cw) / 2);
                    int ny = pos.Y + 84;
                    RunProcess("xdotool", "windowmove", wid, nx.ToString(), ny.ToString());
                }
            }
            return wid;
        }

        private static void StripWindowDecorations(string wid, double opacity = 0.96)
        {
            if (string.IsNullOrWhiteSpace(wid)) return;
            if (HasCommand("xprop"))
                RunProcess("xprop", "-id", wid, "-f", "_MOTIF_WM_HINTS", "32c", "-set", "_MOTIF_WM_HINTS", "0x2, 0x0, 0x0, 0x0, 0x0");
            if (ulong.TryParse(wid, out var xwin) && xwin != 0)
                TrySetMotifHintsAndOpacityViaX11(xwin, opacity);
        }

        private static void TrySetMotifHintsAndOpacityViaX11(ulong xwin, double opacity)
        {
            IntPtr dpy = IntPtr.Zero;
            try
            {
                dpy = XOpenDisplay(IntPtr.Zero);
                if (dpy == IntPtr.Zero) return;
                var atom = XInternAtom(dpy, "_MOTIF_WM_HINTS", onlyIfExists: false);
                if (atom != IntPtr.Zero)
                {
                    // MWM_HINTS_DECORATIONS (1 << 1 = 2), decorations = 0 -> frameless borderless window without WM titlebar
                    nint[] hints = [2, 0, 0, 0, 0];
                    XChangeProperty(dpy, (nint)xwin, atom, atom, 32, 0 /*PropModeReplace*/, hints, hints.Length);
                }
                var opAtom = XInternAtom(dpy, "_NET_WM_WINDOW_OPACITY", onlyIfExists: false);
                if (opAtom != IntPtr.Zero)
                {
                    uint val = (uint)Math.Round(Math.Clamp(opacity, 0.10, 1.0) * uint.MaxValue);
                    nint[] opData = [(nint)val];
                    XChangeProperty(dpy, (nint)xwin, opAtom, (IntPtr)6 /*XA_CARDINAL*/, 32, 0 /*PropModeReplace*/, opData, 1);
                }
                XFlush(dpy);
            }
            catch { }
            finally
            {
                if (dpy != IntPtr.Zero) try { XCloseDisplay(dpy); } catch { }
            }
        }

        [System.Runtime.InteropServices.DllImport("libX11.so.6")]
        private static extern IntPtr XOpenDisplay(IntPtr display);
        [System.Runtime.InteropServices.DllImport("libX11.so.6", CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
        private static extern IntPtr XInternAtom(IntPtr display, string atomName, bool onlyIfExists);
        [System.Runtime.InteropServices.DllImport("libX11.so.6")]
        private static extern int XChangeProperty(IntPtr display, nint w, IntPtr property, IntPtr type, int format, int mode, nint[] data, int nelements);
        [System.Runtime.InteropServices.DllImport("libX11.so.6")]
        private static extern int XFlush(IntPtr display);
        [System.Runtime.InteropServices.DllImport("libX11.so.6")]
        private static extern int XCloseDisplay(IntPtr display);

        private string? FindHostWindowId()
        {
            if (!_hasXdotool || !HasDisplayServer) return null;
            // Exact title match avoids accidentally targeting a browser tab whose title mentions "NanoSky"
            var ids = RunProcess("xdotool", "search", "--name", "^NanoSky$");
            if (string.IsNullOrWhiteSpace(ids)) return null;
            return ids.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        }
    }

    internal sealed class LinuxMicCapture : IMicCapture
    {
        private readonly UtteranceDetector _detector = new(1.8);
        private Process? _proc;
        private CancellationTokenSource? _cts;

        public LinuxMicCapture()
        {
            _detector.CountdownTick += s => PauseCountdownTick?.Invoke(s);
            _detector.UtteranceReady += pcm => UtteranceReady?.Invoke(WavUtil.Build(pcm, pcm.Length, UtteranceDetector.SampleRate));
            _detector.SpeechStateChanged += sp => SpeechStateChanged?.Invoke(sp);
        }

        public bool IsSupported => HasCommand("arecord");
        public bool IsRecording => _proc is { HasExited: false };
        public bool DetectorEnabled { get; set; } = true;

        public event Action<int>? PauseCountdownTick;
        public event Action<byte[]>? UtteranceReady;
        public event Action<bool>? SpeechStateChanged;
        public event Action<byte[]>? ChunkCaptured;
        public event Action<string>? Warning;

        public void SetPauseSeconds(double seconds) => _detector.SetPauseSeconds(seconds);
        public void SetSuppressed(bool suppressed) => _detector.SetSuppressed(suppressed);

        public bool Start(out string? error)
        {
            error = null;
            if (!IsSupported) { error = "arecord not installed; using browser Web Speech fallback."; return false; }
            if (IsRecording) return true;
            try
            {
                _cts = new CancellationTokenSource();
                var psi = new ProcessStartInfo("arecord")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                foreach (var a in new[] { "-q", "-f", "S16_LE", "-r", "16000", "-c", "1", "-t", "raw" })
                    psi.ArgumentList.Add(a);
                _proc = Process.Start(psi);
                if (_proc is null) { error = "Failed to launch arecord."; return false; }

                var ct = _cts.Token;
                var stream = _proc.StandardOutput.BaseStream;
                _ = Task.Run(async () =>
                {
                    var buf = new byte[3200];
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            int n = await stream.ReadAsync(buf, ct);
                            if (n <= 0) break;
                            var chunk = buf.AsSpan(0, n).ToArray();
                            ChunkCaptured?.Invoke(chunk);
                            if (DetectorEnabled) _detector.Feed(chunk, n);
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { Warning?.Invoke($"Mic stopped: {ex.Message}"); }
                }, ct);
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        public void Stop()
        {
            try { _cts?.Cancel(); _cts?.Dispose(); } catch { }
            _cts = null;
            try { if (_proc is { HasExited: false }) _proc.Kill(true); _proc?.Dispose(); } catch { }
            _proc = null;
        }

        public void Dispose() => Stop();
    }

    internal sealed class LinuxLiveAudioPlayer : ILiveAudioPlayer
    {
        private Process? _aplay;
        private readonly object _lock = new();
        private long _lastWriteTick;
        public bool IsSupported => HasCommand("aplay");
        public bool IsPlaying
        {
            get
            {
                if (_aplay is { HasExited: false }) return true;
                long last = Interlocked.Read(ref _lastWriteTick);
                return last != 0 && (Environment.TickCount64 - last) < 400;
            }
        }

        public void Enqueue(byte[] pcm24k)
        {
            if (!IsSupported || pcm24k.Length == 0) return;
            lock (_lock)
            {
                try
                {
                    if (_aplay is null || _aplay.HasExited)
                    {
                        var psi = new ProcessStartInfo("aplay")
                        {
                            RedirectStandardInput = true,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        foreach (var a in new[] { "-q", "-f", "S16_LE", "-r", "24000", "-c", "1", "-t", "raw" })
                            psi.ArgumentList.Add(a);
                        _aplay = Process.Start(psi);
                    }
                    _aplay?.StandardInput.BaseStream.Write(pcm24k, 0, pcm24k.Length);
                    _aplay?.StandardInput.BaseStream.Flush();
                    Interlocked.Exchange(ref _lastWriteTick, Environment.TickCount64);
                }
                catch { Clear(); }
            }
        }

        public void Flush()
        {
            lock (_lock)
            {
                try { _aplay?.StandardInput.Close(); } catch { }
                Interlocked.Exchange(ref _lastWriteTick, Environment.TickCount64);
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                try { if (_aplay is { HasExited: false }) _aplay.Kill(true); _aplay?.Dispose(); } catch { }
                _aplay = null;
                Interlocked.Exchange(ref _lastWriteTick, 0);
            }
        }

        public void Dispose() => Clear();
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
                var plain = new byte[raw.Length - 28];
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(raw.AsSpan(0, 12), raw.AsSpan(28), raw.AsSpan(12, 16), plain);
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

    private static string? RunProcess(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(2500);
            return output;
        }
        catch { return null; }
    }

    private static void StartDetached(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi);
    }

    private static bool WriteStdin(string file, string input, params string[] args)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        if (p is null) return false;
        p.StandardInput.Write(input);
        p.StandardInput.Close();
        p.WaitForExit(1500);
        return p.ExitCode == 0;
    }
}
