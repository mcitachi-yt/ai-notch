using System.Text.RegularExpressions;

namespace GhostyNav.Services.Assistant;

/// <summary>
/// The four durable kinds of memory. The fifth, working memory, is the current conversation: it
/// stays in RAM and is what makes "it", "that" and "and tomorrow?" work.
/// </summary>
public enum MemoryKind
{
    /// <summary>Lasting personal details: a name, a city, a project.</summary>
    Fact,
    /// <summary>Things that happened, newest last, searchable by what was said or done.</summary>
    Event,
    /// <summary>Notes the user taught it, and preferences that don't fit one key.</summary>
    Knowledge,
    /// <summary>How the user likes something done, found by its trigger ("goodnight").</summary>
    Procedure
}

public sealed class MemoryEntry
{
    public string Id { get; set; } = "";
    public MemoryKind Kind { get; set; }
    /// <summary>A short key for facts ("name"), the trigger for procedures, or a subject for knowledge.</summary>
    public string Topic { get; set; } = "";
    public string Text { get; set; } = "";
    public bool Pinned { get; set; }
    public DateTime Created { get; set; }
    public DateTime Updated { get; set; }
}

public sealed class MemoryFile
{
    public List<MemoryEntry> Entries { get; set; } = [];
}

/// <summary>
/// GhostyNav's memory. Durable entries live in one DPAPI-encrypted file next to the settings;
/// working memory never touches the disk. Everything is safe to call from the UI thread.
/// </summary>
public sealed class MemoryService
{
    private const string FileName = "memory.dat";
    private const string Purpose = "assistant-memory";
    private const int HistoryTurns = 3;
    private static readonly TimeSpan HistoryLifetime = TimeSpan.FromMinutes(5);
    private const int MaxEpisodes = 200;
    private const int MaxEntries = 150;
    private const int MaxTextChars = 300;
    private const int MaxContextChars = 1400;

    private readonly object _gate = new();
    private readonly List<MemoryEntry> _entries;
    private readonly List<(AgentTurn Turn, DateTime When)> _working = [];

    public MemoryService()
    {
        _entries = (Store.LoadProtected<MemoryFile>(FileName, Purpose)?.Entries ?? [])
            .Where(e => !string.IsNullOrWhiteSpace(e.Text))
            .ToList();
        var now = DateTime.Now;
        foreach (var entry in _entries)
        {
            if (entry.Id.Length == 0) entry.Id = NewId();
            if (entry.Created == default) entry.Created = entry.Updated == default ? now : entry.Updated;
            if (entry.Updated == default) entry.Updated = entry.Created;
        }
    }

    public (int Facts, int Episodes, int Knowledge, int Procedures) Counts
    {
        get
        {
            lock (_gate)
            {
                return (
                    _entries.Count(e => e.Kind == MemoryKind.Fact),
                    _entries.Count(e => e.Kind == MemoryKind.Event),
                    _entries.Count(e => e.Kind == MemoryKind.Knowledge),
                    _entries.Count(e => e.Kind == MemoryKind.Procedure));
            }
        }
    }

    /// <summary>The last few exchanges, oldest first: follow-ups only.</summary>
    public IReadOnlyList<AgentTurn> History
    {
        get
        {
            lock (_gate)
            {
                PruneWorking();
                return _working.Select(t => t.Turn).ToList();
            }
        }
    }

    public void RememberTurn(string user, string assistant)
    {
        lock (_gate)
        {
            _working.Add((new AgentTurn(user, assistant), DateTime.Now));
            PruneWorking();
        }
    }

    /// <summary>
    /// Saves one entry. Facts with the same topic and procedures with the same trigger replace what
    /// they said before; repeated notes and events are ignored rather than piled up.
    /// </summary>
    public MemoryEntry? Remember(MemoryKind kind, string text, string? topic = null, bool pinned = false)
    {
        text = SingleLine(text);
        if (text.Length == 0) return null;
        if (text.Length > MaxTextChars) text = text[..MaxTextChars].TrimEnd();
        topic = SingleLine(topic ?? "");
        if (topic.Length > 60) topic = topic[..60].TrimEnd();

        lock (_gate)
        {
            var now = DateTime.Now;
            MemoryEntry? existing = kind switch
            {
                MemoryKind.Fact => FindFact(topic, text),
                MemoryKind.Procedure => FindByTopic(MemoryKind.Procedure, topic) ?? FindByText(MemoryKind.Procedure, text),
                MemoryKind.Knowledge => FindByText(MemoryKind.Knowledge, text),
                _ => FindRecentEvent(text, now)
            };
            if (existing != null)
            {
                bool changed = false;
                if (existing.Text != text) { existing.Text = text; changed = true; }
                if (topic.Length > 0 && existing.Topic != topic) { existing.Topic = topic; changed = true; }
                if (pinned && !existing.Pinned) { existing.Pinned = true; changed = true; }
                if (changed)
                {
                    existing.Updated = now;
                    Save();
                }
                return existing;
            }

            var entry = new MemoryEntry
            {
                Id = NewId(), Kind = kind, Topic = topic, Text = text, Pinned = pinned,
                Created = now, Updated = now
            };
            _entries.Add(entry);
            Trim(kind);
            Save();
            return entry;
        }
    }

    public void RecordEpisode(string summary)
    {
        summary = SingleLine(summary);
        if (summary.Length == 0) return;
        if (summary.Length > MaxTextChars) summary = summary[..MaxTextChars].TrimEnd();

        lock (_gate)
        {
            var now = DateTime.Now;
            if (_entries.Any(e => e.Kind == MemoryKind.Event && Norm(e.Text) == Norm(summary) &&
                                  now - e.Updated < TimeSpan.FromMinutes(10))) return;
            _entries.Add(new MemoryEntry
            {
                Id = NewId(), Kind = MemoryKind.Event, Text = summary, Created = now, Updated = now
            });
            Trim(MemoryKind.Event);
            Save();
        }
    }

    /// <summary>What matches <paramref name="query"/>, best first. An empty query gives what matters most.</summary>
    public IReadOnlyList<MemoryEntry> Recall(string? query, MemoryKind? kind = null, int limit = 6)
    {
        limit = Math.Clamp(limit, 1, 20);
        lock (_gate)
        {
            IEnumerable<MemoryEntry> entries = _entries.Where(e => kind is null || e.Kind == kind);
            var tokens = Tokens(query);
            if (tokens.Count == 0)
                return entries.OrderByDescending(e => e.Pinned).ThenByDescending(e => e.Updated)
                    .Take(limit).ToList();
            return entries
                .Select(e => (Entry: e, Score: Score(e, tokens, query)))
                .Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score).ThenByDescending(x => x.Entry.Updated)
                .Take(limit)
                .Select(x => x.Entry)
                .ToList();
        }
    }

    /// <summary>
    /// Forgets only what clearly matches: the exact topic or text, a whole-phrase prefix, or most of
    /// the entry's words. "forget pizza" won't wipe an unrelated note that merely mentions pizza.
    /// </summary>
    public IReadOnlyList<MemoryEntry> Forget(string query, MemoryKind? kind = null)
    {
        string q = ForgetQuery(query);
        if (q.Length < 2) return [];
        lock (_gate)
        {
            var removed = _entries
                .Where(e => (kind is null || e.Kind == kind) && IsForgetMatch(e, q))
                .ToList();
            if (removed.Count == 0) return removed;
            foreach (var entry in removed) _entries.Remove(entry);
            Save();
            return removed;
        }
    }

    public int Clear()
    {
        lock (_gate)
        {
            int count = _entries.Count;
            _entries.Clear();
            if (count > 0) Save();
            return count;
        }
    }

    /// <summary>
    /// The memory block for the prompt: the entries that matter for this request, plus the two most
    /// recent episodes. Empty when there is nothing worth saying.
    /// </summary>
    public string DescribeForModel(string? query)
    {
        lock (_gate)
        {
            var tokens = Tokens(query);
            var picked = _entries
                .Select(e => (Entry: e, Score: Score(e, tokens, query)))
                .Where(x => x.Score > 0 || x.Entry.Pinned)
                .OrderByDescending(x => x.Score).ThenByDescending(x => x.Entry.Updated)
                .Take(8)
                .Select(x => x.Entry)
                .ToList();

            foreach (var recent in _entries.Where(e => e.Kind == MemoryKind.Event)
                         .OrderByDescending(e => e.Updated).Take(2))
                if (!picked.Contains(recent)) picked.Add(recent);
            if (picked.Count == 0) return "";

            var lines = new List<string>();
            int length = 0;
            foreach (var entry in picked
                         .OrderBy(e => e.Kind switch
                         {
                             MemoryKind.Fact => 0,
                             MemoryKind.Knowledge => 1,
                             MemoryKind.Procedure => 2,
                             _ => 3
                         })
                         .ThenByDescending(e => e.Updated))
            {
                string line = "- " + Describe(entry);
                if (length + line.Length > MaxContextChars) break;
                lines.Add(line);
                length += line.Length + 1;
            }
            return lines.Count == 0
                ? ""
                : "What you remember (use only what is relevant; never read this list out loud):\n" + string.Join("\n", lines);
        }
    }

    /// <summary>
    /// Picks up lasting facts the user states plainly ("my name is...", "I live in..."), and anything
    /// they explicitly ask to remember. Only clear patterns are taken; everything else goes through
    /// the remember_memory tool.
    /// </summary>
    public void ObserveUserText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        text = SingleLine(text);
        if (text.Length is < 3 or > 600) return;

        foreach (Match match in Explicit.Matches(text))
        {
            string value = CleanValue(match.Groups[1].Value);
            if (value.Length >= 3) Remember(MemoryKind.Knowledge, value, "note");
        }
        foreach (Match match in Name.Matches(text)) Take(match, MemoryKind.Fact, "name");
        foreach (Match match in Live.Matches(text)) Take(match, MemoryKind.Fact, "city");
        foreach (Match match in From.Matches(text)) Take(match, MemoryKind.Fact, "from");
        foreach (Match match in Work.Matches(text)) Take(match, MemoryKind.Fact, "work");
        foreach (Match match in Like.Matches(text))
        {
            string value = CleanValue(match.Groups[1].Value);
            if (value.Length >= 2 && value is not ("that" or "this" or "it" or "you" or "your answer"))
                Remember(MemoryKind.Knowledge, $"Likes {value}", "likes");
        }

        void Take(Match match, MemoryKind kind, string topic)
        {
            string value = CleanValue(match.Groups[1].Value);
            if (value.Length >= 2) Remember(kind, value, topic);
        }
    }

    private static readonly Regex Explicit = new(
        @"\b(?:remember|don't forget)\s+(?!to\b)(?:that\s+)?([^.!?;\n]{3,140})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Name = new(
        @"\b(?:my name(?:'s| is)|call me)\s+([\p{L}][\p{L}\p{M}'\-]*(?:\s+(?!and\b|but\b|or\b|who\b|from\b|living\b|working\b)[\p{L}][\p{L}\p{M}'\-]*){0,2})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Live = new(
        @"\bi live in\s+([\p{L}\p{M}'\-]+(?:\s+(?!and\b|but\b|or\b|working\b|where\b)[\p{L}\p{M}'\-]+){0,3})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex From = new(
        @"\bi(?:'m| am) from\s+([\p{L}\p{M}'\-]+(?:\s+(?!and\b|but\b|or\b|working\b|where\b)[\p{L}\p{M}'\-]+){0,3})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Work = new(
        @"\bi work (?:at|for)\s+([\p{L}\p{M}'\-]+(?:\s+(?!and\b|but\b|or\b|living\b|where\b)[\p{L}\p{M}'\-]+){0,3})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Like = new(
        @"\bi (?:like|love|prefer)\s+([^.!?;\n]{2,80})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Word = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled);
    private static readonly Regex NotWord = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "is", "are", "was", "were", "be", "been", "to", "of", "in", "on", "at",
        "for", "and", "or", "but", "i", "me", "my", "you", "your", "it", "that", "this", "what",
        "do", "does", "did", "about", "remember", "recall", "memory", "tell", "know", "have", "has",
        "with", "from", "as", "by", "we", "our", "us", "please", "can", "could", "would", "should",
        "will", "just", "now", "so", "if", "then", "there", "here", "what's", "who", "when", "where",
        "how", "why", "any", "anything", "something", "still"
    };

    private static readonly Dictionary<string, string[]> Related = new(StringComparer.Ordinal)
    {
        ["like"] = ["love", "enjoy", "prefer", "favorite", "favourite", "fond"],
        ["city"] = ["live", "lives", "home", "town", "based", "address"],
        ["work"] = ["job", "employer", "office", "company", "worked"],
        ["name"] = ["called", "named"],
        ["procedure"] = ["routine", "habit", "how"]
    };

    private MemoryEntry? FindFact(string topic, string text)
    {
        if (topic.Length > 0)
        {
            var byTopic = _entries.FirstOrDefault(e =>
                e.Kind == MemoryKind.Fact && Norm(e.Topic) == Norm(topic));
            if (byTopic != null) return byTopic;
        }
        return FindByText(MemoryKind.Fact, text);
    }

    private MemoryEntry? FindByTopic(MemoryKind kind, string topic) =>
        topic.Length == 0
            ? null
            : _entries.FirstOrDefault(e => e.Kind == kind && Norm(e.Topic) == Norm(topic));

    private MemoryEntry? FindByText(MemoryKind kind, string text)
    {
        string normalized = Norm(text);
        return _entries.FirstOrDefault(e => e.Kind == kind && Norm(e.Text) == normalized);
    }

    private MemoryEntry? FindRecentEvent(string text, DateTime now)
    {
        string normalized = Norm(text);
        return _entries.FirstOrDefault(e => e.Kind == MemoryKind.Event && Norm(e.Text) == normalized &&
                                            now - e.Updated < TimeSpan.FromMinutes(10));
    }

    private void Trim(MemoryKind kind)
    {
        int limit = kind == MemoryKind.Event ? MaxEpisodes : MaxEntries;
        var entries = _entries.Where(e => e.Kind == kind).ToList();
        if (entries.Count <= limit) return;
        foreach (var entry in entries
                     .OrderBy(e => e.Pinned)
                     .ThenBy(e => e.Updated)
                     .Take(entries.Count - limit)
                     .Where(e => !e.Pinned))
            _entries.Remove(entry);
    }

    private void PruneWorking()
    {
        var cutoff = DateTime.Now - HistoryLifetime;
        _working.RemoveAll(t => t.When < cutoff);
        while (_working.Count > HistoryTurns) _working.RemoveAt(0);
    }

    private void Save() => Store.SaveProtected(FileName, new MemoryFile { Entries = _entries }, Purpose);

    private static double Score(MemoryEntry entry, HashSet<string> tokens, string? query)
    {
        string text = Norm(entry.Text), topic = Norm(entry.Topic), q = Norm(query);
        double score = 0;
        if (q.Length >= 3)
        {
            if (text == q || topic == q) score += 12;
            else if (text.Contains(q, StringComparison.Ordinal) || topic.Contains(q, StringComparison.Ordinal)) score += 6;
        }

        var entryTokens = Tokens(entry.Text + " " + entry.Topic);
        foreach (var token in tokens)
        {
            if (entryTokens.Contains(token)) { score += 2; continue; }
            if (token.Length >= 4 && entryTokens.Any(t =>
                    t.StartsWith(token, StringComparison.Ordinal) ||
                    token.StartsWith(t, StringComparison.Ordinal))) { score += 1; continue; }
            if (Related.TryGetValue(token, out var related) && related.Any(entryTokens.Contains)) score += 1;
        }
        if (entry.Pinned) score += 1;
        return score;
    }

    private static bool IsForgetMatch(MemoryEntry entry, string query)
    {
        string text = Norm(entry.Text), topic = Norm(entry.Topic);
        if (topic == query || text == query) return true;
        if (query.Length >= 4 && text.Length > 0 &&
            text.Contains(query, StringComparison.Ordinal) &&
            query.Length >= text.Length * 0.6) return true;

        var queryTokens = Tokens(query);
        var entryTokens = Tokens(entry.Text + " " + entry.Topic);
        return queryTokens.Count >= 2 &&
               queryTokens.All(entryTokens.Contains) &&
               queryTokens.Count >= entryTokens.Count * 0.6;
    }

    private static string ForgetQuery(string query)
    {
        string q = Norm(query);
        q = Regex.Replace(q, @"^(?:please\s+)?(?:forget|remove|delete)\s+", "");
        q = Regex.Replace(q, @"^(?:my|the|that|about|i)\s+", "");
        return q.Trim();
    }

    private static string Describe(MemoryEntry entry)
    {
        string text = Shorten(entry.Text, 180);
        return entry.Kind switch
        {
            MemoryKind.Fact => entry.Topic.Length > 0 &&
                               !text.Contains(entry.Topic, StringComparison.OrdinalIgnoreCase)
                ? $"{entry.Topic}: {text}"
                : text,
            MemoryKind.Procedure => entry.Topic.Length > 0
                ? $"When \"{entry.Topic}\": {text}"
                : "Procedure: " + text,
            MemoryKind.Event => $"{text} ({Ago(entry.Updated)})",
            _ => text
        };
    }

    private static string Ago(DateTime when)
    {
        var span = DateTime.Now - when;
        if (span < TimeSpan.FromMinutes(1)) return "just now";
        if (span < TimeSpan.FromHours(1)) return $"{span.TotalMinutes:0} min ago";
        if (span < TimeSpan.FromDays(1)) return $"{span.TotalHours:0} h ago";
        if (span < TimeSpan.FromDays(7)) return $"{span.TotalDays:0} days ago";
        return when.ToString("yyyy-MM-dd");
    }

    private static HashSet<string> Tokens(string? text)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Word.Matches(Norm(text)))
        {
            string word = Stem(match.Value);
            if (word.Length < 2 || Stop.Contains(word)) continue;
            tokens.Add(word);
        }
        return tokens;
    }

    private static string Stem(string word)
    {
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal)) return word[..^3] + "y";
        if (word.Length > 5 && word.EndsWith("ing", StringComparison.Ordinal)) return word[..^3];
        if (word.Length > 4 && word.EndsWith("ed", StringComparison.Ordinal)) return word[..^2];
        if (word.Length > 3 && word.EndsWith("s", StringComparison.Ordinal) &&
            !word.EndsWith("ss", StringComparison.Ordinal)) return word[..^1];
        return word;
    }

    private static string Norm(string? text) =>
        NotWord.Replace((text ?? "").ToLowerInvariant(), " ").Trim();

    private static string SingleLine(string text) =>
        Regex.Replace(text.ReplaceLineEndings(" "), @"\s+", " ").Trim();

    private static string CleanValue(string value)
    {
        value = SingleLine(value);
        value = Regex.Replace(value, @"\s+(?:please|now|too|also)$", "", RegexOptions.IgnoreCase);
        return value.Trim(' ', ',', '.', ';', ':', '-', '!', '?', '"', '\'');
    }

    private static string Shorten(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";

    private static string NewId() => Guid.NewGuid().ToString("N")[..8];
}
