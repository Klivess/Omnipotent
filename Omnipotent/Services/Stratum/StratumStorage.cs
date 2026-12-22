using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.Stratum
{
    /// <summary>
    /// On-disk storage for Stratum projects. Metadata lives in a single JSON index;
    /// artifact and attachment binaries are content-addressed under per-user folders.
    ///
    /// Layout:
    ///   Stratum/stratum_index.json                             (.bak beside it is the previous save)
    ///   Stratum/Projects/&lt;ownerUserID&gt;/&lt;projectID&gt;/...     (currently unused; reserved for per-project work)
    ///   Stratum/Artifacts/&lt;ownerUserID&gt;/&lt;sha256&gt;             (content-addressed blobs)
    ///   Stratum/Attachments/&lt;ownerUserID&gt;/&lt;sha256&gt;
    ///   Stratum/Conversations/&lt;projectID&gt;_&lt;agentRole&gt;.json (per-project chat threads)
    /// </summary>
    public class StratumStorage
    {
        // Lock order: an owner's blob lock, then saveLock, then indexLock.
        private readonly object indexLock = new();
        private readonly object saveLock = new();
        private readonly ConcurrentDictionary<string, object> blobLocks = new(StringComparer.Ordinal);

        // The live projects, only touched under indexLock, and what everyone else sees of them.
        private readonly Dictionary<string, StratumProject> projectsById = new(StringComparer.Ordinal);
        private readonly Dictionary<string, PublishedProject> publishedById = new(StringComparer.Ordinal);
        private long indexVersion;      // under indexLock: bumped by every change
        private long savedVersion;      // under saveLock: the last version on disk
        private bool loaded;            // under indexLock: false until the index was really read
        private string? loadError;

        /// <summary>One project's JSON as saved, and a copy parsed from it for readers to enumerate without a lock.</summary>
        private sealed record PublishedProject(string Json, Lazy<StratumProject> Snapshot);

        private readonly string indexFilePath;
        private readonly string artifactsRoot;
        private readonly string attachmentsRoot;
        private readonly string projectsRoot;
        private readonly string conversationsRoot;
        private readonly Action<string> log;

        private readonly object conversationsLock = new();

        /// <summary>Raised with the project ID once a deleted project is off the index, so the stores that keep
        /// their own files for it (runs, timeline) can remove them.</summary>
        public Action<string>? ProjectDeleted { get; set; }

        public StratumStorage(Action<string> log)
            : this(log, OmniPaths.GetPath(OmniPaths.GlobalPaths.StratumDirectory)) { }

        internal StratumStorage(Action<string> log, string root)
        {
            this.log = log ?? (_ => { });

            string Under(string globalPath) => Path.Combine(root, Path.GetFileName(globalPath));
            artifactsRoot = Under(OmniPaths.GlobalPaths.StratumArtifactsDirectory);
            attachmentsRoot = Under(OmniPaths.GlobalPaths.StratumAttachmentsDirectory);
            projectsRoot = Under(OmniPaths.GlobalPaths.StratumProjectsDirectory);
            conversationsRoot = Under(OmniPaths.GlobalPaths.StratumConversationsDirectory);
            indexFilePath = Under(OmniPaths.GlobalPaths.StratumMetadataFile);

            Directory.CreateDirectory(root);
            Directory.CreateDirectory(artifactsRoot);
            Directory.CreateDirectory(attachmentsRoot);
            Directory.CreateDirectory(projectsRoot);
            Directory.CreateDirectory(conversationsRoot);
            Directory.CreateDirectory(Under(OmniPaths.GlobalPaths.StratumWorkDirectory));
        }

        public void Load()
        {
            long version = 0;
            lock (indexLock)
            {
                loaded = false;
                if (TryLoadUnlocked(out bool migrated) && migrated) version = indexVersion;
            }
            if (version == 0) return;
            try { SaveIndex(version); }
            catch (Exception ex) { log($"Failed to save the migrated Stratum index: {ex.Message}"); }
        }

        /// <summary>A failed load is retried on the next use. Until one works nothing is served as empty and
        /// nothing is saved, since that save would replace every user's projects.</summary>
        private void RequireLoadedUnlocked()
        {
            if (!loaded && !TryLoadUnlocked(out _))
                throw new IOException($"Stratum's project index could not be read, so projects are unavailable and nothing is saved until it can be: {loadError}");
        }

        private bool TryLoadUnlocked(out bool migrated)
        {
            migrated = false;
            List<StratumProject> list;
            try { list = ReadIndexOrFallback(); }
            catch (Exception ex)
            {
                if (loadError != ex.Message) log($"Failed to load Stratum index: {ex.Message}");
                loadError = ex.Message;
                return false;
            }

            projectsById.Clear();
            publishedById.Clear();
            foreach (var p in list)
            {
                if (p == null || string.IsNullOrWhiteSpace(p.ProjectID)) continue;
                migrated |= MigrateProject(p);
                projectsById[p.ProjectID] = p;
            }
            foreach (var p in projectsById.Values) PublishUnlocked(p);
            loaded = true;
            loadError = null;
            log($"Loaded {projectsById.Count} Stratum projects.");
            return true;
        }

        /// <summary>
        /// Reads the index. When it is missing, empty or does not parse, the newest readable copy beside it takes its
        /// place and the damaged file is set aside. Throws when an index exists but no copy can be read.
        /// </summary>
        private List<StratumProject> ReadIndexOrFallback()
        {
            string tmp = indexFilePath + ".tmp", backup = indexFilePath + ".bak";
            string? damage = null;
            // Empty counts as missing: OmniStartupManager creates an empty file when there is none.
            if (new FileInfo(indexFilePath) is { Exists: true, Length: > 0 })
            {
                // An IOException (locked, disk error) is not damage: it propagates and the load is retried.
                try { return ReadIndexFile(indexFilePath); }
                catch (JsonException ex) { damage = ex.Message; }
            }

            var copies = new[] { tmp, backup }.Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).ToList();
            foreach (var copy in copies)
            {
                List<StratumProject> list;
                try { list = ReadIndexFile(copy); }
                catch (JsonException) { continue; }
                if (damage != null) SetAside(indexFilePath);
                File.Copy(copy, indexFilePath, overwrite: true);
                log($"The Stratum index was {(damage == null ? "missing" : $"damaged ({damage})")}; restored it from {Path.GetFileName(copy)}.");
                return list;
            }

            if (damage != null) throw new InvalidDataException($"the index is damaged ({damage}) and no copy of it is readable");
            if (copies.Contains(backup)) throw new InvalidDataException("the index is missing and its backup is damaged");
            // Only a half-written .tmp: the very first save never finished.
            if (copies.Count > 0) SetAside(tmp);
            return new();
        }

        private static List<StratumProject> ReadIndexFile(string path)
            => JsonConvert.DeserializeObject<List<StratumProject>>(File.ReadAllText(path)) ?? throw new JsonSerializationException("the file is empty");

        private static void SetAside(string path) => File.Move(path, $"{path}.damaged-{DateTime.UtcNow:yyyyMMddHHmmssfff}");

        // ─────────── Legacy migration ───────────
        private static readonly Regex VersionSuffixRx = new(@"_v\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex AssemblyProgressRx = new(@"^assembly[_-]progress(?:[_-]after[_-]?\d+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex PlanRx = new(@"^plan(?:_v\d+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex BlueprintRx = new(@"^mechanical[_-]blueprint(?:_v\d+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ElectronicsLayoutRx = new(@"^electronics[_-]layout(?:_v\d+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Backfills Role / SubtaskTitle, and supersede pointers for what it backfilled, on artifacts
        /// saved without them. Returns whether anything changed; a second pass changes nothing.</summary>
        private static bool MigrateProject(StratumProject p)
        {
            bool changed = false;
            var backfilled = new HashSet<StratumArtifact>();
            foreach (var rev in p.Revisions)
            {
                foreach (var art in rev.Artifacts)
                {
                    if (string.IsNullOrEmpty(art.Role))
                    {
                        var (role, subtask) = InferRoleAndSubtask(art);
                        if (role != null) { art.Role = role; backfilled.Add(art); changed = true; }
                        if (subtask != null) { art.SubtaskTitle = subtask; changed = true; }
                    }
                }
            }

            // An artifact that just got its role joins a (Role, SubtaskTitle, Kind) bucket AddArtifact never saw it in.
            // In those buckets the entries that are still current are chained by CreatedAt, newest left current.
            // Pointers that are already set stay as they are.
            var buckets = p.Revisions.SelectMany(r => r.Artifacts)
                .Where(a => !string.IsNullOrEmpty(a.Role))
                .GroupBy(a => $"{(a.Role ?? "").ToLowerInvariant()}|{(a.SubtaskTitle ?? "").ToLowerInvariant()}|{a.Kind}")
                .Where(bucket => bucket.Any(backfilled.Contains));
            foreach (var bucket in buckets)
            {
                var current = bucket.Where(a => string.IsNullOrEmpty(a.SupersededByArtifactID))
                    .OrderBy(a => a.CreatedAt).ThenBy(a => a.ArtifactID, StringComparer.Ordinal).ToList();
                for (int i = 0; i < current.Count - 1; i++)
                {
                    current[i].SupersededByArtifactID = current[i + 1].ArtifactID;
                    changed = true;
                }
            }
            return changed;
        }

        private static (string? role, string? subtaskTitle) InferRoleAndSubtask(StratumArtifact art)
        {
            string nameNoExt = Path.GetFileNameWithoutExtension(art.FileName ?? "");
            string lower = nameNoExt.ToLowerInvariant();

            // Honour explicit metadata if the agent already wrote it.
            if (art.Metadata.TryGetValue("role", out var hint))
            {
                string mappedRole = hint switch
                {
                    "assembly-progress" => StratumArtifactRoles.AssemblySnapshot,
                    "mechanical-blueprint" => StratumArtifactRoles.Blueprint,
                    "plan" => StratumArtifactRoles.Plan,
                    _ => hint,
                };
                art.Metadata.TryGetValue("subtask", out var subtaskHint);
                return (mappedRole, string.IsNullOrWhiteSpace(subtaskHint) ? null : subtaskHint);
            }

            if (PlanRx.IsMatch(lower) && art.Kind == StratumArtifactKind.Document)
                return (StratumArtifactRoles.Plan, null);
            if (BlueprintRx.IsMatch(lower) && art.Kind == StratumArtifactKind.Document)
                return (StratumArtifactRoles.Blueprint, null);
            if (ElectronicsLayoutRx.IsMatch(lower) && art.Kind == StratumArtifactKind.Document)
                return (StratumArtifactRoles.ElectronicsLayout, null);
            if (AssemblyProgressRx.IsMatch(lower) && (art.Kind == StratumArtifactKind.MeshGlb || art.Kind == StratumArtifactKind.StepCad))
                return (StratumArtifactRoles.AssemblySnapshot, null);

            switch (art.Kind)
            {
                case StratumArtifactKind.StepCad:
                case StratumArtifactKind.MeshGlb:
                case StratumArtifactKind.MeshStl:
                    {
                        string stem = VersionSuffixRx.Replace(nameNoExt, "");
                        // Strip a leading "Design_" prefix the planner-era pipeline used.
                        if (stem.StartsWith("Design_", StringComparison.OrdinalIgnoreCase))
                            stem = stem.Substring("Design_".Length);
                        stem = stem.Replace('_', ' ').Trim();
                        return (StratumArtifactRoles.Part, string.IsNullOrWhiteSpace(stem) ? null : stem);
                    }
                case StratumArtifactKind.CadQueryScript:
                    {
                        string stem = nameNoExt;
                        if (stem.EndsWith(".cq", StringComparison.OrdinalIgnoreCase)) stem = stem.Substring(0, stem.Length - 3);
                        stem = VersionSuffixRx.Replace(stem, "");
                        if (stem.StartsWith("Design_", StringComparison.OrdinalIgnoreCase))
                            stem = stem.Substring("Design_".Length);
                        stem = stem.Replace('_', ' ').Trim();
                        return (StratumArtifactRoles.Script, string.IsNullOrWhiteSpace(stem) ? null : stem);
                    }
                case StratumArtifactKind.Schematic: return (StratumArtifactRoles.ElectronicsSchematic, null);
                case StratumArtifactKind.WiringDiagram: return (StratumArtifactRoles.Wiring, null);
                case StratumArtifactKind.Bom: return (StratumArtifactRoles.Bom, null);
                case StratumArtifactKind.FirmwareProject: return (StratumArtifactRoles.Firmware, null);
                case StratumArtifactKind.SimulationResult: return (StratumArtifactRoles.SimulationResult, null);
            }
            return (null, null);
        }

        /// <summary>Makes the current state of a project what readers and the next save see. Returns the version to save.</summary>
        private long PublishUnlocked(StratumProject p)
        {
            string json = JsonConvert.SerializeObject(p);
            publishedById[p.ProjectID] = new PublishedProject(json, new Lazy<StratumProject>(() => JsonConvert.DeserializeObject<StratumProject>(json)!));
            return ++indexVersion;
        }

        /// <summary>
        /// Returns once <paramref name="version"/> is on disk. Called without indexLock, so requests that only read
        /// never wait for the disk, and changes made during a write share the next one.
        /// </summary>
        private void SaveIndex(long version)
        {
            lock (saveLock)
            {
                if (savedVersion >= version) return;
                List<string> projects;
                lock (indexLock)
                {
                    RequireLoadedUnlocked();
                    version = indexVersion;
                    projects = publishedById.Values.Select(p => p.Json).ToList();
                }
                StratumFiles.WriteAllTextAtomic(indexFilePath, "[" + string.Join(",\n", projects) + "]", indexFilePath + ".bak");
                savedVersion = version;
            }
        }

        // ── Projects ──
        public StratumProject CreateProject(string ownerUserID, string name, string description)
        {
            if (string.IsNullOrWhiteSpace(ownerUserID)) throw new ArgumentException("ownerUserID required");
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("name required");

            var project = new StratumProject
            {
                ProjectID = Guid.NewGuid().ToString("N"),
                OwnerUserID = ownerUserID,
                Name = name.Trim(),
                Description = description ?? "",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };

            // Seed an initial empty revision so the workbench always has something to render against.
            project.Revisions.Add(new StratumRevision
            {
                RevisionID = Guid.NewGuid().ToString("N"),
                Index = 0,
                Title = "Initial",
                Notes = "Project created.",
                CreatedAt = project.CreatedAt,
                CreatedByUserID = ownerUserID,
            });

            long version;
            lock (indexLock)
            {
                RequireLoadedUnlocked();
                projectsById[project.ProjectID] = project;
                version = PublishUnlocked(project);
            }
            SaveIndex(version);
            return GetProject(project.ProjectID) ?? project;
        }

        /// <summary>A copy of the project as of its last change, shared between callers: read it, never change it.</summary>
        public StratumProject? GetProject(string projectID)
        {
            PublishedProject? published;
            lock (indexLock)
            {
                RequireLoadedUnlocked();
                publishedById.TryGetValue(projectID, out published);
            }
            return published?.Snapshot.Value;
        }

        public List<string> AllProjectIDsSnapshot()
        {
            lock (indexLock)
            {
                RequireLoadedUnlocked();
                return projectsById.Keys.ToList();
            }
        }

        public List<StratumProject> ListProjectsForUser(string userID)
        {
            List<PublishedProject> published;
            lock (indexLock)
            {
                RequireLoadedUnlocked();
                published = projectsById.Values
                    .Where(p => string.Equals(p.OwnerUserID, userID, StringComparison.Ordinal))
                    .Select(p => publishedById[p.ProjectID])
                    .ToList();
            }
            return published.Select(p => p.Snapshot.Value).OrderByDescending(p => p.UpdatedAt).ToList();
        }

        public bool DeleteProject(string projectID, string requestingUserID)
        {
            StratumProject? p;
            long version;
            lock (indexLock)
            {
                RequireLoadedUnlocked();
                if (!projectsById.TryGetValue(projectID, out p)) return false;
                if (!string.Equals(p.OwnerUserID, requestingUserID, StringComparison.Ordinal)) return false;
                projectsById.Remove(projectID);
                publishedById.Remove(projectID);
                version = ++indexVersion;
            }
            // The files go only once the index without them is on disk.
            SaveIndex(version);
            ReleaseBlobs(artifactsRoot, p.OwnerUserID, ArtifactHashes(p), ArtifactHashes);
            ReleaseBlobs(attachmentsRoot, p.OwnerUserID, AttachmentHashes(p), AttachmentHashes);
            lock (conversationsLock)
            {
                foreach (var file in Directory.GetFiles(conversationsRoot, projectID + "_*")) StratumFiles.TryDelete(file, log);
            }
            try { ProjectDeleted?.Invoke(projectID); }
            catch (Exception ex) { log($"Failed to remove the run and timeline files of deleted project {projectID}: {ex.Message}"); }
            return true;
        }

        public void RenameProject(string projectID, string newName, string newDescription)
        {
            long version;
            lock (indexLock)
            {
                RequireLoadedUnlocked();
                if (!projectsById.TryGetValue(projectID, out var p)) return;
                if (!string.IsNullOrWhiteSpace(newName)) p.Name = newName.Trim();
                if (newDescription != null) p.Description = newDescription;
                p.UpdatedAt = DateTime.UtcNow;
                version = PublishUnlocked(p);
            }
            SaveIndex(version);
        }

        // ── Revisions ──
        public StratumRevision CreateRevision(string projectID, string title, string notes, string createdByUserID, string? agentRunID = null)
        {
            StratumRevision rev;
            long version;
            lock (indexLock)
            {
                RequireLoadedUnlocked();
                if (!projectsById.TryGetValue(projectID, out var p))
                    throw new InvalidOperationException("Project not found");

                rev = new StratumRevision
                {
                    RevisionID = Guid.NewGuid().ToString("N"),
                    Index = p.Revisions.Count,
                    Title = title ?? "",
                    Notes = notes ?? "",
                    CreatedAt = DateTime.UtcNow,
                    CreatedByUserID = createdByUserID,
                    ProducedByAgentRunID = agentRunID,
                };
                p.Revisions.Add(rev);
                p.UpdatedAt = rev.CreatedAt;
                version = PublishUnlocked(p);
            }
            SaveIndex(version);
            // The copy, not the live revision: artifacts may already be landing in that one.
            return GetProject(projectID)?.Revisions.FirstOrDefault(r => r.RevisionID == rev.RevisionID) ?? rev;
        }

        // ── Artifacts ──
        public StratumArtifact AddArtifact(string projectID, string revisionID, StratumArtifactKind kind, string fileName, string contentType, byte[] data, Dictionary<string, string>? metadata = null)
            => AddArtifact(projectID, revisionID, kind, fileName, contentType, data, metadata, role: null, subtaskTitle: null, autoSupersedePeers: true);

        /// <summary>
        /// Full artifact-add overload. <paramref name="role"/> and <paramref name="subtaskTitle"/> drive
        /// the grouped tree view in the UI. When <paramref name="autoSupersedePeers"/> is true (default),
        /// any prior current artifact within the same (role, subtaskTitle, kind) bucket on this project
        /// is automatically marked as superseded by the new one.
        /// </summary>
        public StratumArtifact AddArtifact(
            string projectID,
            string revisionID,
            StratumArtifactKind kind,
            string fileName,
            string contentType,
            byte[] data,
            Dictionary<string, string>? metadata,
            string? role,
            string? subtaskTitle,
            bool autoSupersedePeers = true)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));

            string ownerUserID = GetProject(projectID)?.OwnerUserID ?? throw new InvalidOperationException("Project not found");

            string hash = ComputeSha256(data);
            var artifact = new StratumArtifact
            {
                ArtifactID = Guid.NewGuid().ToString("N"),
                Kind = kind,
                FileName = fileName,
                ContentType = contentType ?? "application/octet-stream",
                SizeBytes = data.LongLength,
                ContentHash = hash,
                CreatedAt = DateTime.UtcNow,
                Metadata = metadata ?? new Dictionary<string, string>(),
                Role = role,
                SubtaskTitle = subtaskTitle,
            };

            long version;
            lock (BlobLockFor(ownerUserID))
            {
                lock (indexLock)
                {
                    RequireLoadedUnlocked();
                    if (!projectsById.TryGetValue(projectID, out var p))
                        throw new InvalidOperationException("Project not found");
                    if (!p.Revisions.Any(r => r.RevisionID == revisionID))
                        throw new InvalidOperationException("Revision not found");
                }
                StoreBlob(artifactsRoot, ownerUserID, hash, data);

                lock (indexLock)
                {
                    // Deleted while the blob was written: DeleteProject is waiting for the blob lock and won't know this one.
                    if (!projectsById.TryGetValue(projectID, out var p))
                    {
                        ReleaseBlobs(artifactsRoot, ownerUserID, new[] { hash }, ArtifactHashes);
                        throw new InvalidOperationException("Project not found");
                    }

                    if (autoSupersedePeers && !string.IsNullOrEmpty(role))
                    {
                        foreach (var existing in p.Revisions.SelectMany(r => r.Artifacts))
                        {
                            if (!string.IsNullOrEmpty(existing.SupersededByArtifactID)) continue;
                            if (existing.Kind != kind) continue;
                            if (!string.Equals(existing.Role, role, StringComparison.OrdinalIgnoreCase)) continue;
                            if (!string.Equals(existing.SubtaskTitle ?? "", subtaskTitle ?? "", StringComparison.OrdinalIgnoreCase)) continue;
                            existing.SupersededByArtifactID = artifact.ArtifactID;
                        }
                    }

                    p.Revisions.First(r => r.RevisionID == revisionID).Artifacts.Add(artifact);
                    p.UpdatedAt = DateTime.UtcNow;
                    version = PublishUnlocked(p);
                }
            }
            SaveIndex(version);
            return artifact;
        }

        /// <summary>Marks those of <paramref name="artifactIDs"/> that are still current as replaced by
        /// <paramref name="replacementArtifactID"/>, whatever bucket they are in.</summary>
        public void SupersedeArtifacts(string projectID, IEnumerable<string> artifactIDs, string replacementArtifactID)
        {
            var ids = artifactIDs.ToHashSet(StringComparer.Ordinal);
            long version;
            lock (indexLock)
            {
                RequireLoadedUnlocked();
                if (!projectsById.TryGetValue(projectID, out var p)) throw new InvalidOperationException("Project not found");
                var current = p.Revisions.SelectMany(r => r.Artifacts)
                    .Where(a => ids.Contains(a.ArtifactID) && a.ArtifactID != replacementArtifactID && string.IsNullOrEmpty(a.SupersededByArtifactID)).ToList();
                if (current.Count == 0) return;
                foreach (var old in current) old.SupersededByArtifactID = replacementArtifactID;
                p.UpdatedAt = DateTime.UtcNow;
                version = PublishUnlocked(p);
            }
            SaveIndex(version);
        }

        public (StratumProject project, StratumRevision revision, StratumArtifact artifact, string blobPath)? ResolveArtifact(string projectID, string artifactID)
        {
            var p = GetProject(projectID);
            if (p == null) return null;
            foreach (var rev in p.Revisions)
            {
                var art = rev.Artifacts.FirstOrDefault(a => a.ArtifactID == artifactID);
                if (art != null) return (p, rev, art, Path.Combine(artifactsRoot, p.OwnerUserID, art.ContentHash));
            }
            return null;
        }

        // ── Attachments ──
        public StratumAttachment AddAttachment(string projectID, string fileName, string contentType, byte[] data, string uploadedByUserID, string? caption = null)
        {
            string ownerUserID = GetProject(projectID)?.OwnerUserID ?? throw new InvalidOperationException("Project not found");

            string hash = ComputeSha256(data);
            var att = new StratumAttachment
            {
                AttachmentID = Guid.NewGuid().ToString("N"),
                FileName = fileName,
                ContentType = contentType ?? "application/octet-stream",
                SizeBytes = data.LongLength,
                ContentHash = hash,
                UploadedAt = DateTime.UtcNow,
                UploadedByUserID = uploadedByUserID,
                UserCaption = caption,
            };

            long version;
            lock (BlobLockFor(ownerUserID))
            {
                StoreBlob(attachmentsRoot, ownerUserID, hash, data);
                lock (indexLock)
                {
                    RequireLoadedUnlocked();
                    if (!projectsById.TryGetValue(projectID, out var p))
                    {
                        ReleaseBlobs(attachmentsRoot, ownerUserID, new[] { hash }, AttachmentHashes);
                        throw new InvalidOperationException("Project not found");
                    }
                    p.Attachments.Add(att);
                    p.UpdatedAt = DateTime.UtcNow;
                    version = PublishUnlocked(p);
                }
            }
            SaveIndex(version);
            return att;
        }

        public (StratumProject project, StratumAttachment attachment, string blobPath)? ResolveAttachment(string projectID, string attachmentID)
        {
            var p = GetProject(projectID);
            var att = p?.Attachments.FirstOrDefault(a => a.AttachmentID == attachmentID);
            if (att == null) return null;
            return (p!, att, Path.Combine(attachmentsRoot, p!.OwnerUserID, att.ContentHash));
        }

        public bool DeleteAttachment(string projectID, string attachmentID, string requestingUserID)
        {
            List<StratumAttachment> removed;
            long version;
            lock (indexLock)
            {
                RequireLoadedUnlocked();
                if (!projectsById.TryGetValue(projectID, out var p)) return false;
                if (!string.Equals(p.OwnerUserID, requestingUserID, StringComparison.Ordinal)) return false;
                removed = p.Attachments.Where(a => a.AttachmentID == attachmentID).ToList();
                if (removed.Count == 0) return false;
                p.Attachments.RemoveAll(removed.Contains);
                p.UpdatedAt = DateTime.UtcNow;
                version = PublishUnlocked(p);
            }
            SaveIndex(version);
            ReleaseBlobs(attachmentsRoot, requestingUserID, removed.Select(a => a.ContentHash), AttachmentHashes);
            return true;
        }

        // ── Blobs ──

        // One owner's blobs are shared by content between projects, so adding a reference and dropping the last
        // one must not overlap.
        private object BlobLockFor(string ownerUserID) => blobLocks.GetOrAdd(ownerUserID, _ => new object());

        private static IEnumerable<string> ArtifactHashes(StratumProject p) => p.Revisions.SelectMany(r => r.Artifacts).Select(a => a.ContentHash);
        private static IEnumerable<string> AttachmentHashes(StratumProject p) => p.Attachments.Select(a => a.ContentHash);

        private static void StoreBlob(string root, string ownerUserID, string hash, byte[] data)
        {
            string userDir = Path.Combine(root, ownerUserID);
            Directory.CreateDirectory(userDir);
            string blobPath = Path.Combine(userDir, hash);
            if (File.Exists(blobPath)) return;
            // A half-written file under the hash would be taken for the finished blob from then on.
            File.WriteAllBytes(blobPath + ".tmp", data);
            File.Move(blobPath + ".tmp", blobPath, overwrite: true);
        }

        /// <summary>Deletes the blobs among <paramref name="hashes"/> that none of the owner's projects uses any more.</summary>
        private void ReleaseBlobs(string root, string ownerUserID, IEnumerable<string> hashes, Func<StratumProject, IEnumerable<string>> hashesOf)
        {
            lock (BlobLockFor(ownerUserID))
            {
                var unused = hashes.Where(h => !string.IsNullOrEmpty(h)).ToHashSet(StringComparer.Ordinal);
                lock (indexLock)
                {
                    foreach (var p in projectsById.Values.Where(p => string.Equals(p.OwnerUserID, ownerUserID, StringComparison.Ordinal)))
                        unused.ExceptWith(hashesOf(p));
                }
                foreach (var hash in unused)
                {
                    string blobPath = Path.Combine(root, ownerUserID, hash);
                    if (File.Exists(blobPath)) StratumFiles.TryDelete(blobPath, log);
                }
            }
        }

        // ── Conversations (persistent agent chat) ──

        private sealed class ConversationFile
        {
            public StratumConversation Conversation { get; set; } = new();
            public List<StratumChatMessage> Messages { get; set; } = new();
        }

        private string ConversationPath(string projectID, string agentRole)
            => Path.Combine(conversationsRoot, $"{projectID}_{SanitizeForFileName(agentRole)}.json");

        private static string SanitizeForFileName(string s)
        {
            var invalid = Path.GetInvalidFileNameChars();
            return new string((s ?? "").Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        }

        /// <summary>Reads the thread from disk each time: these are legacy chats nothing polls, and agentRole comes
        /// from the caller. A file that cannot be read throws, so an append never replaces it.</summary>
        private ConversationFile LoadOrCreateConversation(string projectID, string agentRole)
        {
            string path = ConversationPath(projectID, agentRole);
            var file = File.Exists(path)
                ? JsonConvert.DeserializeObject<ConversationFile>(File.ReadAllText(path)) ?? throw new InvalidDataException($"Stratum conversation '{Path.GetFileName(path)}' is empty.")
                : new ConversationFile();

            if (string.IsNullOrEmpty(file.Conversation.ConversationID))
            {
                file.Conversation = new StratumConversation
                {
                    // The same ID on every read of a thread that has no file yet.
                    ConversationID = ComputeSha256(System.Text.Encoding.UTF8.GetBytes($"{projectID}::{agentRole}"))[..32],
                    ProjectID = projectID,
                    AgentRole = agentRole,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                    NextSequence = 1,
                };
            }
            return file;
        }

        private void FlushConversation(ConversationFile file)
            => StratumFiles.WriteAllTextAtomic(ConversationPath(file.Conversation.ProjectID, file.Conversation.AgentRole),
                JsonConvert.SerializeObject(file, Formatting.Indented));

        public StratumConversation GetOrCreateConversation(string projectID, string agentRole)
        {
            lock (conversationsLock)
            {
                var file = LoadOrCreateConversation(projectID, agentRole);
                return file.Conversation;
            }
        }

        public StratumChatMessage AppendChatMessage(string projectID, string agentRole, string author, string text, string intent, IEnumerable<string>? referencedArtifactIDs = null, string? proposalJson = null)
        {
            lock (conversationsLock)
            {
                var file = LoadOrCreateConversation(projectID, agentRole);
                var msg = new StratumChatMessage
                {
                    MessageID = Guid.NewGuid().ToString("N"),
                    ConversationID = file.Conversation.ConversationID,
                    ProjectID = projectID,
                    AgentRole = agentRole,
                    Author = author,
                    CreatedAt = DateTime.UtcNow,
                    Text = text ?? "",
                    ReferencedArtifactIDs = referencedArtifactIDs?.ToList() ?? new List<string>(),
                    Intent = string.IsNullOrWhiteSpace(intent) ? StratumChatIntents.Answer : intent,
                    ProposalJson = proposalJson,
                    Sequence = file.Conversation.NextSequence++,
                };
                file.Messages.Add(msg);
                file.Conversation.UpdatedAt = msg.CreatedAt;
                FlushConversation(file);
                return msg;
            }
        }

        public List<StratumChatMessage> ListChatMessagesSince(string projectID, string agentRole, long sinceSequence)
        {
            lock (conversationsLock)
            {
                var file = LoadOrCreateConversation(projectID, agentRole);
                return file.Messages.Where(m => m.Sequence > sinceSequence).OrderBy(m => m.Sequence).ToList();
            }
        }

        public StratumChatMessage? GetChatMessage(string projectID, string agentRole, string messageID)
        {
            lock (conversationsLock)
            {
                var file = LoadOrCreateConversation(projectID, agentRole);
                return file.Messages.FirstOrDefault(m => m.MessageID == messageID);
            }
        }

        public bool MarkChatProposalApproved(string projectID, string agentRole, string messageID, string triggeredRunID)
        {
            lock (conversationsLock)
            {
                var file = LoadOrCreateConversation(projectID, agentRole);
                var msg = file.Messages.FirstOrDefault(m => m.MessageID == messageID);
                if (msg == null) return false;
                if (msg.Intent != StratumChatIntents.Proposal) return false;
                if (msg.ProposalApproved) return false;
                msg.ProposalApproved = true;
                msg.TriggeredRunID = triggeredRunID;
                file.Conversation.UpdatedAt = DateTime.UtcNow;
                FlushConversation(file);
                return true;
            }
        }

        // ── Bundle export (ZIP) ──

        public enum BundleScope { Current, All, Printables }

        /// <summary>
        /// Build a ZIP archive of a project's artifacts and return it as a byte buffer the
        /// route can stream back to the user. Directory layout matches the spec in the plan:
        /// Plan/, Blueprint/, Parts/&lt;Subtask&gt;/, Assembly/, Electronics/, Firmware/, README.txt.
        ///
        /// scope=Current: non-superseded artifacts only.
        /// scope=All: every artifact ever produced (full history).
        /// scope=Printables: only the latest STEP/STL per part + latest assembly STEP + README.
        /// </summary>
        public byte[] BuildProjectBundleZip(string projectID, BundleScope scope)
        {
            var project = GetProject(projectID) ?? throw new InvalidOperationException("Project not found.");

            var allArtifacts = project.Revisions.SelectMany(r => r.Artifacts).ToList();
            var artifactsToInclude = ResolveArtifactsForScope(allArtifacts, scope);

            using var ms = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var art in artifactsToInclude)
                {
                    string blobPath = Path.Combine(artifactsRoot, project.OwnerUserID, art.ContentHash);
                    if (!File.Exists(blobPath)) continue;
                    string entryPath = ComputeBundleEntryPath(art, scope);
                    if (string.IsNullOrEmpty(entryPath)) continue;
                    var entry = zip.CreateEntry(entryPath, System.IO.Compression.CompressionLevel.Optimal);
                    using var src = File.OpenRead(blobPath);
                    using var dst = entry.Open();
                    src.CopyTo(dst);
                }

                // README.txt — auto-generated print/assembly checklist.
                string readme = BuildBundleReadme(project, artifactsToInclude, scope);
                var readmeEntry = zip.CreateEntry("README.txt", System.IO.Compression.CompressionLevel.Optimal);
                using (var dst = readmeEntry.Open())
                {
                    var rb = System.Text.Encoding.UTF8.GetBytes(readme);
                    dst.Write(rb, 0, rb.Length);
                }
            }
            return ms.ToArray();
        }

        private static List<StratumArtifact> ResolveArtifactsForScope(List<StratumArtifact> all, BundleScope scope)
        {
            switch (scope)
            {
                case BundleScope.All:
                    return all;
                case BundleScope.Current:
                    return all.Where(a => string.IsNullOrEmpty(a.SupersededByArtifactID)).ToList();
                case BundleScope.Printables:
                {
                    var current = all.Where(a => string.IsNullOrEmpty(a.SupersededByArtifactID)).ToList();
                    // Keep: current STEP/STL of each part, latest assembly STEP, plan, blueprint, electronics layout (informational), BOM, firmware.
                    return current.Where(a =>
                        (a.Role == StratumArtifactRoles.Part && (a.Kind == StratumArtifactKind.StepCad || a.Kind == StratumArtifactKind.MeshStl))
                        || (a.Role == StratumArtifactRoles.AssemblySnapshot && a.Kind == StratumArtifactKind.StepCad)
                        || a.Role == StratumArtifactRoles.Plan
                        || a.Role == StratumArtifactRoles.Blueprint
                        || a.Role == StratumArtifactRoles.ElectronicsLayout
                        || a.Role == StratumArtifactRoles.Bom
                        || a.Role == StratumArtifactRoles.Firmware
                    ).ToList();
                }
                default: return all;
            }
        }

        private static string ComputeBundleEntryPath(StratumArtifact art, BundleScope scope)
        {
            string safeSubtask = string.IsNullOrEmpty(art.SubtaskTitle) ? "_misc" : SanitizeForFileName(art.SubtaskTitle).Replace(' ', '_');
            switch (art.Role)
            {
                case StratumArtifactRoles.Plan: return $"Plan/{art.FileName}";
                case StratumArtifactRoles.Blueprint: return $"Blueprint/{art.FileName}";
                case StratumArtifactRoles.ElectronicsLayout: return $"Blueprint/{art.FileName}";
                case StratumArtifactRoles.Part:
                    // Scripts go under Parts/<subtask>/ but only when not printables.
                    return $"Parts/{safeSubtask}/{art.FileName}";
                case StratumArtifactRoles.Script:
                    if (scope == BundleScope.Printables) return "";
                    return $"Parts/{safeSubtask}/{art.FileName}";
                case StratumArtifactRoles.AssemblySnapshot: return $"Assembly/{art.FileName}";
                case StratumArtifactRoles.ElectronicsSchematic: return $"Electronics/{art.FileName}";
                case StratumArtifactRoles.Bom: return $"Electronics/{art.FileName}";
                case StratumArtifactRoles.Wiring: return $"Electronics/{art.FileName}";
                case StratumArtifactRoles.Firmware: return $"Firmware/{art.FileName}";
                case StratumArtifactRoles.SimulationResult: return $"Simulation/{art.FileName}";
                default: return $"Other/{art.FileName}";
            }
        }

        private static string BuildBundleReadme(StratumProject project, List<StratumArtifact> artifacts, BundleScope scope)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"# {project.Name}");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(project.Description))
            {
                sb.AppendLine(project.Description);
                sb.AppendLine();
            }
            sb.AppendLine($"Exported on {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
            sb.AppendLine($"Bundle scope: {scope}");
            sb.AppendLine();
            sb.AppendLine("## Contents");
            var byRole = artifacts.GroupBy(a => a.Role ?? "Other").OrderBy(g => g.Key);
            foreach (var g in byRole)
                sb.AppendLine($"  • {g.Key}: {g.Count()} file(s)");

            sb.AppendLine();
            sb.AppendLine("## Parts to print / fabricate");
            var parts = artifacts
                .Where(a => a.Role == StratumArtifactRoles.Part && a.Kind == StratumArtifactKind.StepCad)
                .GroupBy(a => string.IsNullOrEmpty(a.SubtaskTitle) ? a.FileName : a.SubtaskTitle)
                .OrderBy(g => g.Key);
            int n = 0;
            foreach (var g in parts)
            {
                n++;
                sb.AppendLine($"  {n}. {g.Key}  →  {ComputeBundleEntryPath(g.First(), scope)}");
            }
            if (n == 0) sb.AppendLine("  (no part STEP files in this bundle)");

            sb.AppendLine();
            sb.AppendLine("## Electronics assembly checklist");
            sb.AppendLine("  1. Order the parts listed in Electronics/*.bom.json (use the included Mouser links if present).");
            sb.AppendLine("  2. Check Electronics/*.wiring.json for the pin-to-pin wire list.");
            sb.AppendLine("  3. Open Blueprint/electronics_layout.json to see where each module mounts inside the enclosure.");
            sb.AppendLine();
            sb.AppendLine("## Notes");
            sb.AppendLine("  • All dimensions in STEP files are in millimetres.");
            sb.AppendLine("  • Assembly STEP shows the full device with electronics overlay; printables ignore the overlay.");
            return sb.ToString();
        }

        // ── Helpers ──
        private static string ComputeSha256(byte[] data)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(data);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
    }
}
