using Omnipotent.Services.Omniscience.Deduction;

namespace Omnipotent.Tests.AuditFixes.P084Omniscience;

public sealed class AliasFactTests : OmniscienceFixture
{
    private int message;

    public AliasFactTests()
    {
        foreach (var p in new[] { "klives", "a", "b", "c", "d" }) Person(p);
    }

    private void Use(string speaker, string target, string name, string type = "vocative", string? evidence = null, long at = 1_000) => Exec(
        @"INSERT INTO name_usages(speaker_identity_id, name_used, usage_type, target_identity_id, evidence_message_id, occurred_at, extracted_at)
          VALUES('id-'||$s,$n,$ty,'id-'||$t,$e,$at,0)",
        ("$s", speaker), ("$n", name), ("$ty", type), ("$t", target), ("$e", evidence ?? "m" + ++message), ("$at", at));

    private List<AliasResolver.AliasConclusion> Conclude() => new AliasResolver(null!, Db).ComputeAliasConclusions();

    private int Write()
    {
        var conclusions = Conclude();
        using var conn = Db.Open();
        using var tx = conn.BeginTransaction();
        int changed = AliasResolver.WriteNameFacts(conn, tx, conclusions);
        tx.Commit();
        return changed;
    }

    private void LegacyFact(string id, string person, string text, double confidence, string status = "active", string? derivation = null) => Exec(
        @"INSERT INTO person_facts(fact_id, person_id, category, fact_text, confidence, status, first_evidence_at, last_evidence_at,
              evidence_message_ids_json, derived_from_json, extracted_by, created_at, updated_at)
          VALUES($i,$p,'name',$t,$c,$s,1000,1000,'[]',$d,'alias',$i,0)",
        ("$i", id), ("$p", person), ("$t", text), ("$c", confidence), ("$s", status), ("$d", (object?)derivation ?? DBNull.Value));

    [Fact]
    public void OneFactPerName_WhateverTheCounts_AndNoConfidenceFromRepeatedRuns()
    {
        Use("a", "d", "jim");
        Use("a", "d", "jim");
        for (int run = 0; run < 10; run++) Write();
        Assert.Equal(0, Write()); // nothing new: nothing written
        Assert.Equal(1, Number("SELECT COUNT(*) FROM person_facts"));
        Assert.Equal(0.45, Convert.ToDouble(Scalar("SELECT confidence FROM person_facts")), 6);

        Use("a", "d", "jim");
        Write();
        Assert.Equal(1, Number("SELECT COUNT(*) FROM person_facts"));

        // New evidence raises it, and the same fact becomes the real name.
        Use("b", "d", "jim");
        Use("c", "d", "jim");
        Write();
        Assert.Equal(1, Number("SELECT COUNT(*) FROM person_facts"));
        Assert.Equal(0.85, Convert.ToDouble(Scalar("SELECT confidence FROM person_facts")), 6);
        Assert.StartsWith("Called 'jim'", (string)Scalar("SELECT fact_text FROM person_facts")!);
    }

    [Fact]
    public void CopiesLeftByEarlierVersions_AreFoldedIntoOne()
    {
        LegacyFact("1", "d", "Goes by 'jim' (5 uses)", 0.98);
        LegacyFact("2", "d", "Goes by 'jim' (6 uses)", 0.98);
        LegacyFact("3", "d", "Called 'jim' by 2 different people (7× — likely real name)", 0.72);
        LegacyFact("4", "d", "Goes by 'mate' (9 uses)", 0.9);
        LegacyFact("5", "d", "Goes by 'o'brien' (2 uses)", 0.5);
        Use("a", "d", "jim");
        Use("a", "d", "jim");
        Use("a", "d", "mate");
        Use("a", "d", "mate");
        Write();

        // Fact 5 has no usages behind it any more.
        Assert.Equal(new[] { "1" }, Column("SELECT fact_id FROM person_facts WHERE status='active' ORDER BY fact_id"));
        Assert.Equal("Goes by 'jim'", Scalar("SELECT fact_text FROM person_facts WHERE fact_id='1'"));
        Assert.Equal(0.45, Convert.ToDouble(Scalar("SELECT confidence FROM person_facts WHERE fact_id='1'")), 6);
        Assert.Equal("o'brien", AliasResolver.NameInFact("Goes by 'o'brien' (2 uses)"));
    }

    [Fact]
    public void LegacyFactWithoutAConclusionToday_IsSuperseded()
    {
        LegacyFact("1", "d", "Goes by 'jimbo' (2 uses)", 0.98);
        Use("a", "d", "jimbo", evidence: "same"); // one message, reported by two overlapping windows
        Use("a", "d", "jimbo", evidence: "same");
        LegacyFact("2", "d", "Identified themselves as 'dave'", 0.98);
        Use("a", "d", "dave", "self_identification"); // somebody else said it
        LegacyFact("3", "c", "Goes by 'jim'", 0.98); // the name has a conclusion, but for another person
        Use("a", "d", "jim");
        Use("a", "d", "jim");
        Exec("INSERT INTO person_facts(fact_id, person_id, category, fact_text, confidence, status, extracted_by, created_at, updated_at) VALUES('own','d','name','Goes by ''jimbo''',0.8,'active','graph',0,0)");
        Write();

        Assert.Equal(new[] { "1", "2", "3" }, Column("SELECT fact_id FROM person_facts WHERE status='superseded' ORDER BY fact_id"));
        Assert.Equal("active", Scalar("SELECT status FROM person_facts WHERE fact_id='own'")); // not this class's fact
        Assert.Equal(0, Write());

        Use("a", "d", "jimbo"); // a second message brings the name back, at what the evidence is worth
        Write();
        Assert.Equal(0.45, Convert.ToDouble(Scalar("SELECT confidence FROM person_facts WHERE status='active' AND extracted_by='alias' AND fact_text='Goes by ''jimbo'''")), 6);
    }

    [Fact]
    public void NameTheDetectiveRuledOut_ComesBackOnlyWithNewerEvidence()
    {
        LegacyFact("1", "d", "Goes by 'jim'", 0.45, "superseded", "\n[superseded: that is his brother]");
        Use("a", "d", "jim");
        Use("a", "d", "jim");
        Write();
        Assert.Equal(0, Number("SELECT COUNT(*) FROM person_facts WHERE status='active'"));
        Use("a", "d", "jim", at: 2_000);
        Write();
        Assert.Equal(1, Number("SELECT COUNT(*) FROM person_facts WHERE status='active'"));
    }

    [Fact]
    public void Radar_TakesOnlyNamesThatStandForKlives()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var s in new[] { "a", "b", "c" })
        {
            Use(s, "klives", "mate", at: now);      // generic, however many say it
            Use(s, "klives", "klivesy", at: now);   // three people: yes
            Use(s, "klives", "oldnick", at: 1_000); // no longer used
        }
        Use("a", "klives", "chaz", at: now);        // one speaker, twice
        Use("a", "klives", "chaz", at: now);
        Use("a", "klives", "dave", "self_identification", at: now); // someone else "identifying" him
        Use("klives", "klives", "nour", "self_identification", at: 1_000);
        foreach (var s in new[] { "a", "b", "c" }) Use(s, "d", "derek", at: now); // about someone else

        var aliases = AliasResolver.RadarAliases(Conclude(), "klives", DateTimeOffset.UtcNow);
        Assert.Equal(new[] { "klivesy", "nour" }, aliases.OrderBy(a => a));
    }

    [Fact]
    public void SameMessageReportedByTwoWindows_IsOneUse()
    {
        Use("a", "d", "jimbo", evidence: "same");
        Use("a", "d", "jimbo", evidence: "same");
        Assert.Empty(Conclude());
    }

    [Fact]
    public void LearnedAliases_AreReplaced_NotAccumulated()
    {
        var radar = new Omnipotent.Services.Omniscience.Radar.KlivesRadar(null!, Db);
        radar.SetAliases(new[] { "klives" });
        radar.SetLearnedAliases(new[] { "one", "two" });
        radar.SetLearnedAliases(new[] { "two" });
        Assert.Equal(new[] { "klives", "two" }, radar.CurrentAliases);
        radar.SetLearnedAliases(Array.Empty<string>());
        Assert.Equal(new[] { "klives" }, radar.CurrentAliases);
    }
}
