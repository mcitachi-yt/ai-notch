using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Media;
using Windows.Media.SpeechSynthesis;

namespace GhostyNav.Services.Assistant;

/// <summary>The older two-way voice setting: still the fallback when Gemini cannot speak.</summary>
public enum AssistantVoice { Off, Female, Male }

/// <summary>
/// Reads the assistant's replies aloud with a Gemini voice (the same key as the
/// brain), falling back to the voices built into Windows when the API is out of
/// reach or out of quota. One utterance at a time; a new one (or <see cref="Stop"/>)
/// cuts it off.
/// </summary>
public sealed class Speaker : IDisposable
{
    private SpeechSynthesizer? _synth;
    private SoundPlayer? _player;
    private CancellationTokenSource? _cts;
    private int _generation;

    /// <summary>True when the last utterance had to use the Windows voice instead of Gemini.</summary>
    public bool UsedWindowsVoice { get; private set; }

    /// <summary>The WAV of the last sound played; lets callers keep voice samples for later.</summary>
    public byte[]? LastAudio { get; private set; }

    /// <param name="voice">A Gemini voice name (see <see cref="GeminiTts.Voices"/>) or "off".</param>
    /// <param name="fallback">Which Windows voice to use if Gemini cannot answer.</param>
    /// <param name="allowFallback">False to stay silent when Gemini cannot speak (used for samples).</param>
    /// <returns>How long the speech lasts; zero when the voice is off or nothing could be spoken.</returns>
    public async Task<TimeSpan> SpeakAsync(string text, string voice, AssistantVoice fallback = AssistantVoice.Female, bool allowFallback = true)
    {
        Stop();
        UsedWindowsVoice = false;
        if (voice == "off" || string.IsNullOrWhiteSpace(text)) return TimeSpan.Zero;
        int generation = _generation;
        var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            byte[]? wav = await GeminiTts.SynthesizeAsync(text, voice, cts.Token);
            if (generation != _generation) return TimeSpan.Zero; // superseded while synthesizing
            if (wav is { Length: > 44 }) return Play(wav);
            return allowFallback ? await SpeakWindowsAsync(text, fallback, generation) : TimeSpan.Zero;
        }
        catch (OperationCanceledException)
        {
            return TimeSpan.Zero;
        }
        finally
        {
            if (_cts == cts) _cts = null;
            cts.Dispose();
        }
    }

    private TimeSpan Play(byte[] wav)
    {
        LastAudio = wav;
        var stream = new MemoryStream(wav);
        _player = new SoundPlayer(stream);
        _player.Play(); // plays on its own thread
        return Duration(wav);
    }

    /// <summary>Plays a WAV that was already synthesized (a saved voice sample).</summary>
    public TimeSpan PlayWav(byte[] wav)
    {
        Stop();
        UsedWindowsVoice = false;
        return Play(wav);
    }

    private async Task<TimeSpan> SpeakWindowsAsync(string text, AssistantVoice fallback, int generation)
    {
        try
        {
            _synth ??= new SpeechSynthesizer();
            if (PickVoice(fallback) is { } info) _synth.Voice = info;
            _synth.Options.SpeakingRate = 1.08;
            using var stream = await _synth.SynthesizeTextToStreamAsync(text);
            var wav = new MemoryStream();
            await stream.AsStreamForRead().CopyToAsync(wav);
            if (generation != _generation) return TimeSpan.Zero;
            wav.Position = 0;
            _player = new SoundPlayer(wav);
            UsedWindowsVoice = true;
            _player.Play();
            return Duration(wav.GetBuffer(), (int)wav.Length);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Speech failed: {ex.Message}");
            return TimeSpan.Zero;
        }
    }

    public void Stop()
    {
        _generation++;
        _cts?.Cancel();
        _player?.Stop();
        _player?.Dispose();
        _player = null;
    }

    /// <summary>The installed Windows voice of the wanted gender, preferring the display language, then English.</summary>
    private static VoiceInformation? PickVoice(AssistantVoice voice)
    {
        var gender = voice == AssistantVoice.Male ? VoiceGender.Male : VoiceGender.Female;
        string language = CultureInfo.CurrentUICulture.Name;
        return SpeechSynthesizer.AllVoices
            .Where(v => v.Gender == gender)
            .OrderByDescending(v => v.Language.Equals(language, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(v => v.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
    }

    /// <summary>Length of a PCM WAV from its header (byte rate and data chunk size).</summary>
    private static TimeSpan Duration(byte[] bytes) => Duration(bytes, bytes.Length);

    private static TimeSpan Duration(byte[] bytes, int length)
    {
        int byteRate = 0;
        for (int pos = 12; pos + 8 <= length;)
        {
            string id = System.Text.Encoding.ASCII.GetString(bytes, pos, 4);
            int size = BitConverter.ToInt32(bytes, pos + 4);
            if (id == "fmt " && size >= 12) byteRate = BitConverter.ToInt32(bytes, pos + 16);
            if (id == "data") return byteRate > 0 ? TimeSpan.FromSeconds((double)size / byteRate) : TimeSpan.Zero;
            pos += 8 + size + (size & 1);
        }
        return TimeSpan.Zero;
    }

    public void Dispose()
    {
        Stop();
        _synth?.Dispose();
    }
}
