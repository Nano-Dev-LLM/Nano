using System.Text.RegularExpressions;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>
/// Detects CAPTCHA / anti-bot "verify you are human" challenges (out of scope per spec §2.2).
/// NanoSky NEVER solves, clicks, waits out, or bypasses CAPTCHAs — instead it stops cleanly,
/// pauses, and asks the user to complete the check directly in their browser.
/// </summary>
public static class CaptchaGuard
{
    private static readonly Regex CaptchaPhraseRx = new(
        @"\b(i\s*(?:am|'m)\s+(?:a\s+)?human|i\s*(?:am|'m)\s+not\s+a\s+robot|verify\s+(?:that\s+)?you(?:'re|\s+are)\s+human|are\s+you\s+(?:a\s+)?(?:human|robot)|human\s+verification|prove\s+you(?:'re|\s+are)\s+human|captcha|recaptcha|hcaptcha|cloudflare\s+turnstile|turnstile|bot\s+check|anti[\s-]?bot|security\s+challenge)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GateTitleRx = new(
        @"\b(just\s+a\s+moment|attention\s+required|verify\s+you\s+are\s+human|security\s+check|robot\s+check|checking\s+your\s+browser|human\s+verification|captcha)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public const string UserHandoffRule =
        "CAPTCHA / ANTI-BOT RULE: NEVER click, solve, wait out, or bypass any 'I am human', 'I'm not a robot', " +
        "CAPTCHA, reCAPTCHA, hCaptcha, Cloudflare Turnstile, or security verification check. " +
        "If one appears or is requested, stop immediately and ask the user to complete it manually.";

    /// <summary>True if the prompt or target control label asks to click/solve a CAPTCHA or human-verification checkbox.</summary>
    public static bool IsCaptchaTargetOrRequest(string? text) =>
        !string.IsNullOrWhiteSpace(text) && CaptchaPhraseRx.IsMatch(text);

    /// <summary>True if a step's label/target/text points at a human-verification / CAPTCHA widget.</summary>
    public static bool IsCaptchaStep(ScreenStep step)
    {
        var act = ActionNames.Normalize(step.Action);
        if (act is "highlight" or "box" or "arrow" or "annotate" or "wait" or "askuser") return false;
        return IsCaptchaTargetOrRequest(step.Label) || IsCaptchaTargetOrRequest(step.Target);
    }

    /// <summary>Inspects the active window title and UIA elements to detect a visible CAPTCHA / bot gate.</summary>
    public static string? DetectOnScreen(IReadOnlyList<UiElement>? elements, string? windowTitle = null)
    {
        if (!string.IsNullOrWhiteSpace(windowTitle) && GateTitleRx.IsMatch(windowTitle))
            return $"Human verification gate detected in “{windowTitle.Trim()}”";

        if (elements is null || elements.Count == 0) return null;
        foreach (var el in elements)
        {
            if (IsCaptchaTargetOrRequest(el.Name))
                return $"Human verification challenge detected (“{el.Name.Trim()}”)";
        }
        return null;
    }
}
