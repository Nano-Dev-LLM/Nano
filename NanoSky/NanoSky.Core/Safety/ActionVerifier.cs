using NanoSky.Abstractions;
using NanoSky.Models;

namespace NanoSky.Services;

/// <summary>Observe-Act-Verify outcome evaluator per product spec section 10.</summary>
public sealed class ActionVerifier : IActionVerifier
{
    public VerificationResult Verify(VerificationInput input)
    {
        var act = ActionNames.Normalize(input.ActionType);

        if (input.UnexpectedModalDetected)
        {
            var desc = string.IsNullOrWhiteSpace(input.ModalDescription) ? "an unexpected dialog" : input.ModalDescription;
            return new VerificationResult(
                Verified: false,
                ScreenChanged: true,
                UnexpectedModal: true,
                Summary: $"Paused because {desc} appeared.",
                ShouldPauseForModal: true);
        }

        // Pure visual/passive actions succeed without mutating app pixels.
        if (act is "highlight" or "box" or "arrow" or "annotate" or "wait" or "movepointer")
            return new VerificationResult(true, input.ScreenChanged, false, $"Completed {act}.");

        bool windowChanged = !string.IsNullOrWhiteSpace(input.WindowAfter) &&
                             !string.Equals(input.WindowBefore, input.WindowAfter, StringComparison.OrdinalIgnoreCase);

        if (input.ScreenChanged || windowChanged)
        {
            var note = string.IsNullOrWhiteSpace(input.ExpectedResult)
                ? $"Verified {act}: screen updated."
                : $"Verified {act}: {input.ExpectedResult}";
            return new VerificationResult(true, true, false, note);
        }

        // Typing/keys can occasionally land in tiny areas; report honestly that no change was detected.
        return new VerificationResult(
            Verified: false,
            ScreenChanged: false,
            UnexpectedModal: false,
            Summary: $"No visible screen change detected after {act}.");
    }
}
