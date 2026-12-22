using Newtonsoft.Json.Linq;
using Omnipotent.Services.Omniscience.Profiling;

namespace Omnipotent.Tests.AuditFixes.P085Omniscience;

/// <summary>The profiler's sample: text read for the picks alone (I0731), and all of it reaching the prompt (I0732).</summary>
public sealed class ProfileSampleTests : OmniscienceDbTest
{
    private static long DaysAgo(double days) => DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds();

    private List<string> Sample(int limit)
    {
        using var conn = Db.Open();
        return PersonalityProfiler.SampleMessages(conn, new List<string> { "i1", "i2" }, limit);
    }

    [Fact]
    public void TheSample_IsRecentHeavy_OldestFirst_AndSkipsUnusableMessages()
    {
        Person("p", "i1");
        Person("q", "i2");
        Person("r", "other");
        for (int i = 0; i < 60; i++)
        {
            string author = i % 2 == 0 ? "i1" : "i2";
            Message($"old{i}", author, DaysAgo(500 + i), $"old message {i:000}");
            Message($"mid{i}", author, DaysAgo(100 + i), $"mid message {i:000}");
            Message($"new{i}", author, DaysAgo(1 + i), $"new message {i:000}");
            Message($"short{i}", author, DaysAgo(1.5 + i), "lol");
            Message($"null{i}", author, DaysAgo(1.7 + i), null);
            Message($"other{i}", "other", DaysAgo(1 + i), $"someone else {i:000}");
        }

        var sample = Sample(40);
        Assert.Equal(40, sample.Count);
        Assert.Equal(40, sample.Distinct().Count());
        Assert.InRange(sample.Count(s => s.StartsWith("new")), 20, 24);
        Assert.InRange(sample.Count(s => s.StartsWith("mid")), 10, 14);
        Assert.DoesNotContain(sample, s => s == "lol" || s.StartsWith("someone else"));
        Assert.Equal(sample.OrderBy(s => s[0] == 'o' ? 0 : s[0] == 'm' ? 1 : 2).ThenByDescending(s => s), sample);
    }

    [Fact]
    public void FewUsableMessages_AreAllTaken()
    {
        Person("p", "i1");
        for (int i = 0; i < 300; i++) Message($"m{i}", "i1", DaysAgo(i), i % 30 == 7 ? $"worth reading {i}" : "ok");
        Assert.Equal(10, Sample(50).Count);
        Assert.Empty(PersonalityProfiler.SampleMessages(Db.Open(), new List<string> { "nobody" }, 50));
    }

    [Fact]
    public void TheLargestSample_ReachesThePromptWhole()
    {
        var messages = Enumerable.Range(1, ProfilePromptBuilder.MaxSampleMessages).Select(i => $"message number {i}.").ToList();
        string dossier = ProfilePromptBuilder.Build("X", "", new JObject(), messages, new List<string>());
        string biographical = ProfilePromptBuilder.BuildBiographical("X", "", new JObject(), messages);
        Assert.Contains(messages[^1], dossier);
        Assert.Contains(messages[^1], biographical);
    }
}
