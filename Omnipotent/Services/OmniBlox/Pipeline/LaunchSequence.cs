using Omnipotent.Services.OmniBlox.Build;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Marketing;
using Omnipotent.Services.OmniBlox.Pipeline.Tools;
using Omnipotent.Services.OmniBlox.Rbx;
using Omnipotent.Services.OmniBlox.Roblox;

namespace Omnipotent.Services.OmniBlox.Pipeline
{
    public enum LaunchResult { Done, Waiting, BackToMarketing, BackToBuild, Failed }

    /// <summary>
    /// Publishes a game whose marketing is ready, one idempotent step at a time so a restart (or an owner
    /// task) can interrupt it anywhere: API key → experience (made now when none is free) → compliance → final build → engine tests →
    /// retire an earlier game's products left in the slot → products → the publish build (with product ids) →
    /// store page → the icon, store thumbnails and maturity questionnaire, which no API key can do, through the
    /// owner's Roblox session (<see cref="StorePageChores"/>; what cannot be done now is finished from housekeeping)
    /// → a maturity rating on Roblox (an unrated experience is unplayable) → publish → public. Nothing irreversible
    /// happens on Roblox (products) until the game has run clean in the engine and the owner has approved the launch.
    /// </summary>
    public static class LaunchSequence
    {
        private const string RatingStep = "maturity rating";
        private const string PublicOnceRated = "; the game goes public by itself once it is rated";

        public static async Task<(LaunchResult Result, string Message)> RunAsync(StudioContext ctx, string gameId, CancellationToken ct)
        {
            var now = ctx.Clock();
            void Step(string name) => ctx.Update(gameId, g => g.Publish.LastLaunchStep = name);
            // The owner held it (taken down or made private while launching): nothing goes on Roblox until they resume it.
            // They can do that while a step runs, so it is asked again before each change players would see.
            string? Held() => ctx.Game(gameId) is { Paused: true } paused ? paused.WaitingReason ?? "paused by the owner" : null;
            if (Held() is string heldAlready) return (LaunchResult.Waiting, heldAlready);
            bool waitedForRating = ctx.Game(gameId)!.Publish.LastLaunchStep == RatingStep; // read before the steps below replace it

            // 1. The key.
            Step("api key");
            if (!ctx.Cloud.HasKey)
            {
                ctx.Store.Mutate(s => s.FileOwnerTask(OwnerTaskKind.ApiKey, "apikey", "Add a Roblox Open Cloud API key",
                    "OmniBlox needs an Open Cloud API key in the OmniSetting OmniBlox_RobloxApiKey to publish games, create products, run engine tests, download models and read analytics. See Docs/omniblox.md for the permissions.", null, now));
                return (LaunchResult.Waiting, "waiting for the Roblox API key");
            }

            // 2. Somewhere to publish: the game's experience, a free one, or one the studio creates now.
            Step("experience slot");
            var slot = await Slots.EnsureAsync(ctx, gameId, ct);
            if (slot == null) return (LaunchResult.Waiting, "waiting for an experience: " + Slots.Unavailable(ctx, ask: true));

            // 3. Rules (cheap re-check: text may have changed since the marketer ran it).
            Step("compliance");
            var game = ctx.Game(gameId)!;
            var compliance = ComplianceChecker.Check(game.Store, game.Products, game.Brief);
            if (!compliance.Ok)
            {
                ctx.Update(gameId, g => { g.Store.ComplianceOk = false; g.Store.ComplianceNotes = compliance.Errors.Concat(compliance.Warnings).ToList(); g.Publish.LaunchRequestedUtc = null; });
                return (LaunchResult.BackToMarketing, "compliance failed: " + string.Join("; ", compliance.Errors));
            }

            // Waiting on the owner or on Roblox, nothing about the place changes: the final build is not redone every recheck.
            // The approval is asked only after the final build ran clean in Roblox's engine on this revision. After an update
            // that changed the Game Kit the build is redone first: it makes a new revision, and the owner approves that one.
            game = ctx.Game(gameId)!;
            bool buildStands = game.Build.LastBuildOk && game.Build.KitFingerprint == GameKit.Fingerprint && StageGates.EnginePassed(game);
            if (buildStands && !Approvals.LaunchApproved(ctx, game)
                && ctx.Store.Read(s => s.Studio.OwnerTasks.Any(t => t.Status == OwnerTaskStatus.Open && t.Kind == OwnerTaskKind.LaunchApproval && t.GameId == gameId)))
                return (LaunchResult.Waiting, "waiting for the owner's launch approval");
            if (buildStands && waitedForRating && Approvals.LaunchApproved(ctx, game))
            {
                Step(RatingStep);
                await StorePageChoresAsync(ctx, gameId, ct);
                if (await PlayerReach.RatingGateAsync(ctx, gameId, slot, ct) is string stillUnrated) return (LaunchResult.Waiting, stillUnrated + PublicOnceRated);
            }

            // 4. The final build and 5. the game running clean in Roblox's engine — before anything irreversible
            // happens on Roblox (a broken game used to get its products created and then bounce back to Build). A
            // pass in the local engine, which stood in before the key and slot existed, does not count here.
            Step("final build");
            var build = await BuildTools.RunBuildAsync(ctx, gameId, ct);
            if (!build.Ok) return (LaunchResult.BackToBuild, "the final build failed: " + BuildErrors(build));
            Step("engine tests");
            game = ctx.Game(gameId)!;
            if (!StageGates.EnginePassed(game))
            {
                var (engine, message) = await BuildTools.RunEngineTestsAsync(ctx, gameId, ct, build, requireRoblox: true);
                if (engine == null) return (LaunchResult.Failed, "the engine tests could not run: " + message);
                if (!engine.Ok && !TestStage.GameChecksPass(engine))
                {
                    ctx.Update(gameId, g => g.LastTest = new TestReport
                    {
                        Utc = ctx.Clock(), BuildRevision = engine.Revision, StaticOk = true, GeometryOk = true, EngineRan = true, EngineOk = false, EngineVersion = engine.Version, Engine = engine,
                        Summary = "Engine tests failed before launch: " + engine.Summary,
                        Issues = engine.Results.Where(r => !r.Ok && r.Phase != "kit").Select(r => new TestIssue { Severity = "error", Area = "engine " + r.Phase, Message = $"{r.Name}: {r.Detail}" })
                            .Concat(engine.Errors.Select(e => new TestIssue { Severity = "error", Area = "runtime " + e.Phase, Message = (e.File != null ? $"{e.File}{(e.Line is int l ? ":" + l : "")}: " : "") + e.Message })).ToList(),
                    });
                    return (LaunchResult.BackToBuild, "engine tests failed before launch: " + engine.Summary);
                }
            }

            // The launch approval: for this revision, this store page and these products — before anything happens on Roblox.
            Step("approval");
            game = ctx.Game(gameId)!;
            if (!Approvals.LaunchApproved(ctx, game))
            {
                var art = new List<string>();
                if (game.Store.IconFile != null) art.Add(game.Store.IconFile);
                art.AddRange(game.Store.ThumbnailFiles);
                if (!ctx.Store.Read(s => s.Studio.OwnerTasks.Any(t => t.Status == OwnerTaskStatus.Open && t.Kind == OwnerTaskKind.LaunchApproval && t.GameId == gameId)))
                    Approvals.RequestLaunch(ctx, gameId, slot, art.Distinct(), compliance.QuestionnaireNotes);
                return (LaunchResult.Waiting, "waiting for the owner's launch approval");
            }

            // From here on the launch changes the experience: not while the owner is taking it down (they may have since it started).
            using var gate = await ctx.EnterLaunchGateAsync(gameId, ct);
            if (Held() is string heldMeanwhile) return (LaunchResult.Waiting, heldMeanwhile);
            if (ctx.Game(gameId)!.Slot?.UniverseId != slot.UniverseId) return (LaunchResult.Waiting, "its experience changed during the launch; starting again there");

            // 6. An earlier game's products left in this experience come off sale.
            Step("retire old products");
            await StorePageChores.RetireStaleProductsAsync(ctx, slot, ct);

            // 7. Products exist on Roblox (ids are baked into the place's config). Those the owner took off sale when they
            // held the launch go back on sale with it.
            Step("products");
            ctx.Update(gameId, g =>
            {
                if (g.Paused || !g.Publish.HeldByOwner) return;
                foreach (var p in g.Products.Where(p => p.Retired && p.RobloxId != null)) { p.Retired = false; p.RetiredUtc = null; p.SyncedUtc = null; }
            });
            if (Held() is string heldBeforeProducts) return (LaunchResult.Waiting, heldBeforeProducts);
            var (productsChanged, refused) = await SyncProductsAsync(ctx, gameId, slot, all: false, ct);
            if (refused != null) return (LaunchResult.Waiting, refused);
            // A hold made while they synced stays: the owner's action takes them off sale again once this lets go.
            ctx.Update(gameId, g => { if (!g.Paused) g.Publish.HeldByOwner = false; });
            if (Held() is string heldAtProducts) return (LaunchResult.Waiting, heldAtProducts);

            // 8. The publish build: the same files (so the same revision, which the engine run above covers) with the
            // new product ids in its config.
            int revision = ctx.Game(gameId)!.Build.Revision;
            if (productsChanged)
            {
                Step("publish build");
                build = await BuildTools.RunBuildAsync(ctx, gameId, ct);
                if (!build.Ok) return (LaunchResult.BackToBuild, "the publish build failed: " + BuildErrors(build));
                if (ctx.Game(gameId)!.Build.Revision != revision) return (LaunchResult.Failed, "the game's files changed during the launch; starting the checks again");
            }
            ctx.Update(gameId, g =>
            {
                g.Publish.EngineTestedRevision = revision;
                if (g.Build.LastEngineRun is { Local: false } tested && tested.Revision == revision) { g.Publish.LastSavedVersion = tested.Version; g.Publish.LastSavedRevision = revision; }
            });

            // 9. Store page.
            Step("store page");
            game = ctx.Game(gameId)!;
            if (!game.Store.Applied)
            {
                await ctx.Cloud.UpdatePlaceAsync(slot.UniverseId, slot.PlaceId, Clip(game.Store.Title, ComplianceChecker.TitleMax), Clip(game.Store.Description, ComplianceChecker.DescriptionMax), ct);
                ctx.Update(gameId, g => g.Store.Applied = true);
            }

            // 10. What no API key can do — the icon, the store thumbnails and the maturity questionnaire — through the
            // owner's session. (Roblox's homepage-thumbnail API looks like it but is not: its images are homepage
            // candidates, shown nowhere until a personalization is set up, and never on the store page.) Never blocks
            // the launch: what is not done now is finished from housekeeping, and the owner is asked only when it needs them.
            Step("icon, thumbnails and questionnaire");
            await StorePageChoresAsync(ctx, gameId, ct);

            // 11. A maturity rating. Roblox lets nobody but the creator play an unrated experience, so going public
            // without one launches a game no player can open (the first launch did, and nothing noticed for four days).
            Step(RatingStep);
            if (await PlayerReach.RatingGateAsync(ctx, gameId, slot, ct) is string unrated) return (LaunchResult.Waiting, unrated + PublicOnceRated);

            // 12. Publish and 13. go public — unless the owner held the launch while this step ran.
            Step("publish");
            game = ctx.Game(gameId)!;
            if (Held() is string heldBeforePublish) return (LaunchResult.Waiting, heldBeforePublish);
            if (game.Publish.LastPublishedRevision != revision)
            {
                var published = await ctx.Cloud.PublishPlaceAsync(slot.UniverseId, slot.PlaceId, build.Compile.PlaceXml, isXml: true, publish: true, ct);
                ctx.Update(gameId, g =>
                {
                    g.Publish.LastPublishedVersion = published.VersionNumber;
                    g.Publish.LastPublishedRevision = revision;
                    g.Publish.FirstPublishedUtc ??= ctx.Clock();
                    g.Publish.LastPublishedUtc = ctx.Clock();
                });
            }
            Step("public");
            if (Held() is string heldBeforePublic) return (LaunchResult.Waiting, heldBeforePublic);
            await ctx.Cloud.UpdateUniverseAsync(slot.UniverseId, new UniverseUpdate
            {
                Visibility = "PUBLIC",
                DesktopEnabled = true,
                MobileEnabled = true,
                TabletEnabled = true,
                ConsoleEnabled = true,
            }, ct);
            bool launched = ctx.Store.Mutate(s =>
            {
                var g = s.Game(gameId)!;
                if (g.Paused && g.Publish.HeldByOwner) return false; // taken down or made private while Roblox was making it public
                g.Publish.IsPublic = true;
                g.Publish.WentPublicUtc = ctx.Clock();
                g.Publish.LastLaunchError = null;
                g.Stage = GameStage.Live;
                g.StageEnteredUtc = ctx.Clock();
                g.NextMaintenanceUtc = ctx.Clock().AddDays(2);
                g.WaitingReason = null;
                s.Studio.GamesLaunched++;
                s.ResolveOwnerTasks("approve:" + gameId, ctx.Clock());
                s.MarkStudio();
                s.Touch(g, ctx.Clock());
                s.AddEvent(EventLevel.Success, "game.launched", $"\"{g.Store.Title}\" is live (experience {slot.UniverseId}).", gameId, ctx.Clock());
                return true;
            });
            if (!launched)
            {
                await ctx.Cloud.UpdateUniverseAsync(slot.UniverseId, new UniverseUpdate { Visibility = "PRIVATE" }, ct);
                return (LaunchResult.Waiting, Held() ?? "held by the owner while it was going public");
            }
            // Public is not playable: ask Roblox now rather than at the next watch.
            try { await PlayerReach.CheckAsync(ctx, gameId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { ctx.Log($"[OmniBlox] {gameId}: reach check after launch: {ex.Message}"); }
            return (LaunchResult.Done, $"\"{game.Store.Title}\" is live");
        }

        /// <summary>
        /// Puts the game's products on Roblox: those not created or synced yet, or every one still on sale with
        /// <paramref name="all"/> (the owner's "update on Roblox"). Refused is set, and an owner task filed, when the API
        /// key may not.
        /// </summary>
        internal static async Task<(bool Changed, string? Refused)> SyncProductsAsync(StudioContext ctx, string gameId, ExperienceSlot slot, bool all, CancellationToken ct)
        {
            var game = ctx.Game(gameId)!;
            await DropLeftOutCreatesAsync(ctx, game, slot, ct);
            bool changed = false;
            byte[]? scene = null;
            bool rendered = false;
            foreach (var product in game.Products.Where(p => all ? !p.Retired : p.RobloxId == null || p.SyncedUtc == null))
            {
                // One render of the world for every product's icon: only the headline differs.
                if (!rendered) { scene = SceneForIcons(ctx, gameId); rendered = true; }
                byte[]? icon = ProductIcon(ctx, scene, product);
                string? iconHash = icon == null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(icon))[..16];
                var spec = new ProductSpec
                {
                    Name = Clip(product.Name, 50),
                    Description = Clip(product.Description, 900),
                    PriceRobux = product.PriceRobux,
                    IsForSale = true,
                    ImagePng = icon,
                };
                // An update sends the icon only when it changed (a create always does).
                var updateSpec = product.IconHash != null && product.IconHash == iconHash
                    ? new ProductSpec { Name = spec.Name, Description = spec.Description, PriceRobux = spec.PriceRobux, IsForSale = true }
                    : spec;
                try
                {
                    long id;
                    long? existing = product.RobloxId ?? (game.Publish.UnconfirmedCreates.FirstOrDefault(u => IsFor(u, product)) is { } unconfirmed ? await FindUnconfirmedAsync(ctx, gameId, slot, unconfirmed, ct) : null);
                    if (existing is long known)
                    {
                        if (product.Kind == ProductKind.GamePass) await ctx.Cloud.UpdateGamePassAsync(slot.UniverseId, known, product.RobloxId == null ? spec : updateSpec, ct);
                        else await ctx.Cloud.UpdateDeveloperProductAsync(slot.UniverseId, known, product.RobloxId == null ? spec : updateSpec, ct);
                        id = known;
                    }
                    else
                    {
                        await RecordCreateAsync(ctx, gameId, product, spec.Name);
                        try
                        {
                            id = product.Kind == ProductKind.GamePass
                                ? (await ctx.Cloud.CreateGamePassAsync(slot.UniverseId, spec, ct)).GamePassId
                                : (await ctx.Cloud.CreateDeveloperProductAsync(slot.UniverseId, spec, ct)).ProductId;
                        }
                        catch (RobloxApiException ex) when (Refused(ex))
                        {
                            ctx.Update(gameId, g => g.Publish.UnconfirmedCreates.RemoveAll(u => IsFor(u, product)));
                            throw;
                        }
                    }
                    if (id <= 0) throw new InvalidOperationException($"Roblox returned no id for {product.Name}");
                    ctx.Update(gameId, g =>
                    {
                        var p = g.Products.First(x => x.Key == product.Key);
                        p.RobloxId = id;
                        p.SyncedUtc = ctx.Clock();
                        g.Publish.UnconfirmedCreates.RemoveAll(u => IsFor(u, product));
                        if (icon != null) p.IconHash = iconHash;
                    });
                    changed = true;
                }
                catch (RobloxApiException ex) when (ex.IsAuth)
                {
                    ctx.Store.Mutate(s => s.FileOwnerTask(OwnerTaskKind.ApiKey, "apikey-products", "Give the API key game-pass and developer-product permissions",
                        $"Creating \"{product.Name}\" was refused: {ex.Message}", gameId, ctx.Clock()));
                    return (changed, "the API key cannot create products");
                }
            }
            return (changed, null);
        }

        private static bool IsFor(UnconfirmedCreate u, ProductRecord p) => u.Key == p.Key && u.Kind == p.Kind;

        /// <summary>
        /// Written to disk before the create is sent: whatever happens to the answer (none, an unreadable one, the service
        /// stopping or crashing), the next attempt looks for it on Roblox before making another.
        /// </summary>
        private static async Task RecordCreateAsync(StudioContext ctx, string gameId, ProductRecord product, string name)
        {
            var at = ctx.Clock();
            ctx.Update(gameId, g =>
            {
                g.Publish.UnconfirmedCreates.RemoveAll(u => IsFor(u, product));
                g.Publish.UnconfirmedCreates.Add(new UnconfirmedCreate { Key = product.Key, Kind = product.Kind, Name = name, Utc = at });
            });
            try { await ctx.Store.FlushAsync(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"could not save the game before creating \"{name}\" on Roblox: {ex.Message}", ex);
            }
        }

        /// <summary>Roblox said no, so it made nothing (a timeout it reports itself says nothing either way).</summary>
        private static bool Refused(RobloxApiException ex) => (int)ex.Status is >= 400 and < 500 && ex.Status != System.Net.HttpStatusCode.RequestTimeout;

        /// <summary>What an unconfirmed create may have made: the experience's passes or products under its name that no game holds.</summary>
        private static async Task<List<long>> MadeByAsync(StudioContext ctx, ExperienceSlot slot, UnconfirmedCreate create, CancellationToken ct)
        {
            var found = create.Kind == ProductKind.GamePass
                ? (await ctx.Cloud.ListGamePassesAsync(slot.UniverseId, ct)).Where(p => p.Name == create.Name).Select(p => p.GamePassId).ToList()
                : (await ctx.Cloud.ListDeveloperProductsAsync(slot.UniverseId, ct)).Where(p => p.Name == create.Name).Select(p => p.ProductId).ToList();
            var held = ctx.Store.Read(s => s.Games.Values.SelectMany(g => g.Products).Where(p => p.RobloxId != null).Select(p => p.RobloxId!.Value).ToHashSet());
            found.RemoveAll(held.Contains);
            found.Sort();
            return found;
        }

        /// <summary>
        /// The game pass or developer product an unconfirmed create made, if it did. Any further copies (older retries) are
        /// taken off sale.
        /// </summary>
        private static async Task<long?> FindUnconfirmedAsync(StudioContext ctx, string gameId, ExperienceSlot slot, UnconfirmedCreate create, CancellationToken ct)
        {
            var matches = await MadeByAsync(ctx, slot, create, ct);
            if (matches.Count == 0) return null;
            await StrayOffSaleAsync(ctx, gameId, slot, create, matches.Skip(1), ct);
            ctx.Event(EventLevel.Info, "launch.adopted", $"\"{create.Name}\" was made on Roblox by an earlier attempt whose answer was lost (id {matches[0]}); using it rather than making another.", gameId);
            return matches[0];
        }

        /// <summary>An unconfirmed create of a product the game no longer has: what it made comes off sale, as it would grant nothing.</summary>
        private static async Task DropLeftOutCreatesAsync(StudioContext ctx, GameDossier game, ExperienceSlot slot, CancellationToken ct)
        {
            foreach (var create in game.Publish.UnconfirmedCreates.Where(u => !game.Products.Any(p => IsFor(u, p))))
            {
                await StrayOffSaleAsync(ctx, game.GameId, slot, create, await MadeByAsync(ctx, slot, create, ct), ct);
                ctx.Update(game.GameId, g => g.Publish.UnconfirmedCreates.RemoveAll(u => u.Key == create.Key && u.Kind == create.Kind));
            }
        }

        private static async Task StrayOffSaleAsync(StudioContext ctx, string gameId, ExperienceSlot slot, UnconfirmedCreate create, IEnumerable<long> ids, CancellationToken ct)
        {
            foreach (long id in ids)
            {
                var offSale = new ProductSpec { Name = create.Name, Description = "", PriceRobux = 1, IsForSale = false, OnlySaleState = true };
                try
                {
                    if (create.Kind == ProductKind.GamePass) await ctx.Cloud.UpdateGamePassAsync(slot.UniverseId, id, offSale, ct);
                    else await ctx.Cloud.UpdateDeveloperProductAsync(slot.UniverseId, id, offSale, ct);
                }
                catch (RobloxApiException ex) when (Refused(ex))
                {
                    ctx.Event(EventLevel.Warning, "launch.duplicate", $"A stray \"{create.Name}\" (id {id}) is on sale in experience {slot.UniverseId} and Roblox refused to take it off sale ({ex.Message}); set it to not for sale in the Creator Dashboard.", gameId);
                }
            }
        }

        /// <summary>The icon, thumbnails and questionnaire chores, one at a time with the housekeeping sweep (none is done twice).</summary>
        private static async Task StorePageChoresAsync(StudioContext ctx, string gameId, CancellationToken ct)
        {
            await ctx.ChoreGate.WaitAsync(ct);
            try
            {
                await StorePageChores.IconAsync(ctx, gameId, ct);
                await StorePageChores.QuestionnaireAsync(ctx, gameId, ct);
            }
            finally { ctx.ChoreGate.Release(); }
        }

        private static string BuildErrors(BuildTools.BuildRun build) =>
            string.Join("; ", build.Compile.Errors
                .Concat(build.Types?.Errors.Select(d => d.ToString()) ?? Enumerable.Empty<string>())
                .Concat(build.Geometry.Where(g => g.IsError).Select(g => g.ToString())).Take(5));

        /// <summary>The game's own world, rendered once for the product icons.</summary>
        private static byte[]? SceneForIcons(StudioContext ctx, string gameId)
        {
            try { return ctx.Render(gameId, "iso", 600, 600, labels: false, caption: false, marketing: true); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        }

        /// <summary>A small product image: the game's own world behind the product name, in the bright marketing look.</summary>
        private static byte[]? ProductIcon(StudioContext ctx, byte[]? scene, ProductRecord product)
        {
            if (scene == null) return null;
            try
            {
                return ctx.Marketing.MakeIcon(new ArtSpec { Headline = product.Name, SceneRender = scene, Accent = new RbxColor3uint8(255, 190, 60) });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        }

        private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
    }
}
