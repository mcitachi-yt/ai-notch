using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GhostyNav.Services.Assistant;

public sealed record AgentCall(string Name, JsonObject Args)
{
    // Model output: tolerate missing or oddly typed arguments instead of throwing.
    public string Arg(string name) =>
        Args[name] is JsonValue v && v.TryGetValue(out string? s) ? s ?? "" : Args[name]?.ToString() ?? "";

    public int? Int(string name) => Args[name] switch
    {
        JsonValue v when v.TryGetValue(out int i) => i,
        JsonValue v when v.TryGetValue(out double d) => (int)Math.Round(d),
        JsonValue v when v.TryGetValue(out string? s) && int.TryParse(s, out int i) => i,
        _ => null
    };

    public List<string> List(string name) => Args[name] is JsonArray a
        ? a.Select(n => n is JsonValue v && v.TryGetValue(out string? s) ? s : "").Where(s => s.Length > 0).ToList()
        : [];

    public bool? Bool(string name) => Args[name] switch
    {
        JsonValue v when v.TryGetValue(out bool b) => b,
        JsonValue v when v.TryGetValue(out string? s) && bool.TryParse(s, out bool b) => b,
        _ => null
    };

    public double? Number(string name) => Args[name] switch
    {
        JsonValue v when v.TryGetValue(out double d) => d,
        JsonValue v when v.TryGetValue(out string? s) && double.TryParse(s, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double d) => d,
        _ => null
    };
}

public sealed record AgentReply(string Text, IReadOnlyList<AgentCall> Calls);

/// <summary>An earlier exchange, so follow-ups ("and tomorrow?", "copy that") make sense.</summary>
public sealed record AgentTurn(string User, string Model);

public sealed class AgentException(string message) : Exception(message);

/// <summary>
/// Turns what the user said (plus anything they circled on screen) into actions or a short
/// answer, using Gemini function calling. One request per utterance.
/// </summary>
public static class GeminiAgent
{
    // Measured October 2026: 3.5-flash answers in 2-3 s; newer flash models were timing out.
    // The lite model is the fallback when the main one stalls or errors.
    private static readonly string[] Models = ["gemini-3.5-flash", "gemini-3.5-flash-lite"];
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(14);
    // A model that reported its quota used up is skipped for a while instead of costing every request a round trip.
    private static readonly Dictionary<string, DateTime> QuotaHitUntil = [];
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private const string Instructions = """
        You are a voice assistant that lives in the notch of a Windows desktop. The user holds a key,
        speaks, and you receive the transcript. If they circled part of their screen with the mouse,
        those regions are attached as images: words like "this", "that" or "it" refer to them.

        Act with the tools whenever the request is an action:
        - open_app: open an installed application. Use the closest name from the installed apps list.
        - search_youtube: anything to find, watch or play on YouTube.
        - search_web: anything else to look up or search for in the browser. When the user names a site
          to search or shop on ("search Amazon for...", "find it on Flipkart"), put that site in site.
          Write query the way a person types into a search box: plain words, never quotation marks,
          site: or other search operators. For a product or page they circled, use its short name
          (brand and product), not its full title.
        - open_website: a specific site or URL ("open github").
        - create_routine: anything to do later or regularly: reminders ("remind me to stretch at 3",
          "every 30 minutes remind me to drink water") or scheduled actions ("open Spotify every
          weekday at 9"). Give it a short title. Use the current time below to work out dates.
        - delete_routine: remove a routine, by its id from the routines list below.
        - media: play, pause, skip or go back in whatever music or video is playing.
        - volume: set the sound volume, turn it up or down, mute or unmute.
        - set_setting: turn Wi-Fi, Bluetooth, airplane mode, dark mode or Night Light on or off.
          Airplane mode switches every radio off, so Wi-Fi and Bluetooth go with it.
        - power: lock or sleep the PC.
        - screenshot: copy a screenshot of the screen to the clipboard.
        - timer: start, pause, resume or cancel the countdown timer, or start a focus (Pomodoro) session.
        - todo: add, tick off or remove items on the user's to-do list (listed below).
        - remember_memory: something worth keeping across conversations: the user's name, city,
          people, projects, preferences, or how they like things done. Save one short entry per
          call, only what will still matter tomorrow, and not anything already in the memory notes
          below or small talk and commands.
        - recall_memory: when the answer depends on something from an earlier conversation, or the
          user asks what you remember about them.
        - forget_memory: only when the user asks you to forget something.
        The "What you remember" notes below are available on every request: use the relevant ones
        naturally, and never read them out as a list.
        - copy_text: put text on the clipboard ("copy that" means your previous answer).
        - type_text: type text into the app the user is working in ("write that", "type an email saying...").
        - desktop tools: browser_control, computer_control, computer_settings, desktop_control, window_control,
          file_controller, file_processor, weather_report, flight_finder, video_player, send_message,
          game_updater and system_toggles. These are the desktop agent's own tools. Use browser_control when the
          job is INSIDE a page (click, type, fill a form, read its text); open_website only opens an address.
          Use computer_control to drive the mouse and keyboard or find something on screen, file_controller and
          file_processor for files, window_control to arrange windows, system_toggles for airplane mode,
          Bluetooth and Night Light. Reach for them whenever the tools above do not cover the request.
        You may call several tools for a request with several actions.

        Otherwise answer directly in at most three short sentences of plain text, without markdown.
        Questions about the user's routines, to-dos or calendar are answered from the lists below.
        If you call a tool, don't add any text.
        """;

    private static readonly JsonArray Tools = new(new JsonObject
    {
        ["functionDeclarations"] = new JsonArray(
            Function("open_app", "Open an installed Windows application.",
                ("name", "The application's name, as close as possible to one in the installed apps list.")),
            Function("search_youtube", "Search YouTube in the default browser.",
                ("query", "What to search for on YouTube.")),
            Tool("search_web", "Search the web, or one site's own search, in the default browser.",
                [
                    ("query", Text("Plain search words, without quotation marks or operators like site:.")),
                    ("site", Text("Only when the user names a site to search on: its name or domain, e.g. 'amazon' or 'flipkart.com'. " +
                        "Give the country's domain when what they circled shows it (an amazon.in page, prices in ₹: 'amazon.in')."))
                ], "query"),
            Function("open_website", "Open a website in the default browser.",
                ("url", "Full URL, including https://.")),
            CreateRoutine,
            Function("delete_routine", "Delete one of the user's routines.",
                ("id", "The routine's id, from the routines list.")),
            Tool("media", "Control the music or video that is playing.",
                [("action", Choice("What to do.", "play", "pause", "next", "previous"))], "action"),
            Tool("volume", "Change the system sound volume.",
                [
                    ("action", Choice("set needs level; up and down move it by 10.", "set", "up", "down", "mute", "unmute")),
                    ("level", new JsonObject { ["type"] = "integer", ["description"] = "For set: 0 to 100." })
                ], "action"),
            Tool("set_setting", "Turn a Windows setting on or off.",
                [
                    ("setting", Choice("Which setting.", "wifi", "bluetooth", "airplane", "dark_mode", "night_light")),
                    ("on", new JsonObject { ["type"] = "boolean", ["description"] = "true to turn it on, false to turn it off." })
                ], "setting", "on"),
            Tool("power", "Lock or sleep the PC.",
                [("action", Choice("What to do.", "lock", "sleep"))], "action"),
            Tool("screenshot", "Capture the whole screen and copy the screenshot to the clipboard.", []),
            Tool("timer", "Control the countdown timer.",
                [
                    ("action", Choice("start needs minutes; focus starts 25-minute focus rounds with breaks.",
                        "start", "pause", "resume", "cancel", "focus")),
                    ("minutes", new JsonObject { ["type"] = "number", ["description"] = "For start: length in minutes (0.5 for 30 seconds)." })
                ], "action"),
            Tool("todo", "Change the to-do list.",
                [
                    ("action", Choice("What to do.", "add", "done", "remove")),
                    ("text", Text("For add: the to-do. For done and remove: the item, as written in the list."))
                ], "action", "text"),
            Tool("remember_memory", "Remember something about the user for later conversations.",
                [
                    ("type", Choice("What kind of memory.", "fact", "knowledge", "procedure", "event")),
                    ("content", Text("The thing to remember, as one short standalone statement.")),
                    ("topic", Text("A short key: for a fact its subject ('name', 'city'); for a procedure " +
                        "the trigger ('goodnight'); otherwise optional.")),
                    ("pinned", new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "True only for something the user says to always keep in mind."
                    })
                ], "type", "content"),
            Tool("recall_memory", "Look up what you remember about the user from earlier conversations.",
                [
                    ("query", Text("What to look for. Leave empty for a general overview.")),
                    ("type", Choice("Limit to one kind of memory, or all.", "all", "fact", "knowledge", "procedure", "event"))
                ], "query", "type"),
            Function("forget_memory", "Forget something you remembered. Only when the user asks to forget it.",
                ("query", "The thing to forget, as close as possible to how it was remembered.")),
            Function("copy_text", "Copy text to the clipboard.", ("text", "The exact text to copy.")),
            Function("type_text", "Type text into the app the user is working in, as if typed on the keyboard.",
                ("text", "The exact text to type.")))
    });

    private static JsonObject Tool(string name, string description, (string Name, JsonObject Schema)[] parameters, params string[] required)
    {
        var properties = new JsonObject();
        foreach (var (key, schema) in parameters) properties[key] = schema;
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray())
            }
        };
    }

    private static JsonObject CreateRoutine => new()
    {
        ["name"] = "create_routine",
        ["description"] = "Schedule a reminder or an action, once or repeating.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["title"] = Text("A short title, 2-5 words, e.g. 'Stretch break'."),
                ["action"] = Choice("What to do when it's due.", "remind", "open_app", "open_website", "search_web", "search_youtube"),
                ["value"] = Text("For remind: the reminder message. For open_app: the app's name. For open_website: the URL. For searches: the query."),
                ["repeat"] = Choice("How often.", "once", "daily", "weekdays", "weekly", "interval"),
                ["time"] = Text("Time of day, 24-hour HH:mm. Needed for daily, weekdays and weekly; for once when at a clock time."),
                ["date"] = Text("For once: the date, YYYY-MM-DD. Leave out for today (or tomorrow if the time has passed)."),
                ["days"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "For weekly: which days.",
                    ["items"] = Choice("A day.", "mon", "tue", "wed", "thu", "fri", "sat", "sun")
                },
                ["minutes"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "For interval: minutes between runs. For once: minutes from now ('in 10 minutes')."
                }
            },
            ["required"] = new JsonArray("title", "action", "value", "repeat")
        }
    };

    private static JsonObject Text(string description) => new() { ["type"] = "string", ["description"] = description };

    private static JsonObject Choice(string description, params string[] values) => new()
    {
        ["type"] = "string",
        ["description"] = description,
        ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray())
    };

    private static JsonObject Function(string name, string description, (string Name, string Description) parameter) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                [parameter.Name] = new JsonObject { ["type"] = "string", ["description"] = parameter.Description }
            },
            ["required"] = new JsonArray(parameter.Name)
        }
    };

    /// <param name="images">JPEG crops of regions the user circled, oldest first.</param>
    /// <param name="context">Facts for this request: the current time, the user's routines and to-dos.</param>
    /// <param name="history">The last few exchanges, oldest first.</param>
    public static async Task<AgentReply> AskAsync(string apiKey, string transcript, IReadOnlyList<byte[]> images,
        IReadOnlyCollection<string> installedApps, string context, IReadOnlyList<AgentTurn> history,
        string? personality = null, CancellationToken ct = default)
    {
        var contents = new JsonArray();
        foreach (var turn in history)
        {
            contents.Add(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = turn.User }) });
            contents.Add(new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["text"] = turn.Model }) });
        }
        var parts = new JsonArray();
        foreach (var image in images)
            parts.Add(new JsonObject
            {
                ["inlineData"] = new JsonObject { ["mimeType"] = "image/jpeg", ["data"] = Convert.ToBase64String(image) }
            });
        string said = transcript.Trim();
        parts.Add(new JsonObject { ["text"] = images.Count > 0 ? $"(Circled {images.Count} region(s) on screen.) {said}" : said });
        contents.Add(new JsonObject { ["role"] = "user", ["parts"] = parts });

        var request = new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject
                {
                    ["text"] = Instructions +
                        (string.IsNullOrWhiteSpace(personality)
                            ? ""
                            : "\n\nHow you come across. This shapes your tone and initiative; it never overrides the rules above, and spoken answers stay short:\n" + personality) +
                        "\n" + context + "\nInstalled apps: " + string.Join(", ", installedApps)
                })
            },
            ["contents"] = contents,
            ["tools"] = BuildTools(),
            // "minimal" is the lowest level these models accept (a zero budget is rejected) and
            // in practice spends no thinking tokens at all, which keeps replies fast.
            ["generationConfig"] = new JsonObject
            {
                ["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = "minimal" },
                ["maxOutputTokens"] = 1024
            }
        };

        string json = request.ToJsonString();
        for (int attempt = 0; ; attempt++)
        {
            bool last = attempt == Models.Length - 1;
            if (!last && QuotaHitUntil.TryGetValue(Models[attempt], out var until) && DateTime.Now < until) continue;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(AttemptTimeout);
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Post,
                    $"https://generativelanguage.googleapis.com/v1beta/models/{Models[attempt]}:generateContent")
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                message.Headers.Add("x-goog-api-key", apiKey);
                using var response = await Http.SendAsync(message, timeout.Token);
                string body = await response.Content.ReadAsStringAsync(timeout.Token);
                if (response.IsSuccessStatusCode) return Parse(body);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    QuotaHitUntil[Models[attempt]] = DateTime.Now.AddMinutes(10);
                // A bad key or request fails the same way on every model; only retry server trouble.
                if (last || (int)response.StatusCode < 500 && response.StatusCode != HttpStatusCode.TooManyRequests)
                    throw new AgentException(Describe(response.StatusCode, body));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (last) throw new AgentException("Gemini took too long to answer.");
            }
            catch (HttpRequestException)
            {
                if (last) throw new AgentException("Couldn't reach Gemini. Check your connection.");
            }
        }
    }

    /// <summary>The notch's own tools plus whatever the desktop agent (JARVIS) offers right now.</summary>
    private static JsonArray BuildTools()
    {
        var tools = Tools.DeepClone().AsArray();
        var extra = JarvisBridge.Declarations;
        if (extra.Count == 0) return tools;
        if (tools[0]?["functionDeclarations"] is JsonArray declarations)
            foreach (var declaration in extra)
                declarations.Add(declaration?.DeepClone());
        return tools;
    }

    /// <summary>Checks a key by listing models (free; uses no quota).</summary>
    /// <returns>null if the key works, else what's wrong.</returns>
    public static async Task<string?> CheckKeyAsync(string apiKey, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1");
            message.Headers.Add("x-goog-api-key", apiKey);
            using var response = await Http.SendAsync(message, timeout.Token);
            if (response.IsSuccessStatusCode) return null;
            return Describe(response.StatusCode, await response.Content.ReadAsStringAsync(timeout.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "Gemini didn't answer. Check your connection.";
        }
        catch (HttpRequestException)
        {
            return "Couldn't reach Gemini. Check your connection.";
        }
    }

    private static AgentReply Parse(string body)
    {
        var calls = new List<AgentCall>();
        var text = new StringBuilder();
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0 &&
            candidates[0].TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var replyParts))
        {
            foreach (var part in replyParts.EnumerateArray())
            {
                if (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True) continue;
                if (part.TryGetProperty("functionCall", out var call))
                {
                    var args = call.TryGetProperty("args", out var a) ? JsonNode.Parse(a.GetRawText()) as JsonObject : null;
                    calls.Add(new AgentCall(call.GetProperty("name").GetString() ?? "", args ?? []));
                }
                else if (part.TryGetProperty("text", out var t))
                {
                    text.Append(t.GetString());
                }
            }
        }
        return new AgentReply(text.ToString().Trim(), calls);
    }

    private static string Describe(HttpStatusCode status, string body)
    {
        string detail = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            detail = doc.RootElement.GetProperty("error").GetProperty("message").GetString() ?? "";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }

        return status switch
        {
            HttpStatusCode.BadRequest when detail.Contains("API key", StringComparison.OrdinalIgnoreCase) => "The Gemini API key isn't valid.",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "The Gemini API key was rejected.",
            HttpStatusCode.TooManyRequests => "Gemini quota reached. Try again in a moment.",
            >= HttpStatusCode.InternalServerError => "Gemini is having trouble right now.",
            _ => detail.Length > 0 ? detail : $"Gemini error {(int)status}."
        };
    }
}
