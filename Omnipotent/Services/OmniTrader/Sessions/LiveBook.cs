using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Persistence;

namespace Omnipotent.Services.OmniTrader.Sessions
{
    /// <summary>
    /// What a live deployment believes it holds and has working at the venue, saved whenever either changes.
    /// A restart used to rebuild the session with its equity as cash, no position and no orders, so once armed
    /// the strategy bought again on top of the coins it already held and no pause or stop could sell them.
    /// </summary>
    public sealed class LiveBook
    {
        public string DeploymentId { get; set; } = "";
        public DateTime UpdatedUtc { get; set; }
        public decimal Quote { get; set; }
        /// <summary>Single-symbol sessions: base units, including any the deployment was started with.</summary>
        public decimal Base { get; set; }
        /// <summary>Open positions by symbol.</summary>
        public Dictionary<string, PaperBookPosition> Positions { get; set; } = new();
        public LiveDeskState Desk { get; set; } = new();

        public bool HasExposure => Positions.Values.Any(p => p.Qty != 0m) || Desk.HasWork;

        /// <summary>The holdings and working orders in words, for messages.</summary>
        public string Describe()
        {
            var parts = Positions.Values.Where(p => p.Qty != 0m).Select(p => $"{p.Qty:0.########} {p.Symbol} held").ToList();
            int working = Desk.Orders.Count + Desk.Unknown.Count;
            if (working > 0) parts.Add($"{working} order(s) not yet settled");
            return string.Join(", ", parts);
        }

        internal static PaperBookPosition Copy(Position p) => new() { Symbol = p.Symbol, Qty = p.Qty, AveragePrice = p.AveragePrice, OpenedUtc = p.OpenedUtc };

        internal static Position? ToPosition(PaperBookPosition? p) => p is not { Qty: not 0m } ? null
            : new Position { Symbol = p.Symbol, Qty = p.Qty, AveragePrice = p.AveragePrice, OpenedUtc = p.OpenedUtc };
    }

    /// <summary>The orders a <see cref="LiveOrderDesk"/> follows, as saved in the <see cref="LiveBook"/>.</summary>
    public sealed class LiveDeskState
    {
        public List<LiveOrderState> Orders { get; set; } = new();
        /// <summary>Orders on their way to the venue, or sent with no answer: looked up after a restart, never re-sent.</summary>
        public List<LiveOrderState> Unknown { get; set; } = new();
        public List<LiveBracketState> Brackets { get; set; } = new();
        /// <summary>A pause or trip left its closing order working; what comes of it is still to be judged.</summary>
        public bool Closing { get; set; }

        public bool HasWork => Orders.Count + Unknown.Count + Brackets.Count > 0;
    }

    public sealed class LiveOrderState
    {
        public string Id { get; set; } = "";
        public string? ExchangeOrderId { get; set; }
        public DateTime PlacedUtc { get; set; }
        public OrderRequest Request { get; set; } = null!;
        /// <summary>What the ledger has booked of it.</summary>
        public decimal BookedQty { get; set; }
        public decimal BookedFee { get; set; }
        /// <summary>The entry (its exchange id) whose bracket this order closes; null for the strategy's own orders.</summary>
        public string? Closes { get; set; }
        public bool Cancelled { get; set; }
        /// <summary>Still on its way out: not answered, and perhaps not admitted by the firm's limits yet.</summary>
        [Newtonsoft.Json.JsonIgnore] public bool OnItsWay { get; set; }
    }

    /// <summary>An entry's stop and take-profit, and how far they have been carried out.</summary>
    public sealed class LiveBracketState
    {
        public string ParentId { get; set; } = "";
        public string ParentIntentId { get; set; } = "";
        public string Symbol { get; set; } = "";
        public OrderSide EntrySide { get; set; }
        /// <summary>The leg the venue holds: the stop when both were asked for.</summary>
        public OrderType LegType { get; set; }
        public decimal? StopLoss { get; set; }
        public decimal? TakeProfit { get; set; }
        public DateTime PlacedUtc { get; set; }
        /// <summary>When the entry went on: a market order when it was placed, any other when its first
        /// fill was seen. Prices printed before it say nothing about the take-profit.</summary>
        public DateTime? EnteredUtc { get; set; }
        public decimal FilledQty { get; set; }
        /// <summary>Closed by this bracket's own orders: venue legs, replaced stops, take-profit exits.</summary>
        public decimal LegFilledQty { get; set; }
        /// <summary>Closed by other orders (a strategy exit, a rebalance), so no longer this bracket's to close.</summary>
        public decimal ReducedBy { get; set; }
        /// <summary>The <see cref="ReducedBy"/> the resting legs were sized for.</summary>
        public decimal LegReducedBy { get; set; }
        public decimal Remaining => Math.Max(0m, FilledQty - LegFilledQty - ReducedBy);
        /// <summary>The take-profit was reached: the stop comes off and the rest is closed, however many passes it takes.</summary>
        public bool ExitPending { get; set; }
        public string? ExitId { get; set; }
        /// <summary>The exit is being carried out right now (stop coming off, market order going out).</summary>
        [Newtonsoft.Json.JsonIgnore] public bool ExitUnderWay { get; set; }
        /// <summary>The leg came off to be cut down and its smaller replacement has not been accepted yet.</summary>
        public bool StopPending { get; set; }
        /// <summary>Passes in a row whose replacement was refused; from the third on, retries are spaced out
        /// (a rest below the venue's minimum size is refused every time).</summary>
        public int Refusals { get; set; }
        public DateTime RetryUtc { get; set; }
        public bool ParentClosed { get; set; }
        public bool CheckedAfterClose { get; set; }
        public List<string> LegIds { get; set; } = new();
        public int Lookups { get; set; }
        public bool LegMissing { get; set; }
        public bool Done { get; set; }
        public OrderSide ExitSide => EntrySide == OrderSide.Buy ? OrderSide.Sell : OrderSide.Buy;

        internal LiveBracketState Clone()
        {
            var copy = (LiveBracketState)MemberwiseClone();
            copy.LegIds = LegIds.ToList();
            return copy;
        }
    }

    /// <summary>Live books live in the document table (collection "live-books"), one per deployment.</summary>
    public sealed class LiveBookStore
    {
        private readonly DocumentStore<LiveBook> store;

        public LiveBookStore(OmniTraderDb db)
        {
            store = new DocumentStore<LiveBook>(db, "live-books", b => b.DeploymentId, b => new DocumentKeys(K1: b.DeploymentId, T1: b.UpdatedUtc));
        }

        public Task SaveAsync(LiveBook book, CancellationToken ct = default) => store.UpsertAsync(book, ct);

        /// <summary>The book and another write in one transaction.</summary>
        internal Task SaveWithAsync(LiveBook book, Func<SqliteConnection, SqliteTransaction, Task> alongside, CancellationToken ct)
            => store.UpsertWithAsync(book, alongside, ct);

        /// <summary>Null only when none was ever saved: one that is there but cannot be read throws, so it is
        /// never taken for a flat deployment.</summary>
        public async Task<LiveBook?> GetAsync(string deploymentId, CancellationToken ct = default)
        {
            var book = await store.GetAsync(deploymentId, ct);
            if (book == null && await store.CountAsync(new DocumentQuery { K1 = deploymentId }, ct) > 0)
                throw new InvalidDataException($"The saved live book of {deploymentId} cannot be read.");
            return book;
        }

        public Task<bool> DeleteAsync(string deploymentId, CancellationToken ct = default) => store.DeleteAsync(deploymentId, ct);
    }

    /// <summary>
    /// Saves one session's live book after each change, in order. A failed save is reported and tried again at
    /// the next change; it never stops an order.
    /// </summary>
    internal sealed class LiveBookKeeper
    {
        private readonly LiveBookStore store;
        private readonly Func<LiveBook> capture;
        private readonly Action<string, Exception?> err;
        private readonly SemaphoreSlim gate = new(1, 1);
        private string? lastSaved;

        public LiveBookKeeper(LiveBookStore store, Func<LiveBook> capture, Action<string, Exception?> err)
        {
            this.store = store;
            this.capture = capture;
            this.err = err;
        }

        public async Task SaveAsync()
        {
            await gate.WaitAsync();
            try
            {
                // Captured under the gate, so an older picture can never replace a newer one.
                var at = DateTime.UtcNow;
                var book = capture();
                string body = Newtonsoft.Json.JsonConvert.SerializeObject(book, DocumentStore<LiveBook>.Json);
                if (body == lastSaved) return;
                book.UpdatedUtc = at;
                await store.SaveAsync(book);
                lastSaved = body;
            }
            catch (Exception ex) { err("the live book could not be saved; a restart now would miss the latest change", ex); }
            finally { gate.Release(); }
        }

        /// <summary>
        /// Stores an order's row and the book that has it on its way in one commit instead of two. Unlike
        /// <see cref="SaveAsync"/> it throws when it could not: the caller decides what that means for the order.
        /// </summary>
        public async Task SaveWithAsync(Func<SqliteConnection, SqliteTransaction, Task> row, CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            try
            {
                // As in SaveAsync: captured under the gate, and before the database's write lock is asked for.
                var at = DateTime.UtcNow;
                var book = capture();
                string body = Newtonsoft.Json.JsonConvert.SerializeObject(book, DocumentStore<LiveBook>.Json);
                book.UpdatedUtc = at;
                await store.SaveWithAsync(book, row, ct);
                lastSaved = body;
            }
            finally { gate.Release(); }
        }
    }
}
