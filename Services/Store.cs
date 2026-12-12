using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GhostyNav.Services;

/// <summary>Small JSON files under %LOCALAPPDATA%\GhostyNav.</summary>
public static class Store
{
    public static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GhostyNav");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    /// <summary>Moves data saved before the app was renamed GhostyNav into the new folder, once.</summary>
    public static void MoveFromOldName()
    {
        string old = Path.Combine(Path.GetDirectoryName(Folder)!, "DynamicIsland");
        if (!Directory.Exists(old) || Directory.Exists(Folder)) return;
        try
        {
            Directory.Move(old, Folder);
        }
        catch (IOException ex)
        {
            System.Diagnostics.Debug.WriteLine($"Couldn't move the old settings folder: {ex.Message}");
        }
    }

    public static T Load<T>(string name) where T : new()
    {
        try
        {
            string path = Path.Combine(Folder, name);
            if (File.Exists(path))
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read {name}: {ex.Message}");
        }
        return new T();
    }

    public static void Save<T>(string name, T value) =>
        Write(name, () => File.WriteAllText(Path.Combine(Folder, name) + ".tmp", JsonSerializer.Serialize(value, Options)));

    /// <summary>Like <see cref="Load{T}"/>, for a file encrypted with <see cref="Protect"/>.</summary>
    public static T? LoadProtected<T>(string name, string purpose) where T : class
    {
        try
        {
            string path = Path.Combine(Folder, name);
            if (File.Exists(path) && Protect.DecryptBytes(File.ReadAllBytes(path), purpose) is { } json)
                return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read {name}: {ex.Message}");
        }
        return null;
    }

    public static void SaveProtected<T>(string name, T value, string purpose) =>
        Write(name, () => File.WriteAllBytes(Path.Combine(Folder, name) + ".tmp",
            Protect.EncryptBytes(JsonSerializer.SerializeToUtf8Bytes(value, Options), purpose)));

    private static void Write(string name, Action writeTemp)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            string path = Path.Combine(Folder, name);
            // Write-then-rename so a crash mid-write can't leave a truncated file.
            writeTemp();
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not save {name}: {ex.Message}");
        }
    }
}

public sealed class AppSettings
{
    public List<string> StarredApps { get; set; } = [];
    public List<string> RecentApps { get; set; } = [];
    public List<TodoItem> Todos { get; set; } = [];
    public bool TopAppsByCpu { get; set; }
    public SpeedResult? LastSpeed { get; set; }

    /// <summary>The weather location (rounded to about 1 km), encrypted: see <see cref="Protect"/>.</summary>
    public string? ProtectedLocation { get; set; }

    [JsonIgnore]
    public (double Latitude, double Longitude)? Location
    {
        get => Protect.DecryptText(ProtectedLocation, "location")?.Split(',') is [var a, var b] &&
               double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double lat) &&
               double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double lon)
            ? (lat, lon) : null;
        set => ProtectedLocation = value is { } v
            ? Protect.EncryptToText(string.Create(CultureInfo.InvariantCulture, $"{v.Latitude},{v.Longitude}"), "location")
            : null;
    }

    // Plain values written by earlier versions; moved into ProtectedLocation when loaded.
    [JsonPropertyName("Latitude"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PlainLatitude { get; set; }
    [JsonPropertyName("Longitude"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PlainLongitude { get; set; }
    /// <summary>Blue glow along the screen edges while the voice assistant listens.</summary>
    public bool AssistantHalo { get; set; } = true;
    public Assistant.AssistantVoice AssistantVoice { get; set; } = Assistant.AssistantVoice.Female;
    /// <summary>The Gemini TTS voice name ("Kore", …), or "off". Null follows the older Female/Male setting.</summary>
    public string? GeminiVoice { get; set; }

    /// <summary>The voice replies are spoken with: "off" or a Gemini voice name.</summary>
    [JsonIgnore]
    public string Voice => GeminiVoice ?? AssistantVoice switch
    {
        Assistant.AssistantVoice.Off => "off",
        Assistant.AssistantVoice.Male => Assistant.GeminiTts.DefaultMale,
        _ => Assistant.GeminiTts.DefaultFemale
    };
    public Assistant.Chord AssistantChord { get; set; } = Assistant.Chord.CtrlAlt;
    /// <summary>How the assistant comes across; Lloyd is the default here.</summary>
    public Assistant.Personality Personality { get; set; } = Assistant.Personality.Lloyd;

    /// <summary>The prompt for the chosen personality; null keeps the plain default.</summary>
    [JsonIgnore]
    public string? PersonalityPrompt => Assistant.Personalities.PromptFor(Personality);
    /// <summary>Volume and brightness changes drop down from the notch.</summary>
    public bool LevelPopups { get; set; } = true;
    /// <summary>Paths of files parked on the notch's shelf.</summary>
    public List<string> Shelf { get; set; } = [];
    public bool MirrorNotifications { get; set; } = true;
    public bool PrivacyDots { get; set; } = true;
    /// <summary>Charging, low battery and earbuds connecting.</summary>
    public bool DevicePeeks { get; set; } = true;
    public bool CheckForUpdates { get; set; } = true;
    public NotchSize NotchSize { get; set; } = NotchSize.Medium;
    public string Accent { get; set; } = "Orange";
    /// <summary>Device name of the screen the notch sits on (\\.\DISPLAY2); null for the main one.</summary>
    public string? Screen { get; set; }
    /// <summary>Tabs left out of the tab bar (Controls always stays).</summary>
    public List<string> HiddenTabs { get; set; } = [];

    public void Save() => Store.Save("settings.json", this);

    public static AppSettings Load()
    {
        var settings = Store.Load<AppSettings>("settings.json");
        if (settings.EncryptPlainValues()) settings.Save();
        return settings;
    }

    /// <summary>Encrypts location data that an earlier version stored in plain text.</summary>
    private bool EncryptPlainValues()
    {
        bool changed = false;
        if (PlainLatitude is double lat && PlainLongitude is double lon)
        {
            Location = (lat, lon);
            changed = true;
        }
        if (PlainLatitude != null || PlainLongitude != null)
        {
            PlainLatitude = PlainLongitude = null;
            changed = true;
        }
        if (LastSpeed is { PlainCity: { } city })
        {
            LastSpeed.City = city;
            LastSpeed.PlainCity = null;
            changed = true;
        }
        return changed;
    }
}

/// <summary>How big the closed notch is.</summary>
public enum NotchSize { Small, Medium, Large }

public sealed class TodoItem
{
    public string Text { get; set; } = "";
    public bool Done { get; set; }
}

public sealed class SpeedResult
{
    public double DownMbps { get; set; }
    public double UpMbps { get; set; }
    public DateTime When { get; set; }

    /// <summary>The speed-test server's city, which is roughly the user's: encrypted like the location.</summary>
    public string? ProtectedCity { get; set; }

    [JsonIgnore]
    public string? City
    {
        get => Protect.DecryptText(ProtectedCity, "city");
        set => ProtectedCity = Protect.EncryptToText(value, "city");
    }

    [JsonPropertyName("City"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlainCity { get; set; }
}
