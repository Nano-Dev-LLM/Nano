using System.IO;
using System.Text.RegularExpressions;

namespace NanoSky.Services;

/// <summary>
/// Pure speech/pause detector over 16 kHz mono PCM16 chunks (~100 ms each). No Win32, fully unit-testable.
/// Adaptive noise floor, echo suppression gate (prevents self-triggering from TTS voice), ignores short blips,
/// keeps pre-roll, trims trailing silence, caps utterance length.
/// </summary>
public sealed class UtteranceDetector
{
    public const int SampleRate = 16000;
    public const int NominalChunkBytes = 3200;            // 100 ms

    private const int StartChunks = 2;                     // 200 ms loud to start an utterance
    private const int PreRollChunks = 3 + StartChunks;     // 300 ms before the trigger (+ trigger chunks)
    private const int MinVoicedChunks = 3;                 // < 300 ms of voice = noise, discard
    private const int TrailChunks = 3;                     // keep 300 ms of silence after speech
    private const int MaxChunks = 300;                     // 30 s hard cap
    private const double MinThreshold = 150;
    private const double ThresholdMultiplier = 3.0;
    private const double FloorCap = 250;

    private int _pauseChunks;
    private readonly Queue<byte[]> _preRoll = new();
    private readonly Stack<byte[]> _chunkPool = new();
    private readonly List<byte[]> _utterance = new();

    private double _floor = -1;
    private int _consecLoud, _voiced, _silent, _lastCountdown = -1;
    private bool _inUtterance;
    private bool _suppressed;

    public double MaxRmsSeen { get; private set; }
    public double CurrentThreshold => Math.Max(MinThreshold, Math.Max(0, _floor) * ThresholdMultiplier);
    public bool InUtterance => _inUtterance;
    public bool IsSuppressed => _suppressed;

    public event Action<byte[]>? UtteranceReady;   // raw PCM16
    public event Action<int>? CountdownTick;       // seconds until auto-run
    public event Action<bool>? SpeechStateChanged;

    public UtteranceDetector(double pauseSeconds = 2.0) =>
        _pauseChunks = Math.Max(1, (int)Math.Round(pauseSeconds * 10));

    public void SetPauseSeconds(double seconds) => _pauseChunks = Math.Max(1, (int)Math.Round(seconds * 10));

    /// <summary>Suppresses detection (e.g. while NanoSky is speaking aloud) and clears any buffered audio so TTS never loops back.</summary>
    public void SetSuppressed(bool suppressed)
    {
        if (_suppressed == suppressed) return;
        _suppressed = suppressed;
        Reset();
    }

    public void Reset()
    {
        while (_preRoll.Count > 0) ReturnChunk(_preRoll.Dequeue());
        for (int i = 0; i < _utterance.Count; i++) ReturnChunk(_utterance[i]);
        _utterance.Clear();
        _consecLoud = _voiced = _silent = 0;
        _lastCountdown = -1;
        if (_inUtterance) SpeechStateChanged?.Invoke(false);
        _inUtterance = false;
    }

    private byte[] RentChunk(byte[] src, int count)
    {
        // Only pool standard-sized chunks (NominalChunkBytes) so odd tails don't bloat the pool.
        if (count == NominalChunkBytes && _chunkPool.Count > 0)
        {
            var buf = _chunkPool.Pop();
            Buffer.BlockCopy(src, 0, buf, 0, count);
            return buf;
        }
        var fresh = new byte[count];
        Buffer.BlockCopy(src, 0, fresh, 0, count);
        return fresh;
    }

    private void ReturnChunk(byte[] chunk)
    {
        if (chunk.Length == NominalChunkBytes && _chunkPool.Count < PreRollChunks + 2)
            _chunkPool.Push(chunk);
    }

    public void Feed(byte[] buffer, int count)
    {
        if (_suppressed) return;

        count &= ~1;
        if (count < 2) return;

        var rms = ComputeRms(buffer.AsSpan(0, count));
        if (rms > MaxRmsSeen) MaxRmsSeen = rms;
        bool loud = rms > CurrentThreshold;

        if (!_inUtterance)
        {
            _preRoll.Enqueue(RentChunk(buffer, count));
            while (_preRoll.Count > PreRollChunks) ReturnChunk(_preRoll.Dequeue());

            if (loud) _consecLoud++;
            else
            {
                _consecLoud = 0;
                _floor = _floor < 0 ? Math.Min(rms, FloorCap) : Math.Min(FloorCap, rms < _floor ? rms : _floor * 0.97 + rms * 0.03);
            }

            if (_consecLoud >= StartChunks)
            {
                _inUtterance = true;
                _utterance.Clear();
                while (_preRoll.Count > 0) _utterance.Add(_preRoll.Dequeue());
                _voiced = _consecLoud;
                _silent = 0;
                _lastCountdown = -1;
                SpeechStateChanged?.Invoke(true);
                FireCountdown(0);
            }
            return;
        }

        _utterance.Add(RentChunk(buffer, count));
        if (loud) { _voiced++; _silent = 0; FireCountdown(0); }
        else _silent++;

        if (_silent > 0) FireCountdown(_silent);

        if (_silent >= _pauseChunks || _utterance.Count >= MaxChunks)
            Finish();
    }

    private void FireCountdown(int silentChunks)
    {
        int remaining = (int)Math.Ceiling((_pauseChunks - silentChunks) / 10.0);
        if (remaining == _lastCountdown) return;
        _lastCountdown = remaining;
        CountdownTick?.Invoke(remaining);
    }

    private void Finish()
    {
        byte[]? pcm = null;
        if (_voiced >= MinVoicedChunks)
        {
            int drop = Math.Max(0, _silent - TrailChunks);
            int keep = Math.Max(0, _utterance.Count - drop);
            long total = 0;
            for (int i = 0; i < keep; i++) total += _utterance[i].Length;
            pcm = new byte[total];
            int off = 0;
            for (int i = 0; i < keep; i++) { Buffer.BlockCopy(_utterance[i], 0, pcm, off, _utterance[i].Length); off += _utterance[i].Length; }
        }

        for (int i = 0; i < _utterance.Count; i++) ReturnChunk(_utterance[i]);
        _utterance.Clear();
        while (_preRoll.Count > 0) ReturnChunk(_preRoll.Dequeue());
        _inUtterance = false;
        _consecLoud = _voiced = _silent = 0;
        _lastCountdown = -1;
        SpeechStateChanged?.Invoke(false);
        if (pcm is not null) UtteranceReady?.Invoke(pcm);
    }

    public static double ComputeRms(byte[] pcm16) => ComputeRms(pcm16.AsSpan());

    public static double ComputeRms(ReadOnlySpan<byte> pcm16)
    {
        int n = pcm16.Length / 2;
        if (n == 0) return 0;
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            short s = (short)(pcm16[2 * i] | (pcm16[2 * i + 1] << 8));
            sum += (double)s * s;
        }
        return Math.Sqrt(sum / n);
    }

    public static byte[] ToWav(byte[] pcm) => WavUtil.Build(pcm, SampleRate);
}

/// <summary>
/// Rejects transcripts that echo NanoSky's own recent voice output or accidental duplicate replays
/// when the user is not actually issuing a new command.
/// </summary>
public sealed class EchoFilter
{
    private readonly object _lock = new();
    private readonly List<(string Norm, DateTime Utc)> _recentSpoken = new();
    private string _lastAcceptedTranscript = "";
    private DateTime _lastAcceptedUtc = DateTime.MinValue;
    private readonly Func<DateTime> _utcNow;

    public EchoFilter(Func<DateTime>? utcNow = null) => _utcNow = utcNow ?? (() => DateTime.UtcNow);

    public void RecordAgentSpoke(string? text)
    {
        var norm = Normalize(text);
        if (norm.Length < 4) return;
        lock (_lock)
        {
            var now = _utcNow();
            _recentSpoken.RemoveAll(x => (now - x.Utc).TotalSeconds > 15);
            _recentSpoken.Add((norm, now));
        }
    }

    /// <summary>Returns true if the heard transcript looks like acoustic echo of what NanoSky just spoke, or a tight duplicate.</summary>
    public bool IsLikelyEchoOrDuplicate(string? heard, bool allowStopOverride = true)
    {
        var norm = Normalize(heard);
        if (norm.Length == 0) return true;
        if (allowStopOverride && VoiceCommands.IsStop(heard)) return false;

        var now = _utcNow();
        lock (_lock)
        {
            _recentSpoken.RemoveAll(x => (now - x.Utc).TotalSeconds > 15);
            foreach (var (spoken, _) in _recentSpoken)
            {
                if (spoken == norm || spoken.Contains(norm, StringComparison.Ordinal) || TokenOverlap(spoken, norm) >= 0.72)
                    return true;
            }

            // Prevent exact phantom duplicate within 2.5 seconds when nobody is repeating themselves intentionally.
            if (norm == _lastAcceptedTranscript && (now - _lastAcceptedUtc).TotalSeconds < 2.5)
                return true;

            _lastAcceptedTranscript = norm;
            _lastAcceptedUtc = now;
            return false;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _recentSpoken.Clear();
            _lastAcceptedTranscript = "";
            _lastAcceptedUtc = DateTime.MinValue;
        }
    }

    public static double ComputeTokenOverlap(string? a, string? b)
    {
        var na = Normalize(a);
        var nb = Normalize(b);
        if (na.Length == 0 || nb.Length == 0) return 0;
        return TokenOverlap(na, nb);
    }

    private static string Normalize(string? text) =>
        Regex.Replace((text ?? string.Empty).ToLowerInvariant(), @"[^\p{L}\p{N}\s]", " ")
             .Split(' ', StringSplitOptions.RemoveEmptyEntries)
             is { Length: > 0 } words ? string.Join(' ', words) : "";

    private static double TokenOverlap(string spoken, string heard)
    {
        var hTokens = heard.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (hTokens.Length < 2) return 0;
        var sSet = new HashSet<string>(spoken.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        int hits = hTokens.Count(sSet.Contains);
        return hits / (double)hTokens.Length;
    }
}

public static class WavUtil
{
    /// <summary>Wraps raw mono PCM16 in a WAV header.</summary>
    public static byte[] Build(byte[] pcm, int sampleRate) => Build(pcm, pcm.Length, sampleRate);

    /// <summary>Wraps the first <paramref name="length"/> bytes of raw mono PCM16 in a WAV header without an intermediate copy.</summary>
    public static byte[] Build(byte[] pcm, int length, int sampleRate)
    {
        var wav = new byte[44 + length];
        wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
        BitConverter.TryWriteBytes(wav.AsSpan(4, 4), 36 + length);
        wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';
        wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
        BitConverter.TryWriteBytes(wav.AsSpan(16, 4), 16);
        BitConverter.TryWriteBytes(wav.AsSpan(20, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(22, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(24, 4), sampleRate);
        BitConverter.TryWriteBytes(wav.AsSpan(28, 4), sampleRate * 2);
        BitConverter.TryWriteBytes(wav.AsSpan(32, 2), (short)2);
        BitConverter.TryWriteBytes(wav.AsSpan(34, 2), (short)16);
        wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
        BitConverter.TryWriteBytes(wav.AsSpan(40, 4), length);
        Buffer.BlockCopy(pcm, 0, wav, 44, length);
        return wav;
    }
}
