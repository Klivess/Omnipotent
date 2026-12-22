using DSharpPlus.Entities;
using HevySharp;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveBot_Discord;
using Omnipotent.Profiles.Permissions;
using System.Net;
using System.Threading.Channels;

namespace Omnipotent.Services.KlivesWorkoutManager
{
    public class NewPersonalRecordEventArgs : EventArgs
    {
        public required string ExerciseName { get; set; }
        public required double OldOneRepMaxKg { get; set; }
        public required double NewOneRepMaxKg { get; set; }
        public required double WeightKg { get; set; }
        public required int Reps { get; set; }
        public required string StrengthLevelRating { get; set; }
    }

    public class KlivesWorkoutManager : OmniService
    {

        HevyAPI hevAPI = new HevyAPI();
        public event Func<NewPersonalRecordEventArgs, Task>? OnNewPersonalRecord;

        private const string WebhookSecretSetting = "WorkoutWebhookSecret";
        private const int MaxHistoryPages = 500;
        private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(20)];

        private WorkoutLedger ledger = null!;
        // Workouts acknowledged to Hevy, announced one at a time. After a restart only the id is known.
        private readonly Channel<(string Id, HevySharp.Schemas.HevyWorkout? Workout)> accepted =
            Channel.CreateUnbounded<(string, HevySharp.Schemas.HevyWorkout?)>();
        private readonly WebhookLimiter lookups = new(perCaller: 10, overall: 60, TimeSpan.FromMinutes(10));
        private readonly WebhookLimiter refusalLog = new(perCaller: 1, overall: 1, TimeSpan.FromHours(1));

        public KlivesWorkoutManager()
        {
            name = "Klives Workout Manager";
            threadAnteriority = ThreadAnteriority.Low;
            // Not in ServiceMain: a service restart runs that again on this same instance.
            OnNewPersonalRecord += KlivesWorkoutManager_OnNewPersonalRecord;
        }

        protected override async void ServiceMain()
        {
            // This run's own token: a service restart replaces the field while the previous run may still be in a Hevy call.
            CancellationToken stopping = cancellationToken.Token;
            // One ledger per instance, so that run and this one cannot both complete the same workout.
            ledger ??= await LoadLedger();

            string hevyApiKey = await GetOmniSetting("HevyAPIKey", OmniSettingType.String, true, true);
            await hevAPI.AuthoriseHevy(hevyApiKey);

            if (string.IsNullOrWhiteSpace(await GetStringOmniSetting(WebhookSecretSetting, "", sensitive: true)))
                ServiceLog($"The workout webhook accepts deliveries from anyone, at a limited rate. Set {WebhookSecretSetting} and the same Authorization header in Hevy's webhook settings to accept only Hevy's.");

            foreach (string workoutId in ledger.PendingWorkouts())
                accepted.Writer.TryWrite((workoutId, null));

            await CreateRoutes();
            await AnnounceAcceptedWorkouts(stopping);
        }

        private async Task<WorkoutLedger> LoadLedger()
        {
            string path = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.KlivesWorkoutManagerDirectory), "WorkoutLedger.json");
            WorkoutLedgerState? state = null;
            bool canSave = true;
            if (File.Exists(path))
            {
                try
                {
                    state = JsonConvert.DeserializeObject<WorkoutLedgerState>(await GetDataHandler().ReadDataFromFile(path))
                        ?? throw new JsonSerializationException("The file holds no ledger.");
                }
                catch (Exception ex)
                {
                    try
                    {
                        // Unreadable content is set aside; a file that could not be read at all is left alone and not written over.
                        if (ex is JsonException) File.Move(path, $"{path}.{DateTime.UtcNow:yyyyMMddHHmmss}.corrupt");
                        else canSave = false;
                    }
                    catch { canSave = false; }
                    _ = ServiceLogError(ex, "Could not read the workout ledger; workouts handled before this start are not known.");
                }
            }

            return new WorkoutLedger(state, async json =>
            {
                if (!canSave) return;
                try { await GetDataHandler().WriteToFile(path, json); }
                catch (Exception ex) { _ = ServiceLogError(ex, "Could not save the workout ledger."); }
            });
        }

        private async Task KlivesWorkoutManager_OnNewPersonalRecord(NewPersonalRecordEventArgs arg)
        {
            try
            {
                var embed = new DiscordEmbedBuilder
                {
                    Title = $"GOAT KLIVES HAS JUST MADE A NEW PR IN: {arg.ExerciseName}",
                    Description =
                        $"Old 1RM: **{Math.Round(arg.OldOneRepMaxKg, 2)} kg**\n" +
                        $"New 1RM: **{Math.Round(arg.NewOneRepMaxKg, 2)} kg**\n" +
                        $"Best Set: **{arg.WeightKg} kg × {arg.Reps}**\n",
                    Color = new DiscordColor(0x00C853), // green
                    Timestamp = DateTimeOffset.UtcNow
                };

                var message = new DiscordMessageBuilder().AddEmbed(embed);

                // Target guild and channel IDs (snowflakes)
                // Hypixel server in the general channel
                const ulong targetGuildId = 802103827100467240UL;
                const ulong targetChannelId = 802103827100467243UL;

                // Invoke Klive bot service to send message to the specified guild/channel.
                await ExecuteServiceMethod<KliveBotDiscord>("SendMessageToChannel", targetGuildId, targetChannelId, message);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Failed to send PR notification to Discord channel.");
            }
        }

        private async Task<double> GetAllTimeBest1RM(string exerciseTemplateId, string excludeWorkoutId)
        {
            double best = 0;
            for (int page = 1; page <= MaxHistoryPages; page++)
            {
                var history = await hevAPI.GetExerciseHistory(exerciseTemplateId, page, 10);
                if (history?.History == null || history.History.Count == 0)
                    break;

                foreach (var entry in history.History)
                {
                    if (string.Equals(entry.WorkoutId, excludeWorkoutId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    foreach (var set in entry.Sets ?? [])
                    {
                        if (set.WeightKg.HasValue && set.WeightKg > 0 && set.Reps.HasValue && set.Reps > 0)
                        {
                            double oneRepMax = StrengthLevel.CalculateOneRepMax(set.WeightKg.Value, set.Reps.Value);
                            if (oneRepMax > best)
                                best = oneRepMax;
                        }
                    }
                }

                if (history.History.Count < 10)
                    break;
            }
            return best;
        }

        private async Task CreateRoutes()
        {
            await CreateBufferedAPIRoute("workoutmanager/sendWorkout", HandleWorkoutDelivery, HttpMethod.Post, Perms.Public, 16 * 1024);
        }

        // Answers once Hevy confirms the workout; the slow part runs afterwards, so Hevy has no reason to deliver again.
        private async Task HandleWorkoutDelivery(KliveAPI.KliveAPI.UserRequest req)
        {
            string? claimedId = null;
            try
            {
                string secret = await GetStringOmniSetting(WebhookSecretSetting, "", sensitive: true);
                if (!WorkoutWebhook.IsAuthorised(secret, req.req.Headers["Authorization"]))
                {
                    if (refusalLog.TryTake(""))
                        ServiceLog($"Refused a workout delivery whose Authorization header is not the {WebhookSecretSetting} setting (logged at most once an hour).");
                    await req.ReturnResponse("The Authorization header is missing or wrong.", code: HttpStatusCode.Unauthorized);
                    return;
                }

                string? workoutId = WorkoutWebhook.ReadWorkoutId(req.userMessageContent);
                if (workoutId == null)
                {
                    await req.ReturnResponse("The body must be JSON with a workoutId.", code: HttpStatusCode.BadRequest);
                    return;
                }

                switch (ledger.TryClaim(workoutId))
                {
                    case WorkoutClaim.AlreadyAccepted:
                        await req.ReturnResponse("Already processed this workout.");
                        return;
                    case WorkoutClaim.BeingChecked:
                        await req.ReturnResponse("This workout is being checked. Try again shortly.", code: HttpStatusCode.ServiceUnavailable);
                        return;
                }
                claimedId = workoutId;

                HttpStatusCode refusal = HttpStatusCode.TooManyRequests;
                HevySharp.Schemas.HevyWorkout? workout = null;
                if (lookups.TryTake(OmniDefence.OmniDefence.ExtractClientIp(req.req)))
                {
                    try
                    {
                        workout = await hevAPI.GetWorkout(workoutId).WaitAsync(TimeSpan.FromSeconds(30));
                        refusal = HttpStatusCode.NotFound;
                    }
                    catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { refusal = HttpStatusCode.NotFound; }
                    catch (Exception e)
                    {
                        refusal = HttpStatusCode.BadGateway;
                        _ = ServiceLogError(e, "Failed to read a delivered workout from Hevy.");
                    }
                }
                if (workout == null)
                {
                    await ledger.ReleaseAsync(workoutId);
                    claimedId = null;
                    await req.ReturnResponse(refusal switch
                    {
                        HttpStatusCode.TooManyRequests => "Too many workout deliveries. Try again later.",
                        HttpStatusCode.NotFound => "Hevy has no such workout.",
                        _ => "Hevy could not be reached. Try again later."
                    }, code: refusal);
                    return;
                }

                await ledger.AcceptAsync(workoutId);
                claimedId = null;
                accepted.Writer.TryWrite((workoutId, workout));
                await req.ReturnResponse("OK");
            }
            catch (Exception e)
            {
                if (claimedId != null) await ledger.ReleaseAsync(claimedId);
                _ = ServiceLogError(e, "Failed to handle a workout delivery.");
                try { await req.ReturnResponse("The delivery could not be handled.", code: HttpStatusCode.InternalServerError); } catch { }
            }
        }

        private async Task AnnounceAcceptedWorkouts(CancellationToken stopping)
        {
            try
            {
                await foreach (var (workoutId, workout) in accepted.Reader.ReadAllAsync(stopping))
                {
                    try { await AnnounceWorkout(workoutId, workout, stopping); }
                    catch (Exception e) when (e is not OperationCanceledException || !stopping.IsCancellationRequested)
                    {
                        _ = ServiceLogError(e, "Failed to process workout notification.");
                    }
                    if (stopping.IsCancellationRequested) return; // what is still queued belongs to the next run
                }
            }
            catch (OperationCanceledException) { } // stopping: the workout stays pending and is announced after the next start
        }

        private async Task AnnounceWorkout(string workoutId, HevySharp.Schemas.HevyWorkout? workout, CancellationToken stopping)
        {
            stopping.ThrowIfCancellationRequested();
            if (!ledger.IsPending(workoutId)) return; // queued again by a restart of this service, already announced

            var newBests = new Dictionary<string, BestLift>(StringComparer.OrdinalIgnoreCase);
            var records = new List<NewPersonalRecordEventArgs>();
            DiscordEmbedBuilder summary;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    workout ??= await hevAPI.GetWorkout(workoutId) ?? throw new InvalidDataException("Hevy returned no workout.");
                    newBests.Clear();
                    records.Clear();
                    summary = await BuildSummary(workoutId, workout, newBests, records);
                    break;
                }
                catch (Exception e) when (!stopping.IsCancellationRequested)
                {
                    if (attempt == RetryDelays.Length)
                    {
                        await ledger.ReleaseAsync(workoutId);
                        throw;
                    }
                    _ = ServiceLogError(e, $"Failed to read workout details; trying again in {RetryDelays[attempt].TotalMinutes} min.");
                    await Task.Delay(RetryDelays[attempt], stopping);
                }
            }

            // Recorded before anything is sent: a failure from here on may lose a message but never posts one twice.
            stopping.ThrowIfCancellationRequested();
            if (!await ledger.CompleteAsync(workoutId, newBests)) return; // announced by another run

            foreach (var record in records)
            {
                try
                {
                    // Log the detected PR before invoking handlers
                    ServiceLog($"Detected NEW PR for '{record.ExerciseName}': previous 1RM = {Math.Round(record.OldOneRepMaxKg, 2)} kg, new 1RM = {Math.Round(record.NewOneRepMaxKg, 2)} kg (best set {record.WeightKg}kg × {record.Reps}).");
                    if (OnNewPersonalRecord != null) await OnNewPersonalRecord.Invoke(record);
                }
                catch { }
            }

            await ExecuteServiceMethod<KliveBotDiscord>("SendMessageToKlives", new DiscordMessageBuilder().AddEmbed(summary));
        }

        private async Task<DiscordEmbedBuilder> BuildSummary(string workoutId, HevySharp.Schemas.HevyWorkout workout,
            Dictionary<string, BestLift> newBests, List<NewPersonalRecordEventArgs> records)
        {
            var embedBuilder = new DiscordEmbedBuilder
            {
                Title = $"🏋️ {workout.Title}",
                Color = new DiscordColor(0x008ee6),
                Timestamp = DateTimeOffset.UtcNow
            };

            if (!string.IsNullOrEmpty(workout.StartTime) && !string.IsNullOrEmpty(workout.EndTime)
                && DateTime.TryParse(workout.StartTime, out var start) && DateTime.TryParse(workout.EndTime, out var end))
            {
                var duration = end - start;
                embedBuilder.Description = $"Duration: **{(int)duration.TotalMinutes} min** • Exercises: **{workout.Exercises?.Count ?? 0}**";
            }

            foreach (var exercise in workout.Exercises ?? [])
            {
                var template = await hevAPI.GetExerciseTemplate(exercise.ExerciseTemplateId);
                string exerciseName = template?.Title ?? "Unknown Exercise";

                var validSets = (exercise.Sets ?? [])
                    .Where(s => s.WeightKg.HasValue && s.WeightKg > 0 && s.Reps.HasValue && s.Reps > 0)
                    .ToList();

                if (validSets.Count == 0)
                {
                    embedBuilder.AddField(exerciseName, "No weighted sets recorded", false);
                    continue;
                }

                var bestSet = validSets
                    .OrderByDescending(s => StrengthLevel.CalculateOneRepMax(s.WeightKg!.Value, s.Reps!.Value))
                    .First();

                double bestOneRepMax = StrengthLevel.CalculateOneRepMax(bestSet.WeightKg!.Value, bestSet.Reps!.Value);

                string setsOverview = string.Join(" | ", validSets.Select(s => $"{s.WeightKg}kg × {s.Reps}"));

                string levelText = "";
                try
                {
                    var resolved = await StrengthLevel.ResolveHevyExercise(exerciseName);
                    if (resolved != null)
                    {
                        var slResult = await StrengthLevel.CalculateStrengthLevel(new StrengthLevel.StrengthLevelRequest
                        {
                            Gender = "male",
                            AgeYears = 19,
                            BodyMassKg = 80,
                            Exercise = resolved.NameUrl,
                            LiftMassKg = bestOneRepMax,
                            Repetitions = 1
                        });
                        levelText = $" • **{slResult.Level}** {"★".PadRight(slResult.Stars, '★')}";
                    }
                }
                catch { }

                string prIndicator = "";
                double previousBest = await ledger.PreviousBestAsync(exercise.ExerciseTemplateId, bestOneRepMax, newBests,
                    () => GetAllTimeBest1RM(exercise.ExerciseTemplateId, workoutId));
                ServiceLog($"Previous best 1RM for '{exerciseName}' (excluding current workout): {previousBest} kg. Current workout best 1RM: {bestOneRepMax} kg.");
                if (bestOneRepMax > previousBest && previousBest > 0)
                {
                    prIndicator = " 🎉 **NEW PR!**";

                    records.Add(new NewPersonalRecordEventArgs
                    {
                        ExerciseName = exerciseName,
                        OldOneRepMaxKg = previousBest,
                        NewOneRepMaxKg = bestOneRepMax,
                        WeightKg = bestSet.WeightKg!.Value,
                        Reps = bestSet.Reps!.Value,
                        StrengthLevelRating = levelText.Length > 0 ? levelText.Trim(' ', '•') : "Unknown"
                    });
                }

                string fieldValue = $"Best: **{bestSet.WeightKg}kg × {bestSet.Reps}** (1RM: {bestOneRepMax}kg){levelText}{prIndicator}\n{setsOverview}";
                embedBuilder.AddField(exerciseName, fieldValue, false);
            }

            return embedBuilder;
        }
    }
}
