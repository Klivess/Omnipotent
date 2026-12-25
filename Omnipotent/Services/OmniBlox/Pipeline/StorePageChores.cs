using System.Globalization;
using System.Security.Cryptography;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniBlox.Agents;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Marketing;
using Omnipotent.Services.OmniBlox.Roblox;

namespace Omnipotent.Services.OmniBlox.Pipeline
{
    /// <summary>The questionnaire could not be answered this time (the model's answers stayed incomplete, or Roblox refused them).</summary>
    public sealed class QuestionnaireException : Exception
    {
        public QuestionnaireException(string message) : base(message) { }
    }

    /// <summary>
    /// The Creator Dashboard chores around a launch, done by the studio: an abandoned game's products in a reused
    /// experience come off sale (API key), and the experience icon, store thumbnails and Roblox's maturity
    /// questionnaire are done with the owner's Roblox session (no API key can do them). Each runs at launch and again
    /// from housekeeping until it is done, waiting longer after each failure. The owner is asked only for what needs
    /// a person: a session to act with (once), a session Roblox signed out, a questionnaire Roblox would rate Restricted
    /// or keeps refusing, or a chore Roblox keeps refusing for a day.
    /// </summary>
    public static partial class StorePageChores
    {
        public static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(5);
        public static readonly TimeSpan MaxRetry = TimeSpan.FromHours(6);
        /// <summary>How long a chore may keep failing before the owner hears about it.</summary>
        public static readonly TimeSpan EscalateAfter = TimeSpan.FromHours(24);
        public const string SessionKey = "roblox-session";

        private const string IconPrefix = "icon:", QuestionnairePrefix = "questionnaire:", ProductsPrefix = "products:";
        internal const string RetirePrefix = "retire:";
        public static string IconKey(string gameId) => IconPrefix + gameId;
        public static string QuestionnaireKey(string gameId) => QuestionnairePrefix + gameId;
        public static string RetireKey(long productId) => RetirePrefix + productId.ToString(CultureInfo.InvariantCulture);
        public static string ProductsKey(string gameId) => ProductsPrefix + gameId;

        /// <summary>The game a store-page chore is for; null for the ones that are not a game's own.</summary>
        internal static string? GameOf(string key) =>
            new[] { IconPrefix, QuestionnairePrefix, ProductsPrefix }.FirstOrDefault(p => key.StartsWith(p, StringComparison.Ordinal)) is { } prefix ? key[prefix.Length..] : null;

        internal const string SessionHint =
            "To have OmniBlox do this itself, now and for every later game, connect the Roblox account that owns the experiences once: OmniBlox dashboard → Roblox account → Connect, " +
            "then type the code into Roblox's Quick Log In (Account Settings → Quick Log In) on a device signed in to that account, on the same network as the server.";

        // ─────────────── housekeeping ───────────────

        /// <summary>Finishes whatever launches left: products still on sale, icons, thumbnails and questionnaires (and the owner tasks older launches filed for them).</summary>
        public static async Task SweepAsync(StudioContext ctx, CancellationToken ct)
        {
            await ctx.ChoreGate.WaitAsync(ct);
            try { await SweepLockedAsync(ctx, ct); }
            finally { ctx.ChoreGate.Release(); }
        }

        private static async Task SweepLockedAsync(StudioContext ctx, CancellationToken ct)
        {
            await RetirePendingAsync(ctx, ct);
            if (ctx.Cloud.HasKey)
                foreach (var key in ctx.Store.Read(s => s.Studio.Chores.Keys.Where(k => k.StartsWith(ProductsPrefix, StringComparison.Ordinal)).ToList()))
                    await ProductsAsync(ctx, key[ProductsPrefix.Length..], ct);

            var games = ctx.Store.Read(s => s.Games.Values.Where(g => g.Stage is GameStage.Live or GameStage.Sunset && g.Slot != null).Select(g => g.GameId).ToList());
            bool? modelUp = null;
            foreach (var gameId in games)
            {
                ct.ThrowIfCancellationRequested();
                if (IconPending(ctx, ctx.Game(gameId)!)) await IconAsync(ctx, gameId, ct);
                if (QuestionnairePending(ctx.Game(gameId)!))
                {
                    // Only answering takes the model; asking Roblox about answers already sent does not.
                    if (CurrentAnswers(ctx.Game(gameId)!) is not { Published: true }) modelUp ??= (await ctx.Llm.CheckAvailableAsync(ct)).Ok;
                    if (modelUp != false) await QuestionnaireAsync(ctx, gameId, ct);
                }
            }

            // A session Roblox signed out: the task goes once a session works again.
            if (ctx.Session is { HasSession: true } session && ctx.Store.Read(s => s.Studio.OwnerTasks.Any(t => t.Status == OwnerTaskStatus.Open && t.DedupeKey == SessionKey)) && Due(ctx, SessionKey))
            {
                try
                {
                    await session.GetSignedInUserAsync(ct);
                    Succeeded(ctx, SessionKey);
                }
                catch (RobloxSessionException) { Failed(ctx, SessionKey, "still signed out"); }
                catch (Exception ex) when (ex is RobloxApiException or HttpRequestException or TimeoutException or Newtonsoft.Json.JsonException) { Failed(ctx, SessionKey, ex.Message); }
            }
        }

        // ─────────────── products off sale ───────────────

        /// <summary>
        /// A slot is reused after its game was abandoned, and that game may have created passes and products there
        /// before it stopped (a launch that failed late). Left alone they would sell on the new game's page and grant
        /// nothing, so they come off sale. Never blocks the launch: what Roblox refuses is retried from housekeeping.
        /// </summary>
        public static async Task RetireStaleProductsAsync(StudioContext ctx, ExperienceSlot slot, CancellationToken ct)
        {
            var stale = ctx.Store.Read(s => s.Games.Values
                .Where(g => g.Stage == GameStage.Abandoned && g.Slot?.UniverseId == slot.UniverseId)
                .SelectMany(g => g.Products.Where(p => p.RobloxId != null && NotYetOffSale(s, p)).Select(p => (Game: g.GameId, Product: OmniBloxStore.Clone(p))))
                .ToList());
            foreach (var (oldGame, product) in stale) await RetireAsync(ctx, oldGame, product, slot.UniverseId, ct);
        }

        /// <summary>Still on sale as far as the studio knows: never retired, or marked retired by an older studio that filed an owner task because Roblox refused.</summary>
        private static bool NotYetOffSale(OmniBloxState s, ProductRecord p) =>
            !p.Retired || p.RetiredUtc == null && s.Studio.OwnerTasks.Any(t => t.Status == OwnerTaskStatus.Open && t.DedupeKey == RetireKey(p.RobloxId!.Value));

        /// <summary>Retries the products a launch could not take off sale (its chores and the owner tasks older launches filed).</summary>
        private static async Task RetirePendingAsync(StudioContext ctx, CancellationToken ct)
        {
            if (!ctx.Cloud.HasKey) return;
            var pending = ctx.Store.Read(s =>
            {
                var keys = s.Studio.Chores.Keys.Concat(s.Studio.OwnerTasks.Where(t => t.Status == OwnerTaskStatus.Open).Select(t => t.DedupeKey))
                    .Where(k => k.StartsWith(RetirePrefix, StringComparison.Ordinal)).Distinct().ToList();
                var found = new List<(string Key, string? Game, ProductRecord? Product, long? Universe)>();
                foreach (var key in keys)
                {
                    long id = long.TryParse(key[RetirePrefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) ? parsed : 0;
                    var owner = s.Games.Values.FirstOrDefault(g => g.Products.Any(p => p.RobloxId == id) || g.DroppedProducts.Any(p => p.RobloxId == id));
                    var product = owner?.Products.FirstOrDefault(p => p.RobloxId == id) ?? owner?.DroppedProducts.First(p => p.RobloxId == id);
                    // The experience it sells in: its own game's, else the game that took the experience over (the task's).
                    // A product its game dropped sells where it was dropped, wherever the game is now.
                    long? universe = product?.DroppedFromUniverse ?? owner?.Slot?.UniverseId ?? s.Game(s.Studio.OwnerTasks.FirstOrDefault(t => t.DedupeKey == key)?.GameId)?.Slot?.UniverseId;
                    found.Add((key, owner?.GameId, product == null ? null : OmniBloxStore.Clone(product), universe));
                }
                return found;
            });
            foreach (var (key, game, product, universe) in pending)
            {
                if (game == null || product == null || universe == null || product.RetiredUtc != null)
                {
                    Succeeded(ctx, key); // nothing left to take off sale
                    continue;
                }
                if (Due(ctx, key)) await RetireAsync(ctx, game, product, universe.Value, ct);
            }
        }

        private static async Task RetireAsync(StudioContext ctx, string oldGame, ProductRecord product, long universeId, CancellationToken ct)
        {
            string key = RetireKey(product.RobloxId!.Value);
            string what = product.Kind == ProductKind.GamePass ? "game pass" : "developer product";
            bool dropped = ctx.Game(oldGame)?.DroppedProducts.Any(p => p.RobloxId == product.RobloxId) == true;
            string left = dropped ? "The game's agent left this " + what : "An abandoned game left this " + what;
            // Only "not for sale": the old name and description are not sent again.
            var spec = new ProductSpec { Name = product.Name, Description = "", PriceRobux = Math.Max(1, product.PriceRobux), IsForSale = false, OnlySaleState = true };
            try
            {
                if (product.Kind == ProductKind.GamePass) await ctx.Cloud.UpdateGamePassAsync(universeId, product.RobloxId.Value, spec, ct);
                else await ctx.Cloud.UpdateDeveloperProductAsync(universeId, product.RobloxId.Value, spec, ct);
            }
            catch (RobloxApiException ex) when (ex.IsNotFound)
            {
                // Already gone.
            }
            catch (Exception ex) when (ex is RobloxApiException or HttpRequestException or TimeoutException)
            {
                var state = Failed(ctx, key, ex.Message);
                ctx.Event(EventLevel.Warning, "launch.retire", $"Could not take \"{product.Name}\" off sale yet ({ex.Message}); retrying {RetryIn(state, ctx.Clock())}.", oldGame);
                if (Stuck(state, ctx.Clock()))
                    ctx.Store.Mutate(s => s.FileOwnerTask(OwnerTaskKind.Other, key, $"Take \"{product.Name}\" off sale",
                        $"{left} (id {product.RobloxId}) on sale in experience {universeId}, and Roblox has refused to change it since {state.FirstFailureUtc:yyyy-MM-dd HH:mm} UTC ({ex.Message}). " +
                        "The studio keeps trying; if it is urgent, set it to not for sale in the Creator Dashboard.", oldGame, ctx.Clock()));
                return;
            }
            ctx.Update(oldGame, g =>
            {
                // A dropped product brought back while this ran is a current one again: the next update puts it on sale.
                if ((dropped ? g.DroppedProducts : g.Products).FirstOrDefault(p => p.RobloxId == product.RobloxId) is { } p) { p.Retired = true; p.RetiredUtc = ctx.Clock(); }
            });
            Succeeded(ctx, key);
            ctx.Event(EventLevel.Info, "launch.retired", $"Took \"{product.Name}\" ({(dropped ? "left out of the game's products" : "from an abandoned game")} in experience {universeId}) off sale.", oldGame);
        }

        // ─────────────── a live game's changed products ───────────────

        /// <summary>An update just went out: the products it changed are owed to Roblox (<see cref="ProductsAsync"/>), whatever happens next.</summary>
        internal static void QueueProducts(StudioContext ctx, string gameId) => ctx.Store.Mutate(s =>
        {
            s.Studio.Chores[ProductsKey(gameId)] = new ChoreState();
            s.MarkStudio();
        });

        /// <summary>
        /// Puts a live game's changed products on Roblox once the build with them is out: names, prices, and on sale,
        /// which brings back one that was dropped and taken off sale. What Roblox refuses is retried from housekeeping
        /// and never holds an update back. True when nothing is left to change.
        /// </summary>
        public static async Task<bool> ProductsAsync(StudioContext ctx, string gameId, CancellationToken ct)
        {
            string key = ProductsKey(gameId);
            var game = ctx.Game(gameId);
            var changed = game is { Stage: GameStage.Live, Slot: not null }
                ? game.Products.Where(p => p.RobloxId != null && p.SyncedUtc == null && !p.Retired).ToList()
                : new List<ProductRecord>();
            if (changed.Count == 0)
            {
                Succeeded(ctx, key);
                return true;
            }
            if (!Due(ctx, key)) return false;

            long universe = game!.Slot!.UniverseId;
            var refused = new List<string>();
            foreach (var product in changed)
            {
                // No picture: the one it was created with stays.
                var spec = new ProductSpec
                {
                    Name = product.Name.Length <= 50 ? product.Name : product.Name[..50],
                    Description = product.Description.Length <= 900 ? product.Description : product.Description[..900],
                    PriceRobux = product.PriceRobux,
                    IsForSale = true,
                };
                try
                {
                    if (product.Kind == ProductKind.GamePass) await ctx.Cloud.UpdateGamePassAsync(universe, product.RobloxId!.Value, spec, ct);
                    else await ctx.Cloud.UpdateDeveloperProductAsync(universe, product.RobloxId!.Value, spec, ct);
                    ctx.Update(gameId, g => { if (g.Products.FirstOrDefault(p => p.RobloxId == product.RobloxId) is { } p) p.SyncedUtc = ctx.Clock(); });
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
                {
                    refused.Add($"\"{product.Name}\" ({(ex is OperationCanceledException ? "Roblox timed out" : ex.Message)})");
                }
            }
            if (refused.Count == 0)
            {
                Succeeded(ctx, key);
                ctx.Event(EventLevel.Info, "products.updated", $"Updated {changed.Count} product(s) on Roblox: {string.Join(", ", changed.Select(p => p.Name))}.", gameId);
                return true;
            }
            string problem = string.Join("; ", refused);
            var state = Failed(ctx, key, problem);
            ctx.Event(EventLevel.Warning, "products.updated", $"Could not update products on Roblox yet: {problem}; retrying {RetryIn(state, ctx.Clock())}.", gameId);
            if (Stuck(state, ctx.Clock()))
                ctx.Store.Mutate(s => s.FileOwnerTask(OwnerTaskKind.Other, key, $"Update the products of \"{game.DisplayTitle}\" on Roblox",
                    $"The live game lists them, but Roblox has refused to change them in experience {universe} since {state.FirstFailureUtc:yyyy-MM-dd HH:mm} UTC: {problem}\n" +
                    "The studio keeps trying; until it works they may have an old price or not be for sale.", gameId, ctx.Clock()));
            return false;
        }

        // ─────────────── icon and store thumbnails ───────────────

        private static string? IconPath(StudioContext ctx, GameDossier game) =>
            game.Store.IconFile is { } file && File.Exists(Path.Combine(ctx.Store.MediaDirectory(game.GameId), file)) ? Path.Combine(ctx.Store.MediaDirectory(game.GameId), file) : null;

        private static bool IconPending(StudioContext ctx, GameDossier game) =>
            game.Slot != null && (IconPath(ctx, game) is { } path && Hash(File.ReadAllBytes(path)) != game.Publish.IconUploadedHash || StoreThumbnails(ctx, game).Owed.Count > 0);

        /// <summary>
        /// The game's thumbnails, and those not on the store page yet: new ones and remade ones (by content), in file
        /// order. Only the session's upload puts them on the store page; the homepage-thumbnail API an older launch used
        /// does not (its images are homepage candidates, shown nowhere until a personalization is set up).
        /// </summary>
        private static (List<(string Name, string Hash)> All, List<(string Name, string Hash)> Owed) StoreThumbnails(StudioContext ctx, GameDossier game)
        {
            string dir = ctx.Store.MediaDirectory(game.GameId);
            var all = game.Store.ThumbnailFiles.Where(f => File.Exists(Path.Combine(dir, f))).Select(f => (Name: f, Hash: Hash(File.ReadAllBytes(Path.Combine(dir, f))))).ToList();
            var up = game.Publish.StoreThumbnails.Count > 0
                ? game.Publish.StoreThumbnails.Select(t => t.Hash).ToHashSet()
                : all.Take(game.Publish.StoreThumbnailsUploaded).Select(t => t.Hash).ToHashSet();
            return (all, all.Where(t => !up.Contains(t.Hash)).ToList());
        }

        /// <summary>Uploads the game's icon and the store thumbnails not on its store page yet through the owner's session. True when nothing is left to upload.</summary>
        public static async Task<bool> IconAsync(StudioContext ctx, string gameId, CancellationToken ct)
        {
            string key = IconKey(gameId);
            var game = ctx.Game(gameId)!;
            if (game.Slot is not { } slot) return false;
            string? iconPath = IconPath(ctx, game);
            byte[]? icon = iconPath == null ? null : File.ReadAllBytes(iconPath);
            bool iconOwed = icon != null && Hash(icon) != game.Publish.IconUploadedHash;
            var (thumbnails, owed) = StoreThumbnails(ctx, game);
            if (!iconOwed && owed.Count == 0)
            {
                Succeeded(ctx, key);
                return true;
            }

            var files = new List<string>();
            if (iconOwed) files.Add(game.Store.IconFile!);
            files.AddRange(owed.Select(t => t.Name));
            string what = (iconOwed, owed.Count) switch { (true, 0) => "icon", (true, _) => "icon and thumbnails", _ => "thumbnails" };
            string title = $"Upload the {what} for \"{game.Store.Title}\"";
            string manual = $"Upload the prepared file(s) in the Creator Dashboard for experience {slot.UniverseId}.";

            if (ctx.Session is not { HasSession: true } session)
            {
                ctx.Store.Mutate(s => s.FileOwnerTask(OwnerTaskKind.UploadIcon, key, title,
                    $"Roblox has no API key for an experience's icon or store thumbnails; they need a signed-in session. {manual}\n{SessionHint}", gameId, ctx.Clock(), files));
                return false;
            }
            if (!Due(ctx, key)) return false;
            string doing = "icon";
            try
            {
                if (iconOwed)
                {
                    await session.UploadGameIconAsync(slot.UniverseId, icon!, ct);
                    string hash = Hash(icon!);
                    ctx.Update(gameId, g => { g.Publish.IconUploadedHash = hash; g.Publish.IconUploadedUtc = ctx.Clock(); });
                }
                foreach (var (name, hash) in owed)
                {
                    doing = "thumbnail " + name;
                    long imageId = await session.UploadGameThumbnailAsync(slot.UniverseId, File.ReadAllBytes(Path.Combine(ctx.Store.MediaDirectory(gameId), name)), ct);
                    ctx.Update(gameId, g =>
                    {
                        // What an older studio only counted becomes a record first, so it is not uploaded again.
                        if (g.Publish.StoreThumbnails.Count == 0)
                            g.Publish.StoreThumbnails.AddRange(thumbnails.Take(g.Publish.StoreThumbnailsUploaded).Select(t => new StoreThumbnailRecord { File = t.Name, Hash = t.Hash, UploadedUtc = g.Publish.IconUploadedUtc ?? ctx.Clock() }));
                        g.Publish.StoreThumbnailsUploaded = 0;
                        g.Publish.StoreThumbnails.Add(new StoreThumbnailRecord { File = name, Hash = hash, ImageId = imageId, UploadedUtc = ctx.Clock() });
                    });
                }
            }
            catch (RobloxSessionException ex)
            {
                SessionRefused(ctx, ex);
                return false;
            }
            catch (Exception ex) when (ex is RobloxApiException or HttpRequestException or TimeoutException or IOException or Newtonsoft.Json.JsonException)
            {
                var state = Failed(ctx, key, ex.Message);
                ctx.Event(EventLevel.Warning, "store.icon", $"Roblox did not accept the {doing} yet ({ex.Message}); retrying {RetryIn(state, ctx.Clock())}.", gameId);
                if (Stuck(state, ctx.Clock()))
                    ctx.Store.Mutate(s => s.FileOwnerTask(OwnerTaskKind.UploadIcon, key, title,
                        $"Roblox has refused the upload since {state.FirstFailureUtc:yyyy-MM-dd HH:mm} UTC: {ex.Message}\nThe studio keeps trying. {manual}", gameId, ctx.Clock(), files));
                return false;
            }
            Succeeded(ctx, key);
            Succeeded(ctx, SessionKey);
            string uploaded = (iconOwed, owed.Count) switch
            {
                (true, 0) => "the icon",
                (true, var n) => $"the icon and {n} store thumbnail{(n == 1 ? "" : "s")}",
                (_, var n) => $"{n} store thumbnail{(n == 1 ? "" : "s")}",
            };
            ctx.Event(EventLevel.Success, "store.icon", $"Uploaded {uploaded} for \"{game.Store.Title}\" to experience {slot.UniverseId}; Roblox shows images once its moderation passes them.", gameId);
            return true;
        }

        // ─────────────── the session ───────────────

        /// <summary>Roblox no longer accepts the owner's session: one task to sign in again (every chore waits for it).</summary>
        internal static void SessionRefused(StudioContext ctx, RobloxSessionException ex)
        {
            ctx.Store.Mutate(s =>
            {
                bool filed = s.Studio.OwnerTasks.Any(t => t.Status == OwnerTaskStatus.Open && t.DedupeKey == SessionKey);
                s.FileOwnerTask(OwnerTaskKind.RobloxSession, SessionKey, "Sign OmniBlox in to Roblox again",
                    $"{ex.Message}\nUntil then the studio cannot create experiences, upload icons and thumbnails or answer the maturity questionnaire; everything waiting is done once the session works.\n{SessionHint}", null, ctx.Clock());
                if (!filed) s.AddEvent(EventLevel.Warning, "store.session", "Roblox refused the owner's session: " + ex.Message, null, ctx.Clock());
            });
        }

        // ─────────────── bookkeeping ───────────────

        internal static bool Due(StudioContext ctx, string key) =>
            ctx.Store.Read(s => !s.Studio.Chores.TryGetValue(key, out var c) || c.NextAttemptUtc == null || c.NextAttemptUtc <= ctx.Clock());

        /// <summary>A chore waiting out a failure is due now (the owner asked for it, or what it waited for arrived).</summary>
        internal static void MakeDue(StudioContext ctx, string key) => ctx.Store.Mutate(s =>
        {
            if (s.Studio.Chores.TryGetValue(key, out var c) && c.NextAttemptUtc != null) { c.NextAttemptUtc = null; s.MarkStudio(); }
        });

        internal static void Succeeded(StudioContext ctx, string key) => ctx.Store.Mutate(s =>
        {
            if (s.Studio.Chores.Remove(key)) s.MarkStudio();
            s.ResolveOwnerTasks(key, ctx.Clock());
        });

        /// <summary>Counts a failure and schedules the retry: 5 minutes, doubling up to 6 hours (or <paramref name="maxWait"/>).</summary>
        internal static ChoreState Failed(StudioContext ctx, string key, string error, TimeSpan? maxWait = null) => ctx.Store.Mutate(s =>
        {
            var now = ctx.Clock();
            if (!s.Studio.Chores.TryGetValue(key, out var c)) s.Studio.Chores[key] = c = new ChoreState();
            c.Failures++;
            c.FirstFailureUtc ??= now;
            c.LastError = error.Length <= 500 ? error : error[..500];
            c.NextAttemptUtc = now + TimeSpan.FromMinutes(Math.Min((maxWait ?? MaxRetry).TotalMinutes, FirstRetry.TotalMinutes * Math.Pow(2, Math.Min(10, c.Failures - 1))));
            s.MarkStudio();
            return new ChoreState { Failures = c.Failures, FirstFailureUtc = c.FirstFailureUtc, NextAttemptUtc = c.NextAttemptUtc, LastError = c.LastError };
        });

        private static bool Stuck(ChoreState state, DateTime now) => state.FirstFailureUtc is DateTime first && now - first >= EscalateAfter;

        internal static string RetryIn(ChoreState state, DateTime now) =>
            state.NextAttemptUtc is DateTime next ? $"in {Math.Max(1, (next - now).TotalMinutes):0} min" : "later";

        private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes))[..16];
    }
}
