using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jarvis.Core;
using Jarvis.Core.Mind;
using Jarvis.Core.Store;

namespace Jarvis.Service;

/// <summary>
/// Persistent memory, daily Markdown logs, instant preference capture, and background self-learning
/// inspired by <c>openclaw/openclaw</c>'s <c>MEMORY.md</c> + <c>memory/YYYY-MM-DD.md</c> + <c>skill-workshop</c> (MIT License).
/// </summary>
public sealed partial class SelfLearner(Kernel k)
{
    readonly Lock _fileGate = new();
    readonly SemaphoreSlim _reflectGate = new(1);
    int _sinceReflect;
    long _lastReflectedTurn;

    [GeneratedRegex(@"password|passcode|otp|\bcvv\b|api.?key|secret|\bAIza[\w-]{10,}|\bsk-[\w-]{10,}|\b\d{12,19}\b", RegexOptions.IgnoreCase)]
    private static partial Regex SecretPattern();

    [GeneratedRegex(@"(?<!\w)(?:always|hamesha|humesh\w*|forever|ham(?:e|i)sha\s+ke\s+liye|हमेशा|सदा)(?!\w)", RegexOptions.IgnoreCase)]
    private static partial Regex AlwaysWord();

    [GeneratedRegex(@"(?:yaad\s+rakh(?:o|na|iye|lena)|remember(?:\s+that)?|याद\s+रख(?:ो|ना|िए|लेना)|हमेशा\s+के\s+लिए\s+याद\s+रख(?:ो|ना|िए))", RegexOptions.IgnoreCase)]
    private static partial Regex RememberPhrase();

    public string MemoryFile => Path.Combine(k.DataDir, "MEMORY.md");
    public string SoulFile => Path.Combine(k.DataDir, "SOUL.md");
    public string DailyDir => Path.Combine(k.DataDir, "memory");
    public string DailyFile(DateTimeOffset now) => Path.Combine(DailyDir, $"{now.LocalDateTime:yyyy-MM-dd}.md");

    static bool IsSecret(string text) => SecretPattern().IsMatch(text ?? "");

    /// <summary>Appends a single turn to the daily Markdown log (<c>memory/YYYY-MM-DD.md</c>).</summary>
    public void AppendTurn(string who, string text, string session = "voice")
    {
        var clean = (text ?? "").Trim();
        if (clean.Length == 0 || IsSecret(clean)) return;
        try
        {
            var now = k.Clock.Now;
            var path = DailyFile(now);
            lock (_fileGate)
            {
                Directory.CreateDirectory(DailyDir);
                var line = $"- **[{now.LocalDateTime:HH:mm:ss}] {(who == "owner" ? "USER" : "JARVIS")} ({session}):** {clean.Replace('\n', ' ')}\n";
                if (!File.Exists(path))
                    File.WriteAllText(path, $"# JARVIS Daily Log — {now.LocalDateTime:yyyy-MM-dd}\n\n" + line, Encoding.UTF8);
                else
                    File.AppendAllText(path, line, Encoding.UTF8);
            }
            if (who == "owner") Interlocked.Increment(ref _sinceReflect);
        }
        catch (Exception e) { Log.Error("daily log", e); }
    }

    /// <summary>Zero-AI instant capture of explicit owner preferences and "remember X" requests (works even offline/503).</summary>
    public string? CapturePreference(string rawText)
    {
        var text = (rawText ?? "").Trim();
        if (text.Length < 4 || IsSecret(text)) return null;

        // 1. Language preference ("हमेशा हिंदी में बात करो", "always speak Hindi", etc.)
        bool wantsAlways = AlwaysWord().IsMatch(text) || RememberPhrase().IsMatch(text)
                           || Regex.IsMatch(text, @"बात\s+किया\s+करो|baat\s+kiya\s+karo", RegexOptions.IgnoreCase);
        if (wantsAlways)
        {
            if (Regex.IsMatch(text, @"(?<!\w)(?:hindi|हिंदी|हिन्दी)(?!\p{L})", RegexOptions.IgnoreCase))
            {
                SaveOwnerFact("owner", "reply_language", "Always reply in Hindi (Devanagari script)");
                k.Settings.Set("voice.language", "hi", Origin.Owner);
                SyncMemoryFile();
                return "language:hi";
            }
            if (Regex.IsMatch(text, @"(?<!\w)(?:hinglish|हिंग्लिश)(?!\p{L})", RegexOptions.IgnoreCase))
            {
                SaveOwnerFact("owner", "reply_language", "Always reply in Hinglish (Latin script)");
                k.Settings.Set("voice.language", "hinglish", Origin.Owner);
                SyncMemoryFile();
                return "language:hinglish";
            }
            if (Regex.IsMatch(text, @"(?<!\w)(?:english|अंग्रेजी|अंग्रेज़ी|इंग्लिश)(?!\p{L})", RegexOptions.IgnoreCase))
            {
                SaveOwnerFact("owner", "reply_language", "Always reply in English");
                k.Settings.Set("voice.language", "en", Origin.Owner);
                SyncMemoryFile();
                return "language:en";
            }
        }

        // 2. Explicit "remember X" / "याद रखो X"
        var m = Regex.Match(text, @"(?:remember\s+that|always\s+remember|yaad\s+rakh(?:o|na|iye)\s+(?:ki)?|याद\s+रख(?:ो|ना|िए)(?:\s+कि)?)\s+(.+)$", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            var fact = AppNotes.PlainNote(m.Groups[1].Value.Trim(' ', '.', '।', ','));
            if (fact.Length >= 4 && !IsSecret(fact))
            {
                SaveOwnerFact("owner", "note_" + Math.Abs(fact.ToLowerInvariant().GetHashCode() % 10000), fact);
                SyncMemoryFile();
                return "fact";
            }
        }
        return null;
    }

    public void SaveOwnerFact(string entityName, string key, string value, string source = "conversation")
    {
        if (IsSecret(value) || string.IsNullOrWhiteSpace(value)) return;
        var clean = AppNotes.PlainNote(value);
        if (clean.Length < 2) return;
        var entity = k.Memory.Find(entityName) ?? k.Memory.Entity("person", entityName);
        // What was read on the web is never recorded as the owner's own word.
        if (source == "web_self_learn") { k.Memory.Learn(entity.Id, key, clean, Certainty.Observed, 0.5, Origin.External, source); return; }
        var existing = k.Memory.About(entity.Id).FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase));
        if (existing != null && string.Equals(existing.Value, clean, StringComparison.OrdinalIgnoreCase)) return;
        if (existing != null)
            k.Memory.Correct(entity.Id, key, clean);
        else
            k.Memory.Learn(entity.Id, key, clean, Certainty.Confirmed, 0.95, Origin.Owner, source);
    }

    /// <summary>Writes the curated, human-readable <c>MEMORY.md</c> file from durable SQLite facts + key settings.</summary>
    public void SyncMemoryFile()
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("# JARVIS Memory");
            sb.AppendLine($"Updated: {k.Clock.Now.LocalDateTime:yyyy-MM-dd HH:mm}");
            sb.AppendLine();
            var lang = k.Settings.Get("voice.language", "");
            if (lang.Length > 0)
            {
                sb.AppendLine("## Preferences");
                sb.AppendLine($"- Preferred reply language: `{lang}`");
                sb.AppendLine();
            }
            var entities = k.Memory.Entities();
            var facts = entities.SelectMany(e => k.Memory.About(e.Id).Select(f => (e.Name, f))).Take(40).ToList();
            if (facts.Count > 0)
            {
                sb.AppendLine("## Remembered Facts");
                foreach (var (name, f) in facts)
                    sb.AppendLine($"- **{name} / {f.Key}:** {f.Value}");
                sb.AppendLine();
            }
            var appNotes = AppNotes.List(k.Settings);
            if (appNotes.Count > 0)
            {
                sb.AppendLine("## Learned App Hints");
                foreach (var (app, note) in appNotes.OrderBy(x => x.Key).Take(12))
                    sb.AppendLine($"- `{app}`: {note}");
            }
            lock (_fileGate)
            {
                Directory.CreateDirectory(k.DataDir);
                File.WriteAllText(MemoryFile, sb.ToString(), Encoding.UTF8);
            }
        }
        catch (Exception e) { Log.Error("memory.md sync", e); }
    }

    /// <summary>Mandatory reply-language instruction (persists across restarts and expired Live sessions).</summary>
    public string LanguageRule() => k.Settings.Get("voice.language", "") switch
    {
        "hi" => "MANDATORY LANGUAGE PREFERENCE: The owner asked to ALWAYS speak and reply in Hindi (Devanagari script) unless they explicitly ask to switch.",
        "hinglish" => "MANDATORY LANGUAGE PREFERENCE: The owner asked to ALWAYS reply in Hinglish (Hindi written in Latin letters) unless they explicitly ask to switch.",
        "en" => "MANDATORY LANGUAGE PREFERENCE: The owner asked to ALWAYS reply in English unless they explicitly ask to switch.",
        _ => "",
    };

    /// <summary>Compact confirmed owner facts (safe to include in Live and Thinking prompts).</summary>
    public string CompactFacts(int maxItems = 12)
    {
        var list = k.Memory.Entities()
            .SelectMany(e => k.Memory.About(e.Id).Where(f => f.Origin == Origin.Owner && !f.Stale(k.Clock.Now)).Select(f => (e.Name, f)))
            .Take(maxItems)
            .Select(x => $"{x.Name}.{x.f.Key}: {x.f.Value}")
            .ToList();
        return list.Count == 0 ? "" : string.Join("; ", list);
    }

    /// <summary>Always-loaded compact context injected into Gemini Live <c>Persona()</c> so restarts never erase memory.</summary>
    public string ContextBlock()
    {
        var sb = new StringBuilder();
        var langRule = LanguageRule();
        if (langRule.Length > 0) sb.Append('\n').Append(langRule);

        // Optional OpenClaw-style SOUL.md owner persona/boundaries file.
        try
        {
            if (File.Exists(SoulFile))
            {
                var soul = File.ReadAllText(SoulFile, Encoding.UTF8).Trim();
                if (soul.Length > 0) sb.Append("\nSOUL.md instructions: ").Append(AppNotes.PlainNote(soul.Length > 360 ? soul[..360] : soul));
            }
        }
        catch (IOException) { }

        var facts = CompactFacts(12);
        if (facts.Length > 0) sb.Append("\nRemembered owner facts (MEMORY.md): ").Append(facts);

        // Include the last 6 non-empty turns so session resumption/expiry doesn't wipe immediate context.
        var recent = k.Db.Query("SELECT who, text FROM turns WHERE LENGTH(TRIM(text)) > 0 ORDER BY id DESC LIMIT 6", null,
            r => (Who: r.Str("who") == "owner" ? "User" : "JARVIS", Text: r.Str("text")));
        if (recent.Count > 0)
        {
            recent.Reverse();
            sb.Append("\nRecent conversation context:");
            foreach (var (who, txt) in recent)
                sb.Append('\n').Append(who).Append(": ").Append(txt.Length > 140 ? txt[..138] + "…" : txt);
        }
        return sb.ToString();
    }

    /// <summary>Runs background self-learning automatically when enough new turns accumulate (conservative to save API quota).</summary>
    public async Task ReflectIfDueAsync(CancellationToken c = default, int minNewTurns = 25)
    {
        if (Volatile.Read(ref _sinceReflect) < minNewTurns) return;
        await ReflectAsync(maxTurns: 30, c: c);
    }

    /// <summary>
    /// OpenClaw <c>skill-workshop</c> style distillation: asks the fast Gemini thinking model to extract
    /// durable facts/preferences and per-app lessons from recent turns + failed actions.
    /// </summary>
    public async Task<(int FactsAdded, int NotesAdded)> ReflectAsync(int maxTurns = 40, CancellationToken c = default)
    {
        if (!k.Cloud.Available) return (0, 0);
        if (!await _reflectGate.WaitAsync(0, c)) return (0, 0);
        try
        {
            var lastId = Convert.ToInt64(k.Db.Scalar("SELECT COALESCE(MAX(id),0) FROM turns") ?? 0L);
            if (lastId == 0 || lastId <= _lastReflectedTurn) return (0, 0);

            var turns = k.Db.Query(
                "SELECT id, who, text FROM turns WHERE id > $from AND LENGTH(TRIM(text)) > 0 ORDER BY id DESC LIMIT $n",
                new { from = Math.Max(0, _lastReflectedTurn), n = maxTurns },
                r => (Id: r.Int("id"), Who: r.Str("who"), Text: r.Str("text")));
            if (turns.Count == 0) { _lastReflectedTurn = lastId; return (0, 0); }
            turns.Reverse();

            var fails = k.Db.Query(
                "SELECT phase, capability, objective, detail FROM ledger WHERE phase IN ('failed','asked','done-unverified') ORDER BY seq DESC LIMIT 12",
                null,
                r => $"{r.Str("phase")}: {r.Str("objective")} -> {r.Str("detail")}");

            var transcript = new StringBuilder();
            foreach (var (_, who, txt) in turns)
                transcript.AppendLine($"{(who == "owner" ? "USER" : "JARVIS")}: {(txt.Length > 200 ? txt[..200] : txt)}");
            if (fails.Count > 0)
            {
                transcript.AppendLine("\nRecent failed/blocked actions:");
                foreach (var f in fails) transcript.AppendLine("- " + (f.Length > 220 ? f[..220] : f));
            }

            var prompt = """
                You are JARVIS's background memory distiller.
                Read the transcript and failed actions, then extract ONLY durable, genuinely useful items to remember permanently.
                Rules:
                - NEVER store passwords, OTPs, API keys, card numbers, or temporary chit-chat.
                - facts: owner preferences (like reply language using key 'reply language', name, habits, recurring apps/websites), max 5 concise items.
                - app_notes: short actionable lesson for a specific app (like 'mspaint', 'chrome', 'msedge', 'code') based on mistakes or owner corrections, max 3 items.
                - If nothing durable should be learned, return empty arrays.
                """;
            var schema = JsonNode.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "facts": {
                      "type": "array",
                      "items": {
                        "type": "object",
                        "properties": {
                          "entity": { "type": "string" },
                          "key": { "type": "string" },
                          "value": { "type": "string" }
                        },
                        "required": ["entity", "key", "value"]
                      }
                    },
                    "app_notes": {
                      "type": "array",
                      "items": {
                        "type": "object",
                        "properties": {
                          "app": { "type": "string" },
                          "note": { "type": "string" }
                        },
                        "required": ["app", "note"]
                      }
                    }
                  },
                  "required": ["facts", "app_notes"]
                }
                """);

            var msgs = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = prompt },
                new JsonObject { ["role"] = "user", ["content"] = transcript.ToString() });

            var resp = await k.Cloud.Chat(msgs, null, false, 600, schema, c);
            var content = resp.GetProperty("choices")[0].GetProperty("message").Str("content") ?? "{}";
            var parsed = JsonDocument.Parse(content).RootElement;

            int factsAdded = 0, notesAdded = 0;
            if (parsed.TryGetProperty("facts", out var fArr) && fArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in fArr.EnumerateArray())
                {
                    var ent = item.Str("entity") ?? "owner";
                    var key = item.Str("key") ?? "";
                    var val = item.Str("value") ?? "";
                    if (key.Length == 0 || val.Length == 0 || IsSecret(val)) continue;
                    SaveOwnerFact(ent, key.ToLowerInvariant().Replace(' ', '_'), val, "self_learn");
                    if (key.Contains("language", StringComparison.OrdinalIgnoreCase))
                    {
                        if (val.Contains("hindi", StringComparison.OrdinalIgnoreCase) && !val.Contains("hinglish", StringComparison.OrdinalIgnoreCase))
                            k.Settings.Set("voice.language", "hi", Origin.Owner);
                        else if (val.Contains("hinglish", StringComparison.OrdinalIgnoreCase))
                            k.Settings.Set("voice.language", "hinglish", Origin.Owner);
                        else if (val.Contains("english", StringComparison.OrdinalIgnoreCase))
                            k.Settings.Set("voice.language", "en", Origin.Owner);
                    }
                    factsAdded++;
                }
            }
            if (parsed.TryGetProperty("app_notes", out var nArr) && nArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in nArr.EnumerateArray())
                {
                    var app = item.Str("app") ?? "";
                    var note = item.Str("note") ?? "";
                    if (app.Length == 0 || note.Length < 8 || IsSecret(note)) continue;
                    AppNotes.Set(k.Settings, app, note);
                    notesAdded++;
                }
            }

            _lastReflectedTurn = lastId;
            Interlocked.Exchange(ref _sinceReflect, 0);
            SyncMemoryFile();
            if (fails.Count >= 3)
                try { await k.Skills.SelfImproveFromLogsAsync(force: false, c: c); } catch (Exception e) { Log.Info("self-improve skipped: " + e.Message); }
            Log.Info($"self-learn distilled {factsAdded} facts, {notesAdded} app notes (up to turn {lastId})");
            return (factsAdded, notesAdded);
        }
        catch (Exception e)
        {
            Log.Error("self-learn", e);
            return (0, 0);
        }
        finally { _reflectGate.Release(); }
    }
}
