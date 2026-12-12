using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GhostyNav.Services.Assistant;

/// <summary>
/// The notch's desktop toolset, borrowed from JARVIS (Mark-LVIII): its actions/
/// and plugins/ are read as they are and exposed as extra function declarations.
/// One python process per request — the manifest is cached, so a call costs one
/// interpreter start (~1 s) and then whatever the tool itself takes.
/// </summary>
public static class JarvisBridge
{
    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(180);

    private static readonly string Script = Path.Combine(AppContext.BaseDirectory, "JarvisBridge.py");
    private static readonly string CacheFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostyNav", "jarvis_tools.json");

    private static volatile JsonArray _declarations = [];
    private static volatile HashSet<string> _names = [];
    private static int _warmed;

    /// <summary>Declarations to add to the request. Never null; empty until the manifest is read.</summary>
    public static JsonArray Declarations => _declarations;

    public static bool Has(string name) => _names.Contains(name);

    /// <summary>Loads the cached manifest now, then refreshes it in the background. Idempotent.</summary>
    public static void Warm()
    {
        if (Interlocked.Exchange(ref _warmed, 1) == 1) return;
        LoadCache();
        _ = Task.Run(RefreshAsync);
    }

    /// <summary>Runs one JARVIS tool. Returns what it said, shortened for speech.</summary>
    public static async Task<ActionResult> CallAsync(string name, JsonObject args)
    {
        if (!Has(name))
            return new ActionResult("\uE7BA", "That desktop tool isn't available", Ok: false);

        var payload = new JsonObject
        {
            ["cmd"] = "call",
            ["tool"] = name,
            ["parameters"] = args.DeepClone()
        };
        var (ok, reply) = await ExchangeAsync(payload, CallTimeout);
        string text = (string?)reply[ok ? "text" : "error"] ?? "";
        return ok && text.Length > 0
            ? new ActionResult("\uE8A7", Shorten(text, 300))
            : new ActionResult("\uE7BA", "The desktop action failed: " + Shorten(text.Length > 0 ? text : "no answer", 120), Ok: false);
    }

    private static void LoadCache()
    {
        try
        {
            if (!File.Exists(CacheFile)) return;
            if (JsonNode.Parse(File.ReadAllText(CacheFile)) is JsonArray tools) Publish(tools);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"JarvisBridge cache unreadable: {ex.Message}");
        }
    }

    private static async Task RefreshAsync()
    {
        var (ok, reply) = await ExchangeAsync(new JsonObject { ["cmd"] = "manifest" }, ManifestTimeout);
        if (!ok)
        {
            Log("Manifest failed: " + ((string?)reply["error"] ?? "no error text"));
            return;
        }
        try
        {
            if (reply["tools"] is not JsonArray tools || tools.Count == 0)
            {
                Log("Manifest had no tools.");
                return;
            }
            Publish(tools);
            Directory.CreateDirectory(Path.GetDirectoryName(CacheFile)!);
            File.WriteAllText(CacheFile, tools.ToJsonString(), new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log("Manifest unusable: " + ex.Message);
        }
    }

    /// <summary>Failures are rare; a short log beside the cache makes them diagnosable.</summary>
    private static void Log(string message)
    {
        Debug.WriteLine("JarvisBridge: " + message);
        try
        {
            string directory = Path.GetDirectoryName(CacheFile)!;
            Directory.CreateDirectory(directory);
            string file = Path.Combine(directory, "bridge.log");
            if (File.Exists(file) && new FileInfo(file).Length > 64 * 1024) File.Delete(file);
            File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine("JarvisBridge: could not write the log: " + ex.Message);
        }
    }

    private static void Publish(JsonArray tools)
    {
        _names = new HashSet<string>(
            tools.Select(t => (string?)t?["name"] ?? "").Where(n => n.Length > 0),
            StringComparer.Ordinal);
        _declarations = tools;
    }

    /// <summary>One JSON line in, one JSON line out: the reply object, or an object holding "error".</summary>
    private static async Task<(bool Ok, JsonObject Reply)> ExchangeAsync(JsonObject payload, TimeSpan timeout)
    {
        static JsonObject Failure(string text) => new() { ["ok"] = false, ["error"] = text };

        if (!File.Exists(Script))
            return (false, Failure("JarvisBridge.py is missing from the application folder."));

        var info = new ProcessStartInfo
        {
            FileName = PythonPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(Script)!
        };
        info.ArgumentList.Add("-X");
        info.ArgumentList.Add("utf8");
        info.ArgumentList.Add(Script);

        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (false, Failure("Python was not found. Install it or set GHOSTYNAV_PYTHON."));
        }

        try
        {
            await process.StandardInput.WriteLineAsync(payload.ToJsonString());
            await process.StandardInput.FlushAsync();
            process.StandardInput.Close();

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            using var limit = new CancellationTokenSource(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                return (false, Failure("JARVIS took too long to answer."));
            }

            string error = await stderr;
            if (error.Length > 0) Debug.WriteLine($"JarvisBridge: {error.Trim()}");
            string line = (await stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim()).LastOrDefault() ?? "";
            if (line.Length == 0) return (false, Failure("JARVIS returned nothing."));

            if (JsonNode.Parse(line) is not JsonObject reply)
                return (false, Failure("JARVIS returned an unreadable answer."));
            return ((bool?)reply["ok"] ?? false, reply);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            return (false, Failure(ex.Message));
        }
    }

    private static readonly Lazy<string> _python = new(FindPython);

    private static string PythonPath() => _python.Value;

    private static string FindPython()
    {
        string? chosen = Environment.GetEnvironmentVariable("GHOSTYNAV_PYTHON");
        if (!string.IsNullOrWhiteSpace(chosen) && File.Exists(chosen)) return chosen;

        string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Python");
        // C:\Program Files first: that is the interpreter on PATH, where the tool
        // dependencies are installed on this machine.
        foreach (string root in new[] { @"C:\Program Files", local })
        {
            if (!Directory.Exists(root)) continue;
            foreach (string dir in Directory.GetDirectories(root, "Python3*").OrderByDescending(d => d))
            {
                string exe = Path.Combine(dir, "python.exe");
                if (File.Exists(exe)) return exe;
            }
        }
        return "python";
    }

    private static string Shorten(string text, int max)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
    }
}
