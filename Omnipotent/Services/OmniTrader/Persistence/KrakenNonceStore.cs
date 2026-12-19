using Microsoft.Data.Sqlite;

namespace Omnipotent.Services.OmniTrader.Persistence
{
    /// <summary>
    /// Kraken nonces: strictly rising, handed out from memory. The high-water mark is written to the
    /// database in the background, so a private call never waits behind the shared write lock (which
    /// also carries multi-MB backtest results).
    /// </summary>
    public sealed class KrakenNonceStore
    {
        // Added to the stored mark at start-up, covering nonces handed out after the last background
        // write landed. Kraken only requires each nonce to exceed the last, so a jump is harmless.
        private static readonly long RestartMargin = TimeSpan.FromSeconds(5).Ticks;

        private readonly OmniTraderDb db;
        private readonly object syncRoot = new();
        private long inMemory;
        private long persisted;
        private int flushing;

        public KrakenNonceStore(OmniTraderDb db) { this.db = db; }

        public async Task InitialiseAsync(CancellationToken ct = default)
        {
            await using var conn = await db.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT last_nonce FROM kraken_nonce WHERE singleton=1";
            var result = await cmd.ExecuteScalarAsync(ct);
            long stored = result is long l ? l : 0;
            lock (syncRoot)
            {
                persisted = stored;
                inMemory = stored > 0 ? stored + RestartMargin : 0;
            }
        }

        public Task<long> NextAsync(CancellationToken ct = default)
        {
            long next;
            lock (syncRoot)
            {
                long now = DateTime.UtcNow.Ticks;
                next = now > inMemory ? now : inMemory + 1;
                inMemory = next;
            }
            ScheduleFlush();
            return Task.FromResult(next);
        }

        /// <summary>One background writer at a time, always writing the latest value, so a burst of
        /// nonces costs one or two writes rather than one each.</summary>
        private void ScheduleFlush()
        {
            if (Interlocked.CompareExchange(ref flushing, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                bool failed = false;
                try
                {
                    while (true)
                    {
                        long target;
                        lock (syncRoot)
                        {
                            if (inMemory <= persisted) break;
                            target = inMemory;
                        }

                        await db.WithWriteLockAsync(async conn =>
                        {
                            await using var cmd = conn.CreateCommand();
                            cmd.CommandText = @"INSERT INTO kraken_nonce(singleton, last_nonce) VALUES(1, $n)
                                                ON CONFLICT(singleton) DO UPDATE SET last_nonce=MAX(last_nonce, excluded.last_nonce)";
                            cmd.Parameters.AddWithValue("$n", target);
                            await cmd.ExecuteNonQueryAsync();
                        });

                        lock (syncRoot) persisted = Math.Max(persisted, target);
                    }
                }
                // The next nonce retries the write; the restart margin and the clock keep nonces
                // rising across a restart either way.
                catch (Exception) { failed = true; }
                finally { Volatile.Write(ref flushing, 0); }

                // A nonce taken between the last check and the flag clearing would otherwise wait for
                // the next call to be written.
                bool behind;
                lock (syncRoot) behind = inMemory > persisted;
                if (behind && !failed) ScheduleFlush();
            });
        }
    }
}
