using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PhoneBox.Agent;
using Xunit;

/// <summary>OpenCode Go's three windows from fixture JSON. These tests never read ~/.local/share/opencode or call the network.</summary>
public sealed class OpenCodeGoQuotaTests : IDisposable
{
    private const string Key = "sk-fixture-workspace-key";
    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-opencode-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static readonly long Now = DateTimeOffset.Parse("2026-10-14T10:00:00Z").ToUnixTimeMilliseconds();

    private static string Reply(string rolling = """{"status":"ok","percent":27,"resetsAt":"2026-10-14T11:47:10.000Z"}""",
        string weekly = """{"status":"ok","percent":17,"resetsAt":"2026-10-19T00:00:00.000Z"}""",
        string monthly = """{"status":"ok","percent":61,"resetsAt":"2026-11-01T00:00:00.000Z"}""") =>
        "{\"usage\":{\"rolling\":" + rolling + ",\"weekly\":" + weekly + ",\"monthly\":" + monthly + "}}";

    private (QuotaMonitor Agent, Script Http, ListLog Log) Agent(string? envKey = Key)
    {
        var http = new Script();
        var log = new ListLog();
        var agent = new QuotaMonitor(log)
        {
            HttpHandler = http,
            ReadOpenCodeEnvKey = () => envKey,
            OpenCodeConfigPath = Path.Combine(_root, "opencode.json"),
            OpenCodeAuthPath = Path.Combine(_root, "auth.json"),
            OpenCodeDbPath = Path.Combine(_root, "opencode.db"),
        };
        return (agent, http, log);
    }

    /// <summary>A credential table shaped like the CLI's, with only the columns the reader asks for.</summary>
    private string WriteDb(params (string Integration, string Value, int Active)[] rows)
    {
        var path = Path.Combine(_root, "opencode.db");
        using var connection = new SqliteConnection("Data Source=" + path);
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                create table if not exists credential (id text primary key, integration_id text, label text not null,
                  value text not null, connector_id text, method_id text, active integer,
                  time_created integer not null, time_updated integer not null);
                delete from credential;
                """;
            create.ExecuteNonQuery();
        }
        var clock = 1;
        foreach (var (integration, value, active) in rows)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "insert into credential values ($id,$integration,'Default',$value,null,null,$active,$at,$at)";
            insert.Parameters.AddWithValue("$id", "cred" + clock);
            insert.Parameters.AddWithValue("$integration", integration);
            insert.Parameters.AddWithValue("$value", value);
            insert.Parameters.AddWithValue("$active", active);
            insert.Parameters.AddWithValue("$at", clock++);
            insert.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        return path;
    }

    [Fact]
    public void ThreeWindowsBecomeThreeLimits()
    {
        var reading = OpenCodeQuota.Parse(Reply(), Now);
        Assert.NotNull(reading);
        Assert.Null(reading.Value.Error);
        Assert.Equal(["5-hour", "Weekly", "Monthly"], reading.Value.Limits.Select(l => l.Label));
        Assert.Equal([27d, 17d, 61d], reading.Value.Limits.Select(l => l.Percent));
        Assert.Equal([5 * 3_600L, 7 * 86_400L, 30 * 86_400L], reading.Value.Limits.Select(l => l.WindowSec!.Value));
        Assert.Equal(DateTimeOffset.Parse("2026-10-14T11:47:10Z").ToUnixTimeMilliseconds(), reading.Value.Limits[0].ResetsAt);
        Assert.All(reading.Value.Limits, l => Assert.Equal("normal", l.Severity));
    }

    [Fact]
    public void APercentIsNotScaledTwiceAndStaysInRange()
    {
        // the endpoint publishes 0–100: 1 is one percent, not a full bar
        var one = OpenCodeQuota.Parse(Reply(rolling: """{"status":"ok","percent":1}"""), Now);
        Assert.Equal(1d, one!.Value.Limits[0].Percent);

        var over = OpenCodeQuota.Parse(Reply(rolling: """{"percent":140}""", weekly: """{"percent":-5}"""), Now);
        Assert.Equal(100d, over!.Value.Limits[0].Percent);
        Assert.Equal(0d, over.Value.Limits[1].Percent);
    }

    [Fact]
    public void AWarningAndACriticalSeverityFollowThePercent()
    {
        var reading = OpenCodeQuota.Parse(Reply(rolling: """{"percent":82}""", weekly: """{"percent":97}"""), Now);
        Assert.Equal("warning", reading!.Value.Limits[0].Severity);
        Assert.Equal("critical", reading.Value.Limits[1].Severity);
    }

    [Fact]
    public void ARateLimitedWindowKeepsItsPercentAndSaysSo()
    {
        var reading = OpenCodeQuota.Parse(Reply(rolling: """{"status":"rate-limited","percent":100,"resetsAt":"2026-10-14T11:47:10.000Z"}"""), Now);
        Assert.Equal(100d, reading!.Value.Limits[0].Percent);
        Assert.Equal("critical", reading.Value.Limits[0].Severity);
        Assert.Contains("limiting usage: 5-hour", reading.Value.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingWindowIsLeftOutInsteadOfShownAsZero()
    {
        var reading = OpenCodeQuota.Parse("""{"usage":{"rolling":{"percent":27}}}""", Now);
        Assert.Equal("5-hour", Assert.Single(reading!.Value.Limits).Label);
    }

    [Fact]
    public void AReplyWithoutAUsageObjectIsUnrecognized()
    {
        Assert.Null(OpenCodeQuota.Parse("""{"error":"unauthorized"}""", Now));
        Assert.Null(OpenCodeQuota.Parse("{}", Now));
        Assert.Null(OpenCodeQuota.Parse("""{"usage":{}}""", Now));
        Assert.Null(OpenCodeQuota.Parse("not json", Now));
    }

    /// <summary>The first key a pass would try, which is the one the CLI itself resolves first.</summary>
    private static string? Pick(string? env, string? config = null, string? auth = null) =>
        OpenCodeQuota.Candidates(env, config, auth, []).FirstOrDefault();

    [Fact]
    public void TheKeyIsFoundWhereTheCliPutsIt()
    {
        // the environment wins, as it does for the CLI
        Assert.Equal("sk-env", Pick(" sk-env ", """{"provider":{"opencode-go":{"options":{"apiKey":"sk-config"}}}}""", null));

        var config = """{"provider":{"opencode-go":{"options":{"apiKey":"sk-config"}}}}""";
        Assert.Equal("sk-config", Pick(null, config, """{"opencode-go":{"type":"api","key":"sk-auth"}}"""));

        // the providers array and a bare apiKey are read too
        Assert.Equal("sk-array", Pick(null, """{"providers":[{"id":"opencode-go","apiKey":"sk-array"}]}""", null));
        Assert.Equal("sk-flat", Pick(null, """{"provider":{"opencode-go":{"apiKey":"sk-flat"}}}""", null));

        // the legacy auth.json: an API key, or an OAuth entry's access token
        Assert.Equal("sk-auth", Pick(null, null, """{"opencode-go":{"type":"api","key":"sk-auth"}}"""));
        Assert.Equal("oauth-access", Pick(null, null, """{"opencode-go":{"type":"oauth","access":"oauth-access"}}"""));
    }

    [Fact]
    public void AnotherProvidersKeyAndACookieAreNotThisKey()
    {
        Assert.Null(Pick(null, """{"provider":{"opencode":{"options":{"apiKey":"sk-zen"}}}}""", null));
        Assert.Null(Pick(null, null, """{"opencode":{"key":"sk-zen"}}"""));
        Assert.Null(Pick("Cookie: session=abc", null, null));
        Assert.Null(Pick("", "{}", "{}"));
    }

    [Fact]
    public async Task NoKeyLeavesACardThatSaysSoAndAsksNothing()
    {
        var (agent, http, _) = Agent(envKey: null);
        await agent.OpenCodeTickAsync(Now, default);
        Assert.Empty(http.Urls);
        var card = Assert.Single(agent.Snapshot(Now), p => p.Id == "opencode");
        Assert.Equal("Not signed in to OpenCode Go", card.Error);
        Assert.Empty(card.Limits);
    }

    [Fact]
    public async Task AGoodReplyBecomesTheCard()
    {
        var (agent, http, _) = Agent();
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply(), Encoding.UTF8, "application/json") };
        await agent.OpenCodeTickAsync(Now, default);

        Assert.Equal(OpenCodeQuota.UsageUrl, Assert.Single(http.Urls));
        Assert.Equal("Bearer " + Key, Assert.Single(http.Tokens));
        var card = Assert.Single(agent.Snapshot(Now), p => p.Id == "opencode");
        Assert.Equal("OpenCode Go", card.Name);
        Assert.Null(card.Error);
        Assert.Equal(3, card.Limits.Count);
        Assert.Equal(Now, card.UpdatedAt);
    }

    [Fact]
    public async Task ARefusedKeyIsNotSentAgainAtOnce()
    {
        var (agent, http, _) = Agent();
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        await agent.OpenCodeTickAsync(Now, default);
        Assert.Single(http.Urls);
        await agent.OpenCodeTickAsync(Now + 60_000, default);
        Assert.Single(http.Urls);
        Assert.Contains("did not accept the key", Assert.Single(agent.Snapshot(Now), p => p.Id == "opencode").Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARetryAfterHoldsTheNextCheck()
    {
        var (agent, http, _) = Agent();
        http.Reply = _ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            res.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(30));
            return res;
        };
        await agent.OpenCodeTickAsync(Now, default);
        Assert.Single(http.Urls);
        await agent.OpenCodeTickAsync(Now + 300_000, default); // the healthy interval would already have asked again
        Assert.Single(http.Urls);
        Assert.Contains("limiting quota checks", Assert.Single(agent.Snapshot(Now), p => p.Id == "opencode").Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnrecognizedReplyKeepsTheLastReading()
    {
        var (agent, http, log) = Agent();
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply(), Encoding.UTF8, "application/json") };
        await agent.OpenCodeTickAsync(Now, default);

        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"changed":true}""", Encoding.UTF8, "application/json") };
        await agent.OpenCodeTickAsync(Now + QuotaMonitor.OpenCodeHealthyMs, default);

        var card = Assert.Single(agent.Snapshot(Now + QuotaMonitor.OpenCodeHealthyMs), p => p.Id == "opencode");
        Assert.Equal(3, card.Limits.Count); // the numbers stay, with the note
        Assert.Contains("doesn't recognize", card.Error, StringComparison.Ordinal);
        Assert.Contains(log.Lines, l => l.Contains("unrecognized reply", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheFilesAreReadOnlyWhenTheEnvironmentHasNoKey()
    {
        var (agent, http, _) = Agent(envKey: null);
        File.WriteAllText(agent.OpenCodeConfigPath, """{"provider":{"opencode-go":{"options":{"apiKey":"sk-from-config"}}}}""");
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply(), Encoding.UTF8, "application/json") };
        await agent.OpenCodeTickAsync(Now, default);
        Assert.Equal("Bearer sk-from-config", Assert.Single(http.Tokens));
    }

    [Fact]
    public void APlanLessReplyIsACardNotAnError()
    {
        var reading = OpenCodeQuota.Parse("""{"usage":null}""", Now);
        Assert.NotNull(reading);
        Assert.Empty(reading!.Value.Limits);
        Assert.Equal(OpenCodeQuota.NoPlan, reading.Value.Error);
    }

    [Fact]
    public void TheCliCredentialDatabaseOffersBothWaysToSignIn()
    {
        // the v2 CLI keeps both a console sign-in and an API key in this table
        Assert.Equal(["oauth-from-db"], OpenCodeQuota.DbKeys(WriteDb(("opencode", """{"type":"oauth","access":"oauth-from-db","expires":0}""", 1)), Now));
        Assert.Equal(["api-from-db"], OpenCodeQuota.DbKeys(WriteDb(("opencode", """{"type":"api","key":"api-from-db"}""", 1)), Now));
    }

    [Fact]
    public void AnExpiredOrForeignOrInactiveCredentialIsNotOffered()
    {
        Assert.Empty(OpenCodeQuota.DbKeys(WriteDb(("opencode", """{"type":"oauth","access":"stale","expires":1000}""", 1)), Now));
        Assert.Empty(OpenCodeQuota.DbKeys(WriteDb(("github-copilot", """{"type":"oauth","access":"gho_other"}""", 1)), Now));
        Assert.Empty(OpenCodeQuota.DbKeys(WriteDb(("opencode", """{"type":"oauth","access":"off"}""", 0)), Now));
        Assert.Empty(OpenCodeQuota.DbKeys(Path.Combine(_root, "absent.db"), Now));
    }

    [Fact]
    public void EverySourceIsOfferedOnceInTheOrderTheyAreTried()
    {
        var keys = OpenCodeQuota.Candidates("sk-env", """{"provider":{"opencode-go":{"options":{"apiKey":"sk-config"}}}}""",
            """{"opencode-go":{"type":"api","key":"sk-auth"}}""", ["sk-db", "sk-config"]);
        Assert.Equal(["sk-env", "sk-config", "sk-auth", "sk-db"], keys);
        Assert.Empty(OpenCodeQuota.Candidates(null, null, null, []));
    }

    [Fact]
    public async Task AKeyWithoutTheUsagePermissionFallsThroughToTheConsoleSignIn()
    {
        // the API key was created without the usage permission, and the console sign-in is right next to it
        var (agent, http, _) = Agent(envKey: "sk-no-role");
        WriteDb(("opencode", """{"type":"oauth","access":"oauth-from-db","expires":0}""", 1));
        http.Reply = request => request.Headers.Authorization?.Parameter == "sk-no-role"
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply(), Encoding.UTF8, "application/json") };

        await agent.OpenCodeTickAsync(Now, default);
        Assert.Equal(["Bearer sk-no-role", "Bearer oauth-from-db"], http.Tokens);
        var card = Assert.Single(agent.Snapshot(Now), p => p.Id == "opencode");
        Assert.Equal(3, card.Limits.Count);
        Assert.Null(card.Error);

        // the key that was turned away is skipped until its wait is over: the next pass costs one request
        await agent.OpenCodeTickAsync(Now + QuotaMonitor.OpenCodeHealthyMs, default);
        Assert.Equal(["Bearer sk-no-role", "Bearer oauth-from-db", "Bearer oauth-from-db"], http.Tokens);
    }

    [Fact]
    public async Task EveryRefusedKeyRestsForFifteenMinutes()
    {
        // both sign-ins are turned away: neither may be asked again inside the wait, and the pass reads nothing
        var (agent, http, _) = Agent(envKey: "sk-env");
        File.WriteAllText(agent.OpenCodeConfigPath, """{"provider":{"opencode-go":{"options":{"apiKey":"sk-config"}}}}""");
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);

        await agent.OpenCodeTickAsync(Now, default);
        Assert.Equal(["Bearer sk-env", "Bearer sk-config"], http.Tokens);

        await agent.OpenCodeTickAsync(Now + 60_000, default);
        await agent.OpenCodeTickAsync(Now + 14 * 60_000, default);
        Assert.Equal(2, http.Tokens.Count);

        // the wait is over: both are tried again in the same pass
        await agent.OpenCodeTickAsync(Now + 15 * 60_000, default);
        Assert.Equal(4, http.Tokens.Count);
    }

    [Fact]
    public async Task AForbiddenKeySaysItMayLackTheUsagePermission()
    {
        var (agent, http, _) = Agent();
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.Forbidden);
        await agent.OpenCodeTickAsync(Now, default);
        Assert.Contains("usage permission", Assert.Single(agent.Snapshot(Now), p => p.Id == "opencode").Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheNumbersLeaveWithTheSignIn()
    {
        var (agent, http, _) = Agent();
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply(), Encoding.UTF8, "application/json") };
        await agent.OpenCodeTickAsync(Now, default);
        Assert.Equal(3, Assert.Single(agent.Snapshot(Now), p => p.Id == "opencode").Limits.Count);

        // the CLI signs out: no key anywhere, so the last percentages are not what the account looks like any more
        var (signedOut, _, _) = Agent(envKey: null);
        await signedOut.OpenCodeTickAsync(Now, default);
        var gone = Assert.Single(signedOut.Snapshot(Now), p => p.Id == "opencode");
        Assert.Empty(gone.Limits);
        Assert.Equal("Not signed in to OpenCode Go", gone.Error);
    }

    [Fact]
    public async Task ARefusedKeyClearsTheNumbersItCameWith()
    {
        var (agent, http, _) = Agent();
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply(), Encoding.UTF8, "application/json") };
        await agent.OpenCodeTickAsync(Now, default);

        // the key is rotated or revoked: the card keeps the message, not the old bars
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        await agent.OpenCodeTickAsync(Now + QuotaMonitor.OpenCodeHealthyMs, default);
        var card = Assert.Single(agent.Snapshot(Now + QuotaMonitor.OpenCodeHealthyMs), p => p.Id == "opencode");
        Assert.Empty(card.Limits);
        Assert.Contains("did not accept the key", card.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDatabaseIsUsedWhenTheEnvironmentAndTheFilesHaveNoKey()
    {
        var (agent, http, _) = Agent(envKey: null);
        WriteDb(("opencode", """{"type":"oauth","access":"oauth-from-db","expires":0}""", 1));
        http.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply(), Encoding.UTF8, "application/json") };
        await agent.OpenCodeTickAsync(Now, default);
        Assert.Equal("Bearer oauth-from-db", Assert.Single(http.Tokens));
        Assert.Equal(3, Assert.Single(agent.Snapshot(Now), p => p.Id == "opencode").Limits.Count);
    }

    private sealed class Script : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        public List<string> Tokens { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Reply { get; set; } = static _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            Tokens.Add("Bearer " + (request.Headers.Authorization?.Parameter ?? ""));
            return Task.FromResult(Reply(request));
        }
    }

    private sealed class ListLog : ILogger<QuotaMonitor>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
