using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PhoneBox.Agent;

/// <summary>
/// The three metered windows of a paid OpenCode Go plan (rolling 5 hours, weekly, monthly) from
/// <c>opencode.ai/zen/go/v1/usage</c>, and the workspace key they are asked with. Only the Go plan has limits:
/// OpenCode Zen is pay-as-you-go, a balance with nothing to measure it against, so it has no card here.
/// The key is only parsed here. Nothing in this type refreshes it, logs it, or puts it on a <see cref="QuotaProvider"/>.
/// </summary>
internal static class OpenCodeQuota
{
    internal const string UsageUrl = "https://opencode.ai/zen/go/v1/usage";

    /// <summary><c>XDG_CONFIG_HOME/opencode/opencode.json</c>, or <c>~/.config/opencode/opencode.json</c>.</summary>
    internal static string DefaultConfigPath() => Xdg("XDG_CONFIG_HOME", ".config", "opencode", "opencode.json");

    /// <summary><c>XDG_DATA_HOME/opencode/auth.json</c>, or <c>~/.local/share/opencode/auth.json</c> (the legacy store).</summary>
    internal static string DefaultAuthPath() => Xdg("XDG_DATA_HOME", Path.Combine(".local", "share"), "opencode", "auth.json");

    /// <summary>
    /// <c>XDG_DATA_HOME/opencode/opencode.db</c>, or <c>~/.local/share/opencode/opencode.db</c>: where the current CLI
    /// keeps its sign-in. <c>OPENCODE_DB</c> overrides the whole path, as it does for the CLI.
    /// </summary>
    internal static string DefaultDbPath()
    {
        var explicitPath = Environment.GetEnvironmentVariable("OPENCODE_DB");
        if (!string.IsNullOrWhiteSpace(explicitPath)) return explicitPath;
        return Xdg("XDG_DATA_HOME", Path.Combine(".local", "share"), "opencode", "opencode.db");
    }

    private static string Xdg(string variable, string fallback, params string[] leaf)
    {
        var root = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback);
        return Path.Combine([root, .. leaf]);
    }

    /// <summary>The windows one successful reply carried, and the note a rate-limited one deserves.</summary>
    internal readonly record struct Reading(IReadOnlyList<QuotaLimit> Limits, string? Error);

    internal const string NoPlan = "No OpenCode Go plan on this account";

    /// <summary>
    /// Every key this computer can offer, in the order they are tried: the environment, <c>opencode.json</c>,
    /// <c>auth.json</c>, then the CLI's credential database (API keys and OAuth sign-ins alike). A duplicate is dropped,
    /// so a key that is both exported and saved is asked once. The two ways a v2 CLI signs in — a console OAuth login
    /// and an API key — therefore both work, and one that is turned away does not hide the other.
    /// </summary>
    internal static IReadOnlyList<string> Candidates(string? env, string? configJson, string? authJson,
        IReadOnlyList<string> dbKeys)
    {
        List<string> keys = [];
        foreach (var key in new[] { Clean(env), FromConfig(configJson), FromAuth(authJson) }.Concat(dbKeys))
            if (key is not null && !keys.Contains(key, StringComparer.Ordinal)) keys.Add(key);
        return keys;
    }

    /// <summary>
    /// The sign-ins the current CLI keeps in its own database (<c>credential</c>, integration <c>opencode</c>): an API
    /// key's <c>key</c>, or an OAuth entry's <c>access</c> token while its <c>expires</c> is still ahead. Newest first.
    /// Read only, as the file is: the connection never writes, and an unreadable or busy database is simply no key.
    /// </summary>
    internal static IReadOnlyList<string> DbKeys(string? path, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return [];
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false, // a pooled handle would keep the CLI's file open after this pass
                DefaultTimeout = 2,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                "select value from credential where integration_id in ('opencode','opencode-go') and active = 1 " +
                "order by time_updated desc limit 8";
            using var reader = command.ExecuteReader();
            List<string> keys = [];
            while (reader.Read())
                if (reader.GetValue(0) is string json && FromCredential(json, nowMs) is { } key
                    && !keys.Contains(key, StringComparer.Ordinal)) keys.Add(key);
            return keys;
        }
        // shortcut: a WAL database can refuse a read-only connection while the CLI is writing; that pass has no key
        // and the next one, a minute later, tries again. Add a copy-then-read fallback only if users report it.
        // A build without the SQLite native library (a Windows install that left it out) has no key either, rather
        // than failing the whole quota pass: the key may still be in the environment or the CLI's JSON files.
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException
            or DllNotFoundException or TypeInitializationException)
        {
            return [];
        }
    }

    /// <summary>An API entry's <c>key</c>, or an OAuth entry's <c>access</c> token while it has not expired.</summary>
    private static string? FromCredential(string json, long nowMs)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if ((Clean(Str(doc.RootElement, "key")) ?? Clean(Str(doc.RootElement, "apiKey"))) is { } apiKey) return apiKey;
            if (Number(doc.RootElement, "expires") is { } expires && expires > 0 && expires <= nowMs) return null;
            return Clean(Str(doc.RootElement, "access"));
        }
    }

    /// <summary>
    /// The windows from <c>/zen/go/v1/usage</c>. Null when the body has no <c>usage</c> object or none of the three
    /// windows carries a percent, so a changed reply is reported as unrecognized instead of as an empty card.
    /// Percentages are the endpoint's own 0–100 (<c>1</c> is one percent), clamped; a missing window is left out
    /// rather than shown as zero.
    /// </summary>
    internal static Reading? Parse(string json, long nowMs)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            // a signed-in account without the Go plan answers with no usage at all: that is a card, not an error
            if (!doc.RootElement.TryGetProperty("usage", out var found)) return null;
            if (found.ValueKind == JsonValueKind.Null) return new Reading([], NoPlan);
            if (found.ValueKind != JsonValueKind.Object) return null;
            var usage = found;

            List<QuotaLimit> limits = [];
            List<string> rateLimited = [];
            void Add(string key, string label, long windowSec)
            {
                if (Prop(usage, key) is not { ValueKind: JsonValueKind.Object } window) return;
                if (Number(window, "percent") is not { } raw) return;
                var percent = Math.Clamp(raw, 0, 100);
                var limited = Str(window, "status") is { } status
                    && string.Equals(status, "rate-limited", StringComparison.OrdinalIgnoreCase);
                if (limited) rateLimited.Add(label);
                limits.Add(new QuotaLimit(label, percent, Iso(Str(window, "resetsAt")), windowSec,
                    limited || percent >= 95 ? "critical" : percent >= 80 ? "warning" : "normal"));
            }
            Add("rolling", "5-hour", 5 * 3_600);
            Add("weekly", "Weekly", 7 * 86_400);
            // a calendar month has no fixed length, and the pace marker only needs the window's rough size
            Add("monthly", "Monthly", 30 * 86_400);

            if (limits.Count == 0) return null;
            var error = rateLimited.Count == 0 ? null
                : "OpenCode Go is limiting usage: " + string.Join(" and ", rateLimited);
            return new Reading(limits, error);
        }
    }

    /// <summary>
    /// <c>provider["opencode-go"]</c>, either as an object keyed by provider or inside a <c>providers</c> array.
    /// The key is <c>options.apiKey</c> or <c>apiKey</c>, as the CLI accepts both.
    /// </summary>
    private static string? FromConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (Prop(doc.RootElement, "provider") is { ValueKind: JsonValueKind.Object } providers
                && Prop(providers, "opencode-go") is { ValueKind: JsonValueKind.Object } entry
                && EntryKey(entry) is { } key) return key;
            if (Prop(doc.RootElement, "providers") is { ValueKind: JsonValueKind.Array } list)
                foreach (var item in list.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && IsGo(item) && EntryKey(item) is { } listed) return listed;
            return null;
        }
    }

    /// <summary>The legacy <c>auth.json</c>: an API key in <c>key</c>, or the access token of an OAuth entry.</summary>
    private static string? FromAuth(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (Prop(doc.RootElement, "opencode-go") is not { ValueKind: JsonValueKind.Object } entry) return null;
            return Clean(Str(entry, "key")) ?? Clean(Str(entry, "apiKey")) ?? Clean(Str(entry, "access"));
        }
    }

    private static bool IsGo(JsonElement item) =>
        new[] { Str(item, "id"), Str(item, "name"), Str(item, "provider") }
            .Any(id => string.Equals(id?.Trim(), "opencode-go", StringComparison.OrdinalIgnoreCase));

    private static string? EntryKey(JsonElement entry) =>
        Clean(Str(Prop(entry, "options"), "apiKey")) ?? Clean(Str(entry, "apiKey"));

    /// <summary>A bearer is one token: whitespace, a cookie header or a URL is a different account surface.</summary>
    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var token = value.Trim();
        if (token.Contains(' ') || token.Contains('\t') || token.Contains(';')
            || token.Contains("Cookie:", StringComparison.OrdinalIgnoreCase)) return null;
        return token;
    }

    private static long? Iso(string? value) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var when) ? when.ToUnixTimeMilliseconds() : null;

    private static double? Number(JsonElement e, string key) =>
        Prop(e, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;

    private static JsonElement Prop(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value) ? value : default;

    private static string? Str(JsonElement e, string key) =>
        Prop(e, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
