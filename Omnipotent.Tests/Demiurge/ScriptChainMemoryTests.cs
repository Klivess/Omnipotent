using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.KliveAgent;
using System.Collections;
using System.Reflection;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>Scripts of one session are chained. Each used to add all 450 references again, and Roslyn
    /// keeps with every script those of all scripts before it, so memory grew with the square of the scripts.</summary>
    [Collection("DemiurgeSerial")]
    public class ScriptChainMemoryTests
    {
        private static int References(Script script) => script.GetCompilation().References.Count();

        [Fact]
        public async Task StewardScripts_DoNotAddTheReferencesAgain()
        {
            var make = typeof(AuditFixes.P003Demiurge.StewardToolSafetyTests).GetMethod("NewTools", BindingFlags.NonPublic | BindingFlags.Static)!;
            var (tools, _) = ((StewardCommanderTools, List<StewardGate>))make.Invoke(null, new object[] { GateDecision.Approve })!;
            string key = (string)typeof(StewardCommanderTools).GetMethod("ScriptSessionKey", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(tools, null)!;
            var sessions = (IDictionary)typeof(StewardCommanderTools).GetField("scriptSessions", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var counts = new List<int>();
            try
            {
                for (int i = 0; i < 6; i++)
                {
                    // Names an import (Enumerable), and from the second script on a variable of the one before.
                    string code = i == 0 ? "var sum0 = Enumerable.Range(0, 3).Sum();" : $"var sum{i} = sum{i - 1} + Enumerable.Range(0, 3).Sum(); Output(sum{i});";
                    var result = await tools.DispatchAsync("run_script", JsonConvert.SerializeObject(new { code }), CancellationToken.None);
                    Assert.True(result.Succeeded, result.ResultText);
                    if (i > 0) Assert.Contains((3 * (i + 1)).ToString(), result.ResultText);
                    object session = sessions[key]!;
                    counts.Add(References((Script)session.GetType().GetField("Last")!.GetValue(session)!));
                }
            }
            finally { tools.DropScriptSession(); }
            Assert.All(counts.Skip(1), count => Assert.Equal(0, count)); // the first one's apply to all
        }

        [Fact]
        public void KliveAgentScripts_DoNotAddTheReferencesAgain()
        {
            Script? previous = null;
            var counts = new List<int>();
            for (int i = 0; i < 6; i++)
            {
                var (script, _, errors) = CompileOnly(previous, $"var v{i} = Enumerable.Range(0, 3).Sum();");
                Assert.Empty(errors);
                previous = script;
                counts.Add(References(script!));
            }
            Assert.All(counts, count => Assert.Equal(0, count)); // the shared root's apply to all
        }

        private static (Script?, IReadOnlyList<string>, IReadOnlyList<string>) CompileOnly(Script? previous, string code)
        {
            var method = typeof(ScriptSessionOptions).Assembly.GetTypes().SelectMany(t => t.GetMethods(BindingFlags.NonPublic | BindingFlags.Static))
                .Single(m => m.Name == "CompileOnly" && m.GetParameters().Length == 3);
            return ((Script?, IReadOnlyList<string>, IReadOnlyList<string>))method.Invoke(null, new object?[] { previous, code, false })!;
        }

        public static TheoryData<string[]> Chains => new()
        {
            new[] { "var a = 1;", "a + 1" },
            new[] { "using System.Security.Cryptography;", "SHA256.HashData(new byte[0]).Length" },
            new[] { "using J = System.Text.Json.JsonSerializer;", "J.Serialize(new[] { 1, 2 })" },
            new[] { "dynamic d = new System.Dynamic.ExpandoObject(); d.x = 4;", "(int)d.x + 1" },
            new[] { "int Twice(int x) => x * 2;", "var list = new List<int> { Twice(2) };", "list.Select(Twice).Single()" },
            new[] { "record P(int X);", "var p = new P(3);", "(p with { X = 9 }).X" },
            new[] { "var a = 1;", "var a = \"two\";", "a.Length" },
            new[] { "static class Ext { }", "File.Exists(\"no such file\")", "await Task.FromResult(7)" },
            new[] { "NoSuchName", "1" },
        };

        /// <summary>The same scripts, chained with the options passed each time (as before) and without.</summary>
        [Theory]
        [MemberData(nameof(Chains))]
        public async Task ChainedWithoutOptions_GivesTheSameAnswers(string[] scripts)
        {
            var options = ScriptOptions.Default.WithReferences(OmniScriptReferences.All)
                .WithImports("System", "System.IO", "System.Linq", "System.Collections.Generic", "System.Text", "System.Threading.Tasks");
            async Task<string> Run(bool again)
            {
                Script<object>? script = null;
                foreach (string code in scripts)
                    script = script == null ? CSharpScript.Create<object>(code, options)
                        : again ? script.ContinueWith<object>(code, options) : script.ContinueWith<object>(code);
                try { return (await script!.RunAsync()).ReturnValue?.ToString() ?? "null"; }
                catch (CompilationErrorException ex) { return string.Join("|", ex.Diagnostics.Select(d => d.Id)); }
            }
            Assert.Equal(await Run(true), await Run(false));
        }
    }
}
