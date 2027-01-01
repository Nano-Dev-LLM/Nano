using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using NanoSky.Services;

namespace NanoSky.Linux;

/// <summary>
/// Cross-platform Linux desktop host for NanoSky.
/// Shares 100% of NanoSky.Core and the exact same NanoSky.Maui/Resources/Raw/WebUI assets,
/// bridged over loopback HTTP + WebSocket with a compact 380x74 capsule and standalone theme-matched
/// 85%-opacity flyout windows (Confirm, Input, Annotation, Message, Draw Pad, Inspect).
/// </summary>
public static class Program
{
    private static readonly string[] BrowserCandidates = ["google-chrome", "chromium", "chromium-browser", "microsoft-edge"];

    public static async Task<int> Main(string[] args)
    {
        int port = 0;
        bool noBrowser = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--no-browser" || args[i] == "--headless") noBrowser = true;
            else if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out var p)) { port = p; i++; }
        }
        if (port <= 0) port = PickFreePort();

        var webRoot = Path.Combine(AppContext.BaseDirectory, "WebUI");
        if (!Directory.Exists(webRoot))
        {
            Console.Error.WriteLine($"WebUI directory not found at {webRoot}");
            return 1;
        }

        var bundle = LinuxPlatformBundle.Create();
        var configStore = new LlmConfigStore(bundle.SecretProtector);
        using var controller = new NanoSkyShellController(
            bundle.Displays,
            bundle.Capture,
            bundle.Input,
            bundle.Accessibility,
            configStore,
            hooks: bundle.Hooks,
            mic: bundle.Mic,
            audioPlayer: bundle.AudioPlayer);

        var sockets = new ConcurrentDictionary<string, WebSocket>();
        var flyouts = new ConcurrentDictionary<string, string>();
        var flyoutWids = new ConcurrentDictionary<string, string>();
        var confirmFlyouts = new ConcurrentDictionary<string, string>();
        var flyoutDragOrigin = new ConcurrentDictionary<string, (int WinX, int WinY, int StartSX, int StartSY)>();
        string activeTheme = "midnight";
        int dragStartX = 0, dragStartY = 0;
        var baseUrl = $"http://127.0.0.1:{port}/";
        var cachedHtmlBytes = Encoding.UTF8.GetBytes(BuildInlinedHtml(webRoot));
        var exitTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; exitTcs.TrySetResult(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => exitTcs.TrySetResult();

        static (int Width, int Height) ComputeFlyoutBounds(string type, JsonElement root)
        {
            static int CountLines(string? s, int charsPerLine, bool preserveLongLines = false)
            {
                if (string.IsNullOrWhiteSpace(s)) return 1;
                int total = 0;
                foreach (var seg in s.Replace("\r", "").Split('\n'))
                    total += preserveLongLines ? 1 : Math.Max(1, (int)Math.Ceiling(seg.Length / (double)Math.Max(18, charsPerLine)));
                return Math.Max(1, total);
            }

            if (type == "draw_pad") return (480, 390);

            string text;
            int minW, minH, chromeW, chromeH, lineH;
            double avgW;
            bool preserveLines = false;

            if (type == "confirm")
            {
                var a = root.TryGetProperty("actionDescription", out var ae) ? ae.GetString() ?? "" : "";
                var ap = root.TryGetProperty("targetApplication", out var ape) ? ape.GetString() ?? "" : "";
                var tg = root.TryGetProperty("targetControl", out var te) ? te.GetString() ?? "" : "";
                var rs = root.TryGetProperty("reasons", out var re) && re.ValueKind == JsonValueKind.Array
                    ? string.Join("; ", re.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()))
                    : "";
                text = $"{a}\n{ap}\n{tg}\n{rs}";
                minW = 400; minH = 236; chromeW = 112; chromeH = 168; lineH = 20; avgW = 7.1;
            }
            else if (type == "input")
            {
                text = root.TryGetProperty("prompt", out var pe) ? pe.GetString() ?? "" : "";
                int chCnt = root.TryGetProperty("choices", out var ce) && ce.ValueKind == JsonValueKind.Array ? ce.GetArrayLength() : 0;
                minW = 360; minH = chCnt > 0 ? 182 : 140; chromeW = 58;
                chromeH = (string.IsNullOrWhiteSpace(text) ? 98 : 128) + (chCnt > 0 ? 38 : 0);
                lineH = 19; avgW = 7.1;
            }
            else if (type == "inspect_result")
            {
                text = root.TryGetProperty("content", out var cte) ? cte.GetString() ?? "" : "";
                minW = 420; minH = 190; chromeW = 58; chromeH = 92; lineH = 17; avgW = 6.7; preserveLines = true;
            }
            else
            {
                var htmlRaw = root.TryGetProperty("html", out var he) && he.ValueKind == JsonValueKind.String ? he.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(htmlRaw))
                {
                    text = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(
                        System.Text.RegularExpressions.Regex.Replace(htmlRaw, @"<\s*(/?)(?:br|p|div|tr|li|h[1-6]|pre|hr)\b[^<>]*>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
                        @"</?[a-zA-Z][a-zA-Z0-9:-]*(?:\s[^<>]*)?/?>", ""));
                    preserveLines = htmlRaw.Contains("<pre", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    text = root.TryGetProperty("message", out var me) ? me.GetString() ?? "" : "";
                }
                minW = 280;
                minH = 240;
                chromeW = 72; chromeH = 96; lineH = 20; avgW = preserveLines ? 7.8 : 7.4;
            }

            int longestLine = 20;
            foreach (var seg in text.Replace("\r", "").Split('\n'))
                if (seg.Length > longestLine) longestLine = seg.Length;

            int naturalContentW = (int)Math.Ceiling(longestLine * avgW) + 28;
            int contentW = Math.Clamp(naturalContentW, Math.Max(200, minW - chromeW), 820);
            int w = contentW + chromeW;
            int charsPerLine = Math.Max(22, (int)Math.Floor(Math.Max(160, contentW - 24) / avgW));
            int lines = CountLines(text, charsPerLine, preserveLines);
            int contentH = Math.Clamp(lines * lineH + 28, Math.Max(150, minH - chromeH), 605);
            int h = contentH + chromeH;
            return (w, h);
        }

        void Broadcast(string json)
        {
            if (json.Contains("\"theme\"", StringComparison.Ordinal) ||
                json.Contains("\"confirm\"", StringComparison.Ordinal) ||
                json.Contains("\"dismiss_confirm\"", StringComparison.Ordinal) ||
                json.Contains("\"input\"", StringComparison.Ordinal) ||
                json.Contains("\"annotation\"", StringComparison.Ordinal) ||
                json.Contains("\"message\"", StringComparison.Ordinal) ||
                json.Contains("\"draw_pad\"", StringComparison.Ordinal) ||
                json.Contains("\"inspect_result\"", StringComparison.Ordinal))
            {
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("type", out var tEl))
                    {
                        var type = (tEl.GetString() ?? "").ToLowerInvariant();
                        if (type == "theme" && root.TryGetProperty("theme", out var thEl))
                            activeTheme = thEl.GetString() ?? activeTheme;
                        else if (type == "settings" && root.TryGetProperty("settings", out var sEl) &&
                                 sEl.TryGetProperty("theme", out var sthEl))
                            activeTheme = sthEl.GetString() ?? activeTheme;
                        else if (type == "dismiss_confirm")
                        {
                            var rid = root.TryGetProperty("requestId", out var rEl) ? rEl.GetString() : null;
                            if (!string.IsNullOrEmpty(rid) && confirmFlyouts.TryRemove(rid, out var fidToClose))
                            {
                                flyouts.TryRemove(fidToClose, out _);
                                if (flyoutWids.TryRemove(fidToClose, out var widToClose))
                                    bundle.Hooks.CloseWindowById(widToClose);
                            }
                        }
                        else if (type is "confirm" or "input" or "annotation" or "message" or "draw_pad" or "inspect_result" &&
                                 !noBrowser && LinuxPlatformBundle.HasDisplayServer && FindBrowser() is not null)
                        {
                            var fid = Guid.NewGuid().ToString("N")[..12];
                            flyouts[fid] = json;
                            if (type == "confirm" && root.TryGetProperty("requestId", out var crEl) && crEl.GetString() is { Length: > 0 } rid)
                                confirmFlyouts[rid] = fid;
                            var (fw, fh) = ComputeFlyoutBounds(type, root);
                            LaunchFlyoutWindow($"{baseUrl}flyout?id={fid}&theme={Uri.EscapeDataString(activeTheme)}", fw, fh, fid, bundle.Hooks, flyoutWids);
                            return;
                        }
                    }
                }
                catch { }
            }

            var bytes = Encoding.UTF8.GetBytes(json);
            foreach (var kv in sockets)
            {
                var ws = kv.Value;
                if (ws.State != WebSocketState.Open) { sockets.TryRemove(kv.Key, out _); continue; }
                _ = Task.Run(async () =>
                {
                    try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
                    catch { sockets.TryRemove(kv.Key, out _); }
                });
            }
        }

        controller.PostToJs += Broadcast;

        async Task HandleIncomingJsonAsync(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (root.TryGetProperty("type", out var tp))
                {
                    var type = (tp.GetString() ?? "").ToLowerInvariant();
                    switch (type)
                    {
                        case "set_theme":
                            if (root.TryGetProperty("theme", out var thEl))
                                activeTheme = thEl.GetString() ?? activeTheme;
                            break;
                        case "drag_start":
                        {
                            var pos = bundle.Hooks.BeginHostDrag();
                            if (pos is { } p) { dragStartX = p.X; dragStartY = p.Y; }
                            return;
                        }
                        case "drag_move":
                        {
                            int dx = root.TryGetProperty("dx", out var dxEl) && dxEl.TryGetInt32(out var xVal) ? xVal : 0;
                            int dy = root.TryGetProperty("dy", out var dyEl) && dyEl.TryGetInt32(out var yVal) ? yVal : 0;
                            bundle.Hooks.MoveHostWindow(dragStartX + dx, dragStartY + dy);
                            return;
                        }
                        case "resize_window":
                        {
                            bool expanded = root.TryGetProperty("expanded", out var ex) && ex.GetBoolean();
                            int w = root.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wv) ? wv : (expanded ? 560 : 380);
                            int h = root.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hv) ? hv : (expanded ? 495 : 74);
                            bundle.Hooks.ResizeHostWindow(Math.Max(340, w), Math.Max(70, h));
                            return;
                        }
                        case "minimize_window":
                            bundle.Hooks.MinimizeHostWindow();
                            return;
                        case "restore_window":
                            bundle.Hooks.RestoreHostWindow();
                            return;
                        case "close_window":
                            exitTcs.TrySetResult();
                            return;
                    }
                }
            }
            catch { }
            await controller.HandleJsMessageAsync(raw);
        }

        using var listener = new HttpListener();
        listener.Prefixes.Add(baseUrl);
        listener.Start();

        var serverTask = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var path = ctx.Request.Url?.AbsolutePath ?? "/";
                        if (ctx.Request.IsWebSocketRequest && path == "/ws")
                        {
                            var wsCtx = await ctx.AcceptWebSocketAsync(null);
                            var ws = wsCtx.WebSocket;
                            var id = Guid.NewGuid().ToString("N");
                            sockets[id] = ws;
                            var buf = new byte[32 * 1024];
                            var ms = new MemoryStream();
                            try
                            {
                                while (ws.State == WebSocketState.Open)
                                {
                                    var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                                    if (r.MessageType == WebSocketMessageType.Close)
                                    {
                                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                                        break;
                                    }
                                    ms.Write(buf, 0, r.Count);
                                    if (r.EndOfMessage)
                                    {
                                        var json = Encoding.UTF8.GetString(ms.ToArray());
                                        ms.SetLength(0);
                                        await HandleIncomingJsonAsync(json);
                                    }
                                }
                            }
                            finally
                            {
                                sockets.TryRemove(id, out _);
                                ms.Dispose();
                                ws.Dispose();
                            }
                            return;
                        }

                        if (path == "/api/msg" && ctx.Request.HttpMethod == "POST")
                        {
                            using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                            var body = await sr.ReadToEndAsync();
                            await HandleIncomingJsonAsync(body);
                            ctx.Response.StatusCode = 200;
                            ctx.Response.Close();
                            return;
                        }

                        if (path == "/flyout")
                        {
                            var fid = ctx.Request.QueryString["id"] ?? "";
                            var theme = ctx.Request.QueryString["theme"] ?? activeTheme;
                            if (!flyouts.TryGetValue(fid, out var payloadJson))
                            {
                                ctx.Response.StatusCode = 404;
                                ctx.Response.Close();
                                return;
                            }
                            var pageBytes = Encoding.UTF8.GetBytes(BuildFlyoutHtml(fid, theme, payloadJson));
                            ctx.Response.ContentType = "text/html; charset=utf-8";
                            ctx.Response.Headers["Cache-Control"] = "no-store";
                            await ctx.Response.OutputStream.WriteAsync(pageBytes);
                            ctx.Response.Close();
                            return;
                        }

                        if (path == "/api/flyout-result" && ctx.Request.HttpMethod == "POST")
                        {
                            using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                            var body = await sr.ReadToEndAsync();
                            var fid = ctx.Request.QueryString["id"] ?? "";
                            if (!string.IsNullOrEmpty(fid))
                            {
                                flyouts.TryRemove(fid, out _);
                                flyoutWids.TryRemove(fid, out _);
                                flyoutDragOrigin.TryRemove(fid, out _);
                            }
                            if (!string.IsNullOrWhiteSpace(body))
                                await controller.HandleJsMessageAsync(body);
                            ctx.Response.StatusCode = 200;
                            ctx.Response.Close();
                            return;
                        }

                        if (path == "/api/flyout-drag" && ctx.Request.HttpMethod == "POST")
                        {
                            using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                            var body = await sr.ReadToEndAsync();
                            if (!string.IsNullOrWhiteSpace(body))
                            {
                                using var doc = JsonDocument.Parse(body);
                                var root = doc.RootElement;
                                var fid = root.TryGetProperty("fid", out var fEl) ? fEl.GetString() ?? "" : "";
                                var action = root.TryGetProperty("action", out var aEl) ? aEl.GetString() ?? "" : "";
                                int sx = root.TryGetProperty("sx", out var sxEl) && sxEl.TryGetInt32(out var sxv) ? sxv : 0;
                                int sy = root.TryGetProperty("sy", out var syEl) && syEl.TryGetInt32(out var syv) ? syv : 0;
                                if (!string.IsNullOrEmpty(fid))
                                {
                                    if (!flyoutWids.TryGetValue(fid, out var wid) || string.IsNullOrEmpty(wid))
                                    {
                                        wid = bundle.Hooks.FindNewestFlyoutWindowId() ?? "";
                                        if (!string.IsNullOrEmpty(wid)) flyoutWids[fid] = wid;
                                    }
                                    if (!string.IsNullOrEmpty(wid))
                                    {
                                        if (action == "start")
                                        {
                                            var pos = bundle.Hooks.GetWindowPosition(wid);
                                            if (pos is { } p)
                                                flyoutDragOrigin[fid] = (p.X, p.Y, sx, sy);
                                        }
                                        else if (action == "move" && flyoutDragOrigin.TryGetValue(fid, out var o))
                                        {
                                            bundle.Hooks.MoveWindowById(wid, o.WinX + (sx - o.StartSX), o.WinY + (sy - o.StartSY));
                                        }
                                        else if (action == "end")
                                        {
                                            flyoutDragOrigin.TryRemove(fid, out _);
                                        }
                                    }
                                }
                            }
                            ctx.Response.StatusCode = 200;
                            ctx.Response.Close();
                            return;
                        }

                        if (path == "/api/flyout-resize" && ctx.Request.HttpMethod == "POST")
                        {
                            using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                            var body = await sr.ReadToEndAsync();
                            if (!string.IsNullOrWhiteSpace(body))
                            {
                                using var doc = JsonDocument.Parse(body);
                                var root = doc.RootElement;
                                var fid = root.TryGetProperty("fid", out var fEl) ? fEl.GetString() ?? "" : "";
                                int rw = root.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wv) ? Math.Clamp(wv, 268, 900) : 380;
                                int rh = root.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hv) ? Math.Clamp(hv, 226, 735) : 240;
                                if (!string.IsNullOrEmpty(fid))
                                {
                                    if (!flyoutWids.TryGetValue(fid, out var wid) || string.IsNullOrEmpty(wid))
                                    {
                                        wid = bundle.Hooks.FindNewestFlyoutWindowId() ?? "";
                                        if (!string.IsNullOrEmpty(wid)) flyoutWids[fid] = wid;
                                    }
                                    if (!string.IsNullOrEmpty(wid))
                                        bundle.Hooks.ResizeWindowById(wid, rw, rh);
                                }
                            }
                            ctx.Response.StatusCode = 200;
                            ctx.Response.Close();
                            return;
                        }

                        if (path is "/" or "/index.html")
                        {
                            ctx.Response.ContentType = "text/html; charset=utf-8";
                            ctx.Response.Headers["Cache-Control"] = "no-store";
                            await ctx.Response.OutputStream.WriteAsync(cachedHtmlBytes);
                            ctx.Response.Close();
                            return;
                        }

                        if (path == "/favicon.ico")
                        {
                            ctx.Response.StatusCode = 204;
                            ctx.Response.Close();
                            return;
                        }

                        ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
                    }
                    catch { try { ctx.Response.Close(); } catch { } }
                });
            }
        });

        Console.WriteLine($"NanoSky Linux host listening at {baseUrl}");
        if (!noBrowser)
        {
            LaunchAppWindow(baseUrl);
            _ = Task.Run(() => bundle.Hooks.ConfigureFramelessWindowAsync("NanoSky", isFlyout: false, 380, 74));
        }

        await exitTcs.Task;
        controller.PostToJs -= Broadcast;
        try { listener.Stop(); } catch { }
        try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        return 0;
    }

    private static string BuildInlinedHtml(string webRoot)
    {
        var html = File.ReadAllText(Path.Combine(webRoot, "index.html"));
        var css = File.ReadAllText(Path.Combine(webRoot, "nanosky-ui.css"));
        var voiceJs = File.ReadAllText(Path.Combine(webRoot, "nanosky-voice.js"));
        var appJs = File.ReadAllText(Path.Combine(webRoot, "nanosky-app.js"));

        const string wsShim = """
<script>
(function () {
  var q = [];
  var ws = null;
  function connect() {
    var proto = location.protocol === "https:" ? "wss://" : "ws://";
    ws = new WebSocket(proto + location.host + "/ws");
    ws.onopen = function () {
      while (q.length > 0 && ws.readyState === 1) ws.send(q.shift());
    };
    ws.onmessage = function (ev) {
      if (window.nanoskyReceive) window.nanoskyReceive(ev.data);
    };
    ws.onclose = function () { setTimeout(connect, 1200); };
  }
  window.nanoskyHostSend = function (raw) {
    if (ws && ws.readyState === 1) ws.send(raw);
    else q.push(raw);
  };
  connect();
})();
</script>
""";

        return html
            .Replace("<link rel=\"stylesheet\" href=\"nanosky-ui.css\" />", $"<style>{css}</style>{wsShim}", StringComparison.OrdinalIgnoreCase)
            .Replace("<script src=\"nanosky-voice.js\"></script>", $"<script>{voiceJs}</script>", StringComparison.OrdinalIgnoreCase)
            .Replace("<script src=\"nanosky-app.js\"></script>", $"<script>{appJs}</script>", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildFlyoutHtml(string flyoutId, string theme, string payloadJson)
    {
        var t = (theme ?? "midnight").Trim().ToLowerInvariant();
        var safeTheme = t is "emerald" or "nord" or "light" ? t : "midnight";
        var (winBorder, cardGrad, inputBg, dockBg, dockBorder, border, bevelHi, bevelLo, text, muted, accent, accentBg, accentSoft, ok, okBg, danger, dangerBg, dangerSoft) = safeTheme switch
        {
            "emerald" => (
                "#030605",
                "linear-gradient(180deg, rgba(20, 32, 27, 0.96), rgba(11, 18, 15, 0.98))",
                "rgba(9, 15, 13, 0.84)",
                "rgba(5, 9, 8, 0.82)",
                "rgba(255, 255, 255, 0.08)",
                "rgba(52, 211, 153, 0.22)",
                "rgba(236, 253, 245, 0.22)",
                "rgba(0, 0, 0, 0.55)",
                "#ecfdf5", "#8fb3a5", "#10b981", "#047857", "rgba(16, 185, 129, 0.18)",
                "#34d399", "rgba(16, 185, 129, 0.16)", "#f43f5e", "#9f1239", "rgba(244, 63, 94, 0.18)"
            ),
            "nord" => (
                "#0d1017",
                "linear-gradient(180deg, rgba(40, 47, 63, 0.96), rgba(26, 31, 42, 0.98))",
                "rgba(22, 27, 36, 0.84)",
                "rgba(14, 17, 24, 0.82)",
                "rgba(255, 255, 255, 0.08)",
                "rgba(136, 192, 208, 0.22)",
                "rgba(236, 239, 244, 0.20)",
                "rgba(0, 0, 0, 0.52)",
                "#eceff4", "#a0aec0", "#88c0d0", "#4c6f94", "rgba(136, 192, 208, 0.18)",
                "#a3be8c", "rgba(163, 190, 140, 0.16)", "#bf616a", "#8e3e46", "rgba(191, 97, 106, 0.18)"
            ),
            "light" => (
                "#94a3b8",
                "linear-gradient(180deg, rgba(250, 252, 255, 0.98), rgba(236, 242, 249, 0.96))",
                "rgba(255, 255, 255, 0.88)",
                "rgba(226, 232, 240, 0.82)",
                "rgba(15, 23, 42, 0.10)",
                "rgba(148, 163, 184, 0.45)",
                "rgba(255, 255, 255, 0.95)",
                "rgba(15, 23, 42, 0.10)",
                "#0f172a", "#64748b", "#0284c7", "#0369a1", "rgba(2, 132, 199, 0.14)",
                "#16a34a", "rgba(22, 163, 74, 0.14)", "#dc2626", "#b91c1c", "rgba(220, 38, 38, 0.14)"
            ),
            _ => (
                "#04060a",
                "linear-gradient(180deg, rgba(22, 28, 43, 0.96), rgba(11, 15, 25, 0.98))",
                "rgba(10, 14, 24, 0.84)",
                "rgba(5, 8, 15, 0.82)",
                "rgba(255, 255, 255, 0.08)",
                "rgba(148, 163, 184, 0.22)",
                "rgba(255, 255, 255, 0.22)",
                "rgba(0, 0, 0, 0.58)",
                "#f1f5f9", "#8fa2bf", "#38bdf8", "#0369a1", "rgba(56, 189, 248, 0.18)",
                "#22c55e", "rgba(34, 197, 94, 0.16)", "#ef4444", "#b91c1c", "rgba(239, 68, 68, 0.18)"
            )
        };
        var escapedId = JsonSerializer.Serialize(flyoutId);
        var safeJson = payloadJson.Replace("</", "<\\/", StringComparison.Ordinal);

        return $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<title>NanoSky Flyout</title>
<style>
*{box-sizing:border-box;margin:0;padding:0}
html,body{width:100%;height:100%;background:{{winBorder}};color:{{text}};font-family:-apple-system,BlinkMacSystemFont,"SF Pro Text","SF Pro Display",system-ui,"Segoe UI",Roboto,sans-serif;font-size:12.5px;-webkit-font-smoothing:antialiased;overflow:hidden}
.wrap{width:100%;height:100%;padding:2px;display:flex;align-items:stretch;justify-content:stretch}
.card{position:relative;width:100%;height:100%;background:{{cardGrad}};border-radius:14px;border:1.5px solid {{winBorder}};box-shadow:inset 0 1px 0 {{bevelHi}},inset 0 -1px 0 {{bevelLo}},0 14px 30px rgba(0,0,0,0.44);padding:11px 13px;display:flex;flex-direction:column;gap:8px;min-width:0;min-height:0;cursor:grab}
.card:active{cursor:grabbing}
.card-close{position:absolute;top:8px;right:8px;z-index:5;width:20px;height:20px;padding:0;border-radius:6px;background:{{dockBg}};border:1px solid {{border}};border-top-color:{{bevelHi}};color:{{muted}};display:inline-flex;align-items:center;justify-content:center;font-size:12px;font-weight:700;line-height:1;cursor:pointer;box-shadow:inset 0 1px 0 rgba(255,255,255,0.14)}
.card-close:hover{background:{{accentSoft}};border-color:{{bevelHi}};color:{{text}}}
.card-close:focus-visible{outline:none;border-color:{{accent}};box-shadow:0 0 0 2px {{accentSoft}};color:{{text}}}
.status-row{display:inline-flex;align-items:center;gap:7px;min-width:0}
.risk{font-size:9px;font-weight:700;letter-spacing:0.05em;padding:2px 8px;border-radius:6px;background:{{dangerSoft}};border:1px solid {{danger}};color:{{danger}};flex-shrink:0;box-shadow:inset 0 1px 0 rgba(255,255,255,0.22)}
.grid{display:grid;grid-template-columns:56px 1fr;gap:5px 10px;padding:8px 10px;margin-right:24px;border-radius:10px;background:{{inputBg}};border:1px solid {{border}};box-shadow:inset 0 1px 3px {{bevelLo}};font-size:11.5px;overflow:auto;flex:1 1 auto;min-width:200px;min-height:150px;max-width:820px;max-height:605px;cursor:auto}
.lbl{color:{{muted}};font-weight:600}
input{width:100%;background:{{inputBg}};color:{{text}};border:1px solid {{border}};border-radius:7px;padding:6px 10px;font-size:12px;outline:none;flex-shrink:0;box-shadow:inset 0 1px 2px {{bevelLo}}}
input:focus{border-color:{{accent}};box-shadow:0 0 0 2.5px {{accentSoft}}}
.choices,.tools{display:flex;flex-wrap:wrap;gap:5px;align-items:center;flex-shrink:0;margin-right:24px}
.choices button{background:linear-gradient(180deg,rgba(255,255,255,0.14),rgba(255,255,255,0.03) 48%,rgba(0,0,0,0.18));border:1px solid {{border}};border-top-color:{{bevelHi}};color:{{text}};padding:4px 11px;border-radius:7px;box-shadow:inset 0 1px 0 rgba(255,255,255,0.22),0 1px 3px rgba(0,0,0,0.28)}
.choices button:hover{border-color:{{accent}};background:{{accentSoft}}}
.tools{background:{{dockBg}};border:1px solid {{dockBorder}};border-radius:8px;padding:3px;width:fit-content;box-shadow:inset 0 1px 3px {{bevelLo}}}
.foot{display:flex;align-items:center;justify-content:space-between;gap:8px;margin-top:auto;flex-shrink:0}
.btns{display:inline-flex;gap:4px;margin-left:auto;background:{{dockBg}};border:1px solid {{dockBorder}};border-radius:8px;padding:3px;box-shadow:inset 0 1px 3px {{bevelLo}}}
button{border-radius:7px;border:1px solid rgba(255,255,255,0.10);border-top-color:{{bevelHi}};background:linear-gradient(180deg,rgba(255,255,255,0.12),rgba(255,255,255,0.02) 48%,rgba(0,0,0,0.16));color:{{text}};padding:5px 12px;font-family:inherit;font-size:11.5px;font-weight:600;cursor:pointer;box-shadow:inset 0 1px 0 rgba(255,255,255,0.18),0 1px 3px rgba(0,0,0,0.26);transition:background-color .14s ease,border-color .14s ease}
button:hover{background:{{accentSoft}};border-color:{{border}}}
button.active{background:linear-gradient(180deg,rgba(255,255,255,0.24),rgba(255,255,255,0.06));border-color:{{bevelHi}};color:{{text}};box-shadow:inset 0 1px 0 rgba(255,255,255,0.38),inset 0 -1px 0 {{bevelLo}}}
button.primary{background:linear-gradient(180deg,rgba(255,255,255,0.28) 0%,transparent 45%),linear-gradient(180deg,{{accent}},{{accentBg}});border-color:{{accent}};color:#fff;box-shadow:inset 0 1px 0 rgba(255,255,255,0.44),inset 0 -1px 0 rgba(0,0,0,0.28),0 2px 8px {{accentSoft}}}
button.danger{background:linear-gradient(180deg,rgba(255,255,255,0.24) 0%,transparent 45%),linear-gradient(180deg,{{danger}},{{dangerBg}});border-color:{{danger}};color:#fff;box-shadow:inset 0 1px 0 rgba(255,255,255,0.38),inset 0 -1px 0 rgba(0,0,0,0.28),0 2px 8px {{dangerSoft}}}
.muted{color:{{muted}};font-size:10.5px}
.note-box{background:{{inputBg}};border:1px solid {{border}};border-radius:9px;padding:9px 11px;margin-right:24px;overflow:auto;min-width:200px;min-height:150px;max-width:820px;max-height:605px;flex:1 1 auto;font-size:12px;line-height:1.45;white-space:pre-wrap;overflow-wrap:break-word;box-shadow:inset 0 1px 3px {{bevelLo}};cursor:auto}
.note-box.grow{font-family:"SF Mono",ui-monospace,SFMono-Regular,Menlo,monospace;font-size:11px;white-space:pre;overflow-wrap:normal}
.rich-html{background:{{inputBg}};border:1px solid {{border}};border-radius:9px;padding:9px 11px;margin-right:24px;overflow:auto;min-width:200px;min-height:150px;max-width:820px;max-height:605px;flex:1 1 auto;font-size:12px;line-height:1.48;white-space:normal;overflow-wrap:break-word;cursor:auto}
.rich-html h1,.rich-html h2,.rich-html h3,.rich-html h4{margin:4px 0 6px;font-weight:700}
.rich-html p{margin:4px 0}.rich-html ul,.rich-html ol{margin:4px 0 4px 18px}
.rich-html table{width:100%;border-collapse:collapse;margin:6px 0;font-size:11px}
.rich-html th,.rich-html td{border:1px solid {{border}};padding:4px 7px;text-align:left}
.rich-html pre,.rich-html code{font-family:"SF Mono",ui-monospace,Menlo,monospace;font-size:11px;background:rgba(0,0,0,0.22);border-radius:5px}
.rich-html pre{padding:7px 9px;overflow:auto;white-space:pre}.rich-html code{padding:1px 4px}
.rich-html a{color:{{accent}};text-decoration:underline}
.dyn-form{display:flex;flex-direction:column;gap:7px;margin-right:24px;overflow:auto;min-width:200px;min-height:150px;max-width:820px;max-height:605px;cursor:auto}
.dyn-field{display:flex;flex-direction:column;gap:3px}.dyn-field label{font-size:10.5px;font-weight:600;color:{{muted}}}
.dyn-field textarea,.dyn-field select{width:100%;background:{{inputBg}};color:{{text}};border:1px solid {{border}};border-radius:7px;padding:6px 10px;font-size:12px;font-family:inherit;outline:none}
.dyn-check{display:inline-flex;align-items:center;gap:6px;font-size:11.5px;cursor:pointer}.dyn-check input{width:auto}
.dyn-err{font-size:10.5px;color:{{danger}};font-weight:600}
.note-box::-webkit-scrollbar,.grid::-webkit-scrollbar,.rich-html::-webkit-scrollbar,.dyn-form::-webkit-scrollbar{width:6px;height:6px}
.note-box::-webkit-scrollbar-thumb,.grid::-webkit-scrollbar-thumb,.rich-html::-webkit-scrollbar-thumb,.dyn-form::-webkit-scrollbar-thumb{background:{{border}};border-radius:4px}
canvas{background:{{inputBg}};border:1px solid {{border}};border-radius:10px;width:100%;flex:1;cursor:crosshair;touch-action:none}
.ns-tooltip{position:fixed;z-index:9999;pointer-events:none;padding:3px 7px;border-radius:7px;background:{{inputBg}};color:{{text}};border:1px solid {{bevelHi}};box-shadow:0 4px 12px rgba(0,0,0,0.45);font-size:10px;font-weight:600;white-space:nowrap;opacity:0;transition:opacity .1s ease}
.ns-tooltip.visible{opacity:1}
</style>
</head>
<body>
<div class="wrap"><div id="card" class="card"></div></div>
<div id="ns-tooltip" class="ns-tooltip" role="tooltip"></div>
<script>
(function(){
  const fid = {{escapedId}};
  const msg = {{safeJson}};
  const card = document.getElementById("card");
  const tipEl = document.getElementById("ns-tooltip");
  function showTip(el){
    const txt = el && el.getAttribute("data-tip");
    if(!txt){ tipEl.classList.remove("visible"); return; }
    tipEl.textContent = txt;
    tipEl.classList.add("visible");
    const r = el.getBoundingClientRect();
    const tw = tipEl.offsetWidth || 48, th = tipEl.offsetHeight || 20;
    let left = Math.round(r.left + (r.width - tw) / 2);
    let top = Math.round(r.bottom + 3);
    if(top + th > window.innerHeight - 3) top = Math.round(r.top - th - 3);
    left = Math.max(4, Math.min(window.innerWidth - tw - 4, left));
    top = Math.max(4, Math.min(window.innerHeight - th - 4, top));
    tipEl.style.left = left + "px";
    tipEl.style.top = top + "px";
  }
  document.addEventListener("pointerover", e => { const t = e.target.closest("[data-tip]"); if(t) showTip(t); });
  document.addEventListener("pointerout", e => { if(e.target.closest("[data-tip]")) tipEl.classList.remove("visible"); });
  document.addEventListener("focusin", e => { const t = e.target.closest("[data-tip]"); if(t) showTip(t); });
  document.addEventListener("focusout", () => tipEl.classList.remove("visible"));
  let done = false;
  let timer = null;
  const SAFE_TAGS = new Set(["div","span","p","br","hr","h1","h2","h3","h4","h5","h6","b","strong","i","em","u","s","small","sub","sup","mark","kbd","ul","ol","li","dl","dt","dd","table","thead","tbody","tfoot","tr","th","td","caption","code","pre","blockquote","a","img","details","summary","label","progress","meter"]);
  const SAFE_ATTRS = new Set(["href","src","alt","title","colspan","rowspan","align","class","open","value","max","min"]);
  function safeUrl(raw, mail){ const c=String(raw||"").replace(/[\s\u0000-\u001F]+/g,"").toLowerCase(); return c.startsWith("https://")||c.startsWith("http://")||(mail&&c.startsWith("mailto:")); }
  function renderSafeHtml(box, htmlStr){
    box.innerHTML = "";
    const tpl = document.createElement("template"); tpl.innerHTML = String(htmlStr||"");
    const clean = (n)=>{
      if(n.nodeType===3) return document.createTextNode(n.nodeValue||"");
      if(n.nodeType!==1) return null;
      const t=n.tagName.toLowerCase();
      if(["script","style","iframe","object","embed","svg","math","form"].includes(t)) return null;
      if(!SAFE_TAGS.has(t)){ const f=document.createDocumentFragment(); n.childNodes.forEach(c=>{const x=clean(c); if(x)f.appendChild(x);}); return f; }
      const o=document.createElement(t);
      Array.from(n.attributes).forEach(a=>{
        const k=a.name.toLowerCase(); if(k.startsWith("on")||!SAFE_ATTRS.has(k)) return;
        if(k==="href"&&!safeUrl(a.value,true)) return;
        if(k==="src"&&(t!=="img"||!safeUrl(a.value,false))) return;
        o.setAttribute(k, a.value);
      });
      if(t==="a"&&o.hasAttribute("href")){ o.setAttribute("target","_blank"); o.setAttribute("rel","noopener noreferrer"); }
      n.childNodes.forEach(c=>{const x=clean(c); if(x)o.appendChild(x);}); return o;
    };
    tpl.content.childNodes.forEach(c=>{const x=clean(c); if(x)box.appendChild(x);});
  }
  const ICONS = {
    shield: '<svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/><line x1="12" y1="8" x2="12" y2="12"/><circle cx="12" cy="16" r="0.6" fill="currentColor"/></svg>',
    input: '<svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z"/></svg>',
    pen: '<svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 20h9"/><path d="M16.5 3.5a2.1 2.1 0 1 1 3 3L7 19l-4 1 1-4Z"/></svg>',
    check: '<svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><polyline points="20 6 9 17 4 12"/></svg>',
    inspect: '<svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><circle cx="12" cy="12" r="3"/></svg>'
  };
  function sendAndClose(body){
    if(done) return;
    done = true;
    if(timer) clearInterval(timer);
    const raw = body ? JSON.stringify(body) : "";
    if(raw){
      fetch("/api/flyout-result?id=" + encodeURIComponent(fid), {method:"POST",headers:{"Content-Type":"application/json"},body:raw})
        .catch(()=>{}).finally(()=>window.close());
    } else window.close();
  }
  function attachDrag(headEl){
    let dragging = false, inflight = false, pending = null;
    const postDrag = (payload) => {
      inflight = true;
      fetch("/api/flyout-drag", {method:"POST",headers:{"Content-Type":"application/json"},body:JSON.stringify(payload)})
        .catch(()=>{})
        .finally(()=>{ inflight = false; if(pending){ const next = pending; pending = null; postDrag(next); } });
    };
    headEl.addEventListener("pointerdown", function(e){
      if(e.button !== 0 || e.target.closest("button,input,select,a,canvas,.note-box,.grid")) return;
      dragging = true;
      try { headEl.setPointerCapture(e.pointerId); } catch(_) {}
      postDrag({fid, action:"start", sx:Math.round(e.screenX), sy:Math.round(e.screenY)});
    });
    headEl.addEventListener("pointermove", function(e){
      if(!dragging) return;
      const p = {fid, action:"move", sx:Math.round(e.screenX), sy:Math.round(e.screenY)};
      if(inflight) pending = p; else postDrag(p);
    });
    function endDrag(e){
      if(!dragging) return;
      dragging = false;
      pending = null;
      try { headEl.releasePointerCapture(e.pointerId); } catch(_) {}
      postDrag({fid, action:"end", sx:Math.round(e.screenX), sy:Math.round(e.screenY)});
    }
    headEl.addEventListener("pointerup", endDrag);
    headEl.addEventListener("pointercancel", endDrag);
  }
  function autoFitFlyout(){
    if(msg.type === "draw_pad") return;
    requestAnimationFrame(()=>{
      const scroller = card.querySelector(".note-box, .rich-html, .grid, .dyn-form");
      if(!scroller) return;
      const prevFlex = scroller.style.flex;
      scroller.style.flex = "0 0 auto";
      const naturalH = card.scrollHeight + 12;
      scroller.style.flex = prevFlex;
      const curW = window.innerWidth || 380;
      const curH = window.innerHeight || 240;
      const minW = msg.type === "confirm" ? 390 : (msg.type === "inspect_result" ? 360 : 268);
      const minH = msg.type === "confirm" ? 268 : (msg.type === "input" ? 246 : 236);
      const extraW = Math.max(0, scroller.scrollWidth - scroller.clientWidth);
      const targetW = Math.max(minW, Math.min(896, curW + extraW));
      const targetH = Math.max(minH, Math.min(732, naturalH));
      if(Math.abs(targetW - curW) > 6 || Math.abs(targetH - curH) > 6){
        try { window.resizeTo(targetW, targetH); } catch(_) {}
        fetch("/api/flyout-resize", {method:"POST",headers:{"Content-Type":"application/json"},body:JSON.stringify({fid,width:targetW,height:targetH})}).catch(()=>{});
      }
    });
  }
  window.addEventListener("keydown", function(e){
    if(e.key !== "Escape") return;
    if(msg.type === "confirm") sendAndClose({type:"confirm_result",requestId:msg.requestId,approved:false,timedOut:false,modifiedInstruction:""});
    else if(msg.type === "input") sendAndClose({type:"input_result",requestId:msg.requestId,submitted:false,value:""});
    else sendAndClose(null);
  });
  window.addEventListener("beforeunload", function(){
    if(done || (msg.type !== "confirm" && msg.type !== "input")) return;
    const cancel = msg.type === "confirm"
      ? {type:"confirm_result",requestId:msg.requestId,approved:false,timedOut:false,modifiedInstruction:""}
      : {type:"input_result",requestId:msg.requestId,submitted:false,value:""};
    try{ navigator.sendBeacon("/api/flyout-result?id="+encodeURIComponent(fid), JSON.stringify(cancel)); }catch(_){}
  });
  function h(tag, cls, txt){ const e=document.createElement(tag); if(cls) e.className=cls; if(txt!=null) e.textContent=txt; return e; }
  function mkClose(onClose){
    const closeBtn = h("button","card-close","×");
    closeBtn.setAttribute("data-tip","Close");
    closeBtn.setAttribute("aria-label","Close");
    closeBtn.onclick = onClose || (()=>sendAndClose(null));
    attachDrag(card);
    return closeBtn;
  }
  if(msg.type === "confirm"){
    const onNo = ()=>sendAndClose({type:"confirm_result",requestId:msg.requestId,approved:false,timedOut:false,modifiedInstruction:""});
    const closeBtn = mkClose(onNo);
    const g = h("div","grid");
    [["Action",msg.actionDescription],["App",msg.targetApplication],["Target",msg.targetControl],["Reason",(msg.reasons||[]).join("; ")]].forEach(([k,v])=>{
      g.append(h("span","lbl",k), h("span","",v||""));
    });
    const mod = h("input"); mod.placeholder = "Redirect Nano instead…";
    const foot = h("div","foot");
    const statusRow = h("div","status-row");
    const riskPill = h("span","risk",(msg.risk||"HIGH").toUpperCase());
    let sec = Math.max(10, Number(msg.timeoutSeconds)||60);
    const cd = h("span","muted", sec+"s · Say approve/cancel");
    statusRow.append(riskPill, cd);
    const btns = h("div","btns");
    const bRed = h("button","","Redirect"); bRed.onclick=()=>sendAndClose({type:"confirm_result",requestId:msg.requestId,approved:false,timedOut:false,modifiedInstruction:mod.value.trim()});
    const bCan = h("button","","Cancel"); bCan.onclick=onNo;
    const bApp = h("button","danger","Approve"); bApp.onclick=()=>sendAndClose({type:"confirm_result",requestId:msg.requestId,approved:true,timedOut:false,modifiedInstruction:""});
    btns.append(bRed,bCan,bApp); foot.append(statusRow,btns); card.append(closeBtn,g,mod,foot);
    timer = setInterval(()=>{ sec--; if(sec<=0) sendAndClose({type:"confirm_result",requestId:msg.requestId,approved:false,timedOut:true,modifiedInstruction:""}); else cd.textContent=sec+"s · Say approve/cancel"; },1000);
  } else if(msg.type === "input"){
    const onNo = ()=>sendAndClose({type:"input_result",requestId:msg.requestId,submitted:false,value:""});
    const closeBtn = mkClose(onNo);
    card.append(closeBtn);
    if((msg.html||"").trim()){ const hb=h("div","rich-html"); renderSafeHtml(hb,msg.html); card.append(hb); }
    if(msg.prompt) card.append(h("div","note-box",msg.prompt));
    const chBox = h("div","choices");
    (msg.choices||[]).forEach(c=>{ const b=h("button","",c); b.onclick=()=>sendAndClose({type:"input_result",requestId:msg.requestId,submitted:true,value:c}); chBox.append(b); });
    if((msg.choices||[]).length) card.append(chBox);
    const fields = Array.isArray(msg.fields) ? msg.fields : [];
    const foot = h("div","foot"); const btns = h("div","btns");
    const bCan = h("button","","Cancel"); bCan.onclick=onNo;
    const bOk = h("button","primary", msg.submitLabel||"Send");
    if(fields.length > 0){
      const form = h("div","dyn-form"); const err = h("div","dyn-err");
      const collectors = [];
      fields.forEach((f,i)=>{
        const w=h("div","dyn-field"); const ft=String(f.type||"text").toLowerCase(); const fn=String(f.name||("field_"+i)); const fl=String(f.label||fn)+(f.required?" *":"");
        if(ft==="checkbox"){
          const lb=h("label","dyn-check"); const cb=document.createElement("input"); cb.type="checkbox"; cb.checked=String(f.value||"").toLowerCase()==="true";
          lb.append(cb, document.createTextNode(fl)); w.append(lb); collectors.push({name:fn,label:f.label||fn,req:!!f.required,get:()=>cb.checked?"true":"false"});
        } else if(ft==="select"){
          w.append(h("label","",fl)); const s=document.createElement("select"); (f.options||[]).forEach(o=>{const op=h("option","",o); op.value=o; if(o===f.value)op.selected=true; s.append(op);});
          w.append(s); collectors.push({name:fn,label:f.label||fn,req:!!f.required,get:()=>s.value});
        } else if(ft==="textarea"){
          w.append(h("label","",fl)); const ta=document.createElement("textarea"); ta.value=f.value||""; ta.placeholder=f.placeholder||"";
          w.append(ta); collectors.push({name:fn,label:f.label||fn,req:!!f.required,get:()=>ta.value.trim()});
        } else {
          w.append(h("label","",fl)); const ip=document.createElement("input"); ip.type=["number","email","date","password"].includes(ft)?ft:"text"; ip.value=f.value||""; ip.placeholder=f.placeholder||"";
          w.append(ip); collectors.push({name:fn,label:f.label||fn,req:!!f.required,get:()=>ip.value.trim()});
        }
        form.append(w);
      });
      bOk.onclick=()=>{
        const fv={}; for(const c of collectors){ const v=c.get(); if(c.req&&(!v||v==="false")){ err.textContent=c.label+" is required."; return; } fv[c.name]=v; }
        sendAndClose({type:"input_result",requestId:msg.requestId,submitted:true,value:Object.entries(fv).map(([k,v])=>k+"="+v).join("; "),formValues:fv});
      };
      btns.append(bCan,bOk); foot.append(btns); card.append(form,err,foot);
    } else {
      const inp = h("input"); inp.type=msg.sensitive?"password":"text"; inp.value=msg.defaultValue||""; inp.placeholder=msg.placeholder||"Type your response…";
      inp.onkeydown=(e)=>{ if(e.key==="Enter") sendAndClose({type:"input_result",requestId:msg.requestId,submitted:true,value:inp.value.trim()}); else if(e.key==="Escape") onNo(); };
      bOk.onclick=()=>sendAndClose({type:"input_result",requestId:msg.requestId,submitted:true,value:inp.value.trim()});
      btns.append(bCan,bOk); foot.append(btns); card.append(inp,foot); inp.focus();
    }
  } else if(msg.type === "annotation"){
    const closeBtn = mkClose(()=>sendAndClose(null));
    const txt = (msg.message||"").trim() || msg.title || "Annotation";
    const body = h("div","note-box",txt);
    const foot = h("div","foot"); const btns = h("div","btns");
    const bClr = h("button","","Clear All"); bClr.onclick=()=>sendAndClose({type:"clear_annotations"});
    const bOk = h("button","primary","Done"); bOk.onclick=()=>sendAndClose(null);
    btns.append(bClr,bOk); foot.append(btns); card.append(closeBtn,body,foot);
    if(Number(msg.durationMs)>0) timer=setTimeout(()=>sendAndClose(null), Math.max(2000,Number(msg.durationMs)));
  } else if(msg.type === "message"){
    const kind = String(msg.kind||"info").toLowerCase();
    const isErr = kind === "error" || kind === "danger";
    const closeBtn = mkClose(()=>sendAndClose(null));
    let body;
    if((msg.html||"").trim()){ body = h("div","rich-html"); renderSafeHtml(body, msg.html); }
    else { body = h("div","note-box",(msg.message||"").trim() || msg.title || "Notification"); }
    const foot = h("div","foot"); const btns = h("div","btns");
    const bOk = h("button", isErr ? "danger" : "primary", "OK"); bOk.onclick=()=>sendAndClose(null);
    btns.append(bOk); foot.append(btns); card.append(closeBtn,body,foot);
    if(Number(msg.durationMs)>0) timer=setTimeout(()=>sendAndClose(null), Math.max(2000,Number(msg.durationMs)));
  } else if(msg.type === "draw_pad"){
    const closeBtn = mkClose(()=>sendAndClose(null));
    const tools = h("div","tools");
    let mode = "pen";
    const shapes = [];
    let cur = null;
    const mkTool = (id,lbl) => { const b=h("button", id===mode?"active":"", lbl); b.onclick=()=>{ mode=id; tools.querySelectorAll("button[data-t]").forEach(x=>x.classList.toggle("active",x.dataset.t===id)); }; b.dataset.t=id; return b; };
    const bUndo=h("button","","Undo"); const bClr=h("button","","Clear");
    tools.append(mkTool("pen","Pen"), mkTool("box","Box"), mkTool("arrow","Arrow"), bUndo, bClr);
    const cvs = document.createElement("canvas"); cvs.width=420; cvs.height=210;
    const ctx = cvs.getContext("2d");
    const drawAll = ()=>{
      ctx.clearRect(0,0,cvs.width,cvs.height);
      ctx.strokeStyle="{{accent}}"; ctx.fillStyle="{{accent}}"; ctx.lineWidth=2.5; ctx.lineCap="round";
      const all = cur ? shapes.concat([cur]) : shapes;
      all.forEach(s=>{
        if(s.t==="pen"){ ctx.beginPath(); s.pts.forEach((p,i)=>i?ctx.lineTo(p[0],p[1]):ctx.moveTo(p[0],p[1])); ctx.stroke(); }
        else if(s.t==="box"){ ctx.strokeRect(s.x,s.y,s.x2-s.x,s.y2-s.y); }
        else if(s.t==="arrow"){ ctx.beginPath(); ctx.moveTo(s.x,s.y); ctx.lineTo(s.x2,s.y2); ctx.stroke(); ctx.beginPath(); ctx.arc(s.x2,s.y2,4,0,Math.PI*2); ctx.fill(); }
      });
    };
    const pt = (e)=>{ const r=cvs.getBoundingClientRect(); return [(e.clientX-r.left)*(cvs.width/r.width),(e.clientY-r.top)*(cvs.height/r.height)]; };
    cvs.onpointerdown=(e)=>{ const [x,y]=pt(e); cur=mode==="pen"?{t:"pen",pts:[[x,y]]}:{t:mode,x,y,x2:x,y2:y}; drawAll(); };
    cvs.onpointermove=(e)=>{ if(!cur) return; const [x,y]=pt(e); if(cur.t==="pen") cur.pts.push([x,y]); else {cur.x2=x;cur.y2=y;} drawAll(); };
    window.onpointerup=()=>{ if(cur){ shapes.push(cur); cur=null; drawAll(); } };
    bUndo.onclick=()=>{ shapes.pop(); drawAll(); };
    bClr.onclick=()=>{ shapes.length=0; drawAll(); };
    const note = h("input"); note.placeholder="Add annotation message or instruction…";
    const foot = h("div","foot"); const btns = h("div","btns");
    const bPin = h("button","","Pin Note"); bPin.onclick=()=>sendAndClose({type:"annotation_submitted",note:note.value.trim(),strokes:shapes.length,run:false});
    const bRun = h("button","primary","Send"); bRun.onclick=()=>sendAndClose({type:"annotation_submitted",note:note.value.trim(),strokes:shapes.length,run:true});
    btns.append(bPin,bRun); foot.append(btns); card.append(closeBtn,tools,cvs,note,foot);
  } else {
    const closeBtn = mkClose(()=>sendAndClose(null));
    const pre = h("div","note-box grow",(msg.content||"").trim() || "No inspect data returned.");
    const foot = h("div","foot"); foot.append(h("span","muted",msg.copied?"Copied to clipboard.":""));
    const btns = h("div","btns"); const bOk=h("button","primary","Done"); bOk.onclick=()=>sendAndClose(null);
    btns.append(bOk); foot.append(btns); card.append(closeBtn,pre,foot);
  }
  autoFitFlyout();
})();
</script>
</body>
</html>
""";
    }

    private static int PickFreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private static string? FindBrowser()
    {
        foreach (var b in BrowserCandidates)
            if (LinuxPlatformBundle.HasCommand(b)) return b;
        return null;
    }

    private static void AddLeanChromeFlags(ProcessStartInfo psi, string profileDir)
    {
        psi.ArgumentList.Add($"--user-data-dir={profileDir}");
        psi.ArgumentList.Add("--no-first-run");
        psi.ArgumentList.Add("--disable-extensions");
        psi.ArgumentList.Add("--disable-background-networking");
        psi.ArgumentList.Add("--disable-sync");
        psi.ArgumentList.Add("--disable-default-apps");
        psi.ArgumentList.Add("--disable-component-update");
        psi.ArgumentList.Add("--disable-gpu-shader-disk-cache");
        psi.ArgumentList.Add("--disable-features=TranslateUI,MediaRouter,OptimizationHints");
        psi.ArgumentList.Add("--js-flags=--max-old-space-size=48");
    }

    private static void LaunchAppWindow(string url)
    {
        var profileDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NanoSky", "ui-profile");
        Directory.CreateDirectory(profileDir);

        var browser = FindBrowser();
        if (browser is not null)
        {
            try
            {
                var psi = new ProcessStartInfo(browser) { UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add($"--app={url}");
                psi.ArgumentList.Add("--window-size=380,74");
                psi.ArgumentList.Add("--class=NanoSky");
                AddLeanChromeFlags(psi, profileDir);
                Process.Start(psi);
                return;
            }
            catch { }
        }
        if (LinuxPlatformBundle.HasCommand("xdg-open"))
        {
            try { Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false }); } catch { }
        }
    }

    private static void LaunchFlyoutWindow(
        string url,
        int width,
        int height,
        string flyoutId,
        LinuxPlatformBundle.LinuxDesktopHooks hooks,
        ConcurrentDictionary<string, string> flyoutWids)
    {
        var profileDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NanoSky", "ui-flyout-profile");
        Directory.CreateDirectory(profileDir);

        var browser = FindBrowser();
        if (browser is null) return;
        try
        {
            var psi = new ProcessStartInfo(browser) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add($"--app={url}");
            psi.ArgumentList.Add($"--window-size={width},{height}");
            psi.ArgumentList.Add("--class=NanoSkyFlyout");
            AddLeanChromeFlags(psi, profileDir);
            Process.Start(psi);
            _ = Task.Run(async () =>
            {
                var wid = await hooks.ConfigureFramelessWindowAsync("NanoSkyFlyout", isFlyout: true, width, height);
                if (!string.IsNullOrEmpty(wid) && !string.IsNullOrEmpty(flyoutId))
                    flyoutWids[flyoutId] = wid;
            });
        }
        catch { }
    }
}
