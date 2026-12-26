namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// The pointer/keyboard primitives a desktop action is made of. Two implementations reach the same
    /// X display by different routes: <see cref="VncTransport"/> (RFB events from the host) and
    /// <see cref="DaemonDesktopInput"/> (XTEST inside the container, through klive-computerd). Either can
    /// serve an action when the other is down, so a wedged x11vnc no longer means a blind, handless agent.
    /// </summary>
    public interface IDesktopInput
    {
        int Width { get; }
        int Height { get; }
        int PointerX { get; }
        int PointerY { get; }
        /// <summary>Short name for results and logs ("vnc", "computerd").</summary>
        string Route { get; }

        Task MoveMouseAsync(int x, int y, CancellationToken ct = default);
        /// <summary>Plays a planned pointer path, holding each sample for its delay.</summary>
        Task MovePathAsync(IReadOnlyList<MotionStep> path, CancellationToken ct = default);
        Task MoveMouseRelativeAsync(int dx, int dy, int steps = 1, CancellationToken ct = default);
        Task MouseDownAsync(int x, int y, int button = 1, CancellationToken ct = default);
        Task MouseUpAsync(int x, int y, int button = 1, CancellationToken ct = default);
        Task ClickAsync(int x, int y, int button = 1, int clicks = 1, CancellationToken ct = default);
        Task DragAsync(int fromX, int fromY, int toX, int toY, int button = 1, CancellationToken ct = default);
        Task ScrollAsync(int x, int y, int dy, int dx, CancellationToken ct = default, int notchDelayMs = 25);
        Task TypeTextAsync(string text, int charDelayMs = 18, CancellationToken ct = default);
        Task TypeCharAsync(char c, int holdMs = 45, CancellationToken ct = default);
        Task KeyChordAsync(string chord, int holdMs = 55, int repeats = 1, CancellationToken ct = default);
        Task KeyDownAsync(string key, CancellationToken ct = default);
        Task KeyUpAsync(string key, CancellationToken ct = default);
        Task ReleaseAllAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// Input through klive-computerd's /input route: the events run as XTEST calls inside the container,
    /// so a planned path keeps its timing exactly instead of being re-timed by the host's scheduler and
    /// the Docker port proxy. Used whenever the VNC route is unavailable.
    /// </summary>
    public sealed class DaemonDesktopInput : IDesktopInput
    {
        private readonly ComputerDaemonClient daemon;
        private int pointerX;
        private int pointerY;
        private readonly object held = new();
        private readonly HashSet<string> heldKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<int> heldButtons = new();

        public DaemonDesktopInput(ComputerDaemonClient daemon, int width, int height, int pointerX = 0, int pointerY = 0)
        {
            this.daemon = daemon;
            Width = Math.Max(1, width);
            Height = Math.Max(1, height);
            this.pointerX = pointerX;
            this.pointerY = pointerY;
        }

        public int Width { get; }
        public int Height { get; }
        public int PointerX => pointerX;
        public int PointerY => pointerY;
        public string Route => "computerd";

        /// <summary>False once the desktop restarted: Docker then publishes its daemon on another port.</summary>
        internal bool Reaches(ComputerDaemonClient current) => daemon.Endpoint == current.Endpoint;

        private int ClampX(int x) => Math.Clamp(x, 0, Width - 1);
        private int ClampY(int y) => Math.Clamp(y, 0, Height - 1);

        /// <summary>The daemon was sent the input and did not answer: it may or may not have been applied.</summary>
        private sealed class UnconfirmedInputException(string message) : InvalidOperationException(message);

        private async Task PlayAsync(List<DesktopInputEvent> events, CancellationToken ct)
        {
            var outcome = await daemon.InputAsync(events, ct)
                ?? throw new InvalidOperationException("The desktop's control daemon could not take input (unreachable, outdated or not yet authorised).");
            if (outcome.Unconfirmed) throw new UnconfirmedInputException(outcome.Error ?? "The input was not confirmed.");
            if (!outcome.Ok)
                throw new InvalidOperationException("Desktop input failed inside the container: " + (outcome.Error ?? "unknown error"));
            if (outcome.Pointer is { } pointer)
            {
                pointerX = pointer.X;
                pointerY = pointer.Y;
            }
        }

        public Task MoveMouseAsync(int x, int y, CancellationToken ct = default)
        {
            pointerX = ClampX(x);
            pointerY = ClampY(y);
            return PlayAsync(new() { DesktopInputEvent.Move(pointerX, pointerY) }, ct);
        }

        public Task MovePathAsync(IReadOnlyList<MotionStep> path, CancellationToken ct = default)
        {
            var events = new List<DesktopInputEvent>(path.Count * 2);
            foreach (var step in path)
            {
                events.Add(DesktopInputEvent.Move(ClampX(step.X), ClampY(step.Y)));
                if (step.DelayMs > 0) events.Add(DesktopInputEvent.Sleep(step.DelayMs));
            }
            if (path.Count > 0)
            {
                pointerX = ClampX(path[^1].X);
                pointerY = ClampY(path[^1].Y);
            }
            return PlayAsync(events, ct);
        }

        public Task MoveMouseRelativeAsync(int dx, int dy, int steps = 1, CancellationToken ct = default)
        {
            int fromX = pointerX, fromY = pointerY;
            int toX = ClampX(fromX + dx), toY = ClampY(fromY + dy);
            int count = Math.Clamp(steps, 1, 120);
            var path = new List<MotionStep>(count);
            for (int i = 1; i <= count; i++)
                path.Add(new MotionStep(fromX + (toX - fromX) * i / count, fromY + (toY - fromY) * i / count, i < count ? 8 : 0));
            return MovePathAsync(path, ct);
        }

        public async Task MouseDownAsync(int x, int y, int button = 1, CancellationToken ct = default)
        {
            pointerX = ClampX(x);
            pointerY = ClampY(y);
            await PressAsync(new() { DesktopInputEvent.Move(pointerX, pointerY), DesktopInputEvent.Down(button) }, () => heldButtons.Add(button), ct);
        }

        public async Task MouseUpAsync(int x, int y, int button = 1, CancellationToken ct = default)
        {
            pointerX = ClampX(x);
            pointerY = ClampY(y);
            await PlayAsync(new() { DesktopInputEvent.Move(pointerX, pointerY), DesktopInputEvent.Up(button) }, ct);
            lock (held) heldButtons.Remove(button);
        }

        public Task ClickAsync(int x, int y, int button = 1, int clicks = 1, CancellationToken ct = default)
        {
            pointerX = ClampX(x);
            pointerY = ClampY(y);
            var events = new List<DesktopInputEvent> { DesktopInputEvent.Move(pointerX, pointerY) };
            for (int i = 0; i < Math.Clamp(clicks, 1, 3); i++)
            {
                if (i > 0) events.Add(DesktopInputEvent.Sleep(90));
                events.Add(DesktopInputEvent.Down(button));
                events.Add(DesktopInputEvent.Sleep(40));
                events.Add(DesktopInputEvent.Up(button));
            }
            return PlayAsync(events, ct);
        }

        public Task DragAsync(int fromX, int fromY, int toX, int toY, int button = 1, CancellationToken ct = default)
        {
            var events = new List<DesktopInputEvent>
            {
                DesktopInputEvent.Move(ClampX(fromX), ClampY(fromY)), DesktopInputEvent.Down(button),
            };
            const int steps = 12;
            for (int i = 1; i <= steps; i++)
            {
                events.Add(DesktopInputEvent.Move(ClampX(fromX + (toX - fromX) * i / steps), ClampY(fromY + (toY - fromY) * i / steps)));
                events.Add(DesktopInputEvent.Sleep(15));
            }
            events.Add(DesktopInputEvent.Up(button));
            pointerX = ClampX(toX);
            pointerY = ClampY(toY);
            return PlayAsync(events, ct);
        }

        public Task ScrollAsync(int x, int y, int dy, int dx, CancellationToken ct = default, int notchDelayMs = 25)
        {
            pointerX = ClampX(x);
            pointerY = ClampY(y);
            return PlayAsync(new() { DesktopInputEvent.Move(pointerX, pointerY), DesktopInputEvent.Scroll(dy, dx) }, ct);
        }

        public Task TypeTextAsync(string text, int charDelayMs = 18, CancellationToken ct = default) =>
            string.IsNullOrEmpty(text) ? Task.CompletedTask
                : PlayAsync(new() { DesktopInputEvent.Type(text, Math.Clamp(charDelayMs, 0, 500)) }, ct);

        public Task TypeCharAsync(char c, int holdMs = 45, CancellationToken ct = default) =>
            PlayAsync(new() { DesktopInputEvent.Type(c.ToString(), Math.Clamp(holdMs, 0, 400)) }, ct);

        public Task KeyChordAsync(string chord, int holdMs = 55, int repeats = 1, CancellationToken ct = default) =>
            PlayAsync(new() { DesktopInputEvent.Key(chord, Math.Clamp(holdMs, 1, 1000), Math.Clamp(repeats, 1, 50)) }, ct);

        public Task KeyDownAsync(string key, CancellationToken ct = default) =>
            PressAsync(new() { DesktopInputEvent.KeyDown(key) }, () => heldKeys.Add(key), ct);

        /// <summary>A press cancelled half-way or never confirmed may still have reached the display, so it
        /// is recorded as held too; one the daemon refused was never pressed.</summary>
        private async Task PressAsync(List<DesktopInputEvent> events, Action record, CancellationToken ct)
        {
            try { await PlayAsync(events, ct); }
            catch (Exception ex) when (ex is OperationCanceledException or UnconfirmedInputException) { lock (held) record(); throw; }
            lock (held) record();
        }

        public async Task KeyUpAsync(string key, CancellationToken ct = default)
        {
            await PlayAsync(new() { DesktopInputEvent.KeyUp(key) }, ct);
            lock (held) heldKeys.Remove(key);
        }

        public async Task ReleaseAllAsync(CancellationToken ct = default)
        {
            int[] buttons;
            string[] keys;
            lock (held)
            {
                buttons = heldButtons.ToArray();
                keys = heldKeys.ToArray();
            }
            var events = buttons.Select(DesktopInputEvent.Up)
                .Concat(new[] { "shift", "ctrl", "alt", "super" }.Concat(keys).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(DesktopInputEvent.KeyUp)).ToList();
            try { await PlayAsync(events, ct); }
            catch { return; /* best effort by definition; what was held is still recorded for the next release */ }
            lock (held)
            {
                heldButtons.ExceptWith(buttons);
                heldKeys.ExceptWith(keys);
            }
        }

        /// <summary>End-of-wake release: nothing is sent when nothing is held, and a daemon that does not
        /// answer cannot hold the wake's cleanup up for long.</summary>
        internal async Task ReleaseHeldAsync()
        {
            lock (held) if (heldButtons.Count == 0 && heldKeys.Count == 0) return;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ReleaseAllAsync(budget.Token);
        }
    }
}
