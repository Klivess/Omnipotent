using System.Collections.Specialized;
using System.Net;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAPI;

namespace Omnipotent.Tests.KliveAPI;

/// <summary>Routes registered before their service's data is loaded (Stratum, KliveCloud) must not run a handler until it is.</summary>
public sealed class RouteStartupGateTests
{
    private readonly List<(JObject Body, NameValueCollection Headers, HttpStatusCode Code)> refused = new();
    private readonly RouteStartupGate gate;
    private int handled;

    public RouteStartupGateTests()
    {
        gate = new RouteStartupGate("Test")
        {
            RefuseForTests = (body, headers, code) => { refused.Add((JObject.Parse(body), headers, code)); return Task.CompletedTask; },
        };
    }

    private Task Request() => gate.Guard(_ => { handled++; return Task.CompletedTask; })(default);

    [Fact]
    public async Task WhileLoading_TheHandlerDoesNotRun_AndTheCallerIsToldToRetry()
    {
        await Request();

        Assert.Equal(0, handled);
        var (body, headers, code) = Assert.Single(refused);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, code);
        Assert.Equal("Starting", (string?)body["error"]); // what the website's GETs retry on
        Assert.Equal("1", headers["Retry-After"]);
        Assert.Equal("no-store", headers["Cache-Control"]);
    }

    [Fact]
    public async Task ARouteRegisteredWhileLoading_WorksOnceReady_AndClosesAgainForARestart()
    {
        var route = gate.Guard(_ => { handled++; return Task.CompletedTask; });
        gate.Ready(gate.Begin());
        await route(default);
        Assert.Equal(1, handled);
        Assert.Empty(refused);

        gate.Begin();
        await route(default);
        Assert.Equal(1, handled);
        Assert.Single(refused);
    }

    [Fact]
    public async Task AFailedLoad_NeverRunsTheHandler_AndIsNotCalledStarting()
    {
        gate.Fail(gate.Begin());
        await Request();

        Assert.Equal(0, handled);
        var (body, headers, code) = Assert.Single(refused);
        Assert.Equal(HttpStatusCode.InternalServerError, code);
        Assert.Equal("StartFailed", (string?)body["error"]);
        Assert.Null(headers["Retry-After"]);
    }

    [Fact]
    public async Task AStartThatAnotherHasOvertaken_NeitherOpensTheGateNorFailsIt()
    {
        int first = gate.Begin(), second = gate.Begin();
        gate.Ready(first);
        await Request();
        gate.Fail(first);
        await Request();
        Assert.All(refused, r => Assert.Equal("Starting", (string?)r.Body["error"]));
        Assert.Equal(0, handled);

        gate.Ready(second);
        gate.Fail(first);
        await Request();
        Assert.Equal(1, handled);
    }
}
