using System.IO;
using System.Text.Json;

namespace NanoSky.Services;

/// <summary>Counts model requests per day so you can stay inside free-tier limits. Stores only a date and a number.</summary>
public sealed class UsageTracker
{
    private sealed record Data(string Date, int Count);

    private readonly string _path;
    private readonly object _lock = new();
    private string _date = Today();
    private int _count;

    public UsageTracker(string? path = null)
    {
        _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NanoSky", "usage.json");
        try
        {
            if (File.Exists(_path) && JsonSerializer.Deserialize<Data>(File.ReadAllText(_path)) is { } d && d.Date == _date)
                _count = d.Count;
        }
        catch { }
    }

    public int Count { get { lock (_lock) { Roll(); return _count; } } }

    public int Increment()
    {
        lock (_lock)
        {
            Roll();
            _count++;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(_path, JsonSerializer.Serialize(new Data(_date, _count)));
            }
            catch { }
            return _count;
        }
    }

    private void Roll()
    {
        var t = Today();
        if (t != _date) { _date = t; _count = 0; }
    }

    private static string Today() => DateTime.Now.ToString("yyyy-MM-dd");
}
