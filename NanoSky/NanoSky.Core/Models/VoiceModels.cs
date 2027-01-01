using System.Text.RegularExpressions;

namespace NanoSky.Models;

/// <summary>Curated human voice profile mapping gender + accent to natural Edge WebView2 neural voices and Windows SAPI voices.</summary>
public sealed record VoiceProfile(
    string Id,
    string DisplayName,
    VoiceGender Gender,
    VoiceAccent Accent,
    string CultureTag,
    string AccentLabel,
    string[] PreferredWebVoices,
    string[] PreferredSapiVoices,
    double PitchHint = 1.0);

public static class VoiceCatalog
{
    public static readonly IReadOnlyList<VoiceProfile> All =
    [
        // US English
        new("en-US-female", "Aria — Female (US English)", VoiceGender.Female, VoiceAccent.UsEnglish, "en-US", "US English",
            ["Microsoft Aria Online (Natural)", "Microsoft Jenny Online (Natural)", "Microsoft Ava Online (Natural)", "Microsoft Zira", "Google US English"],
            ["Microsoft Zira Desktop", "Microsoft Aria", "Microsoft Jenny", "Zira"], 1.03),
        new("en-US-male", "Guy — Male (US English)", VoiceGender.Male, VoiceAccent.UsEnglish, "en-US", "US English",
            ["Microsoft Guy Online (Natural)", "Microsoft Andrew Online (Natural)", "Microsoft Christopher Online (Natural)", "Microsoft David", "Microsoft Mark"],
            ["Microsoft David Desktop", "Microsoft Mark", "Microsoft Guy", "David"], 0.96),

        // UK English
        new("en-GB-female", "Sonia — Female (British English)", VoiceGender.Female, VoiceAccent.UkEnglish, "en-GB", "British English",
            ["Microsoft Sonia Online (Natural)", "Microsoft Libby Online (Natural)", "Microsoft Maisie Online (Natural)", "Microsoft Hazel", "Google UK English Female"],
            ["Microsoft Hazel Desktop", "Microsoft Susan", "Microsoft Sonia", "Hazel"], 1.02),
        new("en-GB-male", "Ryan — Male (British English)", VoiceGender.Male, VoiceAccent.UkEnglish, "en-GB", "British English",
            ["Microsoft Ryan Online (Natural)", "Microsoft Thomas Online (Natural)", "Microsoft George", "Google UK English Male"],
            ["Microsoft George Desktop", "Microsoft Ryan", "George"], 0.95),

        // Australian English
        new("en-AU-female", "Natasha — Female (Australian English)", VoiceGender.Female, VoiceAccent.AustralianEnglish, "en-AU", "Australian English",
            ["Microsoft Natasha Online (Natural)", "Microsoft Catherine"],
            ["Microsoft Catherine", "Microsoft Hayley", "Catherine"], 1.02),
        new("en-AU-male", "William — Male (Australian English)", VoiceGender.Male, VoiceAccent.AustralianEnglish, "en-AU", "Australian English",
            ["Microsoft William Online (Natural)", "Microsoft James"],
            ["Microsoft James", "Microsoft William", "James"], 0.96),

        // Indian English
        new("en-IN-female", "Neerja — Female (Indian English)", VoiceGender.Female, VoiceAccent.IndianEnglish, "en-IN", "Indian English",
            ["Microsoft Neerja Online (Natural)", "Microsoft Heera"],
            ["Microsoft Heera Desktop", "Microsoft Heera", "Heera"], 1.02),
        new("en-IN-male", "Prabhat — Male (Indian English)", VoiceGender.Male, VoiceAccent.IndianEnglish, "en-IN", "Indian English",
            ["Microsoft Prabhat Online (Natural)", "Microsoft Ravi"],
            ["Microsoft Ravi Desktop", "Microsoft Ravi", "Ravi"], 0.96),

        // Canadian English
        new("en-CA-female", "Clara — Female (Canadian English)", VoiceGender.Female, VoiceAccent.CanadianEnglish, "en-CA", "Canadian English",
            ["Microsoft Clara Online (Natural)", "Microsoft Linda"],
            ["Microsoft Linda", "Microsoft Clara", "Linda"], 1.02),
        new("en-CA-male", "Liam — Male (Canadian English)", VoiceGender.Male, VoiceAccent.CanadianEnglish, "en-CA", "Canadian English",
            ["Microsoft Liam Online (Natural)", "Microsoft Richard"],
            ["Microsoft Richard", "Microsoft Liam", "Richard"], 0.96),

        // Irish English
        new("en-IE-female", "Emily — Female (Irish English)", VoiceGender.Female, VoiceAccent.IrishEnglish, "en-IE", "Irish English",
            ["Microsoft Emily Online (Natural)"],
            ["Microsoft Emily", "Microsoft Hazel Desktop"], 1.02),
        new("en-IE-male", "Connor — Male (Irish English)", VoiceGender.Male, VoiceAccent.IrishEnglish, "en-IE", "Irish English",
            ["Microsoft Connor Online (Natural)"],
            ["Microsoft Connor", "Microsoft George Desktop"], 0.95)
    ];

    public static VoiceProfile Resolve(VoiceGender gender, VoiceAccent accent, string? preferredName = null)
    {
        var baseProfile = All.FirstOrDefault(v => v.Gender == gender && v.Accent == accent) ?? All[0];
        if (string.IsNullOrWhiteSpace(preferredName)) return baseProfile;
        var clean = preferredName.Trim();
        var merged = new[] { clean }.Concat(baseProfile.PreferredWebVoices).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var mergedSapi = new[] { clean }.Concat(baseProfile.PreferredSapiVoices).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return baseProfile with { PreferredWebVoices = merged, PreferredSapiVoices = mergedSapi };
    }

    public static string ResolveGeminiLiveVoice(VoiceGender gender) =>
        gender == VoiceGender.Male ? "Charon" : "Aoede";

    public static string ResolveOpenAiRealtimeVoice(VoiceGender gender) =>
        gender == VoiceGender.Male ? "echo" : "shimmer";

    public static IReadOnlyList<(VoiceAccent Accent, string Label)> Accents =>
    [
        (VoiceAccent.UsEnglish, "US English (en-US)"),
        (VoiceAccent.UkEnglish, "British English (en-GB)"),
        (VoiceAccent.AustralianEnglish, "Australian English (en-AU)"),
        (VoiceAccent.IndianEnglish, "Indian English (en-IN)"),
        (VoiceAccent.CanadianEnglish, "Canadian English (en-CA)"),
        (VoiceAccent.IrishEnglish, "Irish English (en-IE)")
    ];
}

/// <summary>Converts technical status messages into natural, concise human speech.</summary>
public static class SpeechFormatter
{
    private static readonly Regex CoordsRx = new(@"\s*@?\(\s*\d+\s*,\s*\d+\s*\)", RegexOptions.Compiled);
    private static readonly Regex UrlRx = new(@"https?://([^\s/]+)\S*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRx = new(@"\s+", RegexOptions.Compiled);

    public static string FormatForSpeech(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();
        s = UrlRx.Replace(s, m => m.Groups[1].Value.Replace("www.", ""));
        s = CoordsRx.Replace(s, "");
        s = s.Replace("•", ", ").Replace("“", "").Replace("”", "").Replace("\"", "").Replace("_", " ");
        s = MultiSpaceRx.Replace(s, " ").Trim();
        if (s.Length > 1200)
        {
            var cut = s.LastIndexOf('.', 1180);
            s = cut > 300 ? s[..(cut + 1)] : s[..1180].TrimEnd() + ".";
        }
        return s;
    }
}
