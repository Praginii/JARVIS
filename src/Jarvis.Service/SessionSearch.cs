using System.Text.RegularExpressions;
using Jarvis.Core.Store;

namespace Jarvis.Service;

public sealed record SessionHit(string Who, string Lang, string Text, DateTimeOffset At, double Score);

/// <summary>
/// Hermes-Agent-inspired zero-LLM full-text search across every past JARVIS conversation turn.
/// Uses an additive SQLite FTS5 virtual table (<c>turns_fts</c>) and triggers so there is NO
/// <c>PRAGMA user_version</c> bump (100% compatible with existing JARVIS 1.0.0 backups).
/// Returns raw, exact historical quotes with zero LLM summarization overhead or hallucination.
/// </summary>
public sealed class SessionSearch
{
    readonly Db _db;
    readonly Lock _gate = new();
    bool _ready;

    public SessionSearch(Kernel k)
    {
        _db = k.Db;
    }

    void EnsureIndex()
    {
        if (_ready) return;
        lock (_gate)
        {
            if (_ready) return;
            _db.Exec("""
                CREATE VIRTUAL TABLE IF NOT EXISTS turns_fts USING fts5(
                    turn_rowid UNINDEXED,
                    who,
                    text,
                    lang,
                    at_ms UNINDEXED,
                    tokenize='unicode61 remove_diacritics 0'
                );
                CREATE TRIGGER IF NOT EXISTS tr_turns_fts_ai AFTER INSERT ON turns BEGIN
                    INSERT INTO turns_fts(turn_rowid, who, text, lang, at_ms)
                    VALUES (new.id, new.who, new.text, COALESCE(new.lang, ''), new.at);
                END;
                CREATE TRIGGER IF NOT EXISTS tr_turns_fts_ad AFTER DELETE ON turns BEGIN
                    DELETE FROM turns_fts WHERE turn_rowid = old.id;
                END;
                """);
            RebuildIfOutOfSync();
            _ready = true;
        }
    }

    /// <summary>Re-syncs <c>turns_fts</c> once if pre-existing rows haven't been indexed yet.</summary>
    public int RebuildIfOutOfSync()
    {
        var turnsCount = Convert.ToInt64(_db.Scalar("SELECT COUNT(*) FROM turns") ?? 0L);
        var ftsCount = Convert.ToInt64(_db.Scalar("SELECT COUNT(*) FROM turns_fts") ?? 0L);
        if (turnsCount == ftsCount) return 0;
        _db.Tx(() =>
        {
            _db.Exec("DELETE FROM turns_fts");
            _db.Exec("""
                INSERT INTO turns_fts(turn_rowid, who, text, lang, at_ms)
                SELECT id, who, text, COALESCE(lang, ''), at FROM turns
                """);
        });
        return (int)turnsCount;
    }

    /// <summary>Formats raw user words into a safe FTS5 MATCH query (quotes every token, avoids syntax crashes).</summary>
    public static string ToFtsQuery(string query)
    {
        var tokens = Regex.Matches(query ?? "", @"[\p{L}\p{N}_]+")
            .Select(m => m.Value)
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .Select(t => "\"" + t.Replace("\"", "") + "\"*");
        return string.Join(" ", tokens);
    }

    public List<SessionHit> Search(string query, int limit = 8, string? who = null)
    {
        EnsureIndex();
        limit = Math.Clamp(limit, 1, 25);
        query = (query ?? "").Trim();
        if (query.Length < 2) return [];
        var whoFilter = string.IsNullOrWhiteSpace(who) ? null : who.Trim().ToLowerInvariant();

        var fts = ToFtsQuery(query);
        if (fts.Length > 0)
        {
            try
            {
                var sql = whoFilter == null
                    ? "SELECT who, lang, text, at_ms, bm25(turns_fts) AS rank FROM turns_fts WHERE turns_fts MATCH $q ORDER BY rank LIMIT $n"
                    : "SELECT who, lang, text, at_ms, bm25(turns_fts) AS rank FROM turns_fts WHERE turns_fts MATCH $q AND lower(who)=$w ORDER BY rank LIMIT $n";
                var hits = _db.Query(sql, new { q = fts, w = whoFilter, n = limit }, r =>
                    new SessionHit(
                        r.Str("who"),
                        r.Str("lang"),
                        r.Str("text"),
                        DateTimeOffset.FromUnixTimeMilliseconds(r.Int("at_ms")).ToLocalTime(),
                        Math.Round(-r.Num("rank"), 3)));
                if (hits.Count > 0) return hits;
            }
            catch (Exception)
            {
                // Fall back to LIKE for unusual punctuation/scripts.
            }
        }

        // Exact substring fallback (handles single chars, Hindi punctuation, code symbols).
        var likeSql = whoFilter == null
            ? "SELECT who, COALESCE(lang, '') AS lang, text, at FROM turns WHERE text LIKE $p ORDER BY at DESC LIMIT $n"
            : "SELECT who, COALESCE(lang, '') AS lang, text, at FROM turns WHERE text LIKE $p AND lower(who)=$w ORDER BY at DESC LIMIT $n";
        return _db.Query(likeSql, new { p = "%" + query + "%", w = whoFilter, n = limit }, r =>
            new SessionHit(r.Str("who"), r.Str("lang"), r.Str("text"), r.Time("at"), 0.0));
    }

    public string FormatHits(string query, int limit = 8, string? who = null)
    {
        var hits = Search(query, limit, who);
        if (hits.Count == 0) return $"No past conversation turns matched “{query}”.";
        var lines = hits.Select(h =>
        {
            var text = h.Text.Length > 260 ? h.Text[..258] + "…" : h.Text;
            var langTag = h.Lang.Length > 0 ? $" ({h.Lang})" : "";
            return $"- [{h.At:yyyy-MM-dd HH:mm}] {h.Who}{langTag}: {text.Replace('\n', ' ')}";
        });
        return $"Found {hits.Count} exact past turn(s) for “{query}” (raw FTS5 recall, no LLM summary):\n" + string.Join('\n', lines);
    }
}
