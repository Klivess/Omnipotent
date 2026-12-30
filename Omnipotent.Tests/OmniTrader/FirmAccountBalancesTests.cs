using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Venues;
using Omnipotent.Tests.AuditFixes.P020OmniTrader;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// /api/omnitrader/firm/portfolio/account-balances read the whole account_snapshots table
    /// (212 s measured on the live store, once timed out at 300 s). Two things were wrong in
    /// SnapshotSeriesAsync: the date bound was written as `($f IS NULL OR ts >= $f)`, which SQLite
    /// cannot turn into an index seek, and every row's json blob was deserialised just to read the
    /// currency that SQLite can lift out itself.
    /// </summary>
    public sealed class FirmAccountBalancesTests : TempDbTests
    {
        private AccountRepository Accounts() => new(Db);

        private static VenueAccountSnapshot Snap(string accountId, VenueId venue, TradingEnvironment env,
            DateTime asOf, string currency, decimal? equity, decimal? balance)
            => new()
            {
                AccountId = accountId,
                Venue = venue,
                Environment = env,
                AsOfUtc = asOf,
                BaseCurrency = currency,
                Equity = equity,
                Balance = balance
            };

        private async Task SeedAsync()
        {
            var accounts = Accounts();
            var day1 = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
            var day2 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            await accounts.RecordSnapshotAsync(Snap("IG-1", VenueId.IG, TradingEnvironment.Live, day1, "GBP", 1000m, 900m));
            // No equity on this one: the series falls back to the balance.
            await accounts.RecordSnapshotAsync(Snap("KR-1", VenueId.Kraken, TradingEnvironment.Demo, day1.AddMinutes(5), "USD", null, 40m));
            await accounts.RecordSnapshotAsync(Snap("IG-1", VenueId.IG, TradingEnvironment.Live, day2, "GBP", 1100m, 950m));
        }

        [Fact]
        public async Task TheDateBoundReturnsOnlyRowsFromThatDateInTimeOrder()
        {
            await SeedAsync();
            var series = await Accounts().SnapshotSeriesAsync(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));

            Assert.Single(series);
            Assert.Equal("IG-1", series[0].AccountId);
            Assert.Equal(1100m, series[0].Value);
            Assert.Equal("GBP", series[0].Currency);
        }

        [Fact]
        public async Task EveryRowCarriesItsOwnCurrencyEquityFallsBackToBalanceAndNoBoundReturnsAll()
        {
            await SeedAsync();
            var all = await Accounts().SnapshotSeriesAsync();

            Assert.Equal(3, all.Count);
            Assert.True(all[0].Ts < all[1].Ts && all[1].Ts < all[2].Ts, "rows come back oldest first");

            Assert.Equal("GBP", all[0].Currency);          // read from the row, not a literal default
            Assert.Equal(1000m, all[0].Value);             // equity wins when present
            Assert.Equal("USD", all[1].Currency);
            Assert.Equal(TradingEnvironment.Demo.ToString(), all[1].Environment);
            Assert.Equal(40m, all[1].Value);               // equity absent -> balance
            Assert.Equal("GBP", all[2].Currency);
            Assert.Equal(1100m, all[2].Value);
        }

        [Fact]
        public async Task TheDateBoundIsAnIndexSeekNotATableScan()
        {
            await SeedAsync();
            await using var conn = await Db.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"EXPLAIN QUERY PLAN SELECT ts, venue, environment, account_id, COALESCE(equity, balance, 0),
                                       COALESCE(json_extract(json, '$.BaseCurrency'), 'USD')
                                FROM account_snapshots WHERE ts >= $f ORDER BY ts";
            cmd.Parameters.AddWithValue("$f", "2026-12-01T00:00:00.0000000Z");
            var plan = new List<string>();
            await using (var reader = await cmd.ExecuteReaderAsync())
                while (await reader.ReadAsync()) plan.Add(reader.GetString(3));

            Assert.Contains(plan, line => line.Contains("SEARCH account_snapshots", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(plan, line => line.Contains("SCAN account_snapshots", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task TheOldOrFormIsWhatScannedTheTable()
        {
            await SeedAsync();
            await using var conn = await Db.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"EXPLAIN QUERY PLAN SELECT ts FROM account_snapshots WHERE ($f IS NULL OR ts >= $f) ORDER BY ts";
            cmd.Parameters.AddWithValue("$f", "2026-12-01T00:00:00.0000000Z");
            var plan = new List<string>();
            await using (var reader = await cmd.ExecuteReaderAsync())
                while (await reader.ReadAsync()) plan.Add(reader.GetString(3));

            // Pins the reason the predicate was rewritten: the OR form cannot seek the index.
            Assert.Contains(plan, line => line.Contains("SCAN account_snapshots", StringComparison.OrdinalIgnoreCase));
        }
    }
}
