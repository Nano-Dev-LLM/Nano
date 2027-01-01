#if WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Interop.UIAutomationClient;
using NanoSky.Models;
using NanoSky.Services;

namespace NanoSky.Maui.Platforms.Windows;

/// <summary>
/// Full Windows UI Automation 3.0 (COM CUIAutomation8) scanner, taskbar locator, browser/modal finder,
/// and ValuePattern text clearer — ZERO WPF, ZERO WinForms, low-CPU cached requests.
/// Restores full Chrome/Gmail/Edge/Notepad/Taskbar element discovery dropped in the initial MAUI port.
/// </summary>
internal static class WinUiAutomationScanner
{
    private static readonly Lazy<CUIAutomation8?> Automation = new(() =>
    {
        try { return new CUIAutomation8(); }
        catch { return null; }
    });

    private static IntPtr _ownHwnd;
    public static void SetOwnWindowHandle(IntPtr hwnd) => _ownHwnd = hwnd;

    public static IReadOnlyList<UiElement> ScanWithRetry(IntPtr hwnd, int max = 220)
    {
        bool browser = IsBrowser(hwnd);
        int effectiveMax = browser ? Math.Max(max, 220) : max;
        var first = Scan(hwnd, effectiveMax);
        if (!browser) return first;

        // Chrome's own toolbar/tabstrip easily has 25-45 controls, so checking first.Count < 12 missed lazy Gmail AX trees!
        // Retry until at least 6 webpage content controls appear below the browser toolbar/tab bar.
        int contentTop = GetWindowRect(hwnd, out var wr) ? wr.Top + 125 : 125;
        int ContentCount(IReadOnlyList<UiElement> list) => list.Count(e => e.Y >= contentTop);
        var best = first;
        foreach (var waitMs in new[] { 450, 750 })
        {
            if (ContentCount(best) >= 6) break;
            Thread.Sleep(waitMs);
            var next = Scan(hwnd, effectiveMax);
            if (ContentCount(next) > ContentCount(best) || (ContentCount(next) == ContentCount(best) && next.Count > best.Count))
                best = next;
        }
        return best;
    }

    public static IReadOnlyList<UiElement> Scan(IntPtr hwnd, int max = 220)
    {
        using var _ = WindowsPlatformBundle.WinDpiScope.Enter();
        if (hwnd == IntPtr.Zero) return Array.Empty<UiElement>();
        var uia = Automation.Value;
        if (uia is null) return ScanFallbackWin32(hwnd, max);

        bool browser = IsBrowser(hwnd);
        bool hasWinRect = GetWindowRect(hwnd, out var wr);
        int winW = hasWinRect ? Math.Max(1, wr.Right - wr.Left) : 4000;
        int winH = hasWinRect ? Math.Max(1, wr.Bottom - wr.Top) : 3000;

        var sw = Stopwatch.StartNew();
        try
        {
            var root = uia.ElementFromHandle(hwnd);
            if (root is null) return ScanFallbackWin32(hwnd, max);

            var cond = BuildInteractiveCondition(uia);
            var cache = uia.CreateCacheRequest();
            cache.AutomationElementMode = AutomationElementMode.AutomationElementMode_None;
            cache.AddProperty(UIA_PropertyIds.UIA_NamePropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_ControlTypePropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_BoundingRectanglePropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_IsEnabledPropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_HelpTextPropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_AutomationIdPropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_ToggleToggleStatePropertyId);

            var found = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, cond, cache);
            if (found is null || found.Length == 0)
                return ScanFallbackWin32(hwnd, max);

            var raw = new List<(string Kind, string Name, int X, int Y, int W, int H)>(Math.Min(found.Length, max));
            var seen = new HashSet<string>();
            int limit = Math.Min(found.Length, browser ? 1800 : 600);
            int timeBudgetMs = browser ? 1200 : 700;

            for (int i = 0; i < limit; i++)
            {
                if (sw.ElapsedMilliseconds > timeBudgetMs && raw.Count >= 24) break;
                try
                {
                    var el = found.GetElement(i);
                    if (el is null) continue;
                    if (!AsBool(el.GetCachedPropertyValue(UIA_PropertyIds.UIA_IsEnabledPropertyId))) continue;

                    var r = el.CachedBoundingRectangle;
                    int x = r.left, y = r.top, w = r.right - r.left, h = r.bottom - r.top;
                    if (w < 6 || h < 6 || w > 4000 || h > 3000) continue;
                    if (hasWinRect && (r.right < wr.Left - 4 || r.left > wr.Right + 4 || r.bottom < wr.Top - 4 || r.top > wr.Bottom + 4))
                        continue;
                    // Skip huge full-page wrappers that obscure real child controls.
                    if (w > winW * 0.92 && h > winH * 0.85) continue;

                    var kind = KindOf(el.CachedControlType);
                    // Skip giant non-primary browser row/card containers exposed only via InvokePattern or DataItem/ListItem.
                    if (browser && kind is "control" or "item" && w > winW * 0.78 && h > 110) continue;

                    var name = FirstNonEmpty(el.CachedName, el.CachedHelpText);
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        // Keep unnamed inputs (search/address bar) AND unnamed checkboxes (Gmail email row selectors!)
                        if (kind == "input") name = FirstNonEmpty(el.CachedAutomationId) ?? "(text field)";
                        else if (kind == "checkbox") name = FirstNonEmpty(el.CachedAutomationId) ?? "(checkbox)";
                        else continue;
                    }
                    name = name!.Trim();

                    if (kind == "checkbox")
                    {
                        var toggleVal = el.GetCachedPropertyValue(UIA_PropertyIds.UIA_ToggleToggleStatePropertyId);
                        if (toggleVal is int ts)
                        {
                            if (ts == 1) name += " [checked]";
                            else if (ts == 0) name += " [unchecked]";
                        }
                    }

                    if (!seen.Add($"{kind}|{name}|{x / 4}|{y / 4}|{w / 4}|{h / 4}")) continue;
                    raw.Add((kind, name, x, y, w, h));
                }
                catch { /* element vanished mid-scan */ }
            }

            // Suppress redundant generic control/item wrappers whose center & name duplicate a primary interactive control.
            static bool IsPrimaryKind(string k) =>
                k is "button" or "link" or "checkbox" or "radio" or "input" or "combo" or "menuitem" or "tab";
            var primary = raw.Where(t => IsPrimaryKind(t.Kind)).ToList();
            if (primary.Count > 0)
            {
                raw = raw.Where(t =>
                {
                    if (IsPrimaryKind(t.Kind)) return true;
                    int cx = t.X + t.W / 2, cy = t.Y + t.H / 2;
                    return !primary.Any(p =>
                        Math.Abs((p.X + p.W / 2) - cx) <= 4 &&
                        Math.Abs((p.Y + p.H / 2) - cy) <= 4 &&
                        string.Equals(p.Name, t.Name, StringComparison.OrdinalIgnoreCase));
                }).ToList();
            }

            // Zero-cost row enrichment: pair generic Gmail/table row checkboxes ("Select", "(checkbox)") with nearest compact label to their right.
            for (int i = 0; i < raw.Count; i++)
            {
                var item = raw[i];
                if (item.Kind != "checkbox") continue;
                var stripped = System.Text.RegularExpressions.Regex.Replace(item.Name, @"\s*\[(?:checked|unchecked)\]\s*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim().ToLowerInvariant();
                bool generic = stripped is "" or "(checkbox)" or "checkbox" or "select" or "select conversation" or "select email" or "select message" or "select row" or "select this";
                if (!generic) continue;

                int cbCy = item.Y + item.H / 2;
                int cbRight = item.X + item.W;
                string? rowText = null;
                int bestDx = int.MaxValue;
                for (int j = 0; j < raw.Count; j++)
                {
                    if (j == i) continue;
                    var sib = raw[j];
                    if (sib.Kind is "checkbox" or "radio" or "taskbar" || sib.H > 72) continue;
                    if (sib.Name.Length < 3 || sib.Name.StartsWith("(", StringComparison.Ordinal)) continue;
                    int sibCy = sib.Y + sib.H / 2;
                    int dx = sib.X - cbRight;
                    if (Math.Abs(sibCy - cbCy) <= 22 && dx >= -6 && dx <= 460 && dx < bestDx)
                    {
                        var sl = sib.Name.Trim().ToLowerInvariant();
                        if (sl is "not starred" or "starred" or "important" or "not important" or "star" or "snooze") continue;
                        bestDx = dx;
                        rowText = sib.Name;
                    }
                }
                if (!string.IsNullOrWhiteSpace(rowText))
                {
                    var shortRow = rowText.Length > 42 ? rowText[..42] + "…" : rowText;
                    raw[i] = item with { Name = $"{item.Name} (row: {shortRow})" };
                }
            }

            // Keep primary interactive controls ahead of generic wrappers when capping to max, then sort kept controls in reading order.
            var kept = raw.Count > max
                ? raw.OrderBy(t => IsPrimaryKind(t.Kind) ? 0 : 1)
                     .ThenBy(t => t.Y / 12)
                     .ThenBy(t => t.X)
                     .Take(max)
                     .ToList()
                : raw;
            var ordered = kept.OrderBy(t => t.Y / 12).ThenBy(t => t.X).ToList();
            var result = new List<UiElement>(ordered.Count);
            for (int i = 0; i < ordered.Count; i++)
            {
                var t = ordered[i];
                result.Add(new UiElement(i + 1, t.Kind, t.Name, t.X, t.Y, t.W, t.H));
            }
            return result;
        }
        catch
        {
            return ScanFallbackWin32(hwnd, max);
        }
    }

    public static IReadOnlyList<TaskbarIconInfo> GetTaskbarIcons()
    {
        using var _ = WindowsPlatformBundle.WinDpiScope.Enter();
        var results = new List<TaskbarIconInfo>();
        var uia = Automation.Value;
        if (uia is null) return results;

        try
        {
            var trayHandles = new List<IntPtr>(2);
            var primary = FindWindowW("Shell_TrayWnd", null);
            if (primary != IntPtr.Zero) trayHandles.Add(primary);
            var secondary = FindWindowW("Shell_SecondaryTrayWnd", null);
            if (secondary != IntPtr.Zero) trayHandles.Add(secondary);

            var btnCond = uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_ButtonControlTypeId);
            var cache = uia.CreateCacheRequest();
            cache.AutomationElementMode = AutomationElementMode.AutomationElementMode_None;
            cache.AddProperty(UIA_PropertyIds.UIA_NamePropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_AutomationIdPropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_BoundingRectanglePropertyId);

            foreach (var hwnd in trayHandles)
            {
                var root = uia.ElementFromHandle(hwnd);
                if (root is null) continue;
                var buttons = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, btnCond, cache);
                if (buttons is null) continue;
                for (int i = 0; i < buttons.Length; i++)
                {
                    try
                    {
                        var el = buttons.GetElement(i);
                        var r = el.CachedBoundingRectangle;
                        int w = r.right - r.left, h = r.bottom - r.top;
                        if (w <= 4 || h <= 4) continue;
                        var name = (el.CachedName ?? string.Empty).Trim();
                        var id = (el.CachedAutomationId ?? string.Empty).Trim();
                        if (name.Length == 0 && id.Length == 0) continue;
                        results.Add(new TaskbarIconInfo(name, id, r.left, r.top, w, h));
                    }
                    catch { }
                }
            }
        }
        catch { }
        return results.OrderBy(t => t.X + t.Width / 2).ToList();
    }

    internal readonly record struct WindowMatch(
        IntPtr Hwnd, string ProcessName, string Title, int Left, int Top, int Right, int Bottom, bool IsMinimized);

    public static IReadOnlyList<WindowMatch> FindWindows(string? appQuery, bool includeMinimized = true)
    {
        using var _ = WindowsPlatformBundle.WinDpiScope.Enter();
        var list = new List<WindowMatch>();
        uint me = (uint)Environment.ProcessId;
        var norm = (appQuery ?? "").Trim().ToLowerInvariant();
        var procAliases = ExpandAppAliases(norm);

        int guard = 0;
        for (var h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero && guard < 500; h = GetWindow(h, 2 /*GW_HWNDNEXT*/), guard++)
        {
            if (h == _ownHwnd || !IsWindowVisible(h)) continue;
            bool minimized = IsIconic(h);
            if (!includeMinimized && minimized) continue;
            GetWindowThreadProcessId(h, out var pid);
            if (pid == me) continue;
            if (!minimized && DwmGetWindowAttribute(h, 14 /*DWMWA_CLOAKED*/, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;

            var cls = GetClassName(h);
            if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "TaskListThumbnailWnd") continue;

            var title = GetWindowText(h);
            if (string.IsNullOrWhiteSpace(title)) continue;
            var proc = "";
            try { using var p = Process.GetProcessById((int)pid); proc = p.ProcessName; } catch { continue; }
            if (AppCommandParser.IsSelfProcessOrTitle(proc, title, (int)pid, (int)me)) continue;

            if (norm.Length > 0)
            {
                bool hit = proc.Contains(norm, StringComparison.OrdinalIgnoreCase) ||
                           title.Contains(norm, StringComparison.OrdinalIgnoreCase) ||
                           procAliases.Any(a => proc.Equals(a, StringComparison.OrdinalIgnoreCase) ||
                                                proc.Contains(a, StringComparison.OrdinalIgnoreCase) ||
                                                title.Contains(a, StringComparison.OrdinalIgnoreCase));
                if (!hit) continue;
            }

            if (!GetWindowRect(h, out var r)) r = new RECT();
            if (!minimized && ((r.Right - r.Left) < 80 || (r.Bottom - r.Top) < 50)) continue;
            list.Add(new WindowMatch(h, proc, title, r.Left, r.Top, r.Right, r.Bottom, minimized));
        }
        return list;
    }

    public static IReadOnlyList<TaskbarIconInfo> GetTaskbarThumbnailItems(string? appQuery)
    {
        using var _ = WindowsPlatformBundle.WinDpiScope.Enter();
        var results = new List<TaskbarIconInfo>();
        var uia = Automation.Value;
        if (uia is null) return results;
        var norm = (appQuery ?? "").Trim().ToLowerInvariant();
        var aliases = ExpandAppAliases(norm);

        try
        {
            var roots = new List<IntPtr>();
            var thumb = FindWindowW("TaskListThumbnailWnd", null);
            if (thumb != IntPtr.Zero && IsWindowVisible(thumb)) roots.Add(thumb);
            var xaml = FindWindowW("XamlExplorerHostIslandWindow", null);
            if (xaml != IntPtr.Zero && IsWindowVisible(xaml)) roots.Add(xaml);

            var cache = uia.CreateCacheRequest();
            cache.AutomationElementMode = AutomationElementMode.AutomationElementMode_None;
            cache.AddProperty(UIA_PropertyIds.UIA_NamePropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_AutomationIdPropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_ControlTypePropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_BoundingRectanglePropertyId);

            var cond = uia.CreateOrCondition(
                uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_ButtonControlTypeId),
                uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_ListItemControlTypeId));

            foreach (var h in roots)
            {
                var root = uia.ElementFromHandle(h);
                if (root is null) continue;
                var items = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, cond, cache);
                if (items is null) continue;
                for (int i = 0; i < items.Length; i++)
                {
                    try
                    {
                        var el = items.GetElement(i);
                        var r = el.CachedBoundingRectangle;
                        int w = r.right - r.left, ht = r.bottom - r.top;
                        if (w < 60 || ht < 36) continue;
                        var name = (el.CachedName ?? "").Trim();
                        var id = (el.CachedAutomationId ?? "").Trim();
                        if (name.Length == 0 || name.StartsWith("Close ", StringComparison.OrdinalIgnoreCase)) continue;
                        if (norm.Length > 0)
                        {
                            bool match = name.Contains(norm, StringComparison.OrdinalIgnoreCase) ||
                                         aliases.Any(a => name.Contains(a, StringComparison.OrdinalIgnoreCase));
                            if (!match) continue;
                        }
                        results.Add(new TaskbarIconInfo(name, id, r.left, r.top, w, ht));
                    }
                    catch { }
                }
            }
        }
        catch { }

        return results
            .GroupBy(x => $"{x.X / 8}|{x.Y / 8}|{x.Name}")
            .Select(g => g.First())
            .OrderBy(t => t.X + t.Width / 2)
            .ToList();
    }

    private static string[] ExpandAppAliases(string norm) => norm switch
    {
        "visual studio" or "visualstudio" or "vs" or "devenv" => ["devenv", "visual studio"],
        "vs code" or "vscode" or "code" or "visual studio code" => ["code", "visual studio code"],
        "cursor" => ["cursor"],
        "windsurf" => ["windsurf"],
        "rider" => ["rider64", "rider"],
        "intellij" or "intellij idea" or "idea" => ["idea64", "idea", "intellij"],
        "pycharm" => ["pycharm64", "pycharm"],
        "webstorm" => ["webstorm64", "webstorm"],
        "clion" => ["clion64", "clion"],
        "sublime" or "sublime text" => ["sublime_text", "sublime"],
        "notepad++" => ["notepad++"],
        "eclipse" => ["eclipse"],
        "word" or "microsoft word" or "ms word" or "winword" => ["winword", "word"],
        "excel" or "microsoft excel" or "ms excel" => ["excel"],
        "powerpoint" or "microsoft powerpoint" => ["powerpnt", "powerpoint"],
        "outlook" => ["outlook", "olk"],
        "chrome" or "google chrome" => ["chrome", "google chrome"],
        "edge" or "microsoft edge" or "msedge" => ["msedge", "edge"],
        "firefox" => ["firefox", "mozilla"],
        "explorer" or "file explorer" => ["explorer"],
        "notepad" or "wordpad" => ["notepad", "wordpad"],
        "editor" or "code editor" or "ide" => ["devenv", "code", "cursor", "windsurf", "rider64", "idea64", "pycharm64", "webstorm64", "clion64", "sublime_text", "notepad++", "eclipse", "notepad"],
        _ when norm.Length > 0 => [norm],
        _ => Array.Empty<string>()
    };

    /// <summary>
    /// Locates the primary code/text editor surface inside a window (e.g. Visual Studio WpfTextView / Text Editor,
    /// VS Code Monaco editor, Notepad RichEditD2DPT, Notepad++ Scintilla) and sets UIA keyboard focus on it.
    /// Returns whether UIA SetFocus succeeded plus the center coordinates of the editor pane.
    /// </summary>
    public static (bool Focused, int CenterX, int CenterY) FocusEditorSurface(IntPtr hwnd, string? procName = null)
    {
        using var _ = WindowsPlatformBundle.WinDpiScope.Enter();
        var uia = Automation.Value;
        if (uia is null || hwnd == IntPtr.Zero) return (false, 0, 0);
        try
        {
            var root = uia.ElementFromHandle(hwnd);
            if (root is null) return (false, 0, 0);

            var cond = uia.CreateAndCondition(
                uia.CreatePropertyCondition(UIA_PropertyIds.UIA_IsOffscreenPropertyId, false),
                uia.CreateOrCondition(
                    uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_DocumentControlTypeId),
                    uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_EditControlTypeId)));

            var found = root.FindAll(TreeScope.TreeScope_Descendants, cond);
            if (found is null || found.Length == 0) return (false, 0, 0);

            IUIAutomationElement? best = null;
            long bestScore = -1;
            int bestCx = 0, bestCy = 0;

            int limit = Math.Min(found.Length, 120);
            for (int i = 0; i < limit; i++)
            {
                try
                {
                    var el = found.GetElement(i);
                    if (!AsBool(el.GetCurrentPropertyValue(UIA_PropertyIds.UIA_IsEnabledPropertyId))) continue;
                    var r = el.CurrentBoundingRectangle;
                    int w = r.right - r.left, h = r.bottom - r.top;
                    if (w < 120 || h < 60) continue; // skip search boxes, filter inputs, combo edits
                    var name = (el.CurrentName ?? "").ToLowerInvariant();
                    var cls = (el.CurrentClassName ?? "").ToLowerInvariant();
                    var aid = (el.CurrentAutomationId ?? "").ToLowerInvariant();
                    if (name.Contains("search") || name.Contains("find") || name.Contains("filter") ||
                        name.Contains("output") || name.Contains("terminal") || name.Contains("immediate") ||
                        name.Contains("package manager") || name.Contains("copilot") || aid.Contains("search"))
                        continue;

                    long score = (long)w * h;
                    if (name.Contains("text editor") || cls.Contains("wpftextview") || cls.Contains("scintilla") ||
                        cls.Contains("richedit") || aid.Contains("texteditor") || aid.Contains("monaco"))
                        score += 5_000_000L;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = el;
                        bestCx = r.left + w / 2;
                        bestCy = r.top + h / 2;
                    }
                }
                catch { }
            }

            if (best is null) return (false, 0, 0);
            try
            {
                best.SetFocus();
                return (true, bestCx, bestCy);
            }
            catch
            {
                return (false, bestCx, bestCy);
            }
        }
        catch { return (false, 0, 0); }
    }

    public static (bool Handled, bool Success, string Message) TryEditNotepadViaUia(
        IntPtr hwnd, string operation, string newText, string? findText)
    {
        var uia = Automation.Value;
        if (uia is null || hwnd == IntPtr.Zero) return (false, false, string.Empty);
        try
        {
            var root = uia.ElementFromHandle(hwnd);
            if (root is null) return (false, false, string.Empty);

            var cond = uia.CreateOrCondition(
                uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_DocumentControlTypeId),
                uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_EditControlTypeId));
            var docs = root.FindAll(TreeScope.TreeScope_Descendants, cond);
            if (docs is null || docs.Length == 0) return (false, false, string.Empty);

            IUIAutomationValuePattern? vp = null;
            for (int i = 0; i < docs.Length; i++)
            {
                var el = docs.GetElement(i);
                var r = el.CurrentBoundingRectangle;
                if ((r.right - r.left) < 100 || (r.bottom - r.top) < 50) continue;
                if (AsBool(el.GetCurrentPropertyValue(UIA_PropertyIds.UIA_ValueIsReadOnlyPropertyId))) continue;
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) is IUIAutomationValuePattern pat)
                {
                    vp = pat;
                    break;
                }
            }
            if (vp is null) return (false, false, string.Empty);

            var op = (operation ?? "append").Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
            string current = vp.CurrentValue ?? string.Empty;
            string nl = current.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\r\n";
            string normNew = (newText ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", nl);
            string updated;
            string msg;

            switch (op)
            {
                case "write":
                case "overwrite":
                    updated = normNew;
                    msg = "Updated content directly in open Notepad window.";
                    break;
                case "clear":
                    updated = string.Empty;
                    msg = "Cleared content in open Notepad window.";
                    break;
                case "append":
                case "add":
                    updated = string.IsNullOrEmpty(current)
                        ? normNew
                        : current + (current.EndsWith('\n') || current.EndsWith('\r') ? "" : nl) + normNew;
                    msg = "Appended content directly in open Notepad window.";
                    break;
                case "insert_after":
                {
                    if (string.IsNullOrEmpty(findText)) return (false, false, string.Empty);
                    int idx = current.IndexOf(findText, StringComparison.OrdinalIgnoreCase);
                    if (idx < 0) return (true, false, $"Could not find '{findText}' in open Notepad window.");
                    int lineEnd = current.IndexOf('\n', idx + findText.Length);
                    int pos = lineEnd >= 0 ? lineEnd + 1 : current.Length;
                    string pre = pos == current.Length && !current.EndsWith('\n') ? nl : "";
                    string suf = normNew.EndsWith('\n') ? "" : nl;
                    updated = current[..pos] + pre + normNew + suf + current[pos..];
                    msg = "Inserted content directly in open Notepad window.";
                    break;
                }
                case "replace":
                {
                    if (string.IsNullOrEmpty(findText)) return (false, false, string.Empty);
                    int idx = current.IndexOf(findText, StringComparison.OrdinalIgnoreCase);
                    if (idx < 0) return (true, false, $"Could not find '{findText}' in open Notepad window.");
                    updated = current[..idx] + normNew + current[(idx + findText.Length)..];
                    msg = "Replaced text directly in open Notepad window.";
                    break;
                }
                case "delete":
                case "remove":
                {
                    var target = !string.IsNullOrEmpty(findText) ? findText : newText;
                    if (string.IsNullOrEmpty(target))
                    {
                        updated = string.Empty;
                        msg = "Cleared content in open Notepad window.";
                        break;
                    }
                    int idx = current.IndexOf(target, StringComparison.OrdinalIgnoreCase);
                    if (idx < 0) return (true, false, $"Could not find '{target}' to delete in open Notepad window.");
                    int delEnd = idx + target.Length;
                    if ((idx == 0 || current[idx - 1] == '\n') && delEnd < current.Length)
                    {
                        if (current[delEnd] == '\r' && delEnd + 1 < current.Length && current[delEnd + 1] == '\n') delEnd += 2;
                        else if (current[delEnd] == '\n') delEnd += 1;
                    }
                    updated = current[..idx] + current[delEnd..];
                    msg = "Deleted text directly in open Notepad window.";
                    break;
                }
                default:
                    return (false, false, string.Empty);
            }

            vp.SetValue(updated);
            return (true, true, msg);
        }
        catch { return (false, false, string.Empty); }
    }

    public static (bool Handled, string Content) TryReadNotepadViaUia(IntPtr hwnd)
    {
        var uia = Automation.Value;
        if (uia is null || hwnd == IntPtr.Zero) return (false, string.Empty);
        try
        {
            var root = uia.ElementFromHandle(hwnd);
            if (root is null) return (false, string.Empty);

            var cond = uia.CreateOrCondition(
                uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_DocumentControlTypeId),
                uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_EditControlTypeId));
            var docs = root.FindAll(TreeScope.TreeScope_Descendants, cond);
            if (docs is null || docs.Length == 0) return (false, string.Empty);

            for (int i = 0; i < docs.Length; i++)
            {
                var el = docs.GetElement(i);
                var r = el.CurrentBoundingRectangle;
                if ((r.right - r.left) < 100 || (r.bottom - r.top) < 50) continue;
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_TextPatternId) is IUIAutomationTextPattern tp)
                {
                    var text = tp.DocumentRange?.GetText(-1) ?? string.Empty;
                    return (true, text);
                }
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) is IUIAutomationValuePattern vp)
                {
                    return (true, vp.CurrentValue ?? string.Empty);
                }
            }
            return (false, string.Empty);
        }
        catch { return (false, string.Empty); }
    }

    public static (bool Handled, bool Success, string Message) TrySelectTextViaUia(IntPtr hwnd, string? findText)
    {
        var uia = Automation.Value;
        if (uia is null || hwnd == IntPtr.Zero) return (false, false, string.Empty);
        try
        {
            var root = uia.ElementFromHandle(hwnd);
            if (root is null) return (false, false, string.Empty);

            var cond = uia.CreateOrCondition(
                uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_DocumentControlTypeId),
                uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_EditControlTypeId));
            var docs = root.FindAll(TreeScope.TreeScope_Descendants, cond);
            if (docs is null || docs.Length == 0) return (false, false, string.Empty);

            for (int i = 0; i < docs.Length; i++)
            {
                var el = docs.GetElement(i);
                var r = el.CurrentBoundingRectangle;
                if ((r.right - r.left) < 100 || (r.bottom - r.top) < 50) continue;
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_TextPatternId) is IUIAutomationTextPattern tp)
                {
                    var docRange = tp.DocumentRange;
                    if (docRange is null) continue;
                    try { el.SetFocus(); } catch { }
                    if (string.IsNullOrWhiteSpace(findText) || findText.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        docRange.Select();
                        return (true, true, "Selected all text via UI Automation.");
                    }
                    var match = docRange.FindText(findText, 0 /*forward*/, 1 /*ignoreCase*/);
                    if (match is not null)
                    {
                        try { match.ScrollIntoView(1); } catch { }
                        match.Select();
                        return (true, true, $"Selected '{findText}' via UI Automation.");
                    }
                }
            }
            return (false, false, string.Empty);
        }
        catch { return (false, false, string.Empty); }
    }

    public static bool ClearActiveTextViaUia(IntPtr fg)
    {
        var uia = Automation.Value;
        if (uia is null || fg == IntPtr.Zero) return false;
        try
        {
            var root = uia.ElementFromHandle(fg);
            if (root is not null)
            {
                var docCond = uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_DocumentControlTypeId);
                var docs = root.FindAll(TreeScope.TreeScope_Descendants, docCond);
                if (docs is not null)
                {
                    for (int i = 0; i < docs.Length; i++)
                    {
                        var doc = docs.GetElement(i);
                        if (TryClearValuePattern(doc)) return true;
                    }
                }
            }
            var focused = uia.GetFocusedElement();
            if (focused is not null && TryClearValuePattern(focused)) return true;
        }
        catch { }
        return false;
    }

    private static bool TryClearValuePattern(IUIAutomationElement el)
    {
        try
        {
            if (AsBool(el.GetCurrentPropertyValue(UIA_PropertyIds.UIA_ValueIsReadOnlyPropertyId)))
                return false;
            if (el.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) is IUIAutomationValuePattern vp)
            {
                vp.SetValue(string.Empty);
                return true;
            }
        }
        catch { }
        return false;
    }

    public static IReadOnlyList<IntPtr> CandidateWindows(int max = 5)
    {
        using var _ = WindowsPlatformBundle.WinDpiScope.Enter();
        var list = new List<IntPtr>(max);
        uint me = (uint)Environment.ProcessId;

        void Consider(IntPtr h)
        {
            if (h == IntPtr.Zero || h == _ownHwnd || list.Contains(h) || list.Count >= max) return;
            if (!IsWindowVisible(h) || IsIconic(h)) return;
            GetWindowThreadProcessId(h, out var pid);
            if (pid == me) return;
            if (DwmGetWindowAttribute(h, 14 /*DWMWA_CLOAKED*/, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return;
            var cls = GetClassName(h);
            if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW") return;
            if (!GetWindowRect(h, out var r) || (r.Right - r.Left) < 40 || (r.Bottom - r.Top) < 30) return;
            list.Add(h);
        }

        Consider(GetForegroundWindow());
        int guard = 0;
        for (var h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero && list.Count < max && guard < 300; h = GetWindow(h, 2 /*GW_HWNDNEXT*/), guard++)
            Consider(h);
        return list;
    }

    public static IReadOnlyList<(IntPtr Hwnd, string Browser)> BrowserWindows(string? wanted = null)
    {
        using var _ = WindowsPlatformBundle.WinDpiScope.Enter();
        var result = new List<(IntPtr, string)>();
        uint me = (uint)Environment.ProcessId;
        int guard = 0;
        for (var h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero && guard < 400; h = GetWindow(h, 2), guard++)
        {
            if (!IsWindowVisible(h) || h == _ownHwnd) continue;
            var c = GetClassName(h);
            if (c != "Chrome_WidgetWin_1" && c != "MozillaWindowClass") continue;
            if (!IsIconic(h) && (!GetWindowRect(h, out var r) || (r.Right - r.Left) < 200 || (r.Bottom - r.Top) < 150)) continue;
            GetWindowThreadProcessId(h, out var pid);
            if (pid == me) continue;
            string? name;
            try { using var p = Process.GetProcessById((int)pid); name = BrowserNames.FromProcess(p.ProcessName); }
            catch { continue; }
            if (name is null) continue;
            if (wanted is not null && !string.Equals(wanted, name, StringComparison.OrdinalIgnoreCase)) continue;
            result.Add((h, name));
        }
        return result;
    }

    public static bool BringToFront(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9 /*SW_RESTORE*/);
        if (GetForegroundWindow() == hwnd) return true;

        // Prefer AttachThreadInput + SetForegroundWindow (avoids tapping Alt, which activates menu bars in Visual Studio / Word / Notepad!).
        IntPtr fg = GetForegroundWindow();
        uint curTid = GetCurrentThreadId();
        uint fgTid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        uint tgtTid = GetWindowThreadProcessId(hwnd, out _);
        bool attachedFg = false, attachedTgt = false;
        try
        {
            if (fgTid != 0 && fgTid != curTid) attachedFg = AttachThreadInput(curTid, fgTid, true);
            if (tgtTid != 0 && tgtTid != curTid && tgtTid != fgTid) attachedTgt = AttachThreadInput(curTid, tgtTid, true);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTgt) AttachThreadInput(curTid, tgtTid, false);
            if (attachedFg) AttachThreadInput(curTid, fgTid, false);
        }

        for (int i = 0; i < 6; i++)
        {
            if (GetForegroundWindow() == hwnd) return true;
            Thread.Sleep(35);
        }

        // Last-resort fallback: Alt tap to satisfy Windows foreground lock, then dismiss any menu-bar focus cleanly.
        keybd_event(0x12, 0x38, 0, UIntPtr.Zero);
        keybd_event(0x12, 0x38, 2, UIntPtr.Zero);
        SetForegroundWindow(hwnd);
        for (int i = 0; i < 8; i++)
        {
            if (GetForegroundWindow() == hwnd) return true;
            Thread.Sleep(40);
        }
        return GetForegroundWindow() == hwnd;
    }

    public static string Describe(IntPtr hwnd)
    {
        var t = GetWindowText(hwnd);
        var cls = GetClassName(hwnd);
        return string.IsNullOrEmpty(t) ? $"[{cls}]" : $"“{t}” [{cls}]";
    }

    public static bool IsBrowser(IntPtr hwnd)
    {
        var c = GetClassName(hwnd);
        return c.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal) || c == "MozillaWindowClass";
    }

    private static IUIAutomationCondition BuildInteractiveCondition(CUIAutomation8 uia)
    {
        var typeIds = new[]
        {
            UIA_ControlTypeIds.UIA_ButtonControlTypeId,
            UIA_ControlTypeIds.UIA_SplitButtonControlTypeId,
            UIA_ControlTypeIds.UIA_HyperlinkControlTypeId,
            UIA_ControlTypeIds.UIA_EditControlTypeId,
            UIA_ControlTypeIds.UIA_ComboBoxControlTypeId,
            UIA_ControlTypeIds.UIA_CheckBoxControlTypeId,
            UIA_ControlTypeIds.UIA_RadioButtonControlTypeId,
            UIA_ControlTypeIds.UIA_MenuItemControlTypeId,
            UIA_ControlTypeIds.UIA_TabItemControlTypeId,
            UIA_ControlTypeIds.UIA_ListItemControlTypeId,
            UIA_ControlTypeIds.UIA_DataItemControlTypeId,
            UIA_ControlTypeIds.UIA_TreeItemControlTypeId
        };

        IUIAutomationCondition orCond = uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, typeIds[0]);
        for (int i = 1; i < typeIds.Length; i++)
        {
            orCond = uia.CreateOrCondition(
                orCond,
                uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, typeIds[i]));
        }
        orCond = uia.CreateOrCondition(
            orCond,
            uia.CreatePropertyCondition(UIA_PropertyIds.UIA_IsInvokePatternAvailablePropertyId, true));
        orCond = uia.CreateOrCondition(
            orCond,
            uia.CreatePropertyCondition(UIA_PropertyIds.UIA_IsTogglePatternAvailablePropertyId, true));

        var onScreen = uia.CreatePropertyCondition(UIA_PropertyIds.UIA_IsOffscreenPropertyId, false);
        return uia.CreateAndCondition(onScreen, orCond);
    }

    private static IReadOnlyList<UiElement> ScanFallbackWin32(IntPtr fg, int max)
    {
        var list = new List<UiElement>(64);
        var sw = Stopwatch.StartNew();
        int visited = 0;
        try
        {
            EnumChildWindows(fg, (IntPtr child, IntPtr _) =>
            {
                if (visited++ >= 400 || sw.ElapsedMilliseconds >= 200 || list.Count >= max) return false;
                if (!IsWindowVisible(child)) return true;
                var text = GetWindowText(child);
                if (string.IsNullOrWhiteSpace(text)) return true;
                if (!GetWindowRect(child, out var r)) return true;
                int w = r.Right - r.Left, h = r.Bottom - r.Top;
                if (w < 6 || h < 6 || w > 4000 || h > 3000) return true;
                var cls = GetClassName(child).ToLowerInvariant();
                var kind = cls.Contains("button") ? "button" : cls.Contains("edit") ? "input" : cls.Contains("combo") ? "combo" : "control";
                list.Add(new UiElement(list.Count + 1, kind, text.Trim(), r.Left, r.Top, w, h));
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return list;
    }

    private static bool AsBool(object? v) => v switch
    {
        bool b => b,
        int i => i != 0,
        _ => false
    };

    private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static string KindOf(int typeId)
    {
        if (typeId == UIA_ControlTypeIds.UIA_ButtonControlTypeId || typeId == UIA_ControlTypeIds.UIA_SplitButtonControlTypeId) return "button";
        if (typeId == UIA_ControlTypeIds.UIA_HyperlinkControlTypeId) return "link";
        if (typeId == UIA_ControlTypeIds.UIA_EditControlTypeId) return "input";
        if (typeId == UIA_ControlTypeIds.UIA_ComboBoxControlTypeId) return "combo";
        if (typeId == UIA_ControlTypeIds.UIA_CheckBoxControlTypeId) return "checkbox";
        if (typeId == UIA_ControlTypeIds.UIA_RadioButtonControlTypeId) return "radio";
        if (typeId == UIA_ControlTypeIds.UIA_MenuItemControlTypeId) return "menuitem";
        if (typeId == UIA_ControlTypeIds.UIA_TabItemControlTypeId) return "tab";
        if (typeId == UIA_ControlTypeIds.UIA_ListItemControlTypeId || typeId == UIA_ControlTypeIds.UIA_DataItemControlTypeId) return "item";
        if (typeId == UIA_ControlTypeIds.UIA_TreeItemControlTypeId) return "treeitem";
        return "control";
    }

    private static string GetWindowText(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString().Trim();
    }

    private static string GetClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(96);
        GetClassNameW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
}
#endif
