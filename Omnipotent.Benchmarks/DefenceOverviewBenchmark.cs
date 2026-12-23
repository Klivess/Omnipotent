using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniDefence;

namespace Omnipotent.Benchmarks;

/// <summary>One 15-second refresh of the OmniDefence overview: 200 requests arrive, then the body is rebuilt.
/// The insert is timed with the rebuild, and costs the same whichever way the rebuild counts.</summary>
public sealed class DefenceOverviewBenchmark : IBenchmark
{
    private const int Rows = 1_000_000, NewRows = 200;
    private const long Now = 1_794_001_234;
    private OmniDefenceStore store = null!;
    private IpThreatTracker tracker = null!;
    private string body = "";

    public string Name => "data/omnidefence/overview-rebuild";
    public string DataSize => $"{Rows:N0} requests over seven days, 2,000 auth events, {NewRows} new requests before each rebuild";
    public int WarmIterations => 15;

    public async Task SetupAsync(string workDirectory)
    {
        store = new OmniDefenceStore(Path.Combine(workDirectory, "omnidefence.db"));
        await store.InitializeAsync();
        await store.WithLockAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {Rows - 1})
                INSERT INTO requests (utc_ts, ip, method, route, status_code, duration_ms, profile_id, matched_route, body_length, user_agent, deny_reason, request_origin, headers_json)
                SELECT {Now - 7 * 86400} + i * {7 * 86400L} / {Rows}, '198.51.' || (i * 7919 % 2000 / 250) || '.' || (i % 250), 'GET', '/service/route-' || (i * 7919 % 400),
                       CASE WHEN i % 9 = 0 THEN 404 ELSE 200 END, 1.5, CASE WHEN i % 3 = 0 THEN 'p' || (i % 5) END, 1, 0, printf('%.110c', 'u'),
                       CASE WHEN i % 50 = 0 THEN 'IPBlocked' END, CASE WHEN i % 2 = 0 THEN 'WebsiteProfile' ELSE 'DirectApi' END, printf('%.300c', 'h') FROM n;
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 1999)
                INSERT INTO auth_events (utc_ts, ip, type) SELECT {Now - 30 * 86400} + i * 1296, '198.51.100.1', CASE WHEN i % 2 = 0 THEN 'UnauthRoute' ELSE 'LoginSuccess' END FROM n;
                """;
            cmd.CommandTimeout = 0;
            await cmd.ExecuteNonQueryAsync();
        });
        tracker = new IpThreatTracker(store);
        await tracker.LoadAsync();
    }

    private static readonly System.Reflection.MethodInfo Build = typeof(OmniDefenceRoutes)
        .GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
        .Single(m => m.Name == "BuildOverviewJsonAsync" && m.GetParameters()[0].ParameterType == typeof(OmniDefenceStore));

    public async Task RunAsync(int iteration)
    {
        long now = Now + iteration * 15L;
        var rows = new List<RequestRow>(NewRows);
        for (int i = 0; i < NewRows; i++)
            rows.Add(new RequestRow { UtcTimestamp = now - i % 15, Ip = "198.51.100.1", Method = "GET", Route = "/service/route-" + i % 40, StatusCode = i % 9 == 0 ? 404 : 200, MatchedRoute = true, RequestOrigin = "DirectApi" });
        await store.InsertRequestsAsync(rows);
        // By reflection, so that this runs on a build from before the running counts as well.
        object?[] args = [store, tracker, (Action<string>)(_ => { }), 0L, (Func<int>)(() => 0), (long?)now, true];
        body = await (Task<string>)Build.Invoke(null, args[..Build.GetParameters().Length])!;
    }

    public Task<string> OutputDigestAsync()
    {
        var shown = JObject.Parse(body);
        shown.Remove("asOfUtc");
        shown.Remove("health"); // the build's own timings
        return Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(shown.ToString(Formatting.None))));
    }

    public async Task CleanupAsync()
    {
        await store.ShutdownAsync();
        store.Connection.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}
