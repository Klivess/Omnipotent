using Omnipotent.Services.Stratum;

namespace Omnipotent.Tests.Stratum
{
    [Trait("Category", "PythonIntegration")]
    public class StratumPythonStateTests
    {
        /// <summary>The page's answer is the one the checks themselves give, whoever asks first and however many ask at once.</summary>
        [Fact]
        public async Task ThePagesState_IsWhatTheChecksSay()
        {
            var runner = new StratumPythonRunner();
            var (venv, cadQuery, host) = runner.Status();
            var expected = new StratumPythonRunner.PythonState(venv, cadQuery, runner.IsPlatformIOInstalled(), host);
            var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => runner.StateForPageAsync()));
            Assert.All(answers, a => Assert.Equal(expected, a));
            Assert.Equal(expected, await runner.StateForPageAsync());
        }
    }
}
