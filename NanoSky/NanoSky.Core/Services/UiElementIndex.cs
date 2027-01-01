namespace NanoSky.Services;

/// <summary>A clickable/typeable control found through Windows UI Automation. Coordinates are physical screen pixels.</summary>
public sealed record UiElement(int Id, string Kind, string Name, int X, int Y, int W, int H)
{
    public int CenterX => X + W / 2;
    public int CenterY => Y + H / 2;
    public bool Contains(int px, int py) => px >= X && px <= X + W && py >= Y && py <= Y + H;
    public long Area => (long)W * H;
}

/// <summary>Pure helpers around the element list: prompt text (sanitized against prompt injection), lookup by id/name, hit-testing, rematching.</summary>
public static class UiElementIndex
{
    public static string FormatForPrompt(IReadOnlyList<UiElement> elements, double toImage, int originX = 0, int originY = 0) =>
        FormatForPrompt(elements, toImage, toImage, originX, originY);

    public static string FormatForPrompt(IReadOnlyList<UiElement> elements, double toImageX, double toImageY, int originX = 0, int originY = 0)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var e in elements)
        {
            var safe = PromptInjectionGuard.SanitizeElementName(e.Name);
            var name = safe.Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ');
            if (name.Length > 78) name = name[..78] + "…";
            sb.Append('[').Append(e.Id).Append("] ").Append(e.Kind).Append(" \"").Append(name).Append("\" @(")
              .Append((int)Math.Round((e.CenterX - originX) * toImageX)).Append(',')
              .Append((int)Math.Round((e.CenterY - originY) * toImageY)).Append(") ")
              .Append((int)Math.Round(e.W * toImageX)).Append('x').Append((int)Math.Round(e.H * toImageY)).AppendLine();
        }
        return sb.ToString();
    }

    public static UiElement? ById(IReadOnlyList<UiElement> elements, int id) => elements.FirstOrDefault(e => e.Id == id);

    private static bool IsInteractiveKind(string kind) =>
        kind is "button" or "link" or "checkbox" or "radio" or "input" or "combo" or "menuitem" or "tab" or "taskbar";

    /// <summary>Best element for a spoken/model-given name ("compose", "discard draft", "send"). Null if nothing matches.</summary>
    public static UiElement? FindByTarget(IReadOnlyList<UiElement> elements, string target, int maxScore = 3)
    {
        var q = ClickTarget.Clean(target);
        if (q.Length == 0) return null;
        var basePart = ClickTarget.ExtractParts(q).BaseName;
        var wordPattern = basePart.Length > 0 ? basePart : q;
        System.Text.RegularExpressions.Regex? boundaryRx = null;
        UiElement? best = null;
        int bestScore = int.MaxValue;
        bool bestInteractive = false;
        foreach (var e in elements)
        {
            int score = ClickTarget.Score(e.Name, q);
            if (score < 0 || score > maxScore) continue;
            if (score == 3)
            {
                boundaryRx ??= new System.Text.RegularExpressions.Regex(
                    $@"(?<![\p{{L}}\p{{N}}]){System.Text.RegularExpressions.Regex.Escape(wordPattern)}(?![\p{{L}}\p{{N}}])",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!boundaryRx.IsMatch(e.Name)) continue;
            }
            bool interactive = IsInteractiveKind(e.Kind);
            bool better = score < bestScore
                || (score == bestScore && interactive && !bestInteractive)
                || (score == bestScore && interactive == bestInteractive && best is not null && e.Name.Length < best.Name.Length)
                || (score == bestScore && interactive == bestInteractive && best is not null && e.Name.Length == best.Name.Length && e.Area > 0 && (best.Area <= 0 || e.Area < best.Area));
            if (better)
            {
                best = e;
                bestScore = score;
                bestInteractive = interactive;
            }
        }
        return best;
    }

    /// <summary>
    /// Safely resolves an element when model supplies Id and/or Target/Label:
    /// - Rejects stale missing IDs instead of silently falling back to weak substring matches.
    /// - Guards against misread IDs when Target/Label contradicts the control at that ID.
    /// </summary>
    public static (UiElement? Element, string? Failure) ResolveExplicitElement(
        IReadOnlyList<UiElement> elements, int id, string? target, string? label)
    {
        if (id > 0)
        {
            var byId = ById(elements, id);
            if (byId is null)
            {
                if (!string.IsNullOrWhiteSpace(target))
                {
                    var exact = FindByTarget(elements, target, maxScore: 0);
                    if (exact is not null) return (exact, null);
                }
                return (null, $"there is no element with id {id} — re-scan screen controls");
            }

            if (!string.IsNullOrWhiteSpace(target))
            {
                var qTarget = ClickTarget.Clean(target);
                var qRow = ClickTarget.GetRowHint(target);
                var elRow = ClickTarget.GetRowHint(byId.Name);
                bool rowMismatch = qRow.Length > 0 && ClickTarget.Score($"x (row: {elRow})", $"x (row: {qRow})") < 0;
                if (rowMismatch)
                    return (null, $"element [{id}] is “{byId.Name}”, which does not match target “{target}” — re-scan before clicking");

                if (qTarget.Length > 0 && ClickTarget.Score(byId.Name, qTarget) < 0 && !SharesMeaningfulToken(byId.Name, qTarget))
                    return (null, $"element [{id}] is “{byId.Name}”, which does not match target “{target}” — re-scan before clicking");
            }
            else if (!string.IsNullOrWhiteSpace(label))
            {
                var qLabel = ClickTarget.Clean(label);
                var qRow = ClickTarget.GetRowHint(label);
                var elRow = ClickTarget.GetRowHint(byId.Name);
                if (qRow.Length > 0 && ClickTarget.Score($"x (row: {elRow})", $"x (row: {qRow})") < 0)
                    return (null, $"element [{id}] is “{byId.Name}”, which does not match “{label}” — re-scan before clicking");

                if (qLabel.Length > 0 && ClickTarget.Score(byId.Name, qLabel) < 0 && !SharesMeaningfulToken(byId.Name, qLabel))
                {
                    // Flag only when another element is a unique exact match for the stated label (avoids false positives on descriptive hints like "search bar").
                    var exactOthers = elements
                        .Where(e => e.Id != byId.Id && ClickTarget.Score(e.Name, qLabel) == 0)
                        .ToList();
                    if (exactOthers.Count == 1)
                        return (null, $"element [{id}] is “{byId.Name}”, which does not match “{label}” (exact match is [{exactOthers[0].Id}]) — re-scan before clicking");
                }
            }
            return (byId, null);
        }

        if (!string.IsNullOrWhiteSpace(target))
        {
            var found = FindByTarget(elements, target, maxScore: 3);
            return found is not null
                ? (found, null)
                : (null, $"nothing on screen is named “{target}”");
        }

        return (null, "no element id or target provided");
    }

    private static bool SharesMeaningfulToken(string elementName, string query)
    {
        var (eb, er) = ClickTarget.ExtractParts(elementName);
        var (qb, qr) = ClickTarget.ExtractParts(query);
        var elText = $"{eb} {er}";
        var qText = $"{qb} {qr}";
        var stop = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "the", "a", "an", "to", "of", "in", "on", "for", "and", "or", "is", "it", "my", "this", "that", "button", "link", "checkbox", "field", "input", "box", "item", "row", "icon" };
        var elTokens = System.Text.RegularExpressions.Regex.Split(elText, @"[^\p{L}\p{N}']+").Where(t => t.Length >= 2 && !stop.Contains(t)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var qTokens = System.Text.RegularExpressions.Regex.Split(qText, @"[^\p{L}\p{N}']+").Where(t => t.Length >= 2 && !stop.Contains(t)).ToList();
        return qTokens.Count > 0 && qTokens.Any(elTokens.Contains);
    }

    /// <summary>The smallest element containing the point, or null when the point is not on any known control.</summary>
    public static UiElement? HitTest(IReadOnlyList<UiElement> elements, int x, int y)
    {
        UiElement? best = null;
        foreach (var e in elements)
            if (e.Contains(x, y) && (best is null || e.Area < best.Area)) best = e;
        return best;
    }

    /// <summary>Find the same control again in a fresh scan (ids and positions may have shifted). Preserves (row: ...) hints across toggle changes and returns null if gone.</summary>
    public static UiElement? Rematch(UiElement old, IReadOnlyList<UiElement> fresh)
    {
        var exact = fresh.Where(e => string.Equals(e.Name, old.Name, StringComparison.OrdinalIgnoreCase) && e.Kind == old.Kind).ToList();
        if (exact.Count > 0)
            return Closest(old, exact);

        // State-normalized match preserves "(row: ...)" even when [unchecked] flips to [checked].
        var oldNorm = ClickTarget.NormalizeForRematch(old.Name);
        var normSameKind = fresh.Where(e => e.Kind == old.Kind && string.Equals(ClickTarget.NormalizeForRematch(e.Name), oldNorm, StringComparison.OrdinalIgnoreCase)).ToList();
        if (normSameKind.Count > 0)
            return Closest(old, normSameKind);

        var exactAnyKind = fresh.Where(e => string.Equals(e.Name, old.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exactAnyKind.Count > 0)
            return Closest(old, exactAnyKind);

        var normAnyKind = fresh.Where(e => string.Equals(ClickTarget.NormalizeForRematch(e.Name), oldNorm, StringComparison.OrdinalIgnoreCase)).ToList();
        if (normAnyKind.Count > 0)
            return Closest(old, normAnyKind);

        // Never jump a row-specific checkbox onto a DIFFERENT email row just because Y shifted!
        var oldRow = ClickTarget.GetRowHint(old.Name);
        if (oldRow.Length > 0)
            return null;

        var loose = fresh.Where(e => e.Kind == old.Kind && ClickTarget.Score(e.Name, oldNorm) is >= 0 and <= 1).ToList();
        return loose.Count > 0 ? Closest(old, loose) : null;
    }

    private static UiElement Closest(UiElement old, IReadOnlyList<UiElement> candidates) =>
        // Weight horizontal drift 3x when picking among repeating column controls (e.g. Gmail checkboxes vs stars/links).
        candidates.OrderBy(e => Math.Abs(e.CenterX - old.CenterX) * 3 + Math.Abs(e.CenterY - old.CenterY)).First();

    public enum RawClickVerdict { Snap, AllowRaw, Reject }
    public sealed record RawClickDecision(RawClickVerdict Verdict, UiElement? Element, string? Reason);

    /// <summary>
    /// Decides what to do with a click given as raw x,y. Snaps ONLY to compact matching controls (never wide email rows/cards),
    /// allows named unexposed controls at most twice per label, and rejects anonymous blind clicks.
    /// </summary>
    public static RawClickDecision CheckRawClick(IReadOnlyList<UiElement> elements, int x, int y, string? label, IDictionary<string, int> attempts)
    {
        if (elements.Count < 8) return new(RawClickVerdict.AllowRaw, null, null);

        var hit = HitTest(elements, x, y);
        if (hit is not null)
        {
            bool compact = hit.W <= 260 && hit.H <= 80;
            bool labelMatches = string.IsNullOrWhiteSpace(label) || ClickTarget.Score(hit.Name, ClickTarget.Clean(label)) >= 0;
            // Only snap when hitting a compact control that agrees with the caller's intent label;
            // otherwise click the exact raw coordinate so we never pull a checkbox click onto the center of a Gmail row!
            return (compact && labelMatches)
                ? new(RawClickVerdict.Snap, hit, null)
                : new(RawClickVerdict.AllowRaw, null, null);
        }

        if (string.IsNullOrWhiteSpace(label))
            return new(RawClickVerdict.Reject, null, $"({x},{y}) is not on any listed control and no label was given; say which control you mean");

        var key = label.Trim().ToLowerInvariant();
        attempts.TryGetValue(key, out var n);
        if (n >= 2) return new(RawClickVerdict.Reject, null, $"I already tried “{label}” by position twice without success");
        attempts[key] = n + 1;
        return new(RawClickVerdict.AllowRaw, null, null);
    }
}
