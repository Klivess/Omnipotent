using Omnipotent.Services.KliveAgent.V2;
using Omnipotent.Services.ServiceTools;

namespace Omnipotent.Tests.KliveAgentV2;

/// <summary>
/// Typed service operations under v2 (29 Nov 2026): the Alpha Lab briefs name v1 tools ("omnitrader_research
/// op=paper_get"), and v2 reaches the same operations through service_op and the catalog, under Klives's policy
/// instead of the old always-ask gate.
/// </summary>
public sealed class KliveAgentV2OpsTests
{
    [Theory]
    [InlineData("omnitrader_research", "paper_get")]
    [InlineData("omnitrader_research", "idea_add")]
    [InlineData("omnitrader_research", "ideas")]
    [InlineData("omnitrader_research", "paper_verdict")]
    [InlineData("omnitrader_research", "alpha_submit")]
    [InlineData("omnitrader_studio", "create")]
    [InlineData("omnitrader_studio", "reference")]
    [InlineData("omnitrader_studio", "validate")]
    [InlineData("omnitrader_studio", "update")]
    [InlineData("omnitrader_studio", "template_get")]
    [InlineData("omnitrader_lab", "quick_backtest")]
    public void EveryOperationTheAlphaLabBriefsName_Exists(string tool, string op)
    {
        Assert.True(OmniToolRegistry.Shared.IsServiceTool(tool), $"{tool} is not a service tool");
        Assert.NotNull(OmniToolRegistry.Shared.FindOnTool(tool, op));
    }

    [Fact]
    public void TheCatalog_FindsAndDescribesTypedOperations_TheWayABriefWritesThem()
    {
        var catalog = new OmniCatalog(Array.Empty<RouteEntry>(), Array.Empty<ServiceEntry>(), Array.Empty<System.Reflection.Assembly>(),
            OmniToolRegistry.Shared.Operations);

        var hits = catalog.Find("paper verdict", "op");
        Assert.Contains(hits, h => h.Id == "op:omnitrader_research.paper_verdict");

        Assert.NotNull(catalog.Operation("omnitrader_research op=paper_get"));
        Assert.NotNull(catalog.Operation("op:omnitrader_research.paper_get"));
        string described = catalog.Describe("op:omnitrader_research.paper_get");
        Assert.Contains("Call it: service_op service:\"omnitrader_research\" op:\"paper_get\"", described);
        Assert.Contains("Arguments (JSON schema)", described);
    }

    [Theory]
    [InlineData(false, false, "anything", "Allow")]
    [InlineData(true, false, "Read the papers and record their ideas", "Allow")]
    [InlineData(true, true, "Read the papers and record their ideas", "Hold")]
    [InlineData(true, true, "delete the rejected strategies", "Allow")]
    public void AnOperation_IsHeldOnlyWhenItCantBeUndone_AndTheRequestDidntAskForIt(bool mutating, bool destructive, string goal, string expected)
    {
        var decision = ActionPolicy.ForOperation("omnitrader_studio", destructive ? "delete" : "update", mutating, destructive, ActionWords.Typed(goal));
        Assert.Equal(expected, decision.Verdict.ToString());
    }

    [Fact]
    public void AnOperationThatSendsAMessage_IsHeld_UnlessTheRequestAskedToMessage()
    {
        Assert.Equal(PolicyVerdict.Hold, ActionPolicy.ForOperation("klivemail", "send_email", mutating: true, destructive: false, ActionKinds.None).Verdict);
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForOperation("klivemail", "send_email", mutating: true, destructive: false, ActionKinds.Message).Verdict);
    }
}
