using FFMpegCore;
using FFMpegCore.Exceptions;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Profiles.Permissions.Legacy;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAPI;
using Omnipotent.Services.KliveAPI.Caching;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.Serialization;
using static Omnipotent.Profiles.KMProfileManager;
using static Omnipotent.Services.KliveCloud.CloudItem;
using UserRequest = Omnipotent.Services.KliveAPI.KliveAPI.UserRequest;

namespace Omnipotent.Services.KliveCloud
{
    /// <summary>
    /// Personal cloud storage. What a profile may do here is decided twice for every action: the
    /// route's <c>klivecloud.*</c> permission (may they upload / delete / share at all?) and the
    /// item's access list (are they a Viewer or Editor of <i>this</i> item?).
    ///
    /// <see cref="CloudItems"/> and <see cref="ShareLinks"/> are copy-on-write: every change builds
    /// a new list under <see cref="metadataLock"/>, so request handlers can enumerate them without
    /// locking and never see a half-applied change.
    /// </summary>
    public class KliveCloud : OmniService
    {
        public List<CloudItem> CloudItems = new();
        public List<ShareLink> ShareLinks = new();
        private Dictionary<string, CloudItem> itemsById = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim metadataLock = new(1, 1);
        private KliveCloudRoutes routes;
        private string metadataFilePath;
        private string shareLinksFilePath;
        private readonly ConcurrentDictionary<string, SemaphoreSlim> videoEmbedTranscodeLocks = new();
        private KMProfileManager? profileManager;

        /// <summary>Opens, downloads and bytes per share link (see <see cref="KliveCloudShareStats"/>).</summary>
        public KliveCloudShareStats ShareStats { get; private set; } = new(null);

        /// <summary>Short-lived keys for opening one file without a header (see <see cref="KliveCloudTickets"/>).</summary>
        public KliveCloudTickets Tickets { get; } = new();

        /// <summary>Virtual folder id listing items shared with the caller whose folder they can't see.</summary>
        public const string SharedWithMeFolderID = "shared-with-me";

        public KliveCloud()
        {
            name = "KliveCloud";
            threadAnteriority = ThreadAnteriority.Standard;
        }

        private readonly RouteStartupGate startupGate = new("KliveCloud");

        // Hide the inherited ones, so that every KliveCloud route answers 503 until items, access lists and share links are loaded.
        public new Task CreateAPIRoute(string path, Func<UserRequest, Task> handler, HttpMethod method, PermissionDef permission)
            => base.CreateAPIRoute(path, startupGate.Guard(handler), method, permission);
        public new Task CreateStreamingAPIRoute(string path, Func<UserRequest, Task> handler, HttpMethod method, PermissionDef permission, long maxBodyBytes)
            => base.CreateStreamingAPIRoute(path, startupGate.Guard(handler), method, permission, maxBodyBytes);

        protected override async void ServiceMain()
        {
            int start = startupGate.Begin();
            routes = new KliveCloudRoutes(this);
            routes.CreateRoutes();
            try { await LoadAsync(); }
            catch { startupGate.Fail(start); throw; }
            startupGate.Ready(start);

            int broken = ShareLinks.Count(link => DiagnoseShareLink(link, DateTime.Now) != ShareLinkProblem.None);
            ServiceLog($"KliveCloud service started with {CloudItems.Count} items loaded and {ShareLinks.Count} share link(s)"
                + (broken > 0 ? $", {broken} of which can't open (see the KliveCloud page's Links view)." : "."));
        }

        /// <summary>Everything a route may read. The clean-up is part of it: unfinished and old previews must not be served.</summary>
        private async Task LoadAsync()
        {
            string storagePath = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudStorageDirectory);
            string metadataPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudMetadataDirectory);
            string thumbnailsPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudThumbnailsDirectory);
            Directory.CreateDirectory(storagePath);
            Directory.CreateDirectory(metadataPath);
            Directory.CreateDirectory(thumbnailsPath);
            Directory.CreateDirectory(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudVideoEmbedsDirectory));
            metadataFilePath = Path.Combine(metadataPath, "cloud_metadata.json");
            shareLinksFilePath = Path.Combine(metadataPath, "share_links.json");

            GlobalFFOptions.Configure(new FFOptions
            {
                BinaryFolder = OmniPaths.GetPath(OmniPaths.GlobalPaths.FFMpegDirectory),
                WorkingDirectory = OmniPaths.GetPath(OmniPaths.GlobalPaths.FFMpegWorkingDirectory),
            });

            EmptyTrash();
            string embedsPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudVideoEmbedsDirectory);
            DeleteMedia(thumbnailsPath, UnfinishedMedia);
            DeleteMedia(embedsPath, UnfinishedMedia);
            DeleteMedia(embedsPath, LegacyVideoEmbeds);

            await LoadMetadata();
            await LoadShareLinks();
            await MigrateLegacyAccessAsync();
            LoadShareStats(Path.Combine(metadataPath, "share_link_stats.json"));
        }

        private void LoadShareStats(string path)
        {
            ShareStats = new KliveCloudShareStats(path);
            try { ShareStats.Load(); }
            catch (Exception ex) { ServiceLogError(ex, "Could not read share-link usage; counting starts again."); }

            _ = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(KliveCloudShareStats.FlushEvery);
                while (await timer.WaitForNextTickAsync())
                {
                    try { ShareStats.FlushIfDirty(); }
                    catch (Exception ex) { await ServiceLogError(ex, "Could not save share-link usage; will retry."); }
                }
            });
        }

        private async Task LoadMetadata()
        {
            var items = new List<CloudItem>();
            if (File.Exists(metadataFilePath))
            {
                try
                {
                    string data = await GetDataHandler().ReadDataFromFile(metadataFilePath);
                    items = JsonConvert.DeserializeObject<List<CloudItem>>(data) ?? new List<CloudItem>();
                }
                catch (Exception ex)
                {
                    ServiceLogError(ex, "Failed to load KliveCloud metadata.");
                    items = new List<CloudItem>();
                }
            }
            foreach (var item in items) item.Access ??= new CloudAccess();
            PublishItems(items);
        }

        // Response-cache dataset keys. CloudItems and ShareLinks are held in memory and
        // read directly by route handlers, so the DataUtil file bump behind SaveMetadata /
        // SaveShareLinks is NOT enough on its own: a handler that reads the in-memory list
        // notes no dependency on it, and a cached response would then survive a revocation.
        // These keys make the in-memory reads visible to the dependency tracker.
        internal const string ItemsCacheKey = "klivecloud:items";
        internal const string ShareLinksCacheKey = "klivecloud:sharelinks";

        /// <summary>Swaps in a new item list and rebuilds the id index (call under the metadata lock).</summary>
        private void PublishItems(List<CloudItem> items)
        {
            var index = new Dictionary<string, CloudItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (!string.IsNullOrEmpty(item.ItemID)) index[item.ItemID] = item;
            }
            CloudItems = items;
            itemsById = index;
        }

        /// <summary>Test seam: where SaveMetadata / SaveShareLinks write instead of the DataUtil queue (path, json).</summary>
        internal Func<string, string, Task>? PersistForTests;

        private Task Persist(string path, string json)
            => PersistForTests != null ? PersistForTests(path ?? "", json) : GetDataHandler().WriteToFile(path, json);

        public async Task SaveMetadata()
        {
            string json = JsonConvert.SerializeObject(CloudItems, Formatting.Indented);
            await Persist(metadataFilePath, json);
            CacheDeps.Bump(ItemsCacheKey); // after the write is visible
        }

        public class ShareLink
        {
            public string ShareCode;
            public string ItemID;
            public string CreatedByUserID;
            public DateTime CreatedDate;
            public DateTime? ExpirationDate;
            public SharePermissionMode PermissionMode = SharePermissionMode.ReadOnly;

            [JsonProperty("SharePermissionMode", NullValueHandling = NullValueHandling.Ignore)]
            public SharePermissionMode? LegacySharePermissionMode { get; set; }

            [OnDeserialized]
            internal void OnDeserialized(StreamingContext context)
            {
                if (LegacySharePermissionMode.HasValue)
                {
                    PermissionMode = LegacySharePermissionMode.Value;
                    LegacySharePermissionMode = null;
                }
            }
        }

        public enum SharePermissionMode
        {
            ReadOnly,
            Write,
            WriteDelete
        }

        private async Task LoadShareLinks()
        {
            var loaded = new List<ShareLink>();
            if (File.Exists(shareLinksFilePath))
            {
                try
                {
                    string data = await GetDataHandler().ReadDataFromFile(shareLinksFilePath);
                    loaded = JsonConvert.DeserializeObject<List<ShareLink>>(data) ?? loaded;
                }
                catch (Exception ex)
                {
                    ServiceLogError(ex, "Failed to load KliveCloud share links.");
                }
            }
            ShareLinks = loaded;
        }

        public async Task SaveShareLinks()
        {
            string json = JsonConvert.SerializeObject(ShareLinks, Formatting.Indented);
            await Persist(shareLinksFilePath, json);
            CacheDeps.Bump(ShareLinksCacheKey); // revocations/permission changes invalidate cached share responses
        }

        // ───────────────────────────── profiles ─────────────────────────────

        /// <summary>Test seam: resolve profiles from this manager instead of the running services.</summary>
        internal void UseProfileManager(KMProfileManager manager) => profileManager = manager;

        /// <summary>Test seam: replaces the item list (as loading does).</summary>
        internal void SetItemsForTests(List<CloudItem> items) => PublishItems(items);

        private KMProfileManager? Profiles()
        {
            if (profileManager != null) return profileManager;
            try { profileManager = GetActiveServices().ToArray().OfType<KMProfileManager>().FirstOrDefault(); }
            catch (InvalidOperationException) { }
            return profileManager;
        }

        public KMProfile? GetProfile(string? userId) => string.IsNullOrEmpty(userId) ? null : Profiles()?.GetProfileByIDFast(userId);

        public IReadOnlyList<KMProfile> AllProfiles() => Profiles()?.Profiles ?? Array.Empty<KMProfile>();

        // ───────────────────────────── access ─────────────────────────────

        /// <summary>
        /// The caller's level on an item: their own entries and "everyone" on the item and, while
        /// <see cref="CloudAccess.Inherit"/> holds, on each folder above it. The owner, and anyone
        /// holding <c>klivecloud.files.all</c> (<paramref name="allFiles"/>), is an Editor everywhere.
        /// </summary>
        public CloudAccessLevel EffectiveLevel(CloudItem item, KMProfile? profile, bool allFiles = false)
        {
            if (item == null || profile == null) return CloudAccessLevel.None;
            if (profile.IsOwner || allFiles) return CloudAccessLevel.Editor;
            var best = CloudAccessLevel.None;
            var node = item;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (node != null && visited.Add(node.ItemID))
            {
                var access = node.Access ?? new CloudAccess();
                if (access.Everyone is CloudAccessLevel everyone && everyone > best) best = everyone;
                foreach (var entry in access.Entries)
                {
                    if (entry.ProfileId == profile.UserID && entry.Level > best) best = entry.Level;
                }
                if (best == CloudAccessLevel.Editor || !access.Inherit || string.IsNullOrEmpty(node.ParentFolderID)) break;
                node = GetItemByID(node.ParentFolderID);
            }
            return best;
        }

        public bool CanView(CloudItem item, KMProfile? profile, bool allFiles = false)
            => EffectiveLevel(item, profile, allFiles) >= CloudAccessLevel.Viewer;

        public bool CanEdit(CloudItem item, KMProfile? profile, bool allFiles = false)
            => EffectiveLevel(item, profile, allFiles) >= CloudAccessLevel.Editor;

        public List<CloudItem> GetDescendants(string folderID)
        {
            CacheDeps.NoteRead(ItemsCacheKey);
            return CloudItems.Where(item => IsDescendantOfFolder(folderID, item)).ToList();
        }

        /// <summary>
        /// Deleting or sharing a folder acts on everything inside it, so the caller must be an
        /// Editor of every descendant. Returns the first item they aren't an editor of.
        /// </summary>
        public CloudItem? FirstNonEditableDescendant(CloudItem folder, KMProfile? profile, bool allFiles)
        {
            if (folder.ItemType != CloudItemType.Folder || profile?.IsOwner == true || allFiles) return null;
            return GetDescendants(folder.ItemID).FirstOrDefault(d => !CanEdit(d, profile, allFiles));
        }

        /// <summary>Items in a folder (or at the root) the caller can see, each with their level.</summary>
        public List<(CloudItem Item, CloudAccessLevel Level)> GetVisibleChildren(string? folderID, KMProfile? profile, bool allFiles)
        {
            CacheDeps.NoteRead(ItemsCacheKey);
            string parent = folderID ?? "";
            return CloudItems
                .Where(k => string.Equals(k.ParentFolderID ?? "", parent, StringComparison.OrdinalIgnoreCase))
                .Select(k => (k, EffectiveLevel(k, profile, allFiles)))
                .Where(t => t.Item2 >= CloudAccessLevel.Viewer)
                .ToList();
        }

        /// <summary>
        /// Items shared with the caller that they can't reach by browsing, because they can't see
        /// the folder above them. Shown in the "Shared with me" virtual folder.
        /// </summary>
        public List<(CloudItem Item, CloudAccessLevel Level)> GetSharedWithMe(KMProfile? profile, bool allFiles)
        {
            CacheDeps.NoteRead(ItemsCacheKey);
            if (profile == null || profile.IsOwner || allFiles) return new();
            var result = new List<(CloudItem, CloudAccessLevel)>();
            foreach (var item in CloudItems)
            {
                if (string.IsNullOrEmpty(item.ParentFolderID)) continue;
                var level = EffectiveLevel(item, profile, allFiles);
                if (level < CloudAccessLevel.Viewer) continue;
                var parent = GetItemByID(item.ParentFolderID);
                if (parent != null && CanView(parent, profile, allFiles)) continue;
                result.Add((item, level));
            }
            return result;
        }

        /// <summary>
        /// Path segments from the highest folder the caller can see down to the item, so a shared
        /// item never reveals the names of folders above it that the caller can't open.
        /// </summary>
        public List<CloudItem> VisibleAncestry(CloudItem item, KMProfile? profile, bool allFiles)
        {
            var chain = new List<CloudItem> { item };
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { item.ItemID };
            var node = item;
            while (!string.IsNullOrEmpty(node.ParentFolderID))
            {
                var parent = GetItemByID(node.ParentFolderID);
                if (parent == null || !visited.Add(parent.ItemID) || !CanView(parent, profile, allFiles)) break;
                chain.Insert(0, parent);
                node = parent;
            }
            return chain;
        }

        public async Task<CloudItem?> SetAccess(string itemID, CloudAccess access)
        {
            await metadataLock.WaitAsync();
            try
            {
                var item = GetItemByID(itemID);
                if (item == null) return null;
                item.Access = access;
                item.ModifiedDate = DateTime.Now;
                await SaveMetadata();
                return item;
            }
            finally { metadataLock.Release(); }
        }

        /// <summary>
        /// One-time conversion of rank floors into access lists, preserving exactly who could see
        /// each item: an item visible to every signed-in profile (Guest floor or lower) becomes
        /// "everyone: Editor"; otherwise the profiles whose rank reached the item's effective floor
        /// become Editors. A child only gets its own list when that set differs from its parent's.
        /// Editor matches the old behaviour, where anyone who could see an item could change it.
        /// </summary>
        private async Task MigrateLegacyAccessAsync()
        {
            if (!CloudItems.Any(i => i.LegacyMinimumPermissionLevel != null)) return;

            var manager = Profiles();
            var deadline = DateTime.UtcNow.AddMinutes(2);
            while ((manager == null || !manager.IsLoaded) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(250);
                manager = Profiles();
            }
            if (manager == null || !manager.IsLoaded)
            {
                await ServiceLogError("KliveCloud: profiles were not available, so item access was not converted. " +
                    "Until it is, only the owner can see KliveCloud items. It will be retried on the next start.");
                return;
            }

            await metadataLock.WaitAsync();
            try
            {
                try
                {
                    string backup = metadataFilePath + ".v1.bak";
                    if (File.Exists(metadataFilePath) && !File.Exists(backup)) File.Copy(metadataFilePath, backup);
                }
                catch { }

                int own = ApplyLegacyAccessMigration(CloudItems, manager.Profiles, GetItemByID, DateTime.UtcNow);
                await SaveMetadata();
                ServiceLog($"KliveCloud: converted {CloudItems.Count} items from rank floors to access lists ({own} with their own list).");
            }
            finally { metadataLock.Release(); }
        }

        /// <summary>
        /// The pure part of the rank-floor migration (tested directly). Returns how many items got
        /// their own list rather than inheriting.
        /// </summary>
        internal static int ApplyLegacyAccessMigration(IReadOnlyList<CloudItem> items, IEnumerable<KMProfile> allProfiles,
            Func<string, CloudItem?> lookup, DateTime now)
        {
            var profiles = allProfiles.Where(p => !p.IsOwner).ToList();
            var effective = new Dictionary<string, LegacyRank>(StringComparer.OrdinalIgnoreCase);
            var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            LegacyRank Effective(CloudItem item)
            {
                if (effective.TryGetValue(item.ItemID, out var known)) return known;
                var rank = item.LegacyMinimumPermissionLevel ?? LegacyRank.Guest;
                var parent = string.IsNullOrEmpty(item.ParentFolderID) ? null : lookup(item.ParentFolderID);
                if (parent != null && visiting.Add(item.ItemID))
                {
                    var parentRank = Effective(parent);
                    if (parentRank > rank) rank = parentRank;
                }
                effective[item.ItemID] = rank;
                return rank;
            }

            // Before access lists, every KliveCloud route needed at least Guest, so an
            // Anybody/Guest floor meant "every signed-in profile".
            string Signature(LegacyRank floor) => floor <= LegacyRank.Guest
                ? "*"
                : string.Join(",", profiles.Where(p => (int)p.Rank >= (int)floor).Select(p => p.UserID).OrderBy(x => x, StringComparer.Ordinal));

            int own = 0;
            foreach (var item in items)
            {
                var floor = Effective(item);
                var parent = string.IsNullOrEmpty(item.ParentFolderID) ? null : lookup(item.ParentFolderID);
                bool sameAsParent = parent != null && Signature(Effective(parent)) == Signature(floor);
                var access = new CloudAccess { Inherit = true };
                if (!sameAsParent)
                {
                    access.Inherit = parent == null;
                    if (floor <= LegacyRank.Guest)
                    {
                        access.Everyone = CloudAccessLevel.Editor;
                    }
                    else
                    {
                        access.Entries = profiles.Where(p => (int)p.Rank >= (int)floor).Select(p => new CloudAccessEntry
                        {
                            ProfileId = p.UserID,
                            Level = CloudAccessLevel.Editor,
                            AddedById = "migration",
                            AddedUtc = now,
                        }).ToList();
                    }
                    own++;
                }
                item.Access = access;
            }
            foreach (var item in items) item.LegacyMinimumPermissionLevel = null;
            return own;
        }

        // ───────────────────────────── share links ─────────────────────────────

        /// <summary>
        /// Creates a link owned by its creator. A creator's own link for the same item and mode is
        /// reused (with the new expiry); someone else's link is never touched.
        /// </summary>
        public async Task<ShareLink> CreateShareLink(string itemID, string createdByUserID, DateTime? expirationDate, SharePermissionMode permissionMode = SharePermissionMode.ReadOnly, bool reuseExisting = true)
        {
            // A link serves only what its creator can see, so one without a creator can never open.
            // Eight such links were made in Sep 2026 and stayed listed as if they worked.
            if (string.IsNullOrWhiteSpace(createdByUserID))
                throw new ArgumentException("A share link needs the profile creating it.", nameof(createdByUserID));
            await metadataLock.WaitAsync();
            try
            {
                DateTime now = DateTime.Now;
                var live = ShareLinks.Where(k => !(k.ExpirationDate.HasValue && k.ExpirationDate.Value < now)).ToList();
                if (reuseExisting)
                {
                    var mine = live.FirstOrDefault(k => k.ItemID == itemID && k.CreatedByUserID == createdByUserID && k.PermissionMode == permissionMode);
                    if (mine != null)
                    {
                        mine.ExpirationDate = expirationDate;
                        ShareLinks = live;
                        await SaveShareLinks();
                        return mine;
                    }
                }

                var link = new ShareLink
                {
                    ShareCode = Guid.NewGuid().ToString("N"),
                    ItemID = itemID,
                    CreatedByUserID = createdByUserID,
                    CreatedDate = now,
                    ExpirationDate = expirationDate,
                    PermissionMode = permissionMode
                };
                ShareLinks = live.Append(link).ToList();
                await SaveShareLinks();
                ServiceLog($"Share link created for item {itemID} by user {createdByUserID}.");
                return link;
            }
            finally { metadataLock.Release(); }
        }

        public async Task<bool> UpdateShareLinkPermission(string shareCode, SharePermissionMode permissionMode)
        {
            await metadataLock.WaitAsync();
            try
            {
                var link = GetShareLinkByCode(shareCode);
                if (link == null) return false;

                link.PermissionMode = permissionMode;
                link.LegacySharePermissionMode = null;
                await SaveShareLinks();
                ServiceLog($"Share link {shareCode} permission updated to {permissionMode}.");
                return true;
            }
            finally { metadataLock.Release(); }
        }

        public bool CanWriteThroughShareLink(ShareLink link)
        {
            return link.PermissionMode == SharePermissionMode.Write || link.PermissionMode == SharePermissionMode.WriteDelete;
        }

        public bool CanDeleteThroughShareLink(ShareLink link)
        {
            return link.PermissionMode == SharePermissionMode.WriteDelete;
        }

        public bool IsItemWithinSharedScope(ShareLink link, CloudItem item)
        {
            if (string.Equals(link.ItemID, item.ItemID, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var sharedRoot = GetItemByID(link.ItemID);
            return sharedRoot != null && sharedRoot.ItemType == CloudItemType.Folder && IsDescendantOfFolder(sharedRoot.ItemID, item);
        }

        /// <summary>
        /// A share link never serves more than its creator can still see: an item inside a shared
        /// folder that the creator has no access to (or lost access to) is invisible through the link.
        /// Links written through share links ("shared:…") act for the link that created them.
        /// </summary>
        public bool LinkCanServe(ShareLink link, CloudItem item)
        {
            if (!IsItemWithinSharedScope(link, item)) return false;
            if (link.CreatedByUserID != null && link.CreatedByUserID.StartsWith("shared:", StringComparison.Ordinal)) return true;
            var creator = GetProfile(link.CreatedByUserID);
            if (creator == null || !InGoodStanding(creator)) return false;
            bool allFiles = AccessEvaluator.Can(creator, KliveCloudPerms.FilesAll);
            return CanView(item, creator, allFiles);
        }

        /// <summary>A disabled or suspended profile's links serve nothing until it is restored.</summary>
        private static bool InGoodStanding(KMProfile profile)
            => profile.CanLogin && (profile.IsOwner || !profile.IsSuspended(DateTime.UtcNow));

        /// <summary>
        /// Whether a visitor holding the link may change <paramref name="item"/>: upload or create
        /// folders in it (<see cref="KliveCloudPerms.FilesUpload"/>), move it
        /// (<see cref="KliveCloudPerms.FilesOrganize"/>) or delete it (<see cref="KliveCloudPerms.FilesDelete"/>).
        /// Never more than the link's creator could do signed in today: the link's mode must allow it,
        /// the creator must still hold that permission (so not suspended, disabled or read-only) and
        /// must still be an Editor of the item. Editor rights checked when the link was made don't count.
        /// </summary>
        public bool LinkCanWrite(ShareLink link, CloudItem item, PermissionDef action) => LinkCanWrite(link, item, action, 0);

        private bool LinkCanWrite(ShareLink link, CloudItem item, PermissionDef action, int depth)
        {
            if (link == null || item == null || depth > 8) return false;
            if (link.ExpirationDate.HasValue && link.ExpirationDate.Value < DateTime.Now) return false;
            bool modeAllows = action == KliveCloudPerms.FilesDelete ? CanDeleteThroughShareLink(link) : CanWriteThroughShareLink(link);
            if (!modeAllows || !IsItemWithinSharedScope(link, item)) return false;
            if (link.CreatedByUserID != null && link.CreatedByUserID.StartsWith("shared:", StringComparison.Ordinal))
            {
                // Made through another link: it may write only what that link still may.
                var origin = GetShareLinkByCode(link.CreatedByUserID.Substring("shared:".Length));
                return origin != null && LinkCanWrite(origin, item, action, depth + 1);
            }
            var creator = GetProfile(link.CreatedByUserID);
            if (creator == null || !AccessEvaluator.Can(creator, action)) return false;
            bool allFiles = AccessEvaluator.Can(creator, KliveCloudPerms.FilesAll);
            return CanEdit(item, creator, allFiles);
        }

        /// <summary>
        /// Changes made through a share link name it as their actor ("shared:{code}"). Each one is
        /// checked here as well as in its route, so no path can change more than the link may.
        /// Signed-in actors are checked by their routes. Call under the metadata lock.
        /// </summary>
        private void RequireLinkMayWrite(string? actor, PermissionDef action, IEnumerable<CloudItem?> targets)
        {
            if (actor == null || !actor.StartsWith("shared:", StringComparison.Ordinal)) return;
            var link = GetShareLinkByCode(actor.Substring("shared:".Length));
            foreach (var target in targets)
            {
                if (link == null || target == null || !LinkCanWrite(link, target, action))
                    throw new UnauthorizedAccessException("This share link may not change that: its creator can't edit it any more, or the link doesn't allow it.");
            }
        }

        public ShareLink GetShareLinkByCode(string shareCode)
        {
            CacheDeps.NoteRead(ShareLinksCacheKey);
            return ShareLinks.FirstOrDefault(k => k.ShareCode == shareCode);
        }

        public async Task<bool> DeleteShareLink(string shareCode)
        {
            await metadataLock.WaitAsync();
            try
            {
                var link = GetShareLinkByCode(shareCode);
                if (link == null) return false;
                ShareLinks = ShareLinks.Where(k => k.ShareCode != shareCode).ToList();
                await SaveShareLinks();
                ShareStats.Forget(shareCode);
                return true;
            }
            finally { metadataLock.Release(); }
        }

        /// <summary>Why a link can't open, in the order a visitor would hit them.</summary>
        public enum ShareLinkProblem
        {
            None,
            /// <summary>Past its expiry; the next visit deletes it.</summary>
            Expired,
            /// <summary>The shared item was deleted.</summary>
            ItemDeleted,
            /// <summary>No creator, or the creator's profile was deleted: a link serves what its creator can see.</summary>
            NoOwner,
            /// <summary>The creator can no longer see the item.</summary>
            OwnerLostAccess,
        }

        public ShareLinkProblem DiagnoseShareLink(ShareLink link, DateTime now)
        {
            if (link.ExpirationDate.HasValue && link.ExpirationDate.Value < now) return ShareLinkProblem.Expired;
            var item = GetItemByID(link.ItemID);
            if (item == null) return ShareLinkProblem.ItemDeleted;
            bool byLink = link.CreatedByUserID != null && link.CreatedByUserID.StartsWith("shared:", StringComparison.Ordinal);
            if (!byLink && GetProfile(link.CreatedByUserID) == null) return ShareLinkProblem.NoOwner;
            return LinkCanServe(link, item) ? ShareLinkProblem.None : ShareLinkProblem.OwnerLostAccess;
        }

        /// <summary>
        /// Changes a link in place, keeping its address: what visitors may do, when it expires, and
        /// (adopting it) whose access it serves. Null leaves that part as it is.
        /// </summary>
        public async Task<ShareLink?> UpdateShareLink(string shareCode, SharePermissionMode? mode, DateTime? expiry, bool clearExpiry, string? newOwnerId)
        {
            await metadataLock.WaitAsync();
            try
            {
                var current = GetShareLinkByCode(shareCode);
                if (current == null) return null;
                // Copy-on-write like every other change, so a reader never sees half of it.
                var updated = new ShareLink
                {
                    ShareCode = current.ShareCode,
                    ItemID = current.ItemID,
                    CreatedByUserID = string.IsNullOrWhiteSpace(newOwnerId) ? current.CreatedByUserID : newOwnerId,
                    CreatedDate = current.CreatedDate,
                    ExpirationDate = clearExpiry ? null : expiry ?? current.ExpirationDate,
                    PermissionMode = mode ?? current.PermissionMode,
                };
                ShareLinks = ShareLinks.Select(k => k.ShareCode == shareCode ? updated : k).ToList();
                await SaveShareLinks();
                return updated;
            }
            finally { metadataLock.Release(); }
        }

        // ───────────────────────────── ZIP downloads ─────────────────────────────

        /// <summary>One entry of a ZIP built from a share: a file to copy, or a folder when <see cref="SourcePath"/> is null.</summary>
        public sealed record ZipEntrySource(string EntryName, string? SourcePath, DateTime Modified, long Bytes);

        /// <summary>
        /// What a ZIP of part of a shared folder contains. Entry names are paths below
        /// <paramref name="baseFolder"/> ("Day 1/IMG_0001.jpg"); with no selection, everything in it.
        /// Items the link can't serve and files missing on disk are left out, and an item that sits
        /// inside a selected folder comes with that folder rather than twice.
        /// </summary>
        public List<ZipEntrySource> PlanShareZip(ShareLink link, CloudItem baseFolder, IReadOnlyCollection<CloudItem>? selection = null)
        {
            CacheDeps.NoteRead(ItemsCacheKey);
            var picked = (selection ?? CloudItems.Where(k => string.Equals(k.ParentFolderID ?? "", baseFolder.ItemID, StringComparison.OrdinalIgnoreCase)).ToList())
                .Where(item => LinkCanServe(link, item))
                .ToList();
            var pickedFolders = picked.Where(i => i.ItemType == CloudItemType.Folder).Select(i => i.ItemID).ToList();
            picked = picked
                .Where(item => !pickedFolders.Any(folderID => !string.Equals(folderID, item.ItemID, StringComparison.OrdinalIgnoreCase) && IsDescendantOfFolder(folderID, item)))
                .OrderBy(item => item.ItemType == CloudItemType.File)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var entries = new List<ZipEntrySource>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(CloudItem item)
            {
                string? name = PathWithin(baseFolder, item);
                if (string.IsNullOrEmpty(name)) return;
                if (item.ItemType == CloudItemType.Folder)
                {
                    if (names.Add(name + "/")) entries.Add(new ZipEntrySource(name + "/", null, item.ModifiedDate, 0));
                    return;
                }
                string? source = TryGetReadableFilePath(item);
                if (source != null && names.Add(name)) entries.Add(new ZipEntrySource(name, source, item.ModifiedDate, item.FileSizeBytes));
            }

            foreach (var item in picked)
            {
                Add(item);
                if (item.ItemType != CloudItemType.Folder) continue;
                foreach (var descendant in GetDescendants(item.ItemID)
                    .Where(d => LinkCanServe(link, d))
                    .OrderBy(d => (d.RelativePath ?? "").Replace('\\', '/'), StringComparer.OrdinalIgnoreCase))
                {
                    Add(descendant);
                }
            }
            return entries;
        }

        /// <summary>The item's path below <paramref name="baseFolder"/>, built from names; null when it isn't below it.</summary>
        private string? PathWithin(CloudItem baseFolder, CloudItem item)
        {
            var parts = new List<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var node = item;
            while (node != null && visited.Add(node.ItemID))
            {
                if (string.Equals(node.ItemID, baseFolder.ItemID, StringComparison.OrdinalIgnoreCase))
                {
                    parts.Reverse();
                    return string.Join("/", parts);
                }
                parts.Add(node.Name);
                node = GetItemByID(node.ParentFolderID);
            }
            return null;
        }

        /// <summary>Already-compressed formats are stored as they are: deflating them costs CPU and saves nothing.</summary>
        private static readonly HashSet<string> StoredInZip = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".gif", ".webp", ".heic", ".heif", ".avif",
            ".mp4", ".mkv", ".mov", ".webm", ".m4v", ".avi", ".wmv", ".flv", ".3gp",
            ".mp3", ".aac", ".m4a", ".ogg", ".opus", ".flac",
            ".zip", ".rar", ".7z", ".gz", ".tgz", ".bz2", ".xz", ".zst",
            ".docx", ".xlsx", ".pptx", ".apk", ".jar",
        };

        /// <summary>
        /// Writes the planned entries to <paramref name="output"/> as a ZIP, one file at a time.
        /// The output needn't be seekable (entries then carry data descriptors), so the archive
        /// can go straight to the client without being assembled on disk or in memory first.
        /// </summary>
        public static async Task WriteZipAsync(Stream output, IEnumerable<ZipEntrySource> entries, CancellationToken cancellationToken = default)
        {
            using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var source in entries)
            {
                bool store = source.SourcePath == null || StoredInZip.Contains(Path.GetExtension(source.EntryName));
                var entry = archive.CreateEntry(source.EntryName, store ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
                entry.LastWriteTime = ZipTimestamp(source.Modified);
                await using var target = entry.Open();
                if (source.SourcePath == null) continue;
                // FileShare.Delete: the file being zipped can still be deleted (renamed into the trash) by itself.
                // Windows still refuses to rename a folder while any file inside it is open.
                await using var file = new FileStream(source.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    TransferBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await file.CopyToAsync(target, TransferBufferBytes, cancellationToken);
            }
        }

        /// <summary>ZIP timestamps can only hold 1980–2107.</summary>
        private static DateTimeOffset ZipTimestamp(DateTime value)
        {
            var min = new DateTime(1980, 1, 2);
            var max = new DateTime(2107, 12, 30);
            if (value < min) value = min;
            if (value > max) value = max;
            return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), TimeSpan.Zero);
        }

        // ───────────────────────────── storage ─────────────────────────────

        private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

        public static void ValidateItemName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Name cannot be empty.");
            if (name.IndexOfAny(InvalidNameChars) >= 0)
                throw new ArgumentException("Name contains invalid characters.");
            if (name.Contains("..") || name == "." || name == "..")
                throw new ArgumentException("Name contains path traversal sequences.");
            if (string.Equals(name.Trim(), TrashFolderName, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("That name is reserved.");
        }

        /// <summary>
        /// Deleted items are moved here in one step and erased in the background (see
        /// <see cref="DeleteItemInternal"/>). Inside the storage folder so the move never crosses a
        /// volume; never listed, because listing goes by metadata.
        /// </summary>
        internal const string TrashFolderName = ".klivecloud-trash";

        private string GetTrashPath() => Path.Combine(GetStorageBasePath(), TrashFolderName);

        private string GetStorageBasePath()
        {
            return Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudStorageDirectory));
        }

        public string GetFullItemPath(CloudItem item)
        {
            string basePath = GetStorageBasePath();
            string fullPath = Path.GetFullPath(Path.Combine(basePath, item.RelativePath));
            if (!fullPath.StartsWith(basePath + Path.DirectorySeparatorChar) && fullPath != basePath)
                throw new UnauthorizedAccessException("Access denied: path is outside the cloud storage directory.");
            return fullPath;
        }

        public CloudItem GetItemByID(string itemID)
        {
            CacheDeps.NoteRead(ItemsCacheKey);
            if (string.IsNullOrEmpty(itemID)) return null;
            if (itemsById.TryGetValue(itemID, out var hit)) return hit;
            // Callers that populate CloudItems directly (tests) bypass the index.
            return CloudItems.FirstOrDefault(k => k.ItemID == itemID);
        }

        public bool IsDescendantOfFolder(string folderID, CloudItem item)
        {
            string parentFolderID = item.ParentFolderID;
            HashSet<string> visitedFolderIds = new(StringComparer.OrdinalIgnoreCase);

            while (!string.IsNullOrWhiteSpace(parentFolderID) && visitedFolderIds.Add(parentFolderID))
            {
                if (string.Equals(parentFolderID, folderID, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                var parentFolder = GetItemByID(parentFolderID);
                if (parentFolder == null)
                {
                    break;
                }

                parentFolderID = parentFolder.ParentFolderID;
            }

            return false;
        }

        /// <summary>
        /// A name no sibling (in metadata or on disk) already uses: "report.pdf" becomes
        /// "report (1).pdf". Two items must never share a disk path, or deleting one destroys the other.
        /// </summary>
        private string UniqueSiblingName(string desired, string? parentFolderID, CloudItemType type, string parentRelativePath)
        {
            string parent = parentFolderID ?? "";
            var taken = new HashSet<string>(CloudItems
                .Where(k => string.Equals(k.ParentFolderID ?? "", parent, StringComparison.OrdinalIgnoreCase))
                .Select(k => k.Name), StringComparer.OrdinalIgnoreCase);
            string basePath = GetStorageBasePath();
            bool ExistsOnDisk(string candidate)
            {
                string full = Path.GetFullPath(Path.Combine(basePath, parentRelativePath, candidate));
                return File.Exists(full) || Directory.Exists(full);
            }
            if (!taken.Contains(desired) && !ExistsOnDisk(desired)) return desired;

            string stem = type == CloudItemType.File ? Path.GetFileNameWithoutExtension(desired) : desired;
            string ext = type == CloudItemType.File ? Path.GetExtension(desired) : "";
            for (int i = 1; i < 10_000; i++)
            {
                string candidate = $"{stem} ({i}){ext}";
                if (!taken.Contains(candidate) && !ExistsOnDisk(candidate)) return candidate;
            }
            throw new IOException("Could not find a free name for this item.");
        }

        private string ParentRelativePath(string? parentFolderID)
        {
            if (string.IsNullOrEmpty(parentFolderID)) return "";
            var parentFolder = GetItemByID(parentFolderID);
            if (parentFolder == null || parentFolder.ItemType != CloudItemType.Folder)
                throw new Exception("Parent folder not found.");
            return parentFolder.RelativePath;
        }

        /// <summary>New items inherit their folder's access; the creator also becomes an Editor.</summary>
        private static CloudAccess NewItemAccess(string createdByUserID)
        {
            var access = new CloudAccess { Inherit = true };
            if (!string.IsNullOrEmpty(createdByUserID) && !createdByUserID.StartsWith("shared:", StringComparison.Ordinal))
            {
                access.Entries.Add(new CloudAccessEntry
                {
                    ProfileId = createdByUserID,
                    Level = CloudAccessLevel.Editor,
                    AddedById = createdByUserID,
                    AddedUtc = DateTime.UtcNow,
                });
            }
            return access;
        }

        public async Task<CloudItem> CreateFolder(string name, string parentFolderID, string createdByUserID)
        {
            ValidateItemName(name);
            await metadataLock.WaitAsync();
            try
            {
                RequireLinkMayWrite(createdByUserID, KliveCloudPerms.FilesUpload, new[] { GetItemByID(parentFolderID) });
                string parentPath = ParentRelativePath(parentFolderID);
                name = UniqueSiblingName(name, parentFolderID, CloudItemType.Folder, parentPath);
                string relativePath = string.IsNullOrEmpty(parentPath) ? name : Path.Combine(parentPath, name);

                string basePath = GetStorageBasePath();
                string fullPath = Path.GetFullPath(Path.Combine(basePath, relativePath));
                if (!fullPath.StartsWith(basePath + Path.DirectorySeparatorChar))
                    throw new UnauthorizedAccessException("Access denied: path is outside the cloud storage directory.");
                Directory.CreateDirectory(fullPath);

                CloudItem folder = new CloudItem
                {
                    ItemID = NewItemId(),
                    Name = name,
                    RelativePath = relativePath,
                    ParentFolderID = parentFolderID ?? "",
                    CreatedDate = DateTime.Now,
                    ModifiedDate = DateTime.Now,
                    CreatedByUserID = createdByUserID,
                    ItemType = CloudItemType.Folder,
                    Access = NewItemAccess(createdByUserID),
                    FileSizeBytes = 0
                };

                PublishItems(CloudItems.Append(folder).ToList());
                await SaveMetadata();
                ServiceLog($"Folder '{name}' created by user {createdByUserID}.");
                return folder;
            }
            finally { metadataLock.Release(); }
        }

        private string NewItemId()
        {
            string id;
            do { id = RandomGeneration.GenerateRandomLengthOfNumbers(12); } while (itemsById.ContainsKey(id));
            return id;
        }

        /// <summary>
        /// Chunk size for streaming a payload to or from disk. Large enough that a
        /// multi-gigabyte transfer is not paced by syscall overhead, small enough that
        /// the buffers stay off the large object heap's worst behaviour.
        /// </summary>
        internal const int TransferBufferBytes = 1024 * 1024;

        /// <summary>
        /// Ceiling on a single uploaded file. Effectively unbounded for a personal
        /// cloud -- the real limit is free disk space -- but the API pipeline needs a
        /// declared number to reject an absurd Content-Length before reading anything.
        /// </summary>
        public const long MaxUploadBytes = 64L * 1024 * 1024 * 1024;

        /// <summary>Free space an upload must leave on the drive, which the whole server writes to.</summary>
        internal const long MinFreeBytesAfterUpload = 2L * 1024 * 1024 * 1024;

        /// <summary>
        /// How often a running upload looks at free space again. Small, because uploads running side
        /// by side can each write this much past the floor before they notice.
        /// </summary>
        internal const long FreeSpaceCheckEveryBytes = 16L * 1024 * 1024;

        /// <summary>Free bytes on the drive holding a folder, or null when that can't be read (test seam).</summary>
        internal static Func<string, long?> FreeBytesAt = folder =>
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace; }
            catch { return null; }
        };

        /// <summary>An upload was refused because it would leave the server's drive too full.</summary>
        public sealed class InsufficientStorageException : IOException
        {
            public InsufficientStorageException(string message) : base(message) { }
        }

        private static void RequireFreeSpace(string folder, long moreBytes)
        {
            long? free = FreeBytesAt(folder);
            if (free is long bytes && bytes - moreBytes < MinFreeBytesAfterUpload)
                throw new InsufficientStorageException("There isn't enough free space on the server for this upload.");
        }

        /// <summary>
        /// Copies an upload straight from the request socket to disk, one buffer at a
        /// time, and only then records it. Holds one buffer regardless of file size and
        /// overlaps network with disk. Writes land on a sibling temp file that is moved
        /// into place at the end, so an aborted or failed upload never leaves a
        /// half-written file visible under the item's name. A name already used in the
        /// folder gets a " (1)" suffix rather than overwriting the other item's bytes.
        /// </summary>
        public async Task<CloudItem> UploadFileFromStream(
            string fileName, Stream source, long declaredLength, string parentFolderID,
            string createdByUserID, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            ValidateItemName(fileName);

            // Reserve the name under the lock, write outside it (uploads can take minutes),
            // then register under the lock again.
            string relativePath, fullPath;
            await metadataLock.WaitAsync(cancellationToken);
            try
            {
                RequireLinkMayWrite(createdByUserID, KliveCloudPerms.FilesUpload, new[] { GetItemByID(parentFolderID) });
                string parentPath = ParentRelativePath(parentFolderID);
                fileName = UniqueSiblingName(fileName, parentFolderID, CloudItemType.File, parentPath);
                relativePath = string.IsNullOrEmpty(parentPath) ? fileName : Path.Combine(parentPath, fileName);
                string basePath = GetStorageBasePath();
                fullPath = Path.GetFullPath(Path.Combine(basePath, relativePath));
                if (!fullPath.StartsWith(basePath + Path.DirectorySeparatorChar))
                    throw new UnauthorizedAccessException("Access denied: path is outside the cloud storage directory.");
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                // Placeholder so a concurrent upload of the same name picks a different one.
                using (File.Create(fullPath)) { }
            }
            finally { metadataLock.Release(); }

            long written;
            try
            {
                written = await StreamToFileAtomically(fullPath, source, declaredLength, cancellationToken);
            }
            catch
            {
                try { if (File.Exists(fullPath) && new FileInfo(fullPath).Length == 0) File.Delete(fullPath); } catch { }
                throw;
            }
            DataUtil.NoteExternalFileWrite(fullPath);

            // Recorded by whoever holds the lock next, together with every other upload waiting then.
            var upload = new PendingUpload(itemID =>
            {
                // The folder may have been deleted, moved or renamed since the name was reserved.
                string currentParentPath;
                try { currentParentPath = ParentRelativePath(parentFolderID); }
                catch
                {
                    try { if (File.Exists(fullPath)) File.Delete(fullPath); } catch { }
                    throw new IOException("The folder was deleted while the file was uploading.");
                }
                string currentRelativePath = string.IsNullOrEmpty(currentParentPath) ? fileName : Path.Combine(currentParentPath, fileName);
                if (!string.Equals(currentRelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
                {
                    string movedPath = Path.GetFullPath(Path.Combine(GetStorageBasePath(), currentRelativePath));
                    if (!File.Exists(movedPath)) throw new IOException("The folder changed while the file was uploading.");
                    relativePath = currentRelativePath;
                }

                return new CloudItem
                {
                    ItemID = itemID,
                    Name = fileName,
                    RelativePath = relativePath,
                    ParentFolderID = parentFolderID ?? "",
                    CreatedDate = DateTime.Now,
                    ModifiedDate = DateTime.Now,
                    CreatedByUserID = createdByUserID,
                    ItemType = CloudItemType.File,
                    Access = NewItemAccess(createdByUserID),
                    FileSizeBytes = written
                };
            });
            pendingUploads.Enqueue(upload);
            await metadataLock.WaitAsync(CancellationToken.None);
            try { await RecordPendingUploads(); }
            finally { metadataLock.Release(); }
            var file = await upload.Recorded.Task;
            ServiceLog($"File '{fileName}' ({written} bytes) uploaded by user {createdByUserID}.");
            return file;
        }

        /// <summary>An upload whose bytes are in place, waiting to be listed. <paramref name="Register"/> makes its item, given an id.</summary>
        private sealed record PendingUpload(Func<string, CloudItem> Register)
        {
            /// <summary>Completes once a save that contains the item is on disk, or with why it wasn't recorded.</summary>
            public readonly TaskCompletionSource<CloudItem> Recorded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly ConcurrentQueue<PendingUpload> pendingUploads = new();

        /// <summary>Uploads whose bytes are in place and that no save has taken up yet (for tests).</summary>
        internal int PendingUploadCount => pendingUploads.Count;

        /// <summary>
        /// Lists every waiting upload and saves the index once for all of them. Call under the metadata
        /// lock, which is held from the first change until the save is done, so no other change ever comes
        /// between the two. Every upload taken from the queue is answered before the lock is released, so
        /// one that then gets the lock is either still queued or already answered.
        /// </summary>
        private async Task RecordPendingUploads()
        {
            var recorded = new List<(PendingUpload Upload, CloudItem File)>();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (pendingUploads.TryDequeue(out var upload))
            {
                try
                {
                    string id;
                    do { id = NewItemId(); } while (!ids.Add(id));
                    recorded.Add((upload, upload.Register(id)));
                }
                catch (Exception ex) { upload.Recorded.TrySetException(ex); }
            }
            if (recorded.Count == 0) return;
            try
            {
                PublishItems(CloudItems.Concat(recorded.Select(r => r.File)).ToList());
                await SaveMetadata();
            }
            catch (Exception ex)
            {
                // As for any failed save, the items stay listed and the next save writes them.
                foreach (var (upload, _) in recorded) upload.Recorded.TrySetException(ex);
                return;
            }
            foreach (var (upload, file) in recorded) upload.Recorded.TrySetResult(file);
        }

        /// <summary>
        /// Copies <paramref name="source"/> onto a sibling temp file one buffer at a time
        /// and moves it into place, returning the byte count written. Nothing appears at
        /// <paramref name="destinationPath"/> unless the whole payload arrived, so an
        /// aborted transfer leaves the previous file (or no file) rather than a truncated one.
        ///
        /// <paramref name="declaredLength"/> is the sender's Content-Length, or a negative
        /// value when the length is unknown (a chunked upload). When it is known it is
        /// enforced as an exact byte count on completion.
        ///
        /// Nothing is reserved on disk ahead of the bytes: preallocating the declared length let a
        /// caller claim up to 64 GB with a header and then trickle the body, filling the drive every
        /// other service writes to. An upload that would leave less than
        /// <see cref="MinFreeBytesAfterUpload"/> free is refused, before and while it is written.
        /// </summary>
        internal static async Task<long> StreamToFileAtomically(
            string destinationPath, Stream source, long declaredLength,
            CancellationToken cancellationToken = default)
        {
            string directory = Path.GetDirectoryName(destinationPath);
            string tempPath = Path.Combine(
                directory, "." + Path.GetFileName(destinationPath) + "." + Guid.NewGuid().ToString("N") + ".uploading");

            RequireFreeSpace(directory, Math.Max(0, declaredLength)); // a chunked upload declares -1

            long written = 0;
            try
            {
                await using (var destination = new FileStream(
                    tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    TransferBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    byte[] buffer = new byte[TransferBufferBytes];
                    long nextSpaceCheck = FreeSpaceCheckEveryBytes;
                    while (true)
                    {
                        int read = await source.ReadAsync(buffer, cancellationToken);
                        if (read == 0) break;
                        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        written += read;
                        if (written >= nextSpaceCheck)
                        {
                            RequireFreeSpace(directory, 0);
                            nextSpaceCheck = written + FreeSpaceCheckEveryBytes;
                        }
                    }
                }

                if (written == 0)
                {
                    throw new InvalidDataException("Upload contained no data.");
                }

                // A client that vanishes mid-transfer can end the body stream early. The
                // truncated bytes must never be promoted into place as a complete file,
                // so when a length was declared it has to match exactly.
                if (declaredLength >= 0 && written != declaredLength)
                {
                    throw new EndOfStreamException(
                        $"Upload ended early: received {written} of {declaredLength} declared bytes.");
                }

                File.Move(tempPath, destinationPath, overwrite: true);
                return written;
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }

        public async Task<bool> DeleteItem(string itemID, KMProfile user)
        {
            return await DeleteItemInternal(itemID, user?.Name ?? user?.UserID ?? "Unknown user");
        }

        public async Task<bool> DeleteItem(string itemID, string deletedByLabel)
        {
            return await DeleteItemInternal(itemID, deletedByLabel);
        }

        /// <summary>
        /// Deletes an item and everything under it, together with its thumbnails, video embeds
        /// and share links. Callers check the caller may edit every descendant first.
        ///
        /// The item is renamed into the trash in one step and erased after the lock is released.
        /// A recursive delete in place stopped at the first file someone had open, leaving the
        /// folder half gone while its metadata still listed everything, and a file being streamed
        /// held every KliveCloud write for up to 60 s while the delete retried. Now the rename
        /// either moves all of it or none of it, and nothing slow runs under the lock.
        /// </summary>
        private async Task<bool> DeleteItemInternal(string itemID, string deletedByLabel)
        {
            await metadataLock.WaitAsync();
            CloudItem? item;
            List<CloudItem> removed;
            string? trashed;
            try
            {
                item = GetItemByID(itemID);
                if (item == null) return false;

                removed = new List<CloudItem> { item };
                if (item.ItemType == CloudItemType.Folder) removed.AddRange(CloudItems.Where(k => IsDescendantOfFolder(itemID, k)));
                RequireLinkMayWrite(deletedByLabel, KliveCloudPerms.FilesDelete, removed);

                string fullPath = GetFullItemPath(item);
                trashed = MoveToTrash(item, fullPath);
                DataUtil.NoteExternalFileWrite(fullPath);

                var before = CloudItems;
                var removedIds = new HashSet<string>(removed.Select(r => r.ItemID), StringComparer.OrdinalIgnoreCase);
                PublishItems(CloudItems.Where(k => !removedIds.Contains(k.ItemID)).ToList());
                try
                {
                    await SaveMetadata();
                }
                catch
                {
                    // Not recorded, so not deleted: put it back.
                    PublishItems(before);
                    try { if (trashed != null) MoveOutOfTrash(item, trashed, fullPath); } catch { }
                    throw;
                }

                var goneLinks = ShareLinks.Where(l => removedIds.Contains(l.ItemID)).Select(l => l.ShareCode).ToList();
                if (goneLinks.Count > 0)
                {
                    ShareLinks = ShareLinks.Where(l => !removedIds.Contains(l.ItemID)).ToList();
                    await SaveShareLinks();
                    foreach (string code in goneLinks) ShareStats.Forget(code);
                }
            }
            finally { metadataLock.Release(); }

            if (trashed != null) EraseInBackground(trashed);
            foreach (var gone in removed) DeleteDerivedFiles(gone.ItemID);
            ServiceLog($"Item '{item.Name}' deleted by {deletedByLabel} ({removed.Count} item(s)).");
            return true;
        }

        /// <summary>
        /// Renames the item's file or folder into the trash and returns where it went (null when it
        /// was not on disk). Throws, with nothing changed, when something inside is held open.
        /// </summary>
        private string? MoveToTrash(CloudItem item, string fullPath)
        {
            bool isFolder = item.ItemType == CloudItemType.Folder;
            if (isFolder ? !Directory.Exists(fullPath) : !File.Exists(fullPath)) return null;
            string trash = GetTrashPath();
            Directory.CreateDirectory(trash);
            string target = Path.Combine(trash, Guid.NewGuid().ToString("N"));
            try
            {
                if (isFolder) Directory.Move(fullPath, target); else File.Move(fullPath, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"'{item.Name}' was not deleted because something in it is open (a download, stream or upload). Try again when that finishes.", ex);
            }
            return target;
        }

        private static void MoveOutOfTrash(CloudItem item, string trashed, string fullPath)
        {
            if (item.ItemType == CloudItemType.Folder) Directory.Move(trashed, fullPath); else File.Move(trashed, fullPath);
        }

        /// <summary>Erases something in the trash, retrying while a reader still holds a file in it.</summary>
        private void EraseInBackground(string trashed)
        {
            _ = Task.Run(async () =>
            {
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        if (Directory.Exists(trashed)) Directory.Delete(trashed, true);
                        else if (File.Exists(trashed)) File.Delete(trashed);
                        return;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        if (attempt >= 20)
                        {
                            await ServiceLogError(ex, $"Could not erase deleted KliveCloud data at {trashed}; it is erased at the next start.");
                            return;
                        }
                        await Task.Delay(TimeSpan.FromSeconds(30));
                    }
                }
            });
        }

        /// <summary>At start: erase whatever a previous run left in the trash.</summary>
        private void EmptyTrash()
        {
            try
            {
                string trash = GetTrashPath();
                Directory.CreateDirectory(trash); // so no item can take its name (see UniqueSiblingName)
                foreach (string entry in Directory.EnumerateFileSystemEntries(trash))
                {
                    // Only what MoveToTrash put there.
                    if (Guid.TryParseExact(Path.GetFileName(entry), "N", out _)) EraseInBackground(entry);
                }
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, "Could not empty the KliveCloud trash.");
            }
        }

        /// <summary>Thumbnails and Discord embeds are derived from an item and go with it.</summary>
        private void DeleteDerivedFiles(string itemID)
        {
            thumbnailMemory.Forget(itemID);
            try
            {
                string thumbnailsDir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudThumbnailsDirectory);
                if (Directory.Exists(thumbnailsDir))
                {
                    foreach (var thumb in Directory.EnumerateFiles(thumbnailsDir, itemID + "_*.jpg")) File.Delete(thumb);
                }
                string embed = GetVideoEmbedCachePath(itemID);
                if (File.Exists(embed)) File.Delete(embed);
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, $"Could not clean up previews for deleted item {itemID}.");
            }
        }

        public async Task<bool> MoveItem(string itemID, string newParentFolderID, string userID)
        {
            await metadataLock.WaitAsync();
            try
            {
                var item = GetItemByID(itemID);
                if (item == null) return false;

                newParentFolderID = newParentFolderID ?? "";

                // Cannot move an item into itself
                if (string.Equals(itemID, newParentFolderID, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Cannot move a folder into itself.");

                // Cannot move a folder into one of its descendants
                if (item.ItemType == CloudItemType.Folder && !string.IsNullOrEmpty(newParentFolderID))
                {
                    var targetFolder = GetItemByID(newParentFolderID);
                    if (targetFolder != null && IsDescendantOfFolder(itemID, targetFolder))
                    {
                        throw new ArgumentException("Cannot move a folder into one of its descendants.");
                    }
                }

                if (CloudItems.Any(k => k.ItemID != itemID
                    && string.Equals(k.ParentFolderID ?? "", newParentFolderID, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(k.Name, item.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new IOException($"An item called '{item.Name}' already exists in the destination.");
                }

                string oldRelativePath = item.RelativePath;
                string newRelativePath;
                if (string.IsNullOrEmpty(newParentFolderID))
                {
                    newRelativePath = item.Name;
                }
                else
                {
                    var newParent = GetItemByID(newParentFolderID);
                    if (newParent == null || newParent.ItemType != CloudItemType.Folder)
                        throw new Exception("New parent folder not found.");
                    newRelativePath = Path.Combine(newParent.RelativePath, item.Name);
                }

                // Descendants are collected before the item's own parent changes.
                var descendants = item.ItemType == CloudItemType.Folder
                    ? CloudItems.Where(k => IsDescendantOfFolder(itemID, k)).ToList()
                    : new List<CloudItem>();
                RequireLinkMayWrite(userID, KliveCloudPerms.FilesOrganize,
                    descendants.Prepend(item).Append(GetItemByID(newParentFolderID)));
                // Worked out before the disk changes, so nothing after the move can fail half way.
                var (_, relocatedItems) = Relocated(item, descendants, newParentFolderID, item.Name, newRelativePath);

                string basePath = GetStorageBasePath();
                string oldFullPath = Path.GetFullPath(Path.Combine(basePath, oldRelativePath));
                string newFullPath = Path.GetFullPath(Path.Combine(basePath, newRelativePath));

                if (!oldFullPath.StartsWith(basePath + Path.DirectorySeparatorChar) && oldFullPath != basePath)
                    throw new UnauthorizedAccessException("Access denied: path is outside the cloud storage directory.");
                if (!newFullPath.StartsWith(basePath + Path.DirectorySeparatorChar) && newFullPath != basePath)
                    throw new UnauthorizedAccessException("Access denied: path is outside the cloud storage directory.");

                // Check if the destination path already exists
                if (item.ItemType == CloudItemType.Folder)
                {
                    if (Directory.Exists(newFullPath) && !string.Equals(oldFullPath, newFullPath, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("A folder with this name already exists in the destination.");
                }
                else
                {
                    if (File.Exists(newFullPath) && !string.Equals(oldFullPath, newFullPath, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("A file with this name already exists in the destination.");
                }

                // Perform physical move on disk
                if (item.ItemType == CloudItemType.Folder)
                {
                    if (Directory.Exists(oldFullPath) && !string.Equals(oldFullPath, newFullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.Move(oldFullPath, newFullPath);
                    }
                }
                else
                {
                    if (File.Exists(oldFullPath) && !string.Equals(oldFullPath, newFullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        string destDir = Path.GetDirectoryName(newFullPath);
                        if (!Directory.Exists(destDir))
                            Directory.CreateDirectory(destDir);
                        File.Move(oldFullPath, newFullPath);
                    }
                }

                PublishItems(relocatedItems);
                await SaveMetadata();
                ServiceLog($"Item '{item.Name}' moved to parent '{newParentFolderID}' by user {userID}.");
                return true;
            }
            finally { metadataLock.Release(); }
        }

        /// <summary>
        /// The item list after <paramref name="item"/> takes a new parent, name and path, with the
        /// path of everything inside it rewritten below the new one. Changed items are copies, so
        /// readers of the current list never see a half-applied move or rename.
        /// </summary>
        private (CloudItem Item, List<CloudItem> Items) Relocated(CloudItem item, List<CloudItem> descendants,
            string newParentFolderID, string newName, string newRelativePath)
        {
            var now = DateTime.Now;
            var changed = new Dictionary<string, CloudItem>(StringComparer.OrdinalIgnoreCase);
            var moved = item.Clone();
            moved.ParentFolderID = newParentFolderID;
            moved.Name = newName;
            moved.RelativePath = newRelativePath;
            moved.ModifiedDate = now;
            changed[item.ItemID] = moved;

            string oldPrefix = (item.RelativePath ?? "").TrimEnd('\\', '/');
            foreach (var descendant in descendants)
            {
                string old = descendant.RelativePath ?? "";
                string rest;
                if (old.Length > oldPrefix.Length && old.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)
                    && (old[oldPrefix.Length] == '\\' || old[oldPrefix.Length] == '/'))
                {
                    rest = old.Substring(oldPrefix.Length).TrimStart('\\', '/');
                }
                else
                {
                    // A path that doesn't sit under the folder's own (older metadata): rebuild it from names.
                    rest = (PathWithin(item, descendant) ?? descendant.Name).Replace('/', Path.DirectorySeparatorChar);
                }
                var copy = descendant.Clone();
                copy.RelativePath = rest.Length == 0 ? newRelativePath : Path.Combine(newRelativePath, rest);
                changed[descendant.ItemID] = copy;
            }

            var items = CloudItems.Select(k => k.ItemID != null && changed.TryGetValue(k.ItemID, out var c) ? c : k).ToList();
            return (moved, items);
        }

        /// <summary>
        /// Renames an item where it is, on disk and in metadata (and, for a folder, the paths of
        /// everything inside it). Access, share links, thumbnails and embeds follow the item's id, so
        /// they are untouched. Throws IOException when a sibling already has the name.
        /// </summary>
        public async Task<CloudItem?> RenameItem(string itemID, string newName, string renamedBy)
        {
            newName = (newName ?? "").Trim();
            ValidateItemName(newName);
            await metadataLock.WaitAsync();
            try
            {
                var item = GetItemByID(itemID);
                if (item == null) return null;
                if (string.Equals(item.Name, newName, StringComparison.Ordinal)) return item;

                string parentKey = item.ParentFolderID ?? "";
                bool caseOnly = string.Equals(item.Name, newName, StringComparison.OrdinalIgnoreCase);
                if (!caseOnly && CloudItems.Any(k => k.ItemID != item.ItemID
                    && string.Equals(k.ParentFolderID ?? "", parentKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(k.Name, newName, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new IOException($"Something called '{newName}' is already in this folder.");
                }

                string parentPath = ParentRelativePath(item.ParentFolderID);
                string oldRelativePath = item.RelativePath;
                string newRelativePath = string.IsNullOrEmpty(parentPath) ? newName : Path.Combine(parentPath, newName);
                string basePath = GetStorageBasePath();
                string oldFullPath = Path.GetFullPath(Path.Combine(basePath, oldRelativePath));
                string newFullPath = Path.GetFullPath(Path.Combine(basePath, newRelativePath));
                if (!newFullPath.StartsWith(basePath + Path.DirectorySeparatorChar))
                    throw new UnauthorizedAccessException("Access denied: path is outside the cloud storage directory.");
                if (!caseOnly && (File.Exists(newFullPath) || Directory.Exists(newFullPath)))
                    throw new IOException($"Something called '{newName}' is already in this folder.");

                bool isFolder = item.ItemType == CloudItemType.Folder;
                var descendants = isFolder ? CloudItems.Where(k => IsDescendantOfFolder(itemID, k)).ToList() : new List<CloudItem>();
                var (relocated, relocatedItems) = Relocated(item, descendants, item.ParentFolderID ?? "", newName, newRelativePath);

                bool onDisk = isFolder ? Directory.Exists(oldFullPath) : File.Exists(oldFullPath);
                if (onDisk)
                {
                    // Windows can't move "a" onto "A": go through a temporary name for a change of case.
                    string target = caseOnly ? newFullPath + ".renaming-" + Guid.NewGuid().ToString("N")[..8] : newFullPath;
                    if (isFolder) Directory.Move(oldFullPath, target); else File.Move(oldFullPath, target);
                    if (caseOnly)
                    {
                        if (isFolder) Directory.Move(target, newFullPath); else File.Move(target, newFullPath);
                    }
                    DataUtil.NoteExternalFileWrite(oldFullPath);
                    DataUtil.NoteExternalFileWrite(newFullPath);
                }

                PublishItems(relocatedItems);
                await SaveMetadata();
                ServiceLog($"Item '{oldRelativePath}' renamed to '{newName}' by {renamedBy}.");
                return relocated;
            }
            finally { metadataLock.Release(); }
        }

        /// <summary>
        /// The type to send a file inline as, or null when it must only ever be downloaded. Only kinds
        /// a page shows through an element (or reads as text) are inline: an uploaded HTML page served
        /// inline from the API's origin would run as part of it.
        /// </summary>
        public string? InlineMimeType(CloudItem item)
        {
            if (item == null || item.ItemType != CloudItemType.File) return null;
            string ext = Path.GetExtension(item.Name).ToLowerInvariant();
            if (IsVideo(item)) return GetVideoMimeType(item);
            return ext switch
            {
                ".jpg" or ".jpeg" or ".jfif" => "image/jpeg",
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                ".ico" => "image/x-icon",
                ".avif" => "image/avif",
                ".svg" => "image/svg+xml",
                ".mp3" => "audio/mpeg",
                ".wav" => "audio/wav",
                ".flac" => "audio/flac",
                ".aac" => "audio/aac",
                ".m4a" => "audio/mp4",
                ".opus" => "audio/ogg",
                ".oga" => "audio/ogg",
                ".pdf" => "application/pdf",
                ".txt" or ".md" or ".markdown" or ".log" or ".csv" or ".tsv" or ".json" or ".xml" or ".yml" or ".yaml"
                    or ".toml" or ".ini" or ".cfg" or ".conf" or ".srt" or ".vtt" or ".py" or ".cs" or ".js" or ".ts"
                    or ".tsx" or ".jsx" or ".vue" or ".css" or ".scss" or ".html" or ".htm" or ".sql" or ".sh" or ".ps1"
                    or ".bat" or ".java" or ".c" or ".cpp" or ".h" or ".go" or ".rs" or ".rb" or ".php" or ".lua" => "text/plain; charset=utf-8",
                _ => null,
            };
        }

        /// <summary>
        /// Resolves a file item to a path on disk without reading it. Download routes
        /// stream from this path; nothing ever buffers a whole file in memory.
        /// </summary>
        public string TryGetReadableFilePath(CloudItem item)
        {
            if (item == null || item.ItemType != CloudItemType.File) return null;
            string fullPath = GetFullItemPath(item);
            return File.Exists(fullPath) ? fullPath : null;
        }

        private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tiff", ".tif", ".ico", ".svg"
        };

        private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".mkv", ".avi", ".mov", ".qt", ".wmv", ".flv", ".webm", ".m4v", ".mpg", ".mpeg", ".3gp", ".3g2",
            ".ogv", ".ogg", ".ts", ".mts", ".m2ts", ".vob", ".asf", ".divx", ".mxf"
        };

        private static readonly Dictionary<string, string> VideoMimeTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            { ".mp4", "video/mp4" },
            { ".mkv", "video/x-matroska" },
            { ".avi", "video/x-msvideo" },
            { ".mov", "video/quicktime" },
            { ".qt", "video/quicktime" },
            { ".wmv", "video/x-ms-wmv" },
            { ".flv", "video/x-flv" },
            { ".webm", "video/webm" },
            { ".m4v", "video/x-m4v" },
            { ".mpg", "video/mpeg" },
            { ".mpeg", "video/mpeg" },
            { ".3gp", "video/3gpp" },
            { ".3g2", "video/3gpp2" },
            { ".ogv", "video/ogg" },
            { ".ogg", "video/ogg" },
            { ".ts", "video/mp2t" },
            { ".mts", "video/mp2t" },
            { ".m2ts", "video/mp2t" },
            { ".vob", "video/dvd" },
            { ".asf", "video/x-ms-asf" },
            { ".divx", "video/divx" },
            { ".mxf", "application/mxf" }
        };

        public string GetVideoMimeType(CloudItem item)
        {
            string ext = Path.GetExtension(item.Name);
            return VideoMimeTypes.TryGetValue(ext, out string mime) ? mime : "application/octet-stream";
        }

        public bool IsImage(CloudItem item)
        {
            return item.ItemType == CloudItemType.File && ImageExtensions.Contains(Path.GetExtension(item.Name));
        }

        public bool IsVideo(CloudItem item)
        {
            return item.ItemType == CloudItemType.File && VideoExtensions.Contains(Path.GetExtension(item.Name));
        }

        public bool IsPreviewable(CloudItem item)
        {
            return IsImage(item) || IsVideo(item);
        }

        private string GetThumbnailCachePath(string itemID, int width, int height)
        {
            string thumbnailsDir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudThumbnailsDirectory);
            return Path.Combine(thumbnailsDir, $"{itemID}_{width}x{height}.jpg");
        }

        private string GetVideoEmbedCachePath(string itemID)
        {
            string embedsDir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudVideoEmbedsDirectory);
            Directory.CreateDirectory(embedsDir);
            return Path.Combine(embedsDir, $"{itemID}_discord2.mp4");
        }

        /// <summary>
        /// Conversions from before they were written aside (see <see cref="UnfinishedPath"/>). Some are
        /// what a failed run left behind and nothing tells those apart, so all are deleted at start and
        /// made again when next asked for.
        /// </summary>
        internal const string LegacyVideoEmbeds = "*_discord.mp4";

        /// <summary>
        /// The only demuxers ffmpeg may pick for an uploaded file. Left to guess, ffmpeg reads a file
        /// that begins "ffconcat version 1.0" as a playlist (whatever its extension) and opens the
        /// other files it names, so a "video" could hand back someone else's private photos or videos.
        /// Playlist and script formats (concat, hls, dash...) are not on this list, and only local
        /// files may be opened.
        /// </summary>
        internal const string MediaInputFormats =
            "mov,matroska,avi,flv,asf,mpeg,mpegts,mpegvideo,m4v,h264,hevc,ogg,mxf,dv," +
            "image2,jpeg_pipe,png_pipe,apng,gif,webp_pipe,bmp_pipe,tiff_pipe,ico,svg_pipe";

        /// <summary>
        /// ffmpeg input options for an uploaded file. A "%d" in a path makes the image reader open a
        /// numbered series of files beside it, so a path with '%' in it is read as exactly that one file.
        /// </summary>
        internal static string MediaInputArguments(string sourcePath, bool image)
        {
            string args = $"-protocol_whitelist file -format_whitelist {MediaInputFormats}";
            if (image && sourcePath.Contains('%')) args = "-f image2 -pattern_type none " + args;
            return args;
        }

        /// <summary>
        /// Video transcodes running at once, across every item. Each is a full ffmpeg run that can
        /// take many minutes, and a public share link can ask for one per video in its folder.
        /// </summary>
        private readonly SemaphoreSlim videoEmbedSlots = new(1, 1);
        private int videoEmbedWaiting;
        internal const int VideoEmbedQueueLimit = 6;
        internal static readonly TimeSpan VideoEmbedQueueWait = TimeSpan.FromMinutes(10);
        internal static readonly TimeSpan VideoEmbedTimeout = TimeSpan.FromMinutes(90);

        /// <summary>
        /// MP4s are only copied into a new container, which normally takes seconds, so they have slots of
        /// their own and never wait for a transcode. The limit leaves room for the largest uploads.
        /// </summary>
        private readonly SemaphoreSlim videoRemuxSlots = new(2, 2);
        internal static readonly TimeSpan VideoRemuxTimeout = TimeSpan.FromMinutes(20);

        /// <summary>Test seams: stand in for the two ffmpeg runs (source, output, cancellation).</summary>
        internal Func<string, string, CancellationToken, Task>? RemuxForTests, TranscodeForTests;

        /// <summary>Half the cores at most, so a conversion never starves the rest of the server.</summary>
        private static readonly int VideoEmbedThreads = Math.Max(1, Environment.ProcessorCount / 2);

        private Task RemuxDiscordOptimizedMp4(string sourcePath, string outputPath, CancellationToken cancellationToken)
        {
            if (RemuxForTests != null) return RemuxForTests(sourcePath, outputPath, cancellationToken);
            return FFMpegArguments
                .FromFileInput(sourcePath, true, options => options.WithCustomArgument(MediaInputArguments(sourcePath, image: false)))
                .OutputToFile(outputPath, true, options => options
                    .WithCustomArgument("-map 0:v:0 -map 0:a? -c copy -movflags +faststart")
                    .ForceFormat("mp4"))
                .CancellableThrough(cancellationToken, 5000)
                .ProcessAsynchronously();
        }

        private Task TranscodeDiscordOptimizedMp4(string sourcePath, string outputPath, CancellationToken cancellationToken)
        {
            if (TranscodeForTests != null) return TranscodeForTests(sourcePath, outputPath, cancellationToken);
            return FFMpegArguments
                .FromFileInput(sourcePath, true, options => options.WithCustomArgument(MediaInputArguments(sourcePath, image: false)))
                .OutputToFile(outputPath, true, options => options
                    .WithCustomArgument($"-map 0:v:0 -map 0:a? -vf \"scale='min(1280,iw)':'min(720,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2\" -c:v libx264 -preset veryfast -crf 23 -pix_fmt yuv420p -threads {VideoEmbedThreads} -c:a aac -b:a 128k -movflags +faststart")
                    .ForceFormat("mp4"))
                .CancellableThrough(cancellationToken, 5000)
                .ProcessAsynchronously();
        }

        /// <summary>
        /// A sibling of <paramref name="finalPath"/> for ffmpeg to write into. It is moved into place
        /// only once ffmpeg finished, so a failed or killed run never leaves a broken file that is
        /// then served as if it were complete. Keeps the extension, which ffmpeg's muxers go by.
        /// </summary>
        private static string UnfinishedPath(string finalPath)
            => Path.Combine(Path.GetDirectoryName(finalPath)!,
                Path.GetFileNameWithoutExtension(finalPath) + "." + Guid.NewGuid().ToString("N") + UnfinishedMarker + Path.GetExtension(finalPath));

        private const string UnfinishedMarker = ".unfinished";

        /// <summary>Outputs a previous run was still writing when it stopped.</summary>
        private const string UnfinishedMedia = "*" + UnfinishedMarker + ".*";

        /// <summary>Moves a finished output into place; false (and the output removed) when that fails.</summary>
        private bool Promote(string unfinishedPath, string finalPath)
        {
            try
            {
                if (!File.Exists(unfinishedPath) || new FileInfo(unfinishedPath).Length == 0) return false;
                File.Move(unfinishedPath, finalPath, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, $"Could not put {finalPath} in place.");
                return false;
            }
            finally
            {
                try { if (File.Exists(unfinishedPath)) File.Delete(unfinishedPath); } catch { }
            }
        }

        /// <summary>At start: clears derived files that must not be served.</summary>
        internal void DeleteMedia(string folder, string pattern)
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                foreach (string file in Directory.EnumerateFiles(folder, pattern))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, $"Could not clear old previews in {folder}.");
            }
        }

        public async Task<string?> GetDiscordCompatibleVideoPath(CloudItem item)
        {
            string sourcePath = GetFullItemPath(item);
            if (!File.Exists(sourcePath)) return null;

            string sourceExtension = Path.GetExtension(item.Name);
            string cachePath = GetVideoEmbedCachePath(item.ItemID);

            // Fast path: cache exists and is up-to-date - avoid acquiring transcode lock
            // so concurrent Range requests during playback don't serialize behind each other.
            // Only finished conversions are ever at cachePath (see UnfinishedPath).
            if (File.Exists(cachePath) && File.GetLastWriteTimeUtc(cachePath) >= File.GetLastWriteTimeUtc(sourcePath))
            {
                return cachePath;
            }

            var transcodeLock = videoEmbedTranscodeLocks.GetOrAdd(item.ItemID, _ => new SemaphoreSlim(1, 1));
            await transcodeLock.WaitAsync();
            string? unfinished = null;
            try
            {
                var sourceWriteTime = File.GetLastWriteTimeUtc(sourcePath);
                if (File.Exists(cachePath) && File.GetLastWriteTimeUtc(cachePath) >= sourceWriteTime)
                {
                    return cachePath;
                }

                unfinished = UnfinishedPath(cachePath);
                bool isMp4 = string.Equals(sourceExtension, ".mp4", StringComparison.OrdinalIgnoreCase);
                if (!(isMp4 && await TryRemuxInSlot(sourcePath, unfinished)))
                {
                    if (!await TranscodeInSlot(item, sourcePath, unfinished)) return null;
                }
                return Promote(unfinished, cachePath) ? cachePath : null;
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, $"Failed to generate Discord-compatible MP4 for {sourcePath}");
                return null;
            }
            finally
            {
                if (unfinished != null)
                {
                    try { if (File.Exists(unfinished)) File.Delete(unfinished); } catch { }
                }
                transcodeLock.Release();
            }
        }

        /// <summary>False when the video can't simply be copied and needs a transcode. Throws when it took too long.</summary>
        private async Task<bool> TryRemuxInSlot(string sourcePath, string outputPath)
        {
            if (!await videoRemuxSlots.WaitAsync(VideoRemuxTimeout))
                throw new TimeoutException($"Video remux gave up after waiting {VideoRemuxTimeout.TotalMinutes:0} minutes for others to finish.");
            try
            {
                using var timeout = new CancellationTokenSource(VideoRemuxTimeout);
                try
                {
                    await RemuxDiscordOptimizedMp4(sourcePath, outputPath, timeout.Token);
                }
                catch (Exception ex) when (!timeout.IsCancellationRequested)
                {
                    ServiceLogError(ex, $"Failed to remux Discord MP4 for {sourcePath}; retrying with full transcode");
                    if (File.Exists(outputPath)) File.Delete(outputPath);
                    return false;
                }
                if (timeout.IsCancellationRequested)
                    throw new TimeoutException($"Video remux stopped after {VideoRemuxTimeout.TotalMinutes:0} minutes.");
                return true;
            }
            finally { videoRemuxSlots.Release(); }
        }

        /// <summary>False when too many transcodes are already waiting, or the wait for one was too long.</summary>
        private async Task<bool> TranscodeInSlot(CloudItem item, string sourcePath, string outputPath)
        {
            bool haveSlot;
            try
            {
                if (Interlocked.Increment(ref videoEmbedWaiting) > VideoEmbedQueueLimit)
                {
                    ServiceLog($"Video conversion for '{item.Name}' refused: {VideoEmbedQueueLimit} are already waiting.");
                    return false;
                }
                haveSlot = await videoEmbedSlots.WaitAsync(VideoEmbedQueueWait);
            }
            finally { Interlocked.Decrement(ref videoEmbedWaiting); }
            if (!haveSlot)
            {
                ServiceLog($"Video conversion for '{item.Name}' gave up after waiting {VideoEmbedQueueWait.TotalMinutes:0} minutes for another to finish.");
                return false;
            }

            try
            {
                using var timeout = new CancellationTokenSource(VideoEmbedTimeout);
                await TranscodeDiscordOptimizedMp4(sourcePath, outputPath, timeout.Token);
                if (timeout.IsCancellationRequested)
                    throw new TimeoutException($"Video conversion stopped after {VideoEmbedTimeout.TotalMinutes:0} minutes.");
                return true;
            }
            finally { videoEmbedSlots.Release(); }
        }

        /// <summary>
        /// A folder of photos opened in a grid asks for every thumbnail at once; each one not yet
        /// cached is an ffmpeg process. Generation queues here instead of starting them all together.
        /// </summary>
        private static readonly SemaphoreSlim previewGenerationSlots = new(Math.Max(2, Environment.ProcessorCount / 2));

        /// <summary>
        /// The thumbnails asked for most recently, in memory. In Nov 2026 not one of 119 thumbnail
        /// requests in 30 days finished under 29 ms (p50 601 ms), so a repeat view was paying for a
        /// disk read or a fresh ffmpeg run every time. A file's bytes never change under its id
        /// (an upload is always a new item), so id, size and box identify a thumbnail.
        /// </summary>
        private readonly ThumbnailMemory thumbnailMemory = new(24L * 1024 * 1024);

        /// <summary>Where a preview came from: the response says so (X-KliveCloud-Preview) and so does the trace.</summary>
        /// <summary>
        /// Where a thumbnail came from, or why there isn't one. None = making it failed. Missing = the file
        /// is not on disk (it was moved or deleted, often while the page still listed it: on 13 Nov 2026 a
        /// delete and two moves left 6 thumbnail requests in one second answered 500). Unsupported = not an
        /// image or a video.
        /// </summary>
        public enum PreviewSource { None, Memory, Disk, Made, Missing, Unsupported }

        public readonly record struct PreviewResult(byte[]? Data, PreviewSource Source);

        /// <summary>Kept for callers that only want the bytes.</summary>
        public async Task<byte[]> GeneratePreview(CloudItem item, int maxWidth, int maxHeight)
            => (await GetPreviewAsync(item, maxWidth, maxHeight)).Data!;

        /// <summary>
        /// The box sizes thumbnails are made at. A request is served from the smallest box that holds
        /// it (the picture keeps its shape and the page scales it down). Every size used to be made
        /// and kept separately, so a public link could ask for millions of sizes of one photo, each an
        /// ffmpeg run and a file kept until the item was deleted.
        /// </summary>
        internal static readonly int[] PreviewSizes = { 64, 160, 320, 640, 1280, 1920 };

        internal static int SnapPreviewSize(int requested)
        {
            foreach (int size in PreviewSizes)
            {
                if (requested <= size) return size;
            }
            return PreviewSizes[^1];
        }

        public async Task<PreviewResult> GetPreviewAsync(CloudItem item, int maxWidth, int maxHeight)
        {
            maxWidth = SnapPreviewSize(maxWidth);
            maxHeight = SnapPreviewSize(maxHeight);
            string memoryKey = $"{item.ItemID}_{maxWidth}x{maxHeight}";
            byte[]? remembered = thumbnailMemory.Get(memoryKey, item.FileSizeBytes);
            if (remembered != null)
            {
                using (Omnipotent.Services.KliveAPI.Telemetry.RequestTrace.AmbientSpan("preview-memory")) return new PreviewResult(remembered, PreviewSource.Memory);
            }

            string sourcePath = GetFullItemPath(item);
            if (!File.Exists(sourcePath)) return new PreviewResult(null, PreviewSource.Missing);
            // Nothing to make: answer before taking one of the two generation slots.
            if (!IsImage(item) && !IsVideo(item)) return new PreviewResult(null, PreviewSource.Unsupported);

            string cachePath = GetThumbnailCachePath(item.ItemID, maxWidth, maxHeight);
            bool IsCached() => File.Exists(cachePath) && File.GetLastWriteTimeUtc(cachePath) >= File.GetLastWriteTimeUtc(sourcePath);

            async Task<PreviewResult> FromDisk()
            {
                byte[] data;
                using (Omnipotent.Services.KliveAPI.Telemetry.RequestTrace.AmbientSpan("preview-disk")) data = await File.ReadAllBytesAsync(cachePath);
                thumbnailMemory.Put(memoryKey, item.FileSizeBytes, data);
                return new PreviewResult(data, PreviewSource.Disk);
            }

            if (IsCached()) return await FromDisk();

            if (PreviewVersion(memoryKey, sourcePath) is not string version) return new PreviewResult(null, PreviewSource.Missing);
            if (await IsKnownUnreadable(version)) return new PreviewResult(null, PreviewSource.None);

            // The first caller makes it and everyone else asking meanwhile waits for the same one. It takes
            // no caller's cancellation, so one of them going away changes nothing for the others.
            var mine = new Lazy<Task<PreviewResult>>(Make);
            var shared = previewsBeingMade.GetOrAdd(version, mine);
            if (ReferenceEquals(shared, mine)) return await mine.Value;
            using (Omnipotent.Services.KliveAPI.Telemetry.RequestTrace.AmbientSpan("preview-queue")) return await shared.Value;

            async Task<PreviewResult> Make()
            {
                try
                {
                    await Task.Yield(); // those who join never wait on the thread that starts it
                    using (Omnipotent.Services.KliveAPI.Telemetry.RequestTrace.AmbientSpan("preview-queue")) await previewGenerationSlots.WaitAsync();
                    try
                    {
                        // One that finished between this caller's look and its turn may have just made (or failed) this.
                        if (IsCached()) return await FromDisk();
                        if (await IsKnownUnreadable(version)) return new PreviewResult(null, PreviewSource.None);
                        byte[]? made;
                        bool unreadable;
                        using (Omnipotent.Services.KliveAPI.Telemetry.RequestTrace.AmbientSpan("preview-make"))
                        {
                            (made, unreadable) = IsImage(item) ? await GenerateImageThumbnail(sourcePath, cachePath, maxWidth, maxHeight)
                                : await GenerateVideoThumbnail(sourcePath, cachePath, maxWidth, maxHeight);
                        }
                        if (made != null)
                        {
                            thumbnailMemory.Put(memoryKey, item.FileSizeBytes, made);
                            return new PreviewResult(made, PreviewSource.Made);
                        }
                        // A file moved or deleted while it was queued or being made is missing, not a failure.
                        if (!File.Exists(sourcePath)) return new PreviewResult(null, PreviewSource.Missing);
                        if (unreadable && PreviewVersion(memoryKey, sourcePath) == version) RememberUnreadable(version);
                        return new PreviewResult(null, PreviewSource.None);
                    }
                    finally
                    {
                        previewGenerationSlots.Release();
                    }
                }
                finally
                {
                    previewsBeingMade.TryRemove(version, out _);
                }
            }
        }

        /// <summary>Thumbnails being made now, by <see cref="PreviewVersion"/>.</summary>
        private readonly ConcurrentDictionary<string, Lazy<Task<PreviewResult>>> previewsBeingMade = new(StringComparer.Ordinal);

        /// <summary>
        /// Files ffmpeg said it can't read, by <see cref="PreviewVersion"/>, and when to try again
        /// (<see cref="Environment.TickCount64"/>). Each view of one used to start ffmpeg again. Only the
        /// file itself decides this, and the key has its modified time and length, so a changed file is
        /// tried at once. The setting KliveCloudRememberUnreadablePreviews (on) turns it off.
        /// </summary>
        private readonly ConcurrentDictionary<string, long> unreadablePreviews = new(StringComparer.Ordinal);
        internal TimeSpan UnreadablePreviewLife = TimeSpan.FromMinutes(5);
        private const int UnreadablePreviewLimit = 2000;

        /// <summary>Test seam: stands in for the ffmpeg run of an image (source, output, width, height).</summary>
        internal Func<string, string, int, int, Task>? ThumbnailForTests;

        /// <summary>One item, size and state of its file on disk; null when the file isn't there.</summary>
        private static string? PreviewVersion(string memoryKey, string sourcePath)
        {
            var file = new FileInfo(sourcePath);
            return file.Exists ? $"{memoryKey}|{file.LastWriteTimeUtc.Ticks}|{file.Length}|{sourcePath}" : null;
        }

        private async Task<bool> IsKnownUnreadable(string version)
        {
            if (!unreadablePreviews.TryGetValue(version, out long retryAt)) return false;
            if (Environment.TickCount64 >= retryAt)
            {
                unreadablePreviews.TryRemove(version, out _);
                return false;
            }
            try { return await GetBoolOmniSetting("KliveCloudRememberUnreadablePreviews", defaultValue: true); }
            catch { return true; }
        }

        private void RememberUnreadable(string version)
        {
            if (unreadablePreviews.Count >= UnreadablePreviewLimit)
            {
                foreach (var entry in unreadablePreviews)
                {
                    if (Environment.TickCount64 >= entry.Value) unreadablePreviews.TryRemove(entry.Key, out _);
                }
                if (unreadablePreviews.Count >= UnreadablePreviewLimit) unreadablePreviews.Clear();
            }
            unreadablePreviews[version] = Environment.TickCount64 + (long)UnreadablePreviewLife.TotalMilliseconds;
        }

        /// <summary>What ffmpeg and ffprobe say when the file itself is the problem.</summary>
        private static readonly string[] UnreadableSigns =
        {
            "Invalid data found when processing input", "moov atom not found", "does not contain any stream", "no decoder found for",
        };

        /// <summary>What they say when something around it is, which may have passed by the next view.</summary>
        private static readonly string[] PassingSigns =
        {
            "No space left on device", "Permission denied", "Input/output error", "Cannot allocate memory",
            "Resource temporarily unavailable", "Device or resource busy", "Too many open files", "No such file or directory",
        };

        /// <summary>
        /// Whether a failed run proves the file can't be read. Anything not recognised (ffmpeg missing or
        /// stopped, a full disk, a locked file) counts as passing.
        /// </summary>
        internal static bool SaysUnreadable(Exception ex)
        {
            string? said = ex switch
            {
                FFMpegException ffmpeg => ffmpeg.Message + "\n" + ffmpeg.FFMpegErrorOutput,
                FFProbeProcessException ffprobe => ffprobe.Message + "\n" + string.Join("\n", ffprobe.ProcessErrors ?? Array.Empty<string>()),
                _ => null,
            };
            return said != null
                && UnreadableSigns.Any(sign => said.Contains(sign, StringComparison.OrdinalIgnoreCase))
                && !PassingSigns.Any(sign => said.Contains(sign, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>A byte-bounded least-recently-used store of thumbnails.</summary>
        internal sealed class ThumbnailMemory
        {
            private sealed class Entry
            {
                public required byte[] Data;
                public required long Stamp;
                public long LastUse;
            }

            private readonly long maxBytes;
            private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
            private readonly object gate = new();
            private long bytes;
            private long clock;

            public ThumbnailMemory(long maxBytes) => this.maxBytes = maxBytes;

            public long Bytes { get { lock (gate) return bytes; } }
            public int Count { get { lock (gate) return entries.Count; } }

            /// <summary>The thumbnail for <paramref name="key"/> if it was made from the same version (<paramref name="stamp"/>).</summary>
            public byte[]? Get(string key, long stamp)
            {
                lock (gate)
                {
                    if (!entries.TryGetValue(key, out var entry)) return null;
                    if (entry.Stamp != stamp)
                    {
                        entries.Remove(key);
                        bytes -= entry.Data.Length;
                        return null;
                    }
                    entry.LastUse = ++clock;
                    return entry.Data;
                }
            }

            public void Put(string key, long stamp, byte[] data)
            {
                if (data == null || data.Length == 0 || data.Length > maxBytes / 8) return;
                lock (gate)
                {
                    if (entries.Remove(key, out var old)) bytes -= old.Data.Length;
                    entries[key] = new Entry { Data = data, Stamp = stamp, LastUse = ++clock };
                    bytes += data.Length;
                    while (bytes > maxBytes && entries.Count > 1)
                    {
                        var oldest = entries.MinBy(pair => pair.Value.LastUse);
                        entries.Remove(oldest.Key);
                        bytes -= oldest.Value.Data.Length;
                    }
                }
            }

            /// <summary>Drops every size of one item's thumbnail (it was deleted).</summary>
            public void Forget(string itemId)
            {
                lock (gate)
                {
                    foreach (string key in entries.Keys.Where(k => k.StartsWith(itemId + "_", StringComparison.OrdinalIgnoreCase)).ToList())
                    {
                        bytes -= entries[key].Data.Length;
                        entries.Remove(key);
                    }
                }
            }
        }

        /// <summary>The thumbnail, or null and whether the file itself is why (see <see cref="SaysUnreadable"/>).</summary>
        private async Task<(byte[]? Made, bool Unreadable)> GenerateImageThumbnail(string sourcePath, string cachePath, int maxWidth, int maxHeight)
        {
            string unfinished = UnfinishedPath(cachePath);
            try
            {
                if (ThumbnailForTests != null) await ThumbnailForTests(sourcePath, unfinished, maxWidth, maxHeight);
                else await FFMpegArguments
                    .FromFileInput(sourcePath, true, options => options.WithCustomArgument(MediaInputArguments(sourcePath, image: true)))
                    .OutputToFile(unfinished, true, options => options
                        .WithCustomArgument($"-vf \"scale='min({maxWidth},iw)':min'({maxHeight},ih)':force_original_aspect_ratio=decrease\"")
                        .WithFrameOutputCount(1)
                        .ForceFormat("image2"))
                    .ProcessAsynchronously();

                if (File.Exists(unfinished) && new FileInfo(unfinished).Length > 0)
                {
                    byte[] made = await File.ReadAllBytesAsync(unfinished);
                    Promote(unfinished, cachePath);
                    return (made, false);
                }
            }
            catch (Exception ex)
            {
                // Gone while ffmpeg worked on it (moved or deleted): the caller says so, nothing failed.
                if (File.Exists(sourcePath))
                {
                    ServiceLogError(ex, $"Failed to generate image thumbnail for {sourcePath}");
                    return (null, SaysUnreadable(ex));
                }
            }
            finally
            {
                try { if (File.Exists(unfinished)) File.Delete(unfinished); } catch { }
            }
            return (null, false);
        }

        private async Task<(byte[]? Made, bool Unreadable)> GenerateVideoThumbnail(string sourcePath, string cachePath, int maxWidth, int maxHeight)
        {
            string unfinished = UnfinishedPath(cachePath);
            try
            {
                string inputArguments = MediaInputArguments(sourcePath, image: false);
                var mediaInfo = await FFProbe.AnalyseAsync(sourcePath, null, default, inputArguments);
                TimeSpan captureTime = mediaInfo.Duration.TotalSeconds > 1
                    ? TimeSpan.FromSeconds(1)
                    : TimeSpan.Zero;

                await FFMpegArguments
                    .FromFileInput(sourcePath, false, options => options
                        .Seek(captureTime)
                        .WithCustomArgument(inputArguments))
                    .OutputToFile(unfinished, true, options => options
                        .WithCustomArgument($"-vf \"scale='min({maxWidth},iw)':min'({maxHeight},ih)':force_original_aspect_ratio=decrease\"")
                        .WithFrameOutputCount(1)
                        .ForceFormat("image2"))
                    .ProcessAsynchronously();

                if (File.Exists(unfinished) && new FileInfo(unfinished).Length > 0)
                {
                    byte[] made = await File.ReadAllBytesAsync(unfinished);
                    Promote(unfinished, cachePath);
                    return (made, false);
                }
            }
            catch (Exception ex)
            {
                if (File.Exists(sourcePath))
                {
                    ServiceLogError(ex, $"Failed to generate video thumbnail for {sourcePath}");
                    return (null, SaysUnreadable(ex));
                }
            }
            finally
            {
                try { if (File.Exists(unfinished)) File.Delete(unfinished); } catch { }
            }
            return (null, false);
        }
    }
}
