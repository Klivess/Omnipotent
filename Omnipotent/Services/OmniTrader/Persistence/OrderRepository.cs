using Microsoft.Data.Sqlite;
using Omnipotent.Services.KliveAPI.Caching;
using Omnipotent.Services.OmniTrader.Contracts;

namespace Omnipotent.Services.OmniTrader.Persistence
{
    public sealed class OrderRepository
    {
        // Coarse per-table key (order writes carry only the order id, not always the
        // deployment): safe over-invalidation, never staleness.
        private const string CacheKey = "omnitrader:orders";
        private readonly OmniTraderDb db;

        public OrderRepository(OmniTraderDb db) { this.db = db; }

        public Task InsertAsync(OrderIntent intent, CancellationToken ct = default) => db.WithWriteLockAsync(async conn =>
        {
            await InsertAsync(conn, null, intent, ct);
            CacheDeps.Bump(CacheKey);
        }, ct);

        /// <summary>The row as part of a caller's transaction, who calls <see cref="NoteWritten"/> once that has ended.</summary>
        internal static async Task InsertAsync(SqliteConnection conn, SqliteTransaction? tx, OrderIntent intent, CancellationToken ct)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT INTO orders
                (id, deployment_id, intent_id, side, type, symbol, qty, limit_price, stop_price, status, placed_utc, exchange_order_id, error)
                VALUES ($id,$d,$i,$s,$t,$sym,$q,$lp,$sp,$st,$pu,$eo,$err)";
            cmd.Parameters.AddWithValue("$id", intent.Id);
            cmd.Parameters.AddWithValue("$d", intent.DeploymentId);
            cmd.Parameters.AddWithValue("$i", intent.IntentId);
            cmd.Parameters.AddWithValue("$s", intent.Request.Side.ToString().ToLowerInvariant());
            cmd.Parameters.AddWithValue("$t", intent.Request.Type.ToString());
            cmd.Parameters.AddWithValue("$sym", intent.Request.Symbol);
            cmd.Parameters.AddWithValue("$q", (double)intent.Request.Qty);
            cmd.Parameters.AddWithValue("$lp", (object?)(intent.Request.LimitPrice.HasValue ? (double)intent.Request.LimitPrice.Value : (double?)null) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sp", (object?)(intent.Request.StopPrice.HasValue ? (double)intent.Request.StopPrice.Value : (double?)null) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$st", intent.Status.ToString());
            cmd.Parameters.AddWithValue("$pu", intent.PlacedUtc.ToString("o"));
            cmd.Parameters.AddWithValue("$eo", (object?)intent.ExchangeOrderId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$err", (object?)intent.Error ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        internal static void NoteWritten() => CacheDeps.Bump(CacheKey);

        /// <summary>Whether the stored row with this order's id really is this order.</summary>
        internal async Task<bool> IsStoredAsync(OrderIntent intent, CancellationToken ct = default)
        {
            await using var conn = await db.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM orders WHERE id=$id AND deployment_id=$d AND intent_id=$i LIMIT 1";
            cmd.Parameters.AddWithValue("$id", intent.Id);
            cmd.Parameters.AddWithValue("$d", intent.DeploymentId);
            cmd.Parameters.AddWithValue("$i", intent.IntentId);
            return (await cmd.ExecuteScalarAsync(ct)) != null;
        }

        /// <param name="sentQty">The quantity that went out, when it may differ from the one the row was written with.</param>
        public Task UpdateStatusAsync(string id, OrderStatus status, string? exchangeOrderId = null, string? error = null, CancellationToken ct = default,
            decimal? sentQty = null)
            => db.WithWriteLockAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE orders SET status=$s, exchange_order_id=COALESCE($eo, exchange_order_id), error=COALESCE($err, error), qty=COALESCE($q, qty) WHERE id=$id";
            cmd.Parameters.AddWithValue("$s", status.ToString());
            cmd.Parameters.AddWithValue("$eo", (object?)exchangeOrderId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$err", (object?)error ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$q", (object?)(double?)sentQty ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct);
            CacheDeps.Bump(CacheKey);
        }, ct);

        public async Task<List<OrderRecord>> ListByDeploymentAsync(string deploymentId, int limit = 200, CancellationToken ct = default)
        {
            CacheDeps.NoteRead(CacheKey);
            await using var conn = await db.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM orders WHERE deployment_id=$d ORDER BY placed_utc DESC LIMIT $l";
            cmd.Parameters.AddWithValue("$d", deploymentId);
            cmd.Parameters.AddWithValue("$l", limit);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var output = new List<OrderRecord>();
            while (await reader.ReadAsync(ct)) output.Add(Map(reader));
            return output;
        }

        public async Task<List<OrderRecord>> ListOpenAsync(string deploymentId, CancellationToken ct = default)
        {
            CacheDeps.NoteRead(CacheKey);
            await using var conn = await db.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM orders WHERE deployment_id=$d AND status IN ('Pending','Open','PartiallyFilled')";
            cmd.Parameters.AddWithValue("$d", deploymentId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var output = new List<OrderRecord>();
            while (await reader.ReadAsync(ct)) output.Add(Map(reader));
            return output;
        }

        /// <summary>Per deployment: orders placed, filled and rejected, and the newest order's time.</summary>
        public async Task<Dictionary<string, OrderSummary>> SummariesAsync(CancellationToken ct = default)
        {
            CacheDeps.NoteRead(CacheKey);
            var map = new Dictionary<string, OrderSummary>(StringComparer.Ordinal);
            await using var conn = await db.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT deployment_id, COUNT(*),
                                       SUM(CASE WHEN status='Filled' THEN 1 ELSE 0 END),
                                       SUM(CASE WHEN status='Rejected' THEN 1 ELSE 0 END),
                                       MAX(placed_utc)
                                FROM orders GROUP BY deployment_id";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                map[reader.GetString(0)] = new OrderSummary
                {
                    Orders = reader.GetInt32(1),
                    Filled = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                    Rejected = reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                    LastPlacedUtc = reader.IsDBNull(4) ? null : DateTime.Parse(reader.GetString(4)).ToUniversalTime(),
                };
            }
            return map;
        }

        public async Task<bool> ExistsByIntentAsync(string deploymentId, string intentId, CancellationToken ct = default)
        {
            await using var conn = await db.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM orders WHERE deployment_id=$d AND intent_id=$i LIMIT 1";
            cmd.Parameters.AddWithValue("$d", deploymentId);
            cmd.Parameters.AddWithValue("$i", intentId);
            return (await cmd.ExecuteScalarAsync(ct)) != null;
        }

        /// <summary>A live deployment's order matching any of the venue order ids or the client
        /// reference. Reconciliation uses it to tell engine orders resting at the venue from ones
        /// nobody on the platform placed.</summary>
        public async Task<OrderRecord?> FindLiveAsync(IEnumerable<string?> exchangeOrderIds, string? intentId, CancellationToken ct = default)
        {
            var ids = exchangeOrderIds.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).Distinct().ToList();
            if (ids.Count == 0 && string.IsNullOrWhiteSpace(intentId)) return null;
            await using var conn = await db.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            var names = ids.Select((_, i) => $"$x{i}").ToList();
            for (int i = 0; i < ids.Count; i++) cmd.Parameters.AddWithValue(names[i], ids[i]);
            string byExchange = ids.Count == 0 ? "0" : $"o.exchange_order_id IN ({string.Join(",", names)})";
            cmd.CommandText = $@"SELECT o.* FROM orders o JOIN deployments d ON d.id = o.deployment_id
                WHERE d.mode = 'live' AND ({byExchange} OR ($i IS NOT NULL AND o.intent_id = $i)) LIMIT 1";
            cmd.Parameters.AddWithValue("$i", string.IsNullOrWhiteSpace(intentId) ? DBNull.Value : intentId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? Map(reader) : null;
        }

        /// <summary>Symbols live deployments have sent orders to the exchange for since a point in time.</summary>
        public async Task<List<string>> ListLiveSymbolsSinceAsync(DateTime sinceUtc, CancellationToken ct = default)
        {
            await using var conn = await db.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT DISTINCT o.symbol FROM orders o JOIN deployments d ON d.id = o.deployment_id
                WHERE d.mode = 'live' AND o.exchange_order_id IS NOT NULL AND o.placed_utc >= $s";
            cmd.Parameters.AddWithValue("$s", sinceUtc.ToUniversalTime().ToString("o"));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var symbols = new List<string>();
            while (await reader.ReadAsync(ct)) symbols.Add(reader.GetString(0));
            return symbols;
        }

        private static OrderRecord Map(SqliteDataReader r) => new OrderRecord
        {
            Id = r.GetString(r.GetOrdinal("id")),
            DeploymentId = r.GetString(r.GetOrdinal("deployment_id")),
            IntentId = r.GetString(r.GetOrdinal("intent_id")),
            Side = r.GetString(r.GetOrdinal("side")),
            Type = r.GetString(r.GetOrdinal("type")),
            Symbol = r.GetString(r.GetOrdinal("symbol")),
            Qty = (decimal)r.GetDouble(r.GetOrdinal("qty")),
            LimitPrice = r.IsDBNull(r.GetOrdinal("limit_price")) ? null : (decimal)r.GetDouble(r.GetOrdinal("limit_price")),
            StopPrice = r.IsDBNull(r.GetOrdinal("stop_price")) ? null : (decimal)r.GetDouble(r.GetOrdinal("stop_price")),
            Status = r.GetString(r.GetOrdinal("status")),
            PlacedUtc = DateTime.Parse(r.GetString(r.GetOrdinal("placed_utc"))).ToUniversalTime(),
            ExchangeOrderId = r.IsDBNull(r.GetOrdinal("exchange_order_id")) ? null : r.GetString(r.GetOrdinal("exchange_order_id")),
            Error = r.IsDBNull(r.GetOrdinal("error")) ? null : r.GetString(r.GetOrdinal("error"))
        };
    }

    public sealed class OrderSummary
    {
        public int Orders { get; init; }
        public int Filled { get; init; }
        public int Rejected { get; init; }
        public DateTime? LastPlacedUtc { get; init; }
    }

    public sealed class OrderRecord
    {
        public required string Id { get; init; }
        public required string DeploymentId { get; init; }
        public required string IntentId { get; init; }
        public required string Side { get; init; }
        public required string Type { get; init; }
        public required string Symbol { get; init; }
        public required decimal Qty { get; init; }
        public decimal? LimitPrice { get; init; }
        public decimal? StopPrice { get; init; }
        public required string Status { get; init; }
        public required DateTime PlacedUtc { get; init; }
        public string? ExchangeOrderId { get; init; }
        public string? Error { get; init; }
    }
}
