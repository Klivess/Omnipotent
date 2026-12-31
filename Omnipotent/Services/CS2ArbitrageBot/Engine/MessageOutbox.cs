using Newtonsoft.Json;

namespace Omnipotent.Services.CS2ArbitrageBot.Engine
{
    /// <summary>
    /// Messages Klives must get, however long Discord can't be reached: written to disk before anything else happens, and
    /// offered again every minute until Discord has taken them. It is for what stays true (the Steam identity secret was
    /// changed, the bot confirmed a trade). An alert that is about right now is worked out afresh at each check instead.
    /// </summary>
    internal sealed class MessageOutbox
    {
        internal sealed record Message(string Id, string Title, string Text, string? ImageUrl, DateTime AddedUtc);

        private readonly string path;
        private readonly Func<Message, Task<bool>> send;
        private readonly Action<string> log;
        private readonly object gate = new();
        private readonly SemaphoreSlim sending = new(1, 1);
        private readonly List<Message> waiting = new();

        /// <param name="send">True once Discord has taken it.</param>
        public MessageOutbox(string path, Func<Message, Task<bool>> send, Action<string>? log = null)
        {
            this.path = path;
            this.send = send;
            this.log = log ?? (_ => { });
            try
            {
                if (File.Exists(path)) waiting.AddRange((JsonConvert.DeserializeObject<List<Message>>(File.ReadAllText(path)) ?? new()).Where(m => m != null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                this.log($"The messages that were waiting for Discord couldn't be read ({ex.Message}).");
            }
        }

        public int Waiting { get { lock (gate) return waiting.Count; } }

        /// <summary>Writes the message down. It goes out with the next <see cref="SendAsync"/>.</summary>
        /// <returns>Its id, for <see cref="Withdraw"/>.</returns>
        public string Add(string title, string text, string? imageUrl = null)
        {
            var message = new Message(Guid.NewGuid().ToString("N"), title, text, imageUrl, DateTime.UtcNow);
            lock (gate) { waiting.Add(message); Save(); }
            return message.Id;
        }

        /// <summary>Takes back a message about something that didn't happen after all.</summary>
        public void Withdraw(string id)
        {
            lock (gate) if (waiting.RemoveAll(m => m.Id == id) > 0) Save();
        }

        /// <summary>Offers Discord everything that is waiting, oldest first. What it doesn't take stays, and holds nothing else up.</summary>
        public async Task SendAsync()
        {
            await sending.WaitAsync();
            try
            {
                Message[] all;
                lock (gate) all = waiting.ToArray();
                foreach (var next in all)
                {
                    lock (gate) if (!waiting.Contains(next)) continue; // withdrawn meanwhile
                    bool late = DateTime.UtcNow - next.AddedUtc > TimeSpan.FromMinutes(10);
                    // Without its picture: a link Discord doesn't like makes it turn the whole message down.
                    if (await send(late ? next with { Text = next.Text + $"\n(From {next.AddedUtc:d MMM HH:mm} UTC; it couldn't be sent earlier.)", ImageUrl = null } : next)) Withdraw(next.Id);
                }
            }
            finally { sending.Release(); }
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string part = path + ".tmp";
                File.WriteAllText(part, JsonConvert.SerializeObject(waiting, Formatting.Indented));
                File.Move(part, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"The messages that wait for Discord couldn't be saved ({ex.Message}); they are kept in memory."); // still sent, unless the server stops first
            }
        }
    }
}
