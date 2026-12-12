using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GhostyNav.Services.Assistant;

/// <summary>
/// Speaks with Gemini's own text-to-speech voices, using the same API key as the
/// assistant's brain. The answer is a complete WAV file, so <see cref="Speaker"/>
/// can play it with the same player the Windows voices use. Null means "no sound
/// from Gemini right now" and the Windows voice takes over.
/// </summary>
public static class GeminiTts
{
    /// <summary>A prebuilt Gemini voice: the API name, how it sounds, and its gender.</summary>
    public sealed record Voice(string Name, string Tone, bool Male);

    // The documented prebuilt voices, a balanced set rather than all thirty:
    // every one of these has been checked against the TTS model.
    public static readonly IReadOnlyList<Voice> Voices =
    [
        new("Kore", "Firm", false),
        new("Aoede", "Breezy", false),
        new("Leda", "Youthful", false),
        new("Zephyr", "Bright", false),
        new("Sulafat", "Warm", false),
        new("Vindemiatrix", "Gentle", false),
        new("Puck", "Upbeat", true),
        new("Charon", "Informative", true),
        new("Fenrir", "Excitable", true),
        new("Orus", "Firm", true),
        new("Achird", "Friendly", true),
        new("Algenib", "Gravelly", true),
    ];

    public const string DefaultFemale = "Kore";
    public const string DefaultMale = "Puck";

    public static Voice? Find(string name) => Voices.FirstOrDefault(v => v.Name == name);

    /// <summary>A TTS model, and the wording it needs to read text instead of answering it.</summary>
    private sealed record TtsModel(string Name, string? Instruction);

    private static readonly TtsModel[] Models =
    [
        new("gemini-3.8-flash-tts", null),
        new("gemini-3.8-flash-lite-tts", null),
        new("gemini-2.5-flash-preview-tts", "Say this exactly, without adding anything: "),
    ];

    // Every model has its own free-tier quota, so one running out must not hide the others.
    private static readonly Dictionary<string, DateTime> _skipUntil = [];
    private static readonly object _skipGate = new();
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    // The card is not a reader: cap a runaway at a couple of minutes of speech.
    private const int MaxChars = 1200;

    /// <summary>False when every model is known to be out of quota; replies then use Windows.</summary>
    public static bool Available
    {
        get
        {
            lock (_skipGate)
                return Models.Any(m => !_skipUntil.TryGetValue(m.Name, out var until) || until <= DateTime.Now);
        }
    }

    public static async Task<byte[]?> SynthesizeAsync(string text, string voice, CancellationToken ct)
    {
        TtsModel[] models;
        lock (_skipGate)
            models = Models.Where(m => !_skipUntil.TryGetValue(m.Name, out var until) || until <= DateTime.Now).ToArray();
        if (models.Length == 0) return null;
        string? key = GeminiKey.Load();
        if (string.IsNullOrEmpty(key)) return null;

        text = text.Trim();
        if (text.Length == 0) return null;
        if (text.Length > MaxChars) text = text[..MaxChars];

        foreach (var model in models)
        {
            try
            {
                var payload = Payload((model.Instruction ?? "") + text, voice);
                byte[]? wav = await TryAsync(key, model.Name, payload, ct);
                if (wav is { Length: > 44 }) return wav;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or FormatException)
            {
                Debug.WriteLine($"Gemini TTS {model.Name} failed: {ex.Message}");
            }
        }
        return null;
    }

    private static JsonObject Payload(string text, string voice) => new()
    {
        ["contents"] = new JsonArray(new JsonObject
        {
            ["parts"] = new JsonArray(new JsonObject { ["text"] = text })
        }),
        ["generationConfig"] = new JsonObject
        {
            ["responseModalities"] = new JsonArray("AUDIO"),
            ["speechConfig"] = new JsonObject
            {
                ["voiceConfig"] = new JsonObject
                {
                    ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = voice }
                }
            }
        }
    };

    private static async Task<byte[]?> TryAsync(string key, string model, JsonObject payload, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post,
            $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        message.Headers.Add("x-goog-api-key", key);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AttemptTimeout);
        using var response = await Http.SendAsync(message, timeout.Token);
        string body = await response.Content.ReadAsStringAsync(timeout.Token);
        if (response.IsSuccessStatusCode) return ReadAudio(body);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            // Free-tier quotas are daily per model: the reply says when it resets.
            var wait = RetryIn(body) ?? TimeSpan.FromMinutes(1);
            lock (_skipGate) _skipUntil[model] = DateTime.Now + wait;
        }
        Debug.WriteLine($"Gemini TTS {model}: {(int)response.StatusCode} {body[..Math.Min(body.Length, 200)]}");
        return null;
    }

    /// <summary>The server's retry delay (a RetryInfo detail such as "17593s"), if present.</summary>
    private static TimeSpan? RetryIn(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("error", out var error) ||
                !error.TryGetProperty("details", out var details))
                return null;
            foreach (var detail in details.EnumerateArray())
            {
                if (!detail.TryGetProperty("retryDelay", out var delay) || delay.GetString() is not { } value)
                    continue;
                if (double.TryParse(value.TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) &&
                    seconds > 0)
                    return TimeSpan.FromSeconds(Math.Min(seconds, TimeSpan.FromDays(1).TotalSeconds));
            }
        }
        catch (JsonException)
        {
            // Not a JSON error body; fall back to the short skip.
        }
        return null;
    }

    /// <summary>The inline audio as WAV bytes; PCM replies get a header written for them.</summary>
    private static byte[]? ReadAudio(string body)
    {
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0 ||
            !candidates[0].TryGetProperty("content", out var content) ||
            !content.TryGetProperty("parts", out var parts) || parts.GetArrayLength() == 0 ||
            !parts[0].TryGetProperty("inlineData", out var inline) ||
            !inline.TryGetProperty("data", out var data) || data.GetString() is not { Length: > 0 } base64)
            return null;

        byte[] audio = Convert.FromBase64String(base64);
        string mime = inline.TryGetProperty("mimeType", out var m) ? m.GetString() ?? "" : "";
        return mime.StartsWith("audio/wav", StringComparison.OrdinalIgnoreCase)
            ? audio
            : WrapPcm(audio, mime);
    }

    /// <summary>Adds a 44-byte RIFF header to raw 16-bit little-endian PCM.</summary>
    private static byte[] WrapPcm(byte[] pcm, string mime)
    {
        int rate = 24000;
        foreach (string part in mime.Split(';'))
        {
            string value = part.Trim();
            if (value.StartsWith("rate=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(value[5..], out int parsed) && parsed > 0)
                rate = parsed;
        }

        var wav = new MemoryStream(44 + pcm.Length);
        using (var writer = new BinaryWriter(wav, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + pcm.Length);
            writer.Write("WAVE"u8);
            writer.Write("fmt "u8);
            writer.Write(16);
            writer.Write((short)1);              // PCM
            writer.Write((short)1);              // mono
            writer.Write(rate);
            writer.Write(rate * 2);              // byte rate
            writer.Write((short)2);              // block align
            writer.Write((short)16);             // bits per sample
            writer.Write("data"u8);
            writer.Write(pcm.Length);
            writer.Write(pcm);
        }
        return wav.ToArray();
    }
}
