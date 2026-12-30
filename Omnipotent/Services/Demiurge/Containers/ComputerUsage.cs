using Newtonsoft.Json;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// How the sharing of computers went, per day: how often an agent had to wait, how long, how often it was sent
    /// away to do something else, and how often a computer was stopped under an agent that was still working on it.
    /// The last number should stay at nought.
    /// </summary>
    public sealed class ComputerUsage
    {
        public sealed class Day
        {
            public string Date { get; set; } = "";
            /// <summary>Calls that waited and got a computer.</summary>
            public int Waited { get; set; }
            public double WaitedSeconds { get; set; }
            /// <summary>Calls that waited and were given a place in line instead.</summary>
            public int WaitedInVain { get; set; }
            /// <summary>Computers stopped after their agent had been told and its time was up.</summary>
            public int HandedOver { get; set; }
            /// <summary>Computers stopped while their agent was in a work period and had not been told.</summary>
            public int StoppedMidWork { get; set; }
        }

        private const int DaysKept = 30;
        private readonly string? path;
        private readonly Action<string> log;
        private readonly object gate = new();
        private readonly List<Day> days = new();

        /// <param name="path">Where the numbers are kept across restarts; null keeps them in memory.</param>
        public ComputerUsage(string? path, Action<string>? log = null)
        {
            this.path = path;
            this.log = log ?? (_ => { });
            if (path == null || !File.Exists(path)) return;
            try { days = JsonConvert.DeserializeObject<List<Day>>(File.ReadAllText(path)) ?? new(); }
            catch (Exception ex) { this.log($"The numbers on shared computers could not be read and start again: {ex.Message}"); }
        }

        public void Waited(TimeSpan time) => Count(d => { d.Waited++; d.WaitedSeconds = Math.Round(d.WaitedSeconds + time.TotalSeconds, 1); });
        public void WaitedInVain() => Count(d => d.WaitedInVain++);
        public void HandedOver() => Count(d => d.HandedOver++);
        public void StoppedMidWork() => Count(d => d.StoppedMidWork++);

        /// <summary>The last days with numbers, oldest first.</summary>
        public List<Day> Days(int count)
        {
            string from = DateTime.UtcNow.AddDays(1 - count).ToString("yyyy-MM-dd");
            lock (gate)
                return days.Where(d => string.CompareOrdinal(d.Date, from) >= 0)
                    .Select(d => new Day { Date = d.Date, Waited = d.Waited, WaitedSeconds = d.WaitedSeconds, WaitedInVain = d.WaitedInVain, HandedOver = d.HandedOver, StoppedMidWork = d.StoppedMidWork })
                    .ToList();
        }

        private void Count(Action<Day> change)
        {
            lock (gate)
            {
                string today = DateTime.UtcNow.ToString("yyyy-MM-dd");
                var day = days.LastOrDefault(d => d.Date == today);
                if (day == null) days.Add(day = new Day { Date = today });
                change(day);
                if (days.Count > DaysKept) days.RemoveRange(0, days.Count - DaysKept);
                if (path == null) return;
                try
                {
                    File.WriteAllText(path + ".tmp", JsonConvert.SerializeObject(days));
                    File.Move(path + ".tmp", path, overwrite: true);
                }
                catch (Exception ex) { log($"The numbers on shared computers could not be saved: {ex.Message}"); }
            }
        }
    }
}
