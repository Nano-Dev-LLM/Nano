namespace NanoSky.Services;

public static class ScreenWatcher
{
    public const int SigW = 192, SigH = 108, Block = 6;

    /// <summary>
    /// How much the screen differs. For a full 192x108 signature this is the largest per-block (6x6) mean luminance
    /// difference, so small checkbox toggles and typed characters register cleanly without flickering on caret blinks.
    /// 0 = identical, 255 = inverted. Other sizes fall back to a plain mean.
    /// </summary>
    public static double Diff(byte[]? a, byte[]? b)
    {
        if (a is null || b is null || a.Length != b.Length || a.Length == 0) return 255;
        if (a.Length == SigW * SigH)
        {
            double max = 0;
            for (int by = 0; by < SigH; by += Block)
                for (int bx = 0; bx < SigW; bx += Block)
                {
                    int sum = 0;
                    for (int y = by; y < by + Block; y++)
                    {
                        int row = y * SigW;
                        for (int x = bx; x < bx + Block; x++) sum += Math.Abs(a[row + x] - b[row + x]);
                    }
                    double m = sum / (double)(Block * Block);
                    if (m > max) max = m;
                }
            return max;
        }
        long total = 0;
        for (int i = 0; i < a.Length; i++) total += Math.Abs(a[i] - b[i]);
        return total / (double)a.Length;
    }

    /// <summary>Polling interval for settle checks (350 ms keeps CPU usage low while remaining responsive).</summary>
    public const int PollIntervalMs = 350;

    /// <summary>Below this the screen counts as settled (ignores caret blink, tiny animations).</summary>
    public const double StableThreshold = 1.5;

    /// <summary>Above this the screen counts as changed by the action.</summary>
    public const double ChangeThreshold = 3.0;

    /// <summary>Waits until the screen is unchanged for a few samples (or maxMs). Returns true if it differs from <paramref name="before"/>.</summary>
    public static async Task<bool> WaitForSettledAsync(byte[] before, int maxMs, int stableSamples, CancellationToken token, Func<byte[]> sampler)
    {
        var prev = sampler();
        int stable = 0, elapsed = 0;
        while (elapsed < maxMs)
        {
            await Task.Delay(PollIntervalMs, token);
            elapsed += PollIntervalMs;
            var cur = sampler();
            stable = Diff(prev, cur) <= StableThreshold ? stable + 1 : 0;
            prev = cur;
            if (stable >= stableSamples) break;
        }
        return Diff(before, prev) > ChangeThreshold;
    }
}
