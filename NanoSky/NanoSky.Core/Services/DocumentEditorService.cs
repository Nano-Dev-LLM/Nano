using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace NanoSky.Services;

public sealed record DocumentMatch(string Path, string Name, string Extension, long SizeBytes, DateTime ModifiedUtc);

public sealed record DocumentReadResult(bool Success, string Path, string Content, bool Truncated, string? Error = null);

public sealed record DocumentEditResult(bool Success, string Path, string Message, string? BackupPath = null, bool RequiresCloseApp = false);

/// <summary>
/// Safe, cross-platform, zero-dependency local document finder, reader, and editor.
/// Supports Microsoft Word OOXML (.docx — preserving styles and handling split XML runs)
/// as well as plain text, Markdown, RTF, HTML, LaTeX, JSON, CSV, and source code files.
/// Always creates a timestamped backup before modifying an existing document.
/// </summary>
public static class DocumentEditorService
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".xlsm", ".txt", ".md", ".markdown", ".rtf", ".html", ".htm", ".tex",
        ".csv", ".json", ".xml", ".xaml", ".razor", ".yaml", ".yml", ".toml", ".ini", ".cfg",
        ".cs", ".csproj", ".sln", ".vb", ".fs", ".py", ".js", ".jsx", ".ts", ".tsx",
        ".java", ".kt", ".go", ".rs", ".rb", ".php", ".swift", ".cpp", ".c", ".h", ".hpp", ".sql", ".css", ".sh", ".ps1"
    };

    private static readonly HashSet<string> SkipDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", ".ssh", ".gnupg", "node_modules", "bin", "obj",
        "AppData", "Library", "__pycache__", ".cache", ".local", "Windows", "Program Files", "Program Files (x86)"
    };

    private static readonly Regex SensitiveFileRx = new(
        @"(^|[\\/])(\.env(\..+)?|id_rsa.*|id_ed25519.*|authorized_keys|known_hosts|credentials(\..+)?|secrets?(\..+)?|config\.json|.*\.pfx|.*\.pem|.*\.key|.*\.kdbx)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsPathAllowed(string? rawPath, out string fullPath, out string? error)
    {
        fullPath = "";
        error = null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "File path is empty.";
            return false;
        }

        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
            if (expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith("~\\", StringComparison.Ordinal))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                expanded = Path.Combine(home, expanded[2..]);
            }
            fullPath = Path.GetFullPath(expanded);
        }
        catch (Exception ex)
        {
            error = $"Invalid path: {ex.Message}";
            return false;
        }

        if (SensitiveFileRx.IsMatch(fullPath))
        {
            error = "Access to sensitive or credential files is blocked by safety policy.";
            return false;
        }

        var norm = fullPath.Replace('\\', '/').ToLowerInvariant();
        if (norm.StartsWith("/etc/") || norm.StartsWith("/usr/") || norm.StartsWith("/bin/") ||
            norm.StartsWith("/sbin/") || norm.StartsWith("/system/") || norm.StartsWith("/proc/") ||
            norm.StartsWith("/sys/") || Regex.IsMatch(norm, @"^[a-z]:/(windows|program files|program files \(x86\)|programdata)/"))
        {
            error = "Modifying system directories is blocked by safety policy.";
            return false;
        }

        return true;
    }

    public static IReadOnlyList<DocumentMatch> FindDocuments(string query, int maxResults = 12, IEnumerable<string>? extraRoots = null)
    {
        var raw = (query ?? "").Trim().Trim('"');
        if (raw.Length > 0 && File.Exists(raw) && IsPathAllowed(raw, out var directPath, out _))
        {
            var fi = new FileInfo(directPath);
            return new[] { new DocumentMatch(fi.FullName, fi.Name, fi.Extension, fi.Length, fi.LastWriteTimeUtc) };
        }

        var tokens = Regex.Split(raw.ToLowerInvariant(), @"[^\p{L}\p{N}]+")
            .Where(t => t.Length >= 2 && t is not ("my" or "the" or "file" or "doc" or "document" or "existing" or "edit" or "modify" or "update" or "fix" or "please" or "find" or "open"))
            .Distinct()
            .ToArray();

        var roots = new List<string>();
        if (extraRoots is not null)
        {
            foreach (var r in extraRoots)
                if (!string.IsNullOrWhiteSpace(r) && Directory.Exists(r)) roots.Add(r);
        }
        else
        {
            AddIfExists(roots, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            AddIfExists(roots, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                AddIfExists(roots, Path.Combine(home, "Downloads"));
                AddIfExists(roots, Path.Combine(home, "OneDrive", "Documents"));
                AddIfExists(roots, Path.Combine(home, "OneDrive", "Desktop"));
                AddIfExists(roots, Path.Combine(home, "Documents"));
                AddIfExists(roots, Path.Combine(home, "Desktop"));
            }
        }

        var uniqueRoots = roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var matches = new List<(int Score, DocumentMatch Match)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int scannedFiles = 0;

        foreach (var root in uniqueRoots)
        {
            ScanDirectory(root, depth: 0, maxDepth: 3, tokens, matches, seen, ref scannedFiles);
            if (scannedFiles >= 1500) break;
        }

        return matches
            .OrderByDescending(m => m.Score)
            .ThenByDescending(m => m.Match.ModifiedUtc)
            .Take(Math.Clamp(maxResults, 1, 25))
            .Select(m => m.Match)
            .ToList();
    }

    private static void AddIfExists(List<string> list, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            list.Add(path);
    }

    private static void ScanDirectory(
        string dir, int depth, int maxDepth, string[] tokens,
        List<(int Score, DocumentMatch Match)> matches, HashSet<string> seen, ref int scannedFiles)
    {
        if (depth > maxDepth || scannedFiles >= 1500) return;

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir); }
        catch { return; }

        foreach (var f in files)
        {
            if (++scannedFiles > 1500) break;
            var ext = Path.GetExtension(f);
            if (!SupportedExtensions.Contains(ext)) continue;
            if (!IsPathAllowed(f, out var full, out _) || !seen.Add(full)) continue;

            var nameLower = Path.GetFileNameWithoutExtension(full).ToLowerInvariant();
            var fullLower = full.ToLowerInvariant();
            int score = 0;
            if (tokens.Length == 0)
            {
                score = ext.Equals(".docx", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            }
            else
            {
                foreach (var t in tokens)
                {
                    if (nameLower == t) score += 10;
                    else if (nameLower.Contains(t, StringComparison.Ordinal)) score += 6;
                    else if (fullLower.Contains(t, StringComparison.Ordinal)) score += 2;
                }
                if (score == 0) continue;
                if (ext.Equals(".docx", StringComparison.OrdinalIgnoreCase)) score += 2;
                if (nameLower.Contains("resume", StringComparison.Ordinal) || nameLower.Contains("cv", StringComparison.Ordinal))
                    score += 1;
            }

            try
            {
                var fi = new FileInfo(full);
                if (fi.Name.Contains(".bak-", StringComparison.OrdinalIgnoreCase)) continue;
                matches.Add((score, new DocumentMatch(full, fi.Name, fi.Extension, fi.Length, fi.LastWriteTimeUtc)));
            }
            catch { }
        }

        if (depth >= maxDepth) return;
        IEnumerable<string> subdirs;
        try { subdirs = Directory.EnumerateDirectories(dir); }
        catch { return; }

        foreach (var sub in subdirs)
        {
            var leaf = Path.GetFileName(sub);
            if (string.IsNullOrWhiteSpace(leaf) || leaf.StartsWith('.') || SkipDirNames.Contains(leaf)) continue;
            ScanDirectory(sub, depth + 1, maxDepth, tokens, matches, seen, ref scannedFiles);
            if (scannedFiles >= 1500) break;
        }
    }

    public static DocumentReadResult ReadDocument(string rawPath, int maxChars = 16000)
    {
        if (!IsPathAllowed(rawPath, out var path, out var err))
            return new(false, rawPath ?? "", "", false, err);
        if (!File.Exists(path))
            return new(false, path, "", false, $"File not found: {path}");

        var ext = Path.GetExtension(path);
        try
        {
            string text;
            if (ext.Equals(".docx", StringComparison.OrdinalIgnoreCase))
            {
                text = ReadDocxText(path);
            }
            else if (ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".xlsm", StringComparison.OrdinalIgnoreCase))
            {
                var xl = OfficeDocumentService.ReadExcel(path, maxRows: 100);
                if (!xl.Success) return new(false, path, "", false, xl.Error);
                text = xl.MarkdownPreview;
            }
            else if (ext.Equals(".rtf", StringComparison.OrdinalIgnoreCase))
            {
                var raw = ReadTextShared(path);
                text = StripBasicRtf(raw);
            }
            else if (ext.Equals(".doc", StringComparison.OrdinalIgnoreCase))
            {
                return new(false, path, "", false,
                    "Legacy binary .doc format cannot be edited directly. Save it as .docx in Word or edit directly in the open Word window.");
            }
            else
            {
                text = ReadTextShared(path);
            }

            int limit = Math.Clamp(maxChars, 500, 60000);
            bool trunc = text.Length > limit;
            if (trunc) text = text[..limit] + "\n… [truncated]";
            return new(true, path, text, trunc);
        }
        catch (IOException ex)
        {
            return new(false, path, "", false, $"File may be open/locked in another app: {ex.Message}");
        }
        catch (Exception ex)
        {
            return new(false, path, "", false, $"Could not read document: {ex.Message}");
        }
    }

    public static DocumentEditResult ModifyDocument(
        string rawPath,
        string? operation,
        string? newText,
        string? findText = null,
        string? anchorText = null,
        bool createBackup = true)
    {
        if (!IsPathAllowed(rawPath, out var path, out var err))
            return new(false, rawPath ?? "", err ?? "Blocked path.");

        var op = (operation ?? "").Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
        if (op is "section" or "update_section" or "replace_summary" or "update_summary")
            op = "replace_section";
        if (op is "" or "edit" or "update")
            op = !string.IsNullOrEmpty(findText) ? "replace" : !string.IsNullOrEmpty(anchorText) ? "insert_after" : "append";

        var ext = Path.GetExtension(path);
        if (!File.Exists(path))
        {
            if (op == "write" && ext is not (".docx" or ".doc"))
            {
                var parent = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
                File.WriteAllText(path, newText ?? "", new UTF8Encoding(false));
                return new(true, path, $"Created {Path.GetFileName(path)}.");
            }
            return new(false, path, $"File not found: {path}");
        }

        if (ext.Equals(".doc", StringComparison.OrdinalIgnoreCase))
            return new(false, path, "Legacy binary .doc cannot be modified directly. Save as .docx or edit directly inside Word.", RequiresCloseApp: true);

        string? backupPath = null;
        try
        {
            if (createBackup)
            {
                var dir = Path.GetDirectoryName(path) ?? "";
                var stem = Path.GetFileNameWithoutExtension(path);
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                backupPath = Path.Combine(dir, $"{stem}.bak-{stamp}{ext}");
                CopyShared(path, backupPath);
            }

            if (ext.Equals(".docx", StringComparison.OrdinalIgnoreCase))
                return ModifyDocx(path, op, newText ?? "", findText, anchorText, backupPath);

            return ModifyPlainText(path, op, newText ?? "", findText, anchorText, backupPath);
        }
        catch (IOException ex)
        {
            return new(false, path,
                $"Could not save {Path.GetFileName(path)} because it appears to be open in another program (e.g. Word). Close it or edit directly in the open window. ({ex.Message})",
                backupPath, RequiresCloseApp: true);
        }
        catch (Exception ex)
        {
            return new(false, path, $"Failed to modify {Path.GetFileName(path)}: {ex.Message}", backupPath);
        }
    }

    public static bool IsDestructiveEdit(string? operation, string? findText, string? newText)
    {
        var op = (operation ?? "").Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
        if (op is "write" or "overwrite" or "delete" or "remove" or "clear") return true;
        if (op == "replace" && !string.IsNullOrEmpty(findText) && string.IsNullOrEmpty(newText) && findText.Length >= 40)
            return true;
        return false;
    }

    private static string ReadTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return sr.ReadToEnd();
    }

    private static void CopyShared(string src, string dst)
    {
        using var inFs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var outFs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
        inFs.CopyTo(outFs);
    }

    private static DocumentEditResult ModifyPlainText(
        string path, string op, string newText, string? findText, string? anchorText, string? backupPath)
    {
        var original = ReadTextShared(path);
        string updated;
        string summary;
        string nl = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        switch (op)
        {
            case "replace":
            {
                if (string.IsNullOrEmpty(findText))
                    return new(false, path, "replace requires find_text.", backupPath);
                int idx = original.IndexOf(findText, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    updated = original[..idx] + newText + original[(idx + findText.Length)..];
                    summary = $"Replaced text in {Path.GetFileName(path)}.";
                }
                else
                {
                    var rx = BuildFlexibleWhitespaceRegex(findText);
                    var m = rx.Match(original);
                    if (!m.Success)
                        return new(false, path, $"Could not find the target text in {Path.GetFileName(path)}. Read the document first or use replace_section with the section heading.", backupPath);
                    updated = original[..m.Index] + newText + original[(m.Index + m.Length)..];
                    summary = $"Replaced text in {Path.GetFileName(path)}.";
                }
                break;
            }
            case "replace_section":
            {
                var sectionName = !string.IsNullOrWhiteSpace(anchorText) ? anchorText! : findText ?? "";
                if (string.IsNullOrWhiteSpace(sectionName))
                    return new(false, path, "replace_section requires anchor_text or find_text (the section heading, e.g. 'Summary').", backupPath);
                var lines = original.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n').ToList();
                int headIdx = lines.FindIndex(l => MatchesSectionHeading(l, sectionName));
                if (headIdx < 0)
                    return new(false, path, $"Section heading '{Trunc(sectionName)}' not found in {Path.GetFileName(path)}.", backupPath);
                int endIdx = headIdx + 1;
                while (endIdx < lines.Count && !IsLikelySectionHeading(lines[endIdx], isStyledHeading: false))
                    endIdx++;
                lines.RemoveRange(headIdx + 1, endIdx - (headIdx + 1));
                var newLines = SplitLines(newText);
                lines.InsertRange(headIdx + 1, newLines);
                updated = string.Join(nl, lines);
                summary = $"Updated '{sectionName.Trim()}' section in {Path.GetFileName(path)}.";
                break;
            }
            case "insert_after":
            {
                if (string.IsNullOrEmpty(anchorText))
                    return new(false, path, "insert_after requires anchor_text.", backupPath);
                var idx = original.IndexOf(anchorText, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                    return new(false, path, $"Anchor text not found in {Path.GetFileName(path)}.", backupPath);
                int lineEnd = original.IndexOf('\n', idx + anchorText.Length);
                int insertPos = lineEnd >= 0 ? lineEnd + 1 : original.Length;
                var prefix = insertPos == original.Length && !original.EndsWith('\n') ? nl : "";
                var suffix = newText.EndsWith('\n') ? "" : nl;
                updated = original[..insertPos] + prefix + newText + suffix + original[insertPos..];
                summary = $"Inserted new content in {Path.GetFileName(path)}.";
                break;
            }
            case "append":
            {
                var sep = original.Length == 0 ? "" : original.EndsWith("\n\n", StringComparison.Ordinal) ? "" : original.EndsWith('\n') ? nl : nl + nl;
                updated = original + sep + newText;
                summary = $"Appended content to {Path.GetFileName(path)}.";
                break;
            }
            case "delete":
            case "remove":
            case "clear":
            {
                var target = !string.IsNullOrEmpty(findText) ? findText : (!string.IsNullOrEmpty(anchorText) ? anchorText : newText);
                if (op == "clear" && string.IsNullOrEmpty(target))
                {
                    updated = string.Empty;
                    summary = $"Cleared {Path.GetFileName(path)}.";
                    break;
                }
                if (string.IsNullOrEmpty(target))
                    return new(false, path, "delete requires find_text or anchor_text.", backupPath);

                int idx = original.IndexOf(target, StringComparison.Ordinal);
                int matchLen = target.Length;
                if (idx < 0)
                {
                    var rx = BuildFlexibleWhitespaceRegex(target);
                    var m = rx.Match(original);
                    if (m.Success) { idx = m.Index; matchLen = m.Length; }
                }
                if (idx >= 0)
                {
                    int delStart = idx;
                    int delEnd = idx + matchLen;
                    // If the deleted text spans a whole line, also consume one adjacent newline to avoid stray blank lines.
                    bool atLineStart = delStart == 0 || original[delStart - 1] == '\n';
                    if (atLineStart && delEnd < original.Length)
                    {
                        if (original[delEnd] == '\r' && delEnd + 1 < original.Length && original[delEnd + 1] == '\n') delEnd += 2;
                        else if (original[delEnd] == '\n') delEnd += 1;
                    }
                    updated = original[..delStart] + original[delEnd..];
                    summary = $"Deleted text from {Path.GetFileName(path)}.";
                }
                else
                {
                    var lines = original.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n').ToList();
                    int headIdx = lines.FindIndex(l => MatchesSectionHeading(l, target));
                    if (headIdx < 0)
                        return new(false, path, $"Could not find '{Trunc(target)}' to delete in {Path.GetFileName(path)}.", backupPath);
                    int endIdx = headIdx + 1;
                    while (endIdx < lines.Count && !IsLikelySectionHeading(lines[endIdx], isStyledHeading: false))
                        endIdx++;
                    lines.RemoveRange(headIdx, endIdx - headIdx);
                    updated = string.Join(nl, lines);
                    summary = $"Deleted '{target.Trim()}' section from {Path.GetFileName(path)}.";
                }
                break;
            }
            case "write":
            case "overwrite":
                updated = newText;
                summary = $"Updated {Path.GetFileName(path)}.";
                break;
            default:
                return new(false, path, $"Unsupported operation '{op}'. Use replace, replace_section, insert_after, append, delete, or write.", backupPath);
        }

        var tmp = path + ".nanosky.tmp";
        File.WriteAllText(tmp, updated, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        return new(true, path, backupPath is not null ? $"{summary} Backup saved as {Path.GetFileName(backupPath)}." : summary, backupPath);
    }

    private static string ReadDocxText(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        var entry = zip.GetEntry("word/document.xml") ?? throw new InvalidDataException("Missing word/document.xml inside .docx.");
        using var stream = entry.Open();
        var doc = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        var sb = new StringBuilder();
        foreach (var p in doc.Descendants(W + "p"))
        {
            var line = ExtractParagraphText(p);
            sb.AppendLine(line);
        }
        return sb.ToString().TrimEnd();
    }

    private static string ExtractParagraphText(XElement paragraph)
    {
        var sb = new StringBuilder();
        foreach (var node in paragraph.Descendants())
        {
            if (node.Name == W + "t") sb.Append(node.Value);
            else if (node.Name == W + "tab") sb.Append('\t');
            else if (node.Name == W + "br" || node.Name == W + "cr") sb.Append('\n');
        }
        return sb.ToString();
    }

    private static DocumentEditResult ModifyDocx(
        string path, string op, string newText, string? findText, string? anchorText, string? backupPath)
    {
        var tmpZip = path + ".nanosky.tmp.docx";
        try
        {
            // Verify exclusive write availability up front by copying to temp and modifying temp first.
            CopyShared(path, tmpZip);

            string summary;
            using (var zip = ZipFile.Open(tmpZip, ZipArchiveMode.Update))
            {
                var entry = zip.GetEntry("word/document.xml")
                    ?? throw new InvalidDataException("Missing word/document.xml inside .docx.");

                XDocument doc;
                using (var readStream = entry.Open())
                    doc = XDocument.Load(readStream, LoadOptions.PreserveWhitespace);

                var body = doc.Root?.Element(W + "body")
                    ?? throw new InvalidDataException("Invalid .docx structure: missing w:body.");

                switch (op)
                {
                    case "replace":
                    {
                        if (string.IsNullOrEmpty(findText))
                            return new(false, path, "replace requires find_text.", backupPath);
                        bool replaced = ReplaceAcrossParagraphRuns(body, findText, newText);
                        if (!replaced && ReplaceAcrossMultipleParagraphs(body, findText, newText))
                            replaced = true;
                        if (!replaced)
                        {
                            var headings = ListHeadings(body);
                            var hint = headings.Count > 0 ? $" Headings found: {string.Join(", ", headings.Take(8))}. Try operation='replace_section' with anchor_text." : "";
                            return new(false, path, $"Could not find '{Trunc(findText)}' in {Path.GetFileName(path)}.{hint}", backupPath);
                        }
                        summary = $"Updated text in {Path.GetFileName(path)}.";
                        break;
                    }
                    case "replace_section":
                    {
                        var sectionName = !string.IsNullOrWhiteSpace(anchorText) ? anchorText! : findText ?? "";
                        if (string.IsNullOrWhiteSpace(sectionName))
                            return new(false, path, "replace_section requires anchor_text or find_text (e.g. 'Summary').", backupPath);
                        if (!ReplaceSectionInDocx(body, sectionName, newText, out int removedCount, out int insertedCount))
                        {
                            var headings = ListHeadings(body);
                            var hint = headings.Count > 0 ? $" Headings found: {string.Join(", ", headings.Take(8))}." : "";
                            return new(false, path, $"Section heading '{Trunc(sectionName)}' not found in {Path.GetFileName(path)}.{hint}", backupPath);
                        }
                        summary = $"Updated '{sectionName.Trim()}' section in {Path.GetFileName(path)} (replaced {removedCount} with {insertedCount} paragraph(s)).";
                        break;
                    }
                    case "insert_after":
                    {
                        if (string.IsNullOrEmpty(anchorText))
                            return new(false, path, "insert_after requires anchor_text.", backupPath);
                        var flexAnchor = BuildFlexibleWhitespaceRegex(anchorText);
                        var anchorP = body.Descendants(W + "p")
                            .FirstOrDefault(p =>
                            {
                                var pt = ExtractParagraphText(p);
                                return pt.Contains(anchorText, StringComparison.OrdinalIgnoreCase) || flexAnchor.IsMatch(pt);
                            });
                        if (anchorP is null)
                            return new(false, path, $"Anchor paragraph '{Trunc(anchorText)}' not found in {Path.GetFileName(path)}.", backupPath);

                        var lines = SplitLines(newText);
                        XElement insertAfter = anchorP;
                        foreach (var line in lines)
                        {
                            var newP = BuildStyledParagraph(anchorP, line);
                            insertAfter.AddAfterSelf(newP);
                            insertAfter = newP;
                        }
                        summary = $"Inserted {lines.Length} line(s) into {Path.GetFileName(path)}.";
                        break;
                    }
                    case "append":
                    {
                        var styleRef = body.Elements(W + "p").LastOrDefault(p => ExtractParagraphText(p).Trim().Length > 0);
                        var sectPr = body.Element(W + "sectPr");
                        var lines = SplitLines(newText);
                        foreach (var line in lines)
                        {
                            var newP = BuildStyledParagraph(styleRef, line);
                            if (sectPr is not null) sectPr.AddBeforeSelf(newP);
                            else body.Add(newP);
                        }
                        summary = $"Appended {lines.Length} line(s) to {Path.GetFileName(path)}.";
                        break;
                    }
                    case "delete":
                    case "remove":
                    case "clear":
                    {
                        var target = !string.IsNullOrEmpty(findText) ? findText : (!string.IsNullOrEmpty(anchorText) ? anchorText : newText);
                        if (op == "clear" && string.IsNullOrEmpty(target))
                        {
                            foreach (var oldP in body.Elements(W + "p").ToList()) oldP.Remove();
                            summary = $"Cleared {Path.GetFileName(path)}.";
                            break;
                        }
                        if (string.IsNullOrEmpty(target))
                            return new(false, path, "delete requires find_text or anchor_text.", backupPath);

                        bool removed = false;
                        // 1. If a whole paragraph matches target closely, remove the entire paragraph cleanly.
                        var flexRx = BuildFlexibleWhitespaceRegex(target);
                        var exactP = body.Elements(W + "p").FirstOrDefault(p =>
                        {
                            var pt = ExtractParagraphText(p).Trim();
                            return pt.Length > 0 && (pt.Equals(target.Trim(), StringComparison.OrdinalIgnoreCase) ||
                                (flexRx.IsMatch(pt) && flexRx.Match(pt).Length >= pt.Length - 2));
                        });
                        if (exactP is not null)
                        {
                            exactP.Remove();
                            removed = true;
                        }
                        else if (ReplaceAcrossParagraphRuns(body, target, "") || ReplaceAcrossMultipleParagraphs(body, target, ""))
                        {
                            removed = true;
                        }
                        else if (ReplaceSectionInDocx(body, target, "", out _, out _))
                        {
                            // Also remove the section heading paragraph itself when deleting a whole section.
                            var headP = body.Elements(W + "p").FirstOrDefault(p => MatchesSectionHeading(ExtractParagraphText(p), target));
                            headP?.Remove();
                            removed = true;
                        }
                        if (!removed)
                            return new(false, path, $"Could not find '{Trunc(target)}' to delete in {Path.GetFileName(path)}.", backupPath);
                        summary = $"Deleted content from {Path.GetFileName(path)}.";
                        break;
                    }
                    case "write":
                    case "overwrite":
                    {
                        var styleRef = body.Elements(W + "p").FirstOrDefault();
                        var sectPr = body.Element(W + "sectPr");
                        foreach (var oldP in body.Elements(W + "p").ToList()) oldP.Remove();
                        foreach (var line in SplitLines(newText))
                        {
                            var newP = BuildStyledParagraph(styleRef, line);
                            if (sectPr is not null) sectPr.AddBeforeSelf(newP);
                            else body.Add(newP);
                        }
                        summary = $"Rewrote {Path.GetFileName(path)}.";
                        break;
                    }
                    default:
                        return new(false, path, $"Unsupported operation '{op}'. Use replace, replace_section, insert_after, append, delete, or write.", backupPath);
                }

                entry.Delete();
                var fresh = zip.CreateEntry("word/document.xml", CompressionLevel.Optimal);
                using var outStream = fresh.Open();
                doc.Save(outStream, SaveOptions.DisableFormatting);
            }

            File.Move(tmpZip, path, overwrite: true);
            return new(true, path, backupPath is not null ? $"{summary} Backup saved as {Path.GetFileName(backupPath)}." : summary, backupPath);
        }
        finally
        {
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
        }
    }

    private static bool ReplaceAcrossParagraphRuns(XElement body, string findText, string newText)
    {
        var paragraphs = body.Descendants(W + "p").ToList();
        var flexRx = BuildFlexibleWhitespaceRegex(findText);

        foreach (var p in paragraphs)
        {
            var textNodes = p.Descendants(W + "t").ToList();
            if (textNodes.Count == 0) continue;

            var combined = string.Concat(textNodes.Select(t => t.Value));
            int matchStart = combined.IndexOf(findText, StringComparison.Ordinal);
            int matchLen = findText.Length;
            if (matchStart < 0)
            {
                var m = flexRx.Match(combined);
                if (!m.Success) continue;
                matchStart = m.Index;
                matchLen = m.Length;
            }
            int matchEnd = matchStart + matchLen;

            // Map combined character offsets back to individual <w:t> nodes so untouched runs keep exact formatting.
            int cursor = 0;
            bool inserted = false;
            foreach (var tn in textNodes)
            {
                var val = tn.Value;
                int start = cursor;
                int end = cursor + val.Length;
                cursor = end;

                if (end <= matchStart || start >= matchEnd) continue;

                var before = start < matchStart ? val[..(matchStart - start)] : "";
                var after = end > matchEnd ? val[(matchEnd - start)..] : "";

                if (!inserted)
                {
                    SetTextNodeWithLineBreaks(tn, before + newText + after);
                    inserted = true;
                }
                else
                {
                    tn.Value = before + after;
                    if (tn.Value.Length > 0)
                        tn.SetAttributeValue(XNamespace.Xml + "space", "preserve");
                }
            }
            return true;
        }
        return false;
    }

    private static bool ReplaceAcrossMultipleParagraphs(XElement body, string findText, string newText)
    {
        var normFind = NormalizeMatchText(findText);
        if (normFind.Length < 4) return false;
        var findLines = SplitLines(findText).Select(NormalizeMatchText).Where(l => l.Length > 0).ToList();
        if (findLines.Count < 2) return false;

        var parents = body.DescendantsAndSelf()
            .Where(el => el.Elements(W + "p").Count() >= 2)
            .ToList();

        foreach (var parent in parents)
        {
            var paras = parent.Elements(W + "p").ToList();
            for (int i = 0; i < paras.Count; i++)
            {
                if (!NormalizeMatchText(ExtractParagraphText(paras[i])).Contains(findLines[0], StringComparison.OrdinalIgnoreCase))
                    continue;
                int j = i;
                int fIdx = 0;
                var span = new List<XElement>();
                while (j < paras.Count && fIdx < findLines.Count)
                {
                    var pNorm = NormalizeMatchText(ExtractParagraphText(paras[j]));
                    span.Add(paras[j]);
                    if (pNorm.Length > 0 && pNorm.Contains(findLines[fIdx], StringComparison.OrdinalIgnoreCase))
                        fIdx++;
                    else if (pNorm.Length > 0)
                        break;
                    j++;
                }
                if (fIdx == findLines.Count && span.Count >= 2)
                {
                    var styleRef = span[0];
                    var insertAfter = span[^1];
                    foreach (var line in SplitLines(newText))
                    {
                        var np = BuildStyledParagraph(styleRef, line);
                        insertAfter.AddAfterSelf(np);
                        insertAfter = np;
                    }
                    foreach (var oldP in span) oldP.Remove();
                    return true;
                }
            }
        }
        return false;
    }

    private static bool ReplaceSectionInDocx(XElement body, string sectionName, string newText, out int removedCount, out int insertedCount)
    {
        removedCount = 0;
        insertedCount = 0;

        var paras = body.Descendants(W + "p").ToList();
        int headIdx = paras.FindIndex(p => MatchesSectionHeading(ExtractParagraphText(p), sectionName));
        if (headIdx < 0) return false;

        var headP = paras[headIdx];
        var parent = headP.Parent;
        if (parent is null) return false;

        var siblings = parent.Elements(W + "p").ToList();
        int localIdx = siblings.IndexOf(headP);
        if (localIdx < 0) return false;

        var oldBody = new List<XElement>();
        for (int i = localIdx + 1; i < siblings.Count; i++)
        {
            var cand = siblings[i];
            if (IsLikelySectionHeading(ExtractParagraphText(cand), HasHeadingStyle(cand)))
                break;
            oldBody.Add(cand);
        }

        var styleRef = oldBody.FirstOrDefault(p => ExtractParagraphText(p).Trim().Length > 0) ?? headP;
        var insertAfter = headP;
        var lines = SplitLines(newText);
        foreach (var line in lines)
        {
            var newP = BuildStyledParagraph(styleRef, line);
            insertAfter.AddAfterSelf(newP);
            insertAfter = newP;
            insertedCount++;
        }

        foreach (var oldP in oldBody)
        {
            oldP.Remove();
            removedCount++;
        }
        return true;
    }

    private static void SetTextNodeWithLineBreaks(XElement tn, string value)
    {
        var normalized = (value ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
        if (!normalized.Contains('\n'))
        {
            tn.Value = normalized;
            tn.SetAttributeValue(XNamespace.Xml + "space", "preserve");
            return;
        }
        var lines = normalized.Split('\n');
        tn.Value = lines[0];
        tn.SetAttributeValue(XNamespace.Xml + "space", "preserve");
        XNode after = tn;
        for (int i = 1; i < lines.Length; i++)
        {
            var br = new XElement(W + "br");
            var nextT = new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), lines[i]);
            after.AddAfterSelf(br, nextT);
            after = nextT;
        }
    }

    private static bool HasHeadingStyle(XElement p)
    {
        var style = p.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val")?.Value ?? "";
        return style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) ||
               style.Equals("Title", StringComparison.OrdinalIgnoreCase) ||
               style.Equals("Subtitle", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Regex KnownResumeHeadingRx = new(
        @"^(?:(?:professional|executive|career)\s+)?(?:summary|profile|objective|about(?:\s+me)?|highlights|qualifications|experience|work\s+experience|employment(?:\s+history)?|career\s+history|education|academic\s+background|skills|technical\s+skills|core\s+competencies|projects|key\s+projects|certifications?|licenses?(?:\s+&\s+certifications?)?|awards?|honors?|publications?|languages?|volunteer(?:ing)?|interests?|references?|contact(?:\s+information)?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool MatchesSectionHeading(string rawLine, string query)
    {
        var line = NormalizeMatchText(rawLine).Trim(':', '-', '–', '—', ' ', '#');
        var q = NormalizeMatchText(query).Trim(':', '-', '–', '—', ' ', '#');
        if (line.Length == 0 || q.Length == 0 || line.Length > 80) return false;
        if (string.Equals(line, q, StringComparison.OrdinalIgnoreCase)) return true;
        return line.Length <= q.Length + 24 &&
               Regex.IsMatch(line, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(q)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase);
    }

    private static bool IsLikelySectionHeading(string rawLine, bool isStyledHeading)
    {
        var t = NormalizeMatchText(rawLine).Trim(':', '-', '–', '—', ' ', '#');
        if (t.Length == 0) return false;
        if (isStyledHeading) return true;
        if (t.Length > 55) return false;
        if (KnownResumeHeadingRx.IsMatch(t)) return true;
        var letters = t.Where(char.IsLetter).ToArray();
        return letters.Length >= 4 && letters.All(char.IsUpper) && t.Split(' ').Length <= 5;
    }

    private static List<string> ListHeadings(XElement body) =>
        body.Descendants(W + "p")
            .Where(p => IsLikelySectionHeading(ExtractParagraphText(p), HasHeadingStyle(p)))
            .Select(p => ExtractParagraphText(p).Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static XElement BuildStyledParagraph(XElement? template, string line)
    {
        var p = new XElement(W + "p");
        var pPr = template?.Element(W + "pPr");
        if (pPr is not null) p.Add(new XElement(pPr));

        var r = new XElement(W + "r");
        var rPr = template?.Descendants(W + "rPr").FirstOrDefault();
        if (rPr is not null) r.Add(new XElement(rPr));

        var t = new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), line);
        r.Add(t);
        p.Add(r);
        return p;
    }

    private static string[] SplitLines(string text)
    {
        var normalized = (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
        var lines = normalized.Split('\n');
        return lines.Length == 0 ? new[] { "" } : lines;
    }

    private static string NormalizeMatchText(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var t = s.Replace('\u00A0', ' ')
                 .Replace('\u200B', ' ')
                 .Replace('\u2018', '\'').Replace('\u2019', '\'')
                 .Replace('\u201C', '"').Replace('\u201D', '"')
                 .Replace('\u2013', '-').Replace('\u2014', '-');
        return Regex.Replace(t, @"\s+", " ").Trim();
    }

    private static Regex BuildFlexibleWhitespaceRegex(string find)
    {
        var norm = NormalizeMatchText(find);
        var parts = Regex.Split(norm, @"\s+").Where(p => p.Length > 0).Select(part =>
        {
            var sb = new StringBuilder();
            foreach (var ch in part)
            {
                if (ch == '\'') sb.Append(@"['\u2018\u2019]");
                else if (ch == '"') sb.Append(@"[""\u201C\u201D]");
                else if (ch == '-') sb.Append(@"[-\u2013\u2014]");
                else sb.Append(Regex.Escape(ch.ToString()));
            }
            return sb.ToString();
        });
        return new Regex(string.Join(@"[\s\u00A0]+", parts), RegexOptions.IgnoreCase);
    }

    private static string StripBasicRtf(string rtf)
    {
        if (!rtf.TrimStart().StartsWith(@"{\rtf", StringComparison.Ordinal)) return rtf;
        var s = Regex.Replace(rtf, @"\{\\(fonttbl|colortbl|stylesheet|info|pict)[^{}]*(\{[^{}]*\}[^{}]*)*\}", "", RegexOptions.Singleline);
        s = Regex.Replace(s, @"\\(par|line)\b", "\n");
        s = Regex.Replace(s, @"\\tab\b", "\t");
        s = Regex.Replace(s, @"\\[a-zA-Z]+-?\d* ?", "");
        s = s.Replace("{", "").Replace("}", "");
        return Regex.Replace(s, @"\n{3,}", "\n\n").Trim();
    }

    private static string Trunc(string s) => s.Length > 40 ? s[..40] + "…" : s;
}
