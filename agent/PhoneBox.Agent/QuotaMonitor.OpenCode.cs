using System.Net;
using System.Net.Http.Headers;

namespace PhoneBox.Agent;

public sealed partial class QuotaMonitor
{
    /// <summary>The OpenCode CLI's config and auth files (read only). Tests point them at files of their own.</summary>
    internal string OpenCodeConfigPath { get; init; } = OpenCodeQuota.DefaultConfigPath();
    internal string OpenCodeAuthPath { get; init; } = OpenCodeQuota.DefaultAuthPath();
    internal string OpenCodeDbPath { get; init; } = OpenCodeQuota.DefaultDbPath();
    /// <summary>The key the environment holds, when it does; it wins over the files, as it does for the CLI.</summary>
    internal Func<string?> ReadOpenCodeEnvKey { get; init; } = static () => Environment.GetEnvironmentVariable("OPENCODE_API_KEY");

    private volatile QuotaProvider? _openCode;
    private long _openCodeNextAt;
    private int _openCodeFailures;
    private int _openCodeOffline;
    /// <summary>Fingerprint → when a sign-in was turned away and why, so it rests while the next one is tried.</summary>
    private readonly Dictionary<string, (long At, string? Message)> _openCodeRefused = [];

    internal const long OpenCodeHealthyMs = 300_000;
    private const long OpenCodeKeyRecheckMs = 60_000;
    private const long OpenCodeRefusedRetryMs = 900_000;
    /// <summary>While every sign-in rests, nothing is read or sent for longer than this, so a new one is noticed.</summary>
    private const long OpenCodeRefusedRecheckMs = 300_000;
    private const long OpenCodeOfflineRetryMs = 30_000;
    internal const int OpenCodeOfflineRetries = 3;
    private const long OpenCodeUnrecognizedMs = 900_000;
    private const long OpenCodeMaxWaitMs = 3_605_000;
    private const string OpenCodeName = "OpenCode Go";
    private const string OpenCodeNoKey = "Not signed in to OpenCode Go";
    private const string OpenCodeRefusedMessage = "OpenCode Go did not accept the key; it will try another one";
    private const string OpenCodeNoRole = "OpenCode Go refused this key: it may not have the usage permission";

    private enum OpenCodeResult { Ok, Limited, Refused, Offline, Unrecognized, Failed }

    /// <summary>
    /// One pass of the usage loop for OpenCode Go: the workspace key is read and sent to opencode.ai and nowhere
    /// else. It is not refreshed and not written into the quota snapshot. Only the paid Go plan reports limits here;
    /// no key (or an account without the plan) leaves a card that says so, never an error.
    /// </summary>
    internal async Task OpenCodeTickAsync(long nowMs, CancellationToken ct)
    {
        // nowMs was read before this pass; the file reads and the request take time too.
        var started = Environment.TickCount64;
        // Only while an enabled page shows OpenCode quotas: otherwise no file is read and nothing is sent.
        if (!IsOpenCodeEnabled())
        {
            _openCode = null;
            return;
        }
        // A clock set back would otherwise hold the next check for as long as it moved; a clock set forward
        // keeps a pending Retry-After instead of asking at once.
        if (_openCodeNextAt - nowMs > OpenCodeMaxWaitMs) _openCodeNextAt = nowMs + OpenCodeMaxWaitMs;
        if (nowMs < _openCodeNextAt) return;

        var keys = await OpenCodeKeys(nowMs, ct);
        if (keys.Count == 0)
        {
            _openCode = UnsignedCard(OpenCodeNoKey);
            _openCodeNextAt = nowMs + OpenCodeKeyRecheckMs;
            return;
        }

        // A key that was turned away is skipped until its wait is over, and the next one is tried in the same pass:
        // a v2 CLI can hold both a console sign-in and an API key, and a key without the usage permission must not
        // hide the sign-in that works. Every refused key is remembered, so none is asked again inside its wait.
        ForgetExpiredRefusals(nowMs);
        var usable = keys.Where(k => !RefusedRecently(k, nowMs)).ToList();
        if (usable.Count == 0)
        {
            _openCode = UnsignedCard(LatestRefusal() ?? OpenCodeRefusedMessage);
            _openCodeNextAt = NextAfterRefusal(nowMs);
            return;
        }

        OpenCodeResult result = OpenCodeResult.Failed;
        TimeSpan? retryAfter = null;
        foreach (var key in usable)
        {
            var (outcome, wait, refusal) = await FetchOpenCode(key, nowMs, ct);
            if (outcome != OpenCodeResult.Refused)
            {
                (result, retryAfter) = (outcome, wait);
                break;
            }
            _openCodeRefused[Fingerprint(key)] = (nowMs, refusal);
            result = OpenCodeResult.Refused;
        }

        if (result == OpenCodeResult.Refused)
        {
            _openCode = UnsignedCard(LatestRefusal() ?? OpenCodeRefusedMessage);
            _openCodeNextAt = NextAfterRefusal(nowMs);
            return;
        }

        // Retry-After counts from the answer, not from when the request left.
        var answeredMs = nowMs + Math.Max(0, Environment.TickCount64 - started);
        long next;
        switch (result)
        {
            case OpenCodeResult.Ok:
                _openCodeFailures = _openCodeOffline = 0;
                // a plan-less account answers with no window at all: ask again rarely, not every 5 minutes
                next = nowMs + (_openCode is { Limits.Count: > 0 } ? OpenCodeHealthyMs : OpenCodeUnrecognizedMs);
                break;
            case OpenCodeResult.Offline when _openCodeOffline <= OpenCodeOfflineRetries:
                next = nowMs + OpenCodeOfflineRetryMs;
                break;
            case OpenCodeResult.Unrecognized:
                next = nowMs + OpenCodeUnrecognizedMs;
                break;
            case OpenCodeResult.Limited:
                // the wait the server asks for counts from its answer, not from when the request left
                next = answeredMs + (long)Math.Clamp((retryAfter ?? TimeSpan.FromMinutes(5)).TotalMilliseconds, 0, 3_600_000);
                _openCode = KeepOpenCode($"OpenCode Go is limiting quota checks; trying again at {DateTimeOffset.FromUnixTimeMilliseconds(next).ToLocalTime():HH:mm}");
                break;
            default:
                next = nowMs + OpenCodeBackoffMs(++_openCodeFailures);
                break;
        }
        _openCodeNextAt = next;
    }

    /// <summary>True while a key that was turned away is still inside its wait.</summary>
    private bool RefusedRecently(string key, long nowMs) =>
        _openCodeRefused.TryGetValue(Fingerprint(key), out var refusal)
        && nowMs - refusal.At is >= 0 and < OpenCodeRefusedRetryMs;

    /// <summary>Drops the refusals whose wait is over, so an agent running for days does not keep every key it saw.</summary>
    private void ForgetExpiredRefusals(long nowMs)
    {
        foreach (var key in _openCodeRefused.Where(r => nowMs - r.Value.At is < 0 or >= OpenCodeRefusedRetryMs).Select(r => r.Key).ToList())
            _openCodeRefused.Remove(key);
    }

    /// <summary>The message of the most recently refused sign-in, for the card.</summary>
    private string? LatestRefusal() =>
        _openCodeRefused.Count == 0 ? null : _openCodeRefused.MaxBy(r => r.Value.At).Value.Message;

    /// <summary>
    /// When the first resting key may be asked again, capped so a sign-in added meanwhile is noticed within five minutes.
    /// Nothing is read or sent before this: no file, no database and no request.
    /// </summary>
    private long NextAfterRefusal(long nowMs) =>
        Math.Min(nowMs + OpenCodeRefusedRecheckMs,
            _openCodeRefused.Count == 0
                ? nowMs + OpenCodeRefusedRecheckMs
                : _openCodeRefused.Values.Min(r => r.At + OpenCodeRefusedRetryMs));

    /// <summary>
    /// Every key this computer offers: the environment, <c>opencode.json</c> and <c>auth.json</c>, then the credential
    /// database the current CLI keeps its sign-ins in. A file the CLI is rewriting counts as nothing this pass.
    /// </summary>
    private async Task<IReadOnlyList<string>> OpenCodeKeys(long nowMs, CancellationToken ct)
    {
        var (configJson, authJson) = (await ReadTextOrNull(OpenCodeConfigPath, ct), await ReadTextOrNull(OpenCodeAuthPath, ct));
        return OpenCodeQuota.Candidates(ReadOpenCodeEnvKey(), configJson, authJson, OpenCodeQuota.DbKeys(OpenCodeDbPath, nowMs));
    }

    private static async Task<string?> ReadTextOrNull(string path, CancellationToken ct)
    {
        try
        {
            return File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<(OpenCodeResult Result, TimeSpan? RetryAfter, string? Refusal)> FetchOpenCode(string key, long nowMs, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, OpenCodeQuota.UsageUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Headers.Accept.ParseAdd("application/json");
            using var res = await Http.SendAsync(req, ct);
            _openCodeOffline = 0;
            if (res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                return (OpenCodeResult.Limited, RetryAfter(res.Headers.RetryAfter) ?? TimeSpan.FromMinutes(5), null);
            // 401 is a token that is not accepted; 403 is a key without the usage permission. Both fall through to
            // the next sign-in this computer has, and the card says which one it was.
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return (OpenCodeResult.Refused, null,
                    res.StatusCode == HttpStatusCode.Forbidden ? OpenCodeNoRole : OpenCodeRefusedMessage);
            if (!res.IsSuccessStatusCode)
            {
                log.LogDebug("opencode quota: HTTP {Status}", (int)res.StatusCode);
                _openCode = KeepOpenCode($"Could not fetch quota (HTTP {(int)res.StatusCode})");
                return (OpenCodeResult.Failed, null, null);
            }
            var body = await res.Content.ReadAsStringAsync(ct);
            var reading = OpenCodeQuota.Parse(body, nowMs);
            if (reading is null)
            {
                log.LogDebug("opencode quota: unrecognized reply ({Length} bytes)", body.Length);
                _openCode = KeepOpenCode("OpenCode Go sent a quota reply this version doesn't recognize");
                return (OpenCodeResult.Unrecognized, null, null);
            }
            _openCode = new QuotaProvider("opencode", OpenCodeName, "", reading.Value.Limits, null, nowMs, reading.Value.Error);
            return (OpenCodeResult.Ok, null, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            log.LogDebug("opencode quota: {Msg}", ex.Message);
            if (++_openCodeOffline > OpenCodeOfflineRetries || _openCode is not { Limits.Count: > 0 })
                _openCode = KeepOpenCode("Could not reach OpenCode Go: " + ex.Message);
            return (OpenCodeResult.Offline, null, null);
        }
        catch (Exception ex)
        {
            log.LogDebug("opencode quota: {Msg}", ex.Message);
            _openCode = KeepOpenCode("Could not fetch quota: " + ex.Message);
            return (OpenCodeResult.Failed, null, null);
        }
    }

    private static long OpenCodeBackoffMs(int failures) =>
        (long)TimeSpan.FromMinutes(Math.Min(15, Math.Pow(2, Math.Clamp(failures, 1, 10) - 1))).TotalMilliseconds;

    /// <summary>
    /// A card without numbers: the reading was made with a sign-in that is gone or refused, so its percentages no longer
    /// describe the account. Only a transient failure (a network, an unreadable reply) keeps the last good numbers.
    /// </summary>
    private static QuotaProvider UnsignedCard(string error) =>
        new("opencode", OpenCodeName, "", [], null, null, error);

    private QuotaProvider KeepOpenCode(string error) =>
        _openCode is { Limits.Count: > 0 } prev ? prev with { Error = error } : UnsignedCard(error);
}
