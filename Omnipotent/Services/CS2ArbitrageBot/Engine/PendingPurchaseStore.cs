using Newtonsoft.Json;
using Omnipotent.Services.CS2ArbitrageBot.CSFloat;
using Omnipotent.Services.CS2ArbitrageBot.Steam;

namespace Omnipotent.Services.CS2ArbitrageBot.Engine
{
    /// <summary>A purchase CSFloat was (or was about to be) asked for, with what is needed to record it as a position.</summary>
    public sealed class PendingPurchase
    {
        public CSFloatListing Listing { get; set; } = new();
        public OpportunityEvaluation Evaluation { get; set; } = new();
        /// <summary>Kept beside the evaluation, which leaves its plan out of its JSON.</summary>
        public ExitPlan? ExitPlan { get; set; }
        public SteamOrderBook? Book { get; set; }
        public DateTime AskedUtc { get; set; }
    }

    /// <summary>
    /// One file per purchase from just before the request until its outcome is known and saved, so a process that dies
    /// in between settles it at the next start instead of forgetting money it may have spent.
    /// </summary>
    public sealed class PendingPurchaseStore
    {
        private readonly string? directory;

        /// <param name="directory">Null keeps nothing (tests and dry runs).</param>
        public PendingPurchaseStore(string? directory) { this.directory = directory; }

        private string PathFor(string listingId) =>
            Path.Combine(directory!, string.Join("-", listingId.Split(Path.GetInvalidFileNameChars())) + ".json");

        /// <summary>Written directly, not through the shared file queue: the listing can be sniped while it waits there.</summary>
        public void Save(PendingPurchase purchase)
        {
            if (directory == null) return;
            Directory.CreateDirectory(directory);
            string path = PathFor(purchase.Listing.Id);
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(purchase, Formatting.Indented));
            File.Move(temp, path, overwrite: true);
        }

        public void Remove(string listingId)
        {
            if (directory != null && Directory.Exists(directory)) File.Delete(PathFor(listingId));
        }

        /// <summary>Every saved purchase. A file that cannot be read is reported and left where it is.</summary>
        public List<PendingPurchase> Load(Action<string, Exception> unreadable)
        {
            var purchases = new List<PendingPurchase>();
            if (directory == null || !Directory.Exists(directory)) return purchases;
            foreach (string path in Directory.GetFiles(directory, "*.json"))
            {
                try
                {
                    var purchase = JsonConvert.DeserializeObject<PendingPurchase>(File.ReadAllText(path));
                    if (string.IsNullOrEmpty(purchase?.Listing?.Id) || purchase.Evaluation == null) throw new FormatException("The record names no listing.");
                    purchase.Evaluation.ExitPlan = purchase.ExitPlan;
                    purchases.Add(purchase);
                }
                catch (Exception ex) { unreadable(path, ex); }
            }
            return purchases;
        }
    }
}
