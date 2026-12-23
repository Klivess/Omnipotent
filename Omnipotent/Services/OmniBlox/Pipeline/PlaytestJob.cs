using System.Diagnostics;
using System.Globalization;
using Omnipotent.Services.OmniBlox.Roblox;

namespace Omnipotent.Services.OmniBlox.Pipeline
{
    /// <summary>What a playtest does between the click and the link, in order.</summary>
    public enum PlaytestStage
    {
        /// <summary>Compiling the place from the game's files and the library's models.</summary>
        Build,
        /// <summary>Waiting for a launch step or another game's playtest, then getting the private experience.</summary>
        Experience,
        /// <summary>Sending the place file to Roblox.</summary>
        Upload,
        /// <summary>Roblox has the whole file and is making a version of it.</summary>
        Process,
        /// <summary>Asking Roblox to move servers that are already running onto it.</summary>
        Restart,
    }

    public enum PlaytestJobState { Running, Done, Failed, Cancelled }

    /// <summary>
    /// One playtest on its way into Roblox, and how far it has got. The dashboard used to wait on a single request for
    /// all of it: a compile, an upload of 20 MB and more, and up to four tries of it, with nothing to show in between
    /// and no way to tell slow from stuck. Now the click starts a job, and the page asks for its progress.
    /// </summary>
    public sealed class PlaytestJob
    {
        private readonly object sync = new();
        private readonly CancellationTokenSource cancel = new();
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private readonly List<(PlaytestStage Stage, TimeSpan From)> stages = new();
        private TimeSpan lastMove;
        private TimeSpan? ended;
        private TimeSpan attemptFrom;
        private string? detail;
        private int objectsDone, objectsTotal;
        private UploadStep? upload;
        private bool pastCancel;

        public PlaytestJob(string gameId, string build, bool fresh)
        {
            GameId = gameId;
            Asked = build;
            Fresh = fresh;
            Enter(PlaytestStage.Build);
        }

        public string JobId { get; } = Guid.NewGuid().ToString("N")[..12];
        public string GameId { get; }
        /// <summary>The build asked for: latest, or a revision.</summary>
        public string Asked { get; }
        public bool Fresh { get; }
        public PlaytestJobState State { get; private set; } = PlaytestJobState.Running;
        public PlaytestPublishResult? Result { get; private set; }
        public string? Error { get; private set; }
        /// <summary>The build's label once it is compiled (r12, r12+, wip).</summary>
        public string? Label { get; private set; }

        internal CancellationToken Token => cancel.Token;

        /// <summary>The work itself (tests await it; it never throws).</summary>
        internal Task Work { get; set; } = Task.CompletedTask;

        internal void Enter(PlaytestStage stage, string? why = null)
        {
            lock (sync)
            {
                if (stages.Count == 0 || stages[^1].Stage != stage) stages.Add((stage, elapsed.Elapsed));
                detail = why;
                lastMove = elapsed.Elapsed;
            }
        }

        internal void Built(string label) { lock (sync) Label = label; }

        /// <summary>From the compiler, for every object it places; also where a cancelled playtest stops compiling.</summary>
        internal void Placed(int done, int total)
        {
            Token.ThrowIfCancellationRequested();
            lock (sync)
            {
                objectsDone = done;
                objectsTotal = total;
                lastMove = elapsed.Elapsed;
            }
        }

        /// <summary>From the connection, for every piece of the file it takes.</summary>
        internal void Uploaded(UploadStep step)
        {
            lock (sync)
            {
                var now = elapsed.Elapsed;
                if (upload == null || upload.Attempt != step.Attempt)
                {
                    attemptFrom = now;
                    // A second try sends the file from the start again.
                    if (stages[^1].Stage != PlaytestStage.Upload) stages.Add((PlaytestStage.Upload, now));
                }
                upload = step;
                detail = null;
                lastMove = now;
                if (step.Sent >= step.Total) stages.Add((PlaytestStage.Process, now));
            }
        }

        /// <summary>Roblox has the build: cancelling now would only lose the record of it.</summary>
        internal void PastCancel() { lock (sync) pastCancel = true; }

        /// <summary>Stops it at the next step that can stop. False when there is nothing left to stop.</summary>
        public bool Cancel()
        {
            lock (sync)
            {
                if (State != PlaytestJobState.Running || pastCancel) return false;
                detail = "Stopping…";
            }
            cancel.Cancel();
            return true;
        }

        internal void Finish(PlaytestJobState state, PlaytestPublishResult? result, string? error)
        {
            lock (sync)
            {
                State = state;
                Result = result;
                Error = error;
                detail = null;
                ended = elapsed.Elapsed;
            }
        }

        /// <summary>"build 12.4 s, experience 0.1 s, upload 31.0 s": where the time went, for the log.</summary>
        internal string Timings()
        {
            lock (sync)
            {
                var end = ended ?? elapsed.Elapsed;
                return string.Join(", ", stages.Select((s, i) =>
                    $"{s.Stage.ToString().ToLowerInvariant()} {((i + 1 < stages.Count ? stages[i + 1].From : end) - s.From).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s"));
            }
        }

        // Each stage's share of the bar, from where the time goes: mostly the compile and the upload.
        private static (int From, int To) Share(PlaytestStage stage) => stage switch
        {
            PlaytestStage.Build => (0, 35),
            PlaytestStage.Experience => (35, 40),
            PlaytestStage.Upload => (40, 90),
            PlaytestStage.Process => (90, 96),
            _ => (96, 100),
        };

        /// <summary>What the dashboard shows. Times are lengths, so the browser's clock does not matter.</summary>
        public PlaytestProgress Progress()
        {
            lock (sync)
            {
                var now = ended ?? elapsed.Elapsed;
                var stage = stages[^1].Stage;
                var (from, to) = Share(stage);
                double part = stage switch
                {
                    PlaytestStage.Build => objectsTotal > 0 ? (double)objectsDone / objectsTotal : 0,
                    PlaytestStage.Upload => upload is { Total: > 0 } u ? (double)u.Sent / u.Total : 0,
                    _ => 0,
                };
                double sending = (lastMove - attemptFrom).TotalSeconds;
                return new PlaytestProgress
                {
                    JobId = JobId,
                    GameId = GameId,
                    Asked = Asked,
                    Fresh = Fresh,
                    State = State.ToString().ToLowerInvariant(),
                    Stage = stage.ToString().ToLowerInvariant(),
                    Detail = detail,
                    Percent = State == PlaytestJobState.Done ? 100 : (int)(from + (to - from) * Math.Clamp(part, 0, 1)),
                    Build = Label,
                    Objects = objectsTotal > 0 ? new(objectsDone, objectsTotal) : null,
                    Upload = upload == null ? null : new(upload.Sent, upload.Total, upload.Attempt, upload.MaxAttempts,
                        stage == PlaytestStage.Upload && upload.Sent > 0 && sending >= 1 ? (long)(upload.Sent / sending) : null, upload.Problem),
                    CanCancel = State == PlaytestJobState.Running && !pastCancel && !cancel.IsCancellationRequested,
                    ElapsedMs = (long)now.TotalMilliseconds,
                    StageMs = (long)(now - stages[^1].From).TotalMilliseconds,
                    IdleMs = (long)(now - lastMove).TotalMilliseconds,
                    Stages = stages.Select((s, i) => new PlaytestStageTime(s.Stage.ToString().ToLowerInvariant(),
                        (long)((i + 1 < stages.Count ? stages[i + 1].From : now) - s.From).TotalMilliseconds)).ToList(),
                    Error = Error,
                };
            }
        }
    }

    public sealed record PlaytestCount(int Done, int Total);
    /// <param name="BytesPerSecond">Null until there is enough to measure.</param>
    /// <param name="Problem">Why the try before this one failed.</param>
    public sealed record PlaytestUpload(long Sent, long Total, int Attempt, int MaxAttempts, long? BytesPerSecond, string? Problem);
    public sealed record PlaytestStageTime(string Stage, long Ms);

    /// <summary>A <see cref="PlaytestJob"/> at one moment.</summary>
    public sealed class PlaytestProgress
    {
        public required string JobId { get; init; }
        public required string GameId { get; init; }
        public required string Asked { get; init; }
        public bool Fresh { get; init; }
        /// <summary>running, done, failed or cancelled.</summary>
        public required string State { get; init; }
        /// <summary>build, experience, upload, process or restart.</summary>
        public required string Stage { get; init; }
        /// <summary>What it is waiting for, when it is not simply working.</summary>
        public string? Detail { get; init; }
        public int Percent { get; init; }
        public string? Build { get; init; }
        public PlaytestCount? Objects { get; init; }
        public PlaytestUpload? Upload { get; init; }
        public bool CanCancel { get; init; }
        public long ElapsedMs { get; init; }
        public long StageMs { get; init; }
        /// <summary>How long ago anything last moved.</summary>
        public long IdleMs { get; init; }
        public required IReadOnlyList<PlaytestStageTime> Stages { get; init; }
        public string? Error { get; init; }
    }
}
