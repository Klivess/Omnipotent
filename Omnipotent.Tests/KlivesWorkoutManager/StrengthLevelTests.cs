using System.Net;
using System.Reflection;
using Newtonsoft.Json;
using Omnipotent.Services.KlivesWorkoutManager;

namespace Omnipotent.Tests.KlivesWorkoutManager
{
    public class StrengthLevelTests
    {
        #region CalculateOneRepMax

        [Fact]
        public void CalculateOneRepMax_SingleRep_ReturnsWeight()
        {
            double result = StrengthLevel.CalculateOneRepMax(100, 1);
            Assert.Equal(100, result);
        }

        [Fact]
        public void CalculateOneRepMax_AccurateToHevy()
        {
            double result = StrengthLevel.CalculateOneRepMax(59, 6);
            Assert.True(result > 68 && result < 69);
        }

        [Fact]
        public void CalculateOneRepMax_MultipleReps_ReturnsHigherThanWeight()
        {
            double result = StrengthLevel.CalculateOneRepMax(100, 5);
            Assert.True(result > 100);
        }

        [Fact]
        public void CalculateOneRepMax_ZeroReps_ReturnsZero()
        {
            double result = StrengthLevel.CalculateOneRepMax(100, 0);
            Assert.Equal(0, result);
        }

        [Fact]
        public void CalculateOneRepMax_NegativeReps_ReturnsZero()
        {
            double result = StrengthLevel.CalculateOneRepMax(100, -5);
            Assert.Equal(0, result);
        }

        [Fact]
        public void CalculateOneRepMax_ZeroWeight_ReturnsZero()
        {
            double result = StrengthLevel.CalculateOneRepMax(0, 10);
            Assert.Equal(0, result);
        }

        [Fact]
        public void CalculateOneRepMax_NegativeWeight_ReturnsZero()
        {
            double result = StrengthLevel.CalculateOneRepMax(-50, 5);
            Assert.Equal(0, result);
        }

        #endregion

        #region ParseResponse

        /// <summary>The result part of strengthlevel.com's answer to a 5 x 100 kg bench press by an 80 kg man of 30 (captured 2026-12-22, trimmed).</summary>
        private const string ResultPage = """
            <div class="section-box liftresult">
              <div class="columns">
                <div class="column" id="liftResults">
                  <h2 class="title is-3 is-size-4-mobile">
                    Your Strength Level for Bench Press is            Intermediate
                  </h2>
                  <div class="subtitle is-1">
                    <span class="stars" data-nosnippet><span class="star__full">★★★</span><span class="star__half">★</span></span>
                  </div>
                  <div class="columns">
                    <div class="column">
                      <h3 class="subtitle is-5 mb-2">You're stronger than</h3>
                                      <p>
                                              <strong>69%</strong> of male lifters your age weighing 80 kg                                  </p>
                    </div>
                    <div class="column">
                      <h3 class="subtitle is-5 mb-2">Your lift is</h3>
                                          <p>
                            <strong>1.25</strong> times your bodyweight                  </p>
                    </div>
                  </div>
                </div>
                <div class="column">
                  <div class="liftresult__standards content">
                    <h3 class="subtitle is-4 is-size-5-mobile">Strength Level boundaries</h3>
                    <div class="table-container">
                      <table class="table is-striped has-text-right">
                        <thead>
                        <tr><th scope="col" style="width: 10%"><abbr title="Bodyweight"><span>BW</span></abbr></th></tr>
                        </thead>
                        <tbody>
                        <tr><td>80</td><td>56</td><td>75</td><td class=" has-background-tablehighlight">98</td><td>124</td><td>151</td></tr>
                        </tbody>
                      </table>
                    </div>
                  </div>
                </div>
              </div>
            </div>
            """;

        private static StrengthLevel.StrengthLevelResponse Parse(string html) =>
            (StrengthLevel.StrengthLevelResponse)typeof(StrengthLevel)
                .GetMethod("ParseResponse", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, new[] { typeof(string), typeof(string) })!
                .Invoke(null, new object[] { html, "bench-press" })!;

        [Fact]
        public void ParseResponse_ReadsTheRealResultPage()
        {
            var result = Parse(ResultPage);
            Assert.Equal("bench-press", result.Exercise);
            Assert.Equal("Intermediate", result.Level);
            Assert.Equal("69%", result.StrongerThanPercentage);
            Assert.Equal("of male lifters your age weighing 80 kg", result.StrongerThanDescription);
            Assert.Equal("1.25", result.BodyweightRatio);
            var s = result.Standards;
            Assert.Equal(new double[] { 80, 56, 75, 98, 124, 151 }, new[] { s.Bodyweight, s.Beginner, s.Novice, s.Intermediate, s.Advanced, s.Elite });
        }

        [Fact]
        public void ParseResponse_CountsTheFullStars() => Assert.Equal(3, Parse(ResultPage).Stars);

        [Fact]
        public void ParseResponse_CountsTheFullStars_WithoutOtherAttributes() =>
            Assert.Equal(3, Parse(ResultPage.Replace(" data-nosnippet", "")).Stars);

        [Fact]
        public void ParseResponse_APageWithNoResult_HasNoLevel()
        {
            var result = Parse("<html><body><h1>Strength Level Calculator</h1></body></html>");
            Assert.Equal("", result.Level);
            Assert.Equal(0, result.Stars);
            Assert.Equal(0, result.Standards.Elite);
        }

        #endregion

        #region HTTP

        private sealed class Site(Func<string, string> answer, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
        {
            public readonly List<(HttpMethod Method, string Url, string Body)> Requests = new();
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string url = request.RequestUri!.AbsoluteUri;
                Requests.Add((request.Method, url, request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
                return new HttpResponseMessage(status) { Content = new StringContent(answer(url)) };
            }
        }

        private static async Task<T> With<T>(Site site, Func<Task<T>> call)
        {
            var real = StrengthLevel.httpClient;
            StrengthLevel.httpClient = new HttpClient(site);
            try { return await call(); }
            finally { StrengthLevel.httpClient = real; }
        }

        private static string Search(params (string Name, string Url, string Category, string Alias)[] found) => JsonConvert.SerializeObject(new
        {
            data = found.Select(f => new { id = "1", name = f.Name, name_url = f.Url, bodypart = "Chest", count = 5, category = f.Category, aliases = new[] { f.Alias } }),
        });

        [Fact]
        public async Task CalculateStrengthLevel_PostsTheLiftAndReadsTheResult()
        {
            var site = new Site(_ => ResultPage);
            var result = await With(site, () => StrengthLevel.CalculateStrengthLevel(new StrengthLevel.StrengthLevelRequest
                { Gender = "male", AgeYears = 30, BodyMassKg = 80, Exercise = "bench-press", LiftMassKg = 100, Repetitions = 5 }));

            Assert.Equal("Intermediate", result.Level);
            Assert.Equal(3, result.Stars);
            var (method, url, body) = Assert.Single(site.Requests);
            Assert.Equal((HttpMethod.Post, "https://strengthlevel.com/"), (method, url));
            foreach (string field in new[] { "gender=male", "ageyears=30", "bodymass=80", "bodymassunit=kg", "exercise=bench-press", "liftmass=100", "liftmassunit=kg", "repetitions=5" })
                Assert.Contains(field, body.Split('&'));
        }

        [Fact]
        public Task CalculateStrengthLevel_ARefusedRequestThrows() =>
            Assert.ThrowsAsync<HttpRequestException>(() => With(new Site(_ => ResultPage, HttpStatusCode.TooManyRequests), () =>
                StrengthLevel.CalculateStrengthLevel(new StrengthLevel.StrengthLevelRequest { Gender = "male", Exercise = "bench-press" })));

        [Theory]
        [InlineData("Bench Press (Dumbbell)", "dumbbell-bench-press")] // by category
        [InlineData("Bench Press (Smith Machine)", "smith-machine-bench-press")] // by name
        [InlineData("Bench Press (Paused)", "pause-bench-press")] // by alias
        [InlineData("Bench Press (Unheard Of)", "bench-press")] // the most relevant one
        [InlineData("Bench Press", "bench-press")]
        public async Task ResolveHevyExercise_MatchesTheEquipment(string hevyName, string expected)
        {
            var site = new Site(_ => Search(("Bench Press", "bench-press", "Barbell", "Flat Bench"), ("Dumbbell Bench Press", "dumbbell-bench-press", "Dumbbell", "DB Press"),
                ("Smith Machine Bench Press", "smith-machine-bench-press", "Machine", "Smith"), ("Pause Bench Press", "pause-bench-press", "Barbell", "Paused Bench")));
            var resolved = await With(site, () => StrengthLevel.ResolveHevyExercise(hevyName));
            Assert.Equal(expected, resolved!.NameUrl);
            Assert.Contains("query=Bench%20Press&", Assert.Single(site.Requests).Url);
        }

        [Fact]
        public async Task ResolveHevyExercise_NothingFoundIsNull() =>
            Assert.Null(await With(new Site(_ => Search()), () => StrengthLevel.ResolveHevyExercise("Sled Drag")));

        #endregion

        #region StrengthLevelRequest

        [Fact]
        public void StrengthLevelRequest_DefaultTimezone_IsZero()
        {
            var request = new StrengthLevel.StrengthLevelRequest();
            Assert.Equal(0, request.Timezone);
        }

        [Fact]
        public void StrengthLevelRequest_PropertiesSetCorrectly()
        {
            var request = new StrengthLevel.StrengthLevelRequest
            {
                Gender = "male",
                AgeYears = 25,
                BodyMassKg = 80,
                Exercise = "bench-press",
                LiftMassKg = 100,
                Repetitions = 5,
            };

            Assert.Equal("male", request.Gender);
            Assert.Equal(25, request.AgeYears);
            Assert.Equal(80, request.BodyMassKg);
            Assert.Equal("bench-press", request.Exercise);
            Assert.Equal(100, request.LiftMassKg);
            Assert.Equal(5, request.Repetitions);
        }

        #endregion

        #region StrengthLevelResponse defaults

        [Fact]
        public void StrengthLevelResponse_DefaultsAreEmpty()
        {
            var response = new StrengthLevel.StrengthLevelResponse();
            Assert.Equal("", response.Exercise);
            Assert.Equal("", response.Level);
            Assert.Equal(0, response.Stars);
            Assert.Equal("", response.StrongerThanPercentage);
            Assert.Equal("", response.StrongerThanDescription);
            Assert.Equal("", response.BodyweightRatio);
            Assert.NotNull(response.Standards);
        }

        #endregion

        #region StrengthStandards

        [Fact]
        public void StrengthStandards_AllLevelsAreZeroByDefault()
        {
            var standards = new StrengthLevel.StrengthStandards();
            Assert.Equal(0, standards.Bodyweight);
            Assert.Equal(0, standards.Beginner);
            Assert.Equal(0, standards.Novice);
            Assert.Equal(0, standards.Intermediate);
            Assert.Equal(0, standards.Advanced);
            Assert.Equal(0, standards.Elite);
        }

        #endregion
    }
}
