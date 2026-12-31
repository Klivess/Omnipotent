using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.Demiurge;

/// <summary>
/// Managed metadata and safe operations over the existing per-Steward shared volume. The bytes
/// remain ordinary files so containers and CLI tools can use them; SQLite supplies provenance,
/// paging, upload sessions and an audit trail. Direct filesystem changes are reconciled as Unknown.
/// </summary>
public sealed class StewardFileStore
{
    private static readonly string[] ScaffoldDirectories = ["inputs", "shared", "work", "outputs"];
    private static readonly HashSet<string> UnixTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sh", ".bash", ".py", ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx",
        ".dockerfile", ".env", ".yaml", ".yml", ".toml", ".ini", ".conf",
    };
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly StewardFileStoreOptions options;
    private readonly Action<string> log;
    private readonly string volumesRoot;
    private readonly string metadataRoot;
    private readonly string databasePath;
    private readonly string stagingRoot;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> operationGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, UploadConcurrency> uploadConcurrency = new(StringComparer.Ordinal);
    // Stewards whose manifest.json holds every change of their entries so far.
    private readonly ConcurrentDictionary<string, bool> currentManifests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> dueManifests = new(StringComparer.Ordinal);
    // Both by Steward and folder in lower case.
    private readonly Dictionary<(string StewardID, string Folder), WalkLine> walkLines = new(); // locked on itself
    private readonly ConcurrentDictionary<(string StewardID, string Folder), LookedThrough> lookedThrough = new();

    // Windows does not rename or delete a folder while anything in it is open, and a look opens each folder it reads. So
    // a look takes a share per folder, and a folder that moves or goes waits for one folder, not for the whole look.
    private readonly ConcurrentDictionary<string, ReaderWriterLockSlim> folderTurns = new(StringComparer.Ordinal);

    /// <summary>The looks at everything below one folder: the one under way, and the one after it.</summary>
    private sealed class WalkLine { public Task<StewardFileReconcileResult>? Running, Next; }

    /// <summary>The last complete look at everything below a folder.</summary>
    private readonly record struct LookedThrough(DateTime Began, TimeSpan Took, long EndedAt);

    /// <summary>What the disk says of one path.</summary>
    internal readonly record struct DiskState(StewardFileKind Kind, long Size, DateTime Modified);

    private sealed class UploadConcurrency
    {
        public const int ParallelFiles = 3;
        public SemaphoreSlim Slots { get; } = new(ParallelFiles, ParallelFiles);
        public ConcurrentDictionary<string, SemaphoreSlim> FileGates { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public StewardFileStore(StewardFileStoreOptions options, Action<string>? log = null,
        bool cleanupExpiredUploadsOnStart = true)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.log = log ?? (_ => { });
        if (options.MaxFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options.MaxFileBytes));
        if (options.MaxChunkBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options.MaxChunkBytes));
        if (options.MinimumFreeDiskBytes < 0) throw new ArgumentOutOfRangeException(nameof(options.MinimumFreeDiskBytes));
        if (options.UploadTimeToLive <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options.UploadTimeToLive));

        volumesRoot = Path.GetFullPath(options.VolumesRoot);
        metadataRoot = Path.GetFullPath(options.MetadataRoot);
        databasePath = Path.GetFullPath(options.MetadataDatabasePath ?? Path.Combine(metadataRoot, "steward-files.db"));
        stagingRoot = Path.GetFullPath(options.StagingRoot ?? Path.Combine(metadataRoot, "staging"));
        Directory.CreateDirectory(volumesRoot);
        Directory.CreateDirectory(metadataRoot);
        Directory.CreateDirectory(stagingRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        InitializeSchema();
        if (cleanupExpiredUploadsOnStart) CleanupExpiredUploads();
    }

    public StewardFileStoreOptions Options => options;

    public static StewardFileStoreOptions CreateDefaultOptions(
        long maxFileBytes = 10L * 1024 * 1024 * 1024,
        int maxChunkBytes = 8 * 1024 * 1024,
        long minimumFreeDiskBytes = 10L * 1024 * 1024 * 1024) => new()
    {
        VolumesRoot = OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeVolumesDirectory),
        MetadataRoot = OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeFileMetadataDirectory),
        MetadataDatabasePath = OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeFileMetadataDatabase),
        StagingRoot = OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeFileStagingDirectory),
        MaxFileBytes = maxFileBytes,
        MaxChunkBytes = maxChunkBytes,
        MinimumFreeDiskBytes = minimumFreeDiskBytes,
    };

    public StewardFileUploadSession CreateUploadSession(StewardUploadPurpose purpose, string? stewardID, StewardFileActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (purpose == StewardUploadPurpose.ExistingSteward) ValidateStewardID(stewardID ?? "");
        if (purpose == StewardUploadPurpose.Initial && !string.IsNullOrWhiteSpace(stewardID))
            throw new StewardFileException("An initial upload session is not attached to a Steward until Steward creation.");

        DateTime now = UtcNow();
        var session = new StewardFileUploadSession
        {
            SessionID = Guid.NewGuid().ToString("N"),
            StewardID = string.IsNullOrWhiteSpace(stewardID) ? null : stewardID,
            Purpose = purpose,
            Status = StewardUploadStatus.Open,
            Actor = actor,
            CreatedUtc = now,
            ExpiresUtc = now + options.UploadTimeToLive,
        };
        string sessionDirectory = SessionDirectory(session.SessionID);
        Directory.CreateDirectory(sessionDirectory);
        try
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = @"INSERT INTO upload_sessions
                (session_id,steward_id,purpose,status,actor_type,actor_id,actor_name,created_utc,expires_utc)
                VALUES($id,$steward,$purpose,$status,$actorType,$actorId,$actorName,$created,$expires)";
            command.Parameters.AddWithValue("$id", session.SessionID);
            command.Parameters.AddWithValue("$steward", (object?)session.StewardID ?? DBNull.Value);
            command.Parameters.AddWithValue("$purpose", (int)session.Purpose);
            command.Parameters.AddWithValue("$status", (int)session.Status);
            AddActor(command, "actor", actor);
            command.Parameters.AddWithValue("$created", Iso(session.CreatedUtc));
            command.Parameters.AddWithValue("$expires", Iso(session.ExpiresUtc));
            command.ExecuteNonQuery();
        }
        catch { TryDeleteDirectory(sessionDirectory); throw; }
        return session;
    }

    public StewardFileUploadSession? GetUploadSession(string sessionID)
    {
        using var connection = OpenConnection();
        return LoadUploadSession(connection, sessionID);
    }

    public IReadOnlyList<StewardFileUploadItem> ListUploadItems(string sessionID)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT upload_file_id,session_id,path,expected_size,received_size,mime_type,sha256
                                FROM upload_items WHERE session_id=$id ORDER BY path COLLATE NOCASE";
        command.Parameters.AddWithValue("$id", sessionID);
        using var reader = command.ExecuteReader();
        var results = new List<StewardFileUploadItem>();
        while (reader.Read()) results.Add(ReadUploadItem(reader));
        return results;
    }

    /// <summary>Appends one sequential chunk and consumes the supplied stream through EOF.</summary>
    public async Task<StewardFileUploadItem> AppendUploadChunkAsync(
        string sessionID,
        string path,
        long offset,
        long expectedSize,
        string? mimeType,
        Stream body,
        StewardFileActor actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (offset < 0) throw new StewardFileException("offset must be non-negative.");
        if (expectedSize < 0 || expectedSize > options.MaxFileBytes)
            throw new StewardFileException($"expectedSize must be between 0 and {options.MaxFileBytes} bytes.");

        _ = SessionDirectory(sessionID); // validate before using it as a concurrency-map key
        string? targetSteward;
        using (var connection = OpenConnection())
            targetSteward = RequireOpenOwnedSession(connection, sessionID, actor).StewardID;
        // An initial session has no volume yet, so only an existing Steward can hold a real "steward" folder.
        string normalized = targetSteward == null ? NormalizeRelativePath(path) : NormalizeStewardPath(targetSteward, path);
        var concurrency = uploadConcurrency.GetOrAdd(sessionID, _ => new UploadConcurrency());
        var fileGate = concurrency.FileGates.GetOrAdd(normalized, _ => new SemaphoreSlim(1, 1));
        await fileGate.WaitAsync(ct);
        bool slotHeld = false;
        try
        {
            await concurrency.Slots.WaitAsync(ct);
            slotHeld = true;
            StewardFileUploadItem? existing;
            using (var connection = OpenConnection())
            {
                RequireOpenOwnedSession(connection, sessionID, actor);
                using var query = connection.CreateCommand();
                query.CommandText = @"SELECT upload_file_id,session_id,path,expected_size,received_size,mime_type,sha256
                                      FROM upload_items WHERE session_id=$session AND path=$path COLLATE NOCASE";
                query.Parameters.AddWithValue("$session", sessionID);
                query.Parameters.AddWithValue("$path", normalized);
                using var reader = query.ExecuteReader();
                existing = reader.Read() ? ReadUploadItem(reader) : null;
            }

            if (existing != null && existing.ExpectedSize != expectedSize)
                throw new StewardFileException("expectedSize changed between chunks for the same file.");
            long received = existing?.ReceivedSize ?? 0;
            if (offset != received)
                throw new StewardFileException($"Chunk offset {offset} does not match the next resumable offset {received}.");

            string uploadFileID = existing?.UploadFileID ?? Guid.NewGuid().ToString("N");
            string stagingPath = StagingFilePath(sessionID, uploadFileID);
            EnsureFreeDiskSpace(Math.Min(options.MaxChunkBytes, Math.Max(0, expectedSize - received)));
            Directory.CreateDirectory(Path.GetDirectoryName(stagingPath)!);

            long chunkBytes = 0;
            await using (var output = new FileStream(stagingPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (output.Length != received)
                    throw new StewardFileException("The staged file length does not match its upload metadata; restart this file upload.");
                output.Position = received;
                byte[] buffer = new byte[64 * 1024];
                try
                {
                    while (true)
                    {
                        int read = await body.ReadAsync(buffer.AsMemory(), ct);
                        if (read == 0) break;
                        chunkBytes += read;
                        if (chunkBytes > options.MaxChunkBytes || received + chunkBytes > expectedSize)
                            throw new StewardFileException($"Upload chunk exceeds its allowed size or the declared file size ({options.MaxChunkBytes} bytes per chunk).");
                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    await output.FlushAsync(ct);
                }
                catch
                {
                    output.SetLength(received);
                    throw;
                }
            }

            long newReceived = received + chunkBytes;
            try
            {
                using var connection = OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = @"INSERT INTO upload_items
                        (upload_file_id,session_id,path,expected_size,received_size,mime_type,sha256)
                        VALUES($file,$session,$path,$expected,$received,$mime,NULL)
                        ON CONFLICT(session_id,path) DO UPDATE SET received_size=excluded.received_size,mime_type=excluded.mime_type";
                command.Parameters.AddWithValue("$file", uploadFileID);
                command.Parameters.AddWithValue("$session", sessionID);
                command.Parameters.AddWithValue("$path", normalized);
                command.Parameters.AddWithValue("$expected", expectedSize);
                command.Parameters.AddWithValue("$received", newReceived);
                command.Parameters.AddWithValue("$mime", NormalizeMimeType(mimeType));
                command.ExecuteNonQuery();
            }
            catch
            {
                try { using var rollback = new FileStream(stagingPath, FileMode.Open, FileAccess.Write, FileShare.None); rollback.SetLength(received); }
                catch { }
                throw;
            }
            return new StewardFileUploadItem
            {
                UploadFileID = uploadFileID,
                SessionID = sessionID,
                Path = normalized,
                ExpectedSize = expectedSize,
                ReceivedSize = newReceived,
                MimeType = NormalizeMimeType(mimeType),
            };
        }
        finally
        {
            if (slotHeld) concurrency.Slots.Release();
            fileGate.Release();
        }
    }

    public StewardFileCommitResult CommitUploadSession(
        string sessionID,
        string stewardID,
        StewardFileActor actor,
        StewardFileCommitOptions? commitOptions = null)
    {
        ValidateStewardID(stewardID);
        _ = SessionDirectory(sessionID);
        commitOptions ??= new StewardFileCommitOptions();
        var sessionGate = Gate("session:" + sessionID);
        var stewardGate = Gate("steward:" + stewardID);
        var concurrency = uploadConcurrency.GetOrAdd(sessionID, _ => new UploadConcurrency());
        sessionGate.Wait();
        int heldSlots = AcquireAllUploadSlots(concurrency);
        stewardGate.Wait();
        bool terminal = false;
        try
        {
            StewardFileUploadSession session;
            List<StewardFileUploadItem> uploads;
            using (var connection = OpenConnection())
            {
                session = RequireOpenOwnedSession(connection, sessionID, actor);
                if (session.Purpose == StewardUploadPurpose.ExistingSteward &&
                    !string.Equals(session.StewardID, stewardID, StringComparison.Ordinal))
                    throw new StewardFileException("This upload session belongs to a different Steward.");
                uploads = ListUploadItems(sessionID).ToList();
            }
            if (uploads.Count == 0) throw new StewardFileException("The upload session contains no files.");
            var incomplete = uploads.FirstOrDefault(x => x.ReceivedSize != x.ExpectedSize);
            if (incomplete != null)
                throw new StewardFileException($"'{incomplete.Path}' is incomplete ({incomplete.ReceivedSize}/{incomplete.ExpectedSize} bytes).");

            string root = EnsureStewardRoot(stewardID);
            EnsureNoReparsePoints(root, root);
            var recorded = CompareLocked(stewardID, uploads.Select(upload => RequestedPath(session, upload)));
            var decisions = new List<(StewardFileUploadItem upload, string requested, string destination, StewardFileConflictPolicy policy, bool skipped)>();
            var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var upload in uploads)
            {
                string requested = RequestedPath(session, upload);
                string destination = recorded[requested];
                StewardFileConflictPolicy policy = PolicyFor(commitOptions, upload.Path, requested);
                string physical = ResolvePhysicalPath(stewardID, destination, allowMissingLeaf: true);
                bool exists = File.Exists(physical) || Directory.Exists(physical) || claimed.Contains(destination);
                if (exists)
                {
                    switch (policy)
                    {
                        case StewardFileConflictPolicy.Fail: throw new StewardFileConflictException(destination);
                        case StewardFileConflictPolicy.Skip:
                            decisions.Add((upload, requested, destination, policy, true));
                            continue;
                        case StewardFileConflictPolicy.KeepBoth:
                            destination = FindKeepBothPath(stewardID, destination, claimed);
                            break;
                        case StewardFileConflictPolicy.Replace:
                            if (Directory.Exists(physical)) throw new StewardFileException($"Cannot replace directory '{destination}' with a file.");
                            break;
                    }
                }
                if (!claimed.Add(destination)) throw new StewardFileConflictException(destination);
                decisions.Add((upload, requested, destination, policy, false));
            }
            // A name that was free on disk may still have the record of a file a command deleted.
            CompareLocked(stewardID, decisions.Where(d => !d.skipped && d.policy == StewardFileConflictPolicy.KeepBoth).Select(d => d.destination));

            var applied = new List<(string destination, string staged, string? backup)>();
            // Hashed before the metadata transaction opens: it takes the write lock on the shared
            // database, and a multi-GB file takes many seconds to read.
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var createdDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var committed = new List<StewardFileCommitItem>();
            string batchID = Guid.NewGuid().ToString("N");
            long totalBytes = 0;
            try
            {
                foreach (var decision in decisions.Where(x => !x.skipped))
                {
                    string staged = StagingFilePath(sessionID, decision.upload.UploadFileID);
                    if (!File.Exists(staged)) throw new StewardFileException($"Staged bytes are missing for '{decision.upload.Path}'.");
                    hashes[decision.destination] = ComputeSha256(staged);
                    string destination = ResolvePhysicalPath(stewardID, decision.destination, allowMissingLeaf: true);
                    string parentDirectory = Path.GetDirectoryName(destination)!;
                    for (string? missing = parentDirectory;
                         missing != null && !Directory.Exists(missing) && !string.Equals(missing, root, StringComparison.OrdinalIgnoreCase);
                         missing = Path.GetDirectoryName(missing))
                        createdDirectories.Add(missing);
                    Directory.CreateDirectory(parentDirectory);
                    EnsureNoReparsePoints(root, parentDirectory);
                    string temp = destination + "." + Guid.NewGuid().ToString("N") + ".uploading";
                    File.Move(staged, temp);
                    string? backup = null;
                    try
                    {
                        if (File.Exists(destination))
                        {
                            backup = destination + "." + Guid.NewGuid().ToString("N") + ".replaced";
                            File.Move(destination, backup);
                        }
                        File.Move(temp, destination);
                        applied.Add((destination, staged, backup));
                    }
                    catch
                    {
                        try { if (File.Exists(temp)) File.Move(temp, staged, overwrite: true); } catch { }
                        try { if (backup != null && File.Exists(backup)) File.Move(backup, destination, overwrite: true); } catch { }
                        throw;
                    }
                }

                using var connection = OpenConnection();
                using var transaction = connection.BeginTransaction();
                foreach (var decision in decisions)
                {
                    if (decision.skipped)
                    {
                        committed.Add(new StewardFileCommitItem
                        {
                            RequestedPath = decision.requested,
                            CommittedPath = null,
                            AppliedPolicy = decision.policy,
                            Skipped = true,
                        });
                        continue;
                    }
                    string physical = ResolvePhysicalPath(stewardID, decision.destination);
                    string hash = hashes[decision.destination];
                    StewardFileEntry? prior = LoadEntry(connection, stewardID, decision.destination, transaction);
                    StewardFileOrigin origin = session.Purpose == StewardUploadPurpose.Initial
                        ? StewardFileOrigin.InitialUpload : StewardFileOrigin.UserUpload;
                    EnsureParentEntries(connection, transaction, stewardID, decision.destination, actor, origin, batchID);
                    var entry = EntryForFile(stewardID, decision.destination, physical, decision.upload.MimeType, hash, actor, origin, prior, UtcNow());
                    UpsertEntry(connection, transaction, entry);
                    TouchParentEntries(connection, transaction, stewardID, decision.destination, actor);
                    InsertAudit(connection, transaction, stewardID, StewardFileOperation.Upload, decision.destination,
                        actor, batchID, entry.Size, prior == null ? null : "replaced existing file");
                    committed.Add(new StewardFileCommitItem
                    {
                        RequestedPath = decision.requested,
                        CommittedPath = decision.destination,
                        AppliedPolicy = decision.policy,
                        Entry = entry,
                    });
                    totalBytes += entry.Size;
                }
                using (var update = connection.CreateCommand())
                {
                    update.Transaction = transaction;
                    update.CommandText = "UPDATE upload_sessions SET status=$status WHERE session_id=$id";
                    update.Parameters.AddWithValue("$status", (int)StewardUploadStatus.Committed);
                    update.Parameters.AddWithValue("$id", sessionID);
                    update.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            catch
            {
                foreach (var item in applied.AsEnumerable().Reverse())
                {
                    try
                    {
                        if (File.Exists(item.destination)) File.Move(item.destination, item.staged, overwrite: true);
                        if (item.backup != null && File.Exists(item.backup)) File.Move(item.backup, item.destination, overwrite: true);
                    }
                    catch { }
                }
                foreach (string directory in createdDirectories.OrderByDescending(x => x.Length))
                {
                    try
                    {
                        if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                            Directory.Delete(directory);
                    }
                    catch { }
                }
                throw;
            }

            foreach (var item in applied)
                if (item.backup != null) TryDeleteFile(item.backup);
            RetouchParents(stewardID, committed.Where(x => !x.Skipped && x.CommittedPath != null)
                .Select(x => x.CommittedPath!), actor);
            TryDeleteDirectory(SessionDirectory(sessionID));
            ManifestChanged(stewardID);
            terminal = true;
            return new StewardFileCommitResult
            {
                SessionID = sessionID,
                StewardID = stewardID,
                BatchID = batchID,
                Items = committed,
                TotalBytes = totalBytes,
            };
        }
        finally
        {
            stewardGate.Release();
            ReleaseUploadSlots(concurrency, heldSlots);
            sessionGate.Release();
            if (terminal)
            {
                uploadConcurrency.TryRemove(sessionID, out _);
                operationGates.TryRemove("session:" + sessionID, out _);
            }
        }
    }

    private string RequestedPath(StewardFileUploadSession session, StewardFileUploadItem upload) =>
        session.Purpose == StewardUploadPurpose.Initial && !upload.Path.StartsWith("inputs/", StringComparison.OrdinalIgnoreCase)
            ? NormalizeRelativePath("inputs/" + upload.Path)
            : upload.Path;

    public bool CancelUploadSession(string sessionID, StewardFileActor actor)
    {
        _ = SessionDirectory(sessionID);
        var gate = Gate("session:" + sessionID);
        var concurrency = uploadConcurrency.GetOrAdd(sessionID, _ => new UploadConcurrency());
        gate.Wait();
        int heldSlots = AcquireAllUploadSlots(concurrency);
        bool terminal = false;
        try
        {
            using var connection = OpenConnection();
            var session = LoadUploadSession(connection, sessionID);
            if (session == null) { terminal = true; return false; }
            RequireSameActor(session.Actor, actor);
            if (session.Status != StewardUploadStatus.Open) { terminal = true; return false; }
            using var transaction = connection.BeginTransaction();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "UPDATE upload_sessions SET status=$status WHERE session_id=$id";
                command.Parameters.AddWithValue("$status", (int)StewardUploadStatus.Cancelled);
                command.Parameters.AddWithValue("$id", sessionID);
                command.ExecuteNonQuery();
            }
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM upload_items WHERE session_id=$id";
                delete.Parameters.AddWithValue("$id", sessionID);
                delete.ExecuteNonQuery();
            }
            transaction.Commit();
            TryDeleteDirectory(SessionDirectory(sessionID));
            terminal = true;
            return true;
        }
        finally
        {
            ReleaseUploadSlots(concurrency, heldSlots);
            gate.Release();
            if (terminal)
            {
                uploadConcurrency.TryRemove(sessionID, out _);
                operationGates.TryRemove("session:" + sessionID, out _);
            }
        }
    }

    public int CleanupExpiredUploads()
    {
        DateTime now = UtcNow();
        var candidates = new List<string>();
        using (var connection = OpenConnection())
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT session_id FROM upload_sessions WHERE status=$open AND expires_utc <= $now";
            query.Parameters.AddWithValue("$open", (int)StewardUploadStatus.Open);
            query.Parameters.AddWithValue("$now", Iso(now));
            using var reader = query.ExecuteReader();
            while (reader.Read()) candidates.Add(reader.GetString(0));
        }
        int expired = 0;
        foreach (string id in candidates)
        {
            var gate = Gate("session:" + id);
            var concurrency = uploadConcurrency.GetOrAdd(id, _ => new UploadConcurrency());
            gate.Wait();
            int heldSlots = AcquireAllUploadSlots(concurrency);
            bool terminal = false;
            try
            {
                using var connection = OpenConnection();
                var session = LoadUploadSession(connection, id);
                if (session?.Status != StewardUploadStatus.Open) { terminal = true; continue; }
                if (session.ExpiresUtc > UtcNow()) continue;
                using var transaction = connection.BeginTransaction();
                using (var update = connection.CreateCommand())
                {
                    update.Transaction = transaction;
                    update.CommandText = "UPDATE upload_sessions SET status=$status WHERE session_id=$id AND status=$open";
                    update.Parameters.AddWithValue("$status", (int)StewardUploadStatus.Expired);
                    update.Parameters.AddWithValue("$open", (int)StewardUploadStatus.Open);
                    update.Parameters.AddWithValue("$id", id);
                    update.ExecuteNonQuery();
                }
                using (var delete = connection.CreateCommand())
                {
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM upload_items WHERE session_id=$id";
                    delete.Parameters.AddWithValue("$id", id);
                    delete.ExecuteNonQuery();
                }
                transaction.Commit();
                TryDeleteDirectory(SessionDirectory(id));
                terminal = true;
                expired++;
            }
            finally
            {
                ReleaseUploadSlots(concurrency, heldSlots);
                gate.Release();
                if (terminal)
                {
                    uploadConcurrency.TryRemove(id, out _);
                    operationGates.TryRemove("session:" + id, out _);
                }
            }
        }
        return expired;
    }

    public void EnsureStewardScaffold(string stewardID)
    {
        ValidateStewardID(stewardID);
        var gate = Gate("steward:" + stewardID);
        gate.Wait();
        try
        {
            string root = EnsureStewardRoot(stewardID);
            using (var connection = OpenConnection())
                if (ScaffoldDirectories.All(path => LoadEntry(connection, stewardID, path)?.Kind == StewardFileKind.Directory
                        && Directory.Exists(Path.Combine(root, path)))
                    && File.Exists(Path.Combine(root, ".klive", "manifest.json")))
                {
                    if (!currentManifests.ContainsKey(stewardID)) // the last changes before a restart, and what was being deleted then
                    {
                        ManifestChanged(stewardID);
                        if (Directory.Exists(Path.Combine(root, ".klive", "trash"))) EmptyTrashInBackground(stewardID);
                    }
                    return;
                }
            foreach (string path in ScaffoldDirectories)
                CreateDirectoryCore(stewardID, path, StewardFileActor.System);
            WriteManifest(stewardID);
        }
        finally { gate.Release(); }
    }

    public StewardFileListResult List(string stewardID, StewardFileListRequest? request = null)
    {
        ValidateStewardID(stewardID);
        request ??= new StewardFileListRequest();
        string directory = NormalizeStewardPath(stewardID, request.Directory, allowRoot: true, allowManagedMetadata: true);
        bool managed = IsManagedPath(directory);
        int limit = Math.Clamp(request.Limit, 1, 500);
        int offset = Math.Max(0, request.Offset);
        bool complete = true;
        // SQLite folds the case of ASCII letters only, the disk of all: any other folder goes by the name it is recorded under.
        if (!managed && !directory.All(char.IsAscii)) directory = Compare(stewardID, directory);
        if (managed) EnsureManifest(stewardID, directory);
        else if (request.Reconcile && !request.Recursive) Look(stewardID, directory, recursive: false);
        else if (request.Reconcile) complete = LookBelow(stewardID, directory, request.MaxWait);
        // Managed implementation metadata remains available by explicit path, but it is not
        // Steward work and should not consume/default-pollute root list_files results.
        var all = managed ? LoadManagedMetadataEntries(stewardID, directory, request.Recursive)
            : LoadEntriesIn(stewardID, directory, request.Recursive);
        string prefix = directory.Length == 0 ? "" : directory + "/";
        IEnumerable<StewardFileEntry> filtered = all.Where(entry =>
        {
            if (directory.Length > 0 && !entry.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            string remainder = directory.Length == 0 ? entry.Path : entry.Path[prefix.Length..];
            if (!request.Recursive && remainder.Contains('/')) return false;
            if (!string.IsNullOrWhiteSpace(request.Search) &&
                !entry.Path.Contains(request.Search.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
            return string.IsNullOrWhiteSpace(request.Glob) || GlobMatches(request.Glob!, remainder);
        });
        var ordered = filtered.OrderByDescending(e => e.Kind == StewardFileKind.Directory)
            .ThenByDescending(e => e.Important)
            .ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var page = ordered.Skip(offset).Take(limit).ToList();
        if (request.Reconcile && !managed) page = AsOnDisk(stewardID, page);
        return new StewardFileListResult
        {
            Entries = page,
            Total = ordered.Count,
            Offset = offset,
            Limit = limit,
            Complete = complete,
            LookedThroughUtc = complete ? null : LookedThroughSince(stewardID, directory),
        };
    }

    private static bool IsManagedPath(string path) => path.Equals(".klive", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(".klive/", StringComparison.OrdinalIgnoreCase);

    public StewardFileEntry? Stat(string stewardID, string path, bool reconcile = true)
    {
        string normalized = NormalizeStewardPath(stewardID, path, allowManagedMetadata: true);
        if (IsManagedPath(normalized))
        {
            EnsureManifest(stewardID, normalized);
            return LoadManagedMetadataEntries(stewardID, normalized, recursive: false, includeSelf: true).FirstOrDefault(x =>
                string.Equals(x.Path, normalized, StringComparison.OrdinalIgnoreCase));
        }
        if (reconcile) normalized = Compare(stewardID, normalized);
        using var connection = OpenConnection();
        return LoadEntry(connection, stewardID, normalized);
    }

    public FileStream OpenRead(string stewardID, string path)
    {
        string normalized = NormalizeStewardPath(stewardID, path, allowManagedMetadata: true);
        if (IsManagedPath(normalized)) EnsureManifest(stewardID, normalized);
        string physical = ResolvePhysicalPath(stewardID, normalized, allowManagedMetadata: true);
        if (!File.Exists(physical)) throw new FileNotFoundException("Steward file not found.", path);
        return new FileStream(physical, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public string GetPhysicalFilePath(string stewardID, string path)
    {
        string normalized = NormalizeStewardPath(stewardID, path, allowManagedMetadata: true);
        if (IsManagedPath(normalized)) EnsureManifest(stewardID, normalized);
        string physical = ResolvePhysicalPath(stewardID, normalized, allowManagedMetadata: true);
        if (!File.Exists(physical)) throw new FileNotFoundException("Steward file not found.", path);
        return physical;
    }

    public async Task<string> ReadTextAsync(string stewardID, string path, int maxBytes = 1024 * 1024, CancellationToken ct = default)
    {
        if (maxBytes < 1) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        await using var stream = OpenRead(stewardID, path);
        int count = (int)Math.Min(stream.Length, maxBytes);
        byte[] bytes = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = await stream.ReadAsync(bytes.AsMemory(read, count - read), ct);
            if (n == 0) break;
            read += n;
        }
        // A cap that falls inside a multibyte character would otherwise fail a valid file as binary.
        if (stream.Length > read) read = CompleteUtf8Length(bytes, read);
        try
        {
            string text = new UTF8Encoding(false, true).GetString(bytes, 0, read);
            if (text.IndexOf('\0') >= 0) throw new DecoderFallbackException();
            return stream.Length > maxBytes ? text + $"\n[truncated after {maxBytes} bytes]" : text;
        }
        catch (DecoderFallbackException)
        {
            throw new StewardFileException("This is not a UTF-8 text file. Use the shared desktop/CLI or download endpoint for binary files.");
        }
    }

    public Task<StewardFileEntry> WriteTextAsync(string stewardID, string path, string content, StewardFileActor actor, CancellationToken ct = default)
    {
        string normalized = NormalizeStewardPath(stewardID, path);
        return WriteCoreAsync(stewardID, normalized, Encoding.UTF8.GetBytes(NormalizeUnixText(normalized, content ?? "")),
            "text/plain; charset=utf-8", actor, ct);
    }

    /// <summary>Writes a file the host made, such as a PDF, and records it like any other write.</summary>
    public Task<StewardFileEntry> WriteBytesAsync(string stewardID, string path, byte[] bytes, string mediaType, StewardFileActor actor, CancellationToken ct = default) =>
        WriteCoreAsync(stewardID, NormalizeStewardPath(stewardID, path), bytes, mediaType, actor, ct);

    private async Task<StewardFileEntry> WriteCoreAsync(string stewardID, string normalized, byte[] bytes, string mediaType, StewardFileActor actor, CancellationToken ct)
    {
        if (bytes.LongLength > options.MaxFileBytes) throw new StewardFileException("File exceeds the configured maximum size.");
        EnsureFreeDiskSpace(bytes.LongLength);
        var gate = Gate("steward:" + stewardID);
        await gate.WaitAsync(ct);
        try
        {
            normalized = CompareLocked(stewardID, normalized);
            string physical = ResolvePhysicalPath(stewardID, normalized, allowMissingLeaf: true);
            Directory.CreateDirectory(Path.GetDirectoryName(physical)!);
            EnsureNoReparsePoints(EnsureStewardRoot(stewardID), Path.GetDirectoryName(physical)!);
            string temp = physical + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string? backup = null;
            await File.WriteAllBytesAsync(temp, bytes, ct);
            try
            {
                if (File.Exists(physical))
                {
                    backup = physical + "." + Guid.NewGuid().ToString("N") + ".replaced";
                    File.Move(physical, backup);
                }
                File.Move(temp, physical);
                StewardFileEntry entry;
                try
                {
                    using var connection = OpenConnection();
                    using var transaction = connection.BeginTransaction();
                    EnsureParentEntries(connection, transaction, stewardID, normalized, actor, OriginFor(actor), null);
                    var prior = LoadEntry(connection, stewardID, normalized, transaction);
                    entry = EntryForFile(stewardID, normalized, physical, mediaType,
                        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), actor, OriginFor(actor), prior, UtcNow());
                    UpsertEntry(connection, transaction, entry);
                    TouchParentEntries(connection, transaction, stewardID, normalized, actor);
                    InsertAudit(connection, transaction, stewardID, StewardFileOperation.Write, normalized, actor, null, entry.Size, null);
                    transaction.Commit();
                }
                catch
                {
                    TryDeleteFile(physical);
                    if (backup != null && File.Exists(backup)) File.Move(backup, physical);
                    throw;
                }
                TryDeleteFile(backup ?? "");
                RetouchParents(stewardID, [normalized], actor);
                ManifestChanged(stewardID);
                return entry;
            }
            finally { TryDeleteFile(temp); }
        }
        finally { gate.Release(); }
    }

    public StewardFileEntry CreateDirectory(string stewardID, string path, StewardFileActor actor)
    {
        string normalized = NormalizeStewardPath(stewardID, path);
        var gate = Gate("steward:" + stewardID);
        gate.Wait();
        try
        {
            normalized = CompareLocked(stewardID, normalized);
            StewardFileEntry? result = null;
            string current = "";
            foreach (string segment in normalized.Split('/'))
            {
                current = current.Length == 0 ? segment : current + "/" + segment;
                using var connection = OpenConnection();
                var existing = LoadEntry(connection, stewardID, current);
                if (existing != null)
                {
                    if (existing.Kind != StewardFileKind.Directory) throw new StewardFileConflictException(current);
                    result = existing;
                    continue;
                }
                result = CreateDirectoryCore(stewardID, current, actor);
            }
            return result!;
        }
        finally { gate.Release(); }
    }

    public StewardFileEntry Move(string stewardID, string sourcePath, string destinationPath, StewardFileActor actor)
    {
        string source = NormalizeStewardPath(stewardID, sourcePath);
        string destination = NormalizeStewardPath(stewardID, destinationPath);
        var gate = Gate("steward:" + stewardID);
        gate.Wait();
        try
        {
            var recorded = CompareLocked(stewardID, [source, destination]);
            (source, destination) = (recorded[source], recorded[destination]);
            string sourcePhysical = ResolvePhysicalPath(stewardID, source);
            string destinationPhysical = ResolvePhysicalPath(stewardID, destination, allowMissingLeaf: true);
            if (!File.Exists(sourcePhysical) && !Directory.Exists(sourcePhysical)) throw new FileNotFoundException("Source does not exist.", source);
            if (Directory.Exists(sourcePhysical) && destination.StartsWith(source + "/", StringComparison.OrdinalIgnoreCase))
                throw new StewardFileException("A directory cannot be moved inside itself.");
            if (File.Exists(destinationPhysical) || Directory.Exists(destinationPhysical)) throw new StewardFileConflictException(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPhysical)!);
            bool sourceIsFile = File.Exists(sourcePhysical);
            if (sourceIsFile) File.Move(sourcePhysical, destinationPhysical);
            else ChangeFolder(stewardID, () => Directory.Move(sourcePhysical, destinationPhysical));
            try
            {
                using var connection = OpenConnection();
                using var transaction = connection.BeginTransaction();
                EnsureParentEntries(connection, transaction, stewardID, destination, actor, OriginFor(actor), null);
                var affected = LoadEntriesByPrefix(connection, stewardID, source, transaction);
                foreach (var old in affected.OrderBy(e => e.Path.Length))
                {
                    string suffix = old.Path.Length == source.Length ? "" : old.Path[source.Length..];
                    string newPath = destination + suffix;
                    DeleteEntry(connection, transaction, stewardID, old.Path);
                    var updated = CloneEntry(old, path: newPath, modifiedBy: actor, modifiedUtc: UtcNow());
                    UpsertEntry(connection, transaction, updated);
                }
                TouchParentEntries(connection, transaction, stewardID, source, actor);
                TouchParentEntries(connection, transaction, stewardID, destination, actor);
                InsertAudit(connection, transaction, stewardID, StewardFileOperation.Move, destination, actor, null, null, source);
                transaction.Commit();
            }
            catch
            {
                try
                {
                    if (sourceIsFile && File.Exists(destinationPhysical)) File.Move(destinationPhysical, sourcePhysical);
                    else if (!sourceIsFile && Directory.Exists(destinationPhysical)) ChangeFolder(stewardID, () => Directory.Move(destinationPhysical, sourcePhysical));
                }
                catch { }
                throw;
            }
            ManifestChanged(stewardID);
            return Stat(stewardID, destination, reconcile: false)!;
        }
        finally { gate.Release(); }
    }

    public StewardFileEntry Copy(string stewardID, string sourcePath, string destinationPath, StewardFileActor actor)
    {
        string source = NormalizeStewardPath(stewardID, sourcePath);
        string destination = NormalizeStewardPath(stewardID, destinationPath);
        // Every entry below a copied folder is copied with it, so they have to be right. Looked at before the gate is
        // taken: a large folder takes a while, and nothing else of the Steward waits for it.
        if (Directory.Exists(PhysicalPath(EnsureStewardRoot(stewardID), source)))
            Look(stewardID, source, recursive: true);
        var gate = Gate("steward:" + stewardID);
        gate.Wait();
        try
        {
            var recorded = CompareLocked(stewardID, [source, destination]);
            (source, destination) = (recorded[source], recorded[destination]);
            string sourcePhysical = ResolvePhysicalPath(stewardID, source);
            string destinationPhysical = ResolvePhysicalPath(stewardID, destination, allowMissingLeaf: true);
            if (Directory.Exists(sourcePhysical) && destination.StartsWith(source + "/", StringComparison.OrdinalIgnoreCase))
                throw new StewardFileException("A directory cannot be copied inside itself.");
            if (File.Exists(destinationPhysical) || Directory.Exists(destinationPhysical)) throw new StewardFileConflictException(destination);
            if (File.Exists(sourcePhysical))
            {
                EnsureFreeDiskSpace(new FileInfo(sourcePhysical).Length);
                Directory.CreateDirectory(Path.GetDirectoryName(destinationPhysical)!);
                File.Copy(sourcePhysical, destinationPhysical);
            }
            else if (Directory.Exists(sourcePhysical))
            {
                long total = CalculateDirectorySize(sourcePhysical);
                EnsureFreeDiskSpace(total);
                try { CopyDirectory(sourcePhysical, destinationPhysical); }
                catch { ChangeFolder(stewardID, () => TryDeleteDirectory(destinationPhysical)); throw; }
            }
            else throw new FileNotFoundException("Source does not exist.", source);
            try
            {
                using var connection = OpenConnection();
                using var transaction = connection.BeginTransaction();
                EnsureParentEntries(connection, transaction, stewardID, destination, actor, OriginFor(actor), null);
                var sourceEntries = LoadEntriesByPrefix(connection, stewardID, source, transaction);
                if (sourceEntries.Count == 0) throw new StewardFileException("Source metadata could not be reconciled.");
                DateTime now = UtcNow();
                long copiedBytes = 0;
                foreach (var sourceEntry in sourceEntries)
                {
                    string suffix = sourceEntry.Path.Length == source.Length ? "" : sourceEntry.Path[source.Length..];
                    string copiedPath = destination + suffix;
                    string copiedPhysical = PhysicalPath(EnsureStewardRoot(stewardID), copiedPath);
                    // A program at work in the folder may have taken it away before it was copied.
                    if (TryState(copiedPhysical, out DiskState? copied) && copied?.Kind != sourceEntry.Kind && sourceEntry.Path.Length > source.Length) continue;
                    copiedPhysical = ResolvePhysicalPath(stewardID, copiedPath);
                    long size = sourceEntry.Kind == StewardFileKind.File ? new FileInfo(copiedPhysical).Length : 0;
                    string? sha = sourceEntry.Kind == StewardFileKind.File && sourceEntry.Sha256 != null
                        ? ComputeSha256(copiedPhysical) : null;
                    var attributed = new StewardFileEntry
                    {
                        FileID = Guid.NewGuid().ToString("N"), StewardID = stewardID, Path = copiedPath,
                        Kind = sourceEntry.Kind, Size = size, MimeType = sourceEntry.MimeType, Sha256 = sha,
                        FileSystemModifiedUtc = FileSystemTime(copiedPhysical, sourceEntry.Kind),
                        CreatedUtc = now, ModifiedUtc = now, CreatedBy = actor, ModifiedBy = actor,
                        Origin = OriginFor(actor), Description = sourceEntry.Description, Important = sourceEntry.Important,
                    };
                    UpsertEntry(connection, transaction, attributed);
                    if (attributed.Kind == StewardFileKind.File) copiedBytes += attributed.Size;
                }
                TouchParentEntries(connection, transaction, stewardID, destination, actor);
                InsertAudit(connection, transaction, stewardID, StewardFileOperation.Copy, destination, actor, null,
                    copiedBytes, source);
                transaction.Commit();
            }
            catch
            {
                if (File.Exists(destinationPhysical)) TryDeleteFile(destinationPhysical);
                else ChangeFolder(stewardID, () => TryDeleteDirectory(destinationPhysical));
                throw;
            }
            ManifestChanged(stewardID);
            return Stat(stewardID, destination, reconcile: false)!;
        }
        finally { gate.Release(); }
    }

    public bool Delete(string stewardID, string path, bool recursive, StewardFileActor actor)
    {
        string normalized = NormalizeStewardPath(stewardID, path);
        var gate = Gate("steward:" + stewardID);
        bool isFile = true;
        gate.Wait();
        try
        {
            normalized = CompareLocked(stewardID, normalized);
            string physical = ResolvePhysicalPath(stewardID, normalized);
            bool existed = File.Exists(physical) || Directory.Exists(physical);
            if (!existed) return false;
            isFile = File.Exists(physical);
            if (!isFile && !recursive && Directory.EnumerateFileSystemEntries(physical).Any())
                throw new StewardFileException("Directory is not empty; set recursive=true to delete it.");
            string tombstone = isFile ? physical + "." + Guid.NewGuid().ToString("N") + ".deleting" : Path.Combine(Trash(stewardID), Guid.NewGuid().ToString("N"));
            if (isFile) File.Move(physical, tombstone);
            else ChangeFolder(stewardID, () => Directory.Move(physical, tombstone));
            try
            {
                using var connection = OpenConnection();
                using var transaction = connection.BeginTransaction();
                foreach (var entry in LoadEntriesByPrefix(connection, stewardID, normalized, transaction))
                    DeleteEntry(connection, transaction, stewardID, entry.Path);
                TouchParentEntries(connection, transaction, stewardID, normalized, actor);
                InsertAudit(connection, transaction, stewardID, StewardFileOperation.Delete, normalized, actor, null, null, null);
                transaction.Commit();
            }
            catch
            {
                try
                {
                    if (isFile && File.Exists(tombstone)) File.Move(tombstone, physical);
                    else if (!isFile && Directory.Exists(tombstone)) ChangeFolder(stewardID, () => Directory.Move(tombstone, physical));
                }
                catch { }
                throw;
            }
            if (isFile) TryDeleteFile(tombstone);
            RetouchParents(stewardID, [normalized], actor);
            ManifestChanged(stewardID);
        }
        finally { gate.Release(); }
        if (!isFile) EmptyTrashInBackground(stewardID);
        return true;
    }

    private void EmptyTrashInBackground(string stewardID) =>
        _ = Task.Factory.StartNew(() => EmptyTrash(stewardID), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>Where a deleted folder goes until all of it is gone. No look and no listing goes there, so nobody waits for
    /// that: with the thousands of files of a package tree it takes minutes on the server's disk.</summary>
    private string Trash(string stewardID)
    {
        string root = EnsureStewardRoot(stewardID), trash = Path.Combine(root, ".klive", "trash");
        EnsureNoReparsePoints(root, trash);
        Directory.CreateDirectory(trash);
        return trash;
    }

    private void EmptyTrash(string stewardID)
    {
        var gate = Gate("trash:" + stewardID);
        gate.Wait();
        try
        {
            // Everything in it, so that what could not be deleted the last time goes now. Listed under the Steward's gate: a
            // deletion that is under way holds it, and may still put its folder back.
            string[] folders;
            var working = Gate("steward:" + stewardID);
            working.Wait();
            try { folders = Directory.GetDirectories(Trash(stewardID)); }
            finally { working.Release(); }
            foreach (string folder in folders) TryDeleteDirectory(folder);
        }
        catch (Exception ex) { log($"Deleted folders of {stewardID} are still on the disk: {ex.Message}"); }
        finally { gate.Release(); }
    }

    public StewardFileEntry SetMetadata(string stewardID, string path, bool? important, string? description, StewardFileActor actor)
    {
        string normalized = NormalizeStewardPath(stewardID, path);
        var gate = Gate("steward:" + stewardID);
        gate.Wait();
        try
        {
            normalized = CompareLocked(stewardID, normalized);
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            var existing = LoadEntry(connection, stewardID, normalized, transaction)
                ?? throw new FileNotFoundException("Steward file or directory not found.", normalized);
            var updated = new StewardFileEntry
            {
                FileID = existing.FileID, StewardID = existing.StewardID, Path = existing.Path, Kind = existing.Kind,
                Size = existing.Size, MimeType = existing.MimeType, Sha256 = existing.Sha256,
                FileSystemModifiedUtc = existing.FileSystemModifiedUtc, CreatedUtc = existing.CreatedUtc, ModifiedUtc = UtcNow(),
                CreatedBy = existing.CreatedBy, ModifiedBy = actor, Origin = existing.Origin,
                Description = description == null ? existing.Description : NormalizeDescription(description),
                Important = important ?? existing.Important,
            };
            UpsertEntry(connection, transaction, updated);
            InsertAudit(connection, transaction, stewardID, StewardFileOperation.Metadata, normalized, actor, null, existing.Size, null);
            transaction.Commit();
            ManifestChanged(stewardID);
            return updated;
        }
        finally { gate.Release(); }
    }

    /// <summary>Compares the whole volume with the disk, however long that takes, and brings the manifest up to date.</summary>
    public StewardFileReconcileResult Reconcile(string stewardID)
    {
        ValidateStewardID(stewardID);
        var result = LookBelowAsync(stewardID, "").GetAwaiter().GetResult();
        EnsureManifest(stewardID, ".klive/manifest.json");
        return result;
    }

    /// <summary>How long a wake waits for the files in its briefing to be compared with the disk.</summary>
    private static readonly TimeSpan PromptWait = TimeSpan.FromSeconds(5);

    public string DescribeForPrompt(string stewardID, int maxItems = 18)
    {
        bool complete = true;
        try { complete = LookBelow(stewardID, "", PromptWait); }
        catch (Exception ex) { log($"Steward files reconcile failed for {stewardID}: {ex.Message}"); }
        var entries = LoadEntries(stewardID);
        long bytes = entries.Where(e => e.Kind == StewardFileKind.File).Sum(e => e.Size);
        var files = entries.Where(e => e.Kind == StewardFileKind.File).ToList();
        var selected = entries.Where(e => e.Important)
            .OrderByDescending(e => e.Kind == StewardFileKind.Directory)
            .ThenByDescending(e => e.ModifiedUtc)
            .Concat(files.Where(e => e.Origin == StewardFileOrigin.InitialUpload).OrderByDescending(e => e.ModifiedUtc))
            .Concat(entries.OrderByDescending(e => e.ModifiedUtc))
            .DistinctBy(e => e.FileID)
            .Take(Math.Clamp(maxItems, 1, 50))
            .ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"{files.Count} files · {entries.Count(e => e.Kind == StewardFileKind.Directory)} directories · {StewardFileTimeline.FormatBytes(bytes)} total."
            + (complete ? "" : " " + NotLookedThrough(LookedThroughSince(stewardID, ""))));
        if (selected.Count == 0) { sb.Append("(empty — use shared paths for durable team work)"); return sb.ToString(); }
        foreach (var entry in selected)
        {
            string marker = entry.Important ? "★ " : "";
            string type = entry.Kind == StewardFileKind.Directory ? "[dir]" : StewardFileTimeline.FormatBytes(entry.Size);
            string by = entry.CreatedBy.Type == StewardFileActorType.Unknown ? "actor unknown" : $"added by {entry.CreatedBy.DisplayName}";
            string changed = entry.ModifiedUtc - entry.CreatedUtc > TimeSpan.FromSeconds(1) || entry.ModifiedBy != entry.CreatedBy
                ? $"; changed by {(entry.ModifiedBy.Type == StewardFileActorType.Unknown ? "Unknown" : entry.ModifiedBy.DisplayName)} {entry.ModifiedUtc:yyyy-MM-dd HH:mm}Z"
                : "";
            sb.AppendLine($"- {marker}{entry.Path} · {type} · {by} {entry.CreatedUtc:yyyy-MM-dd HH:mm}Z" +
                changed +
                (string.IsNullOrWhiteSpace(entry.Description) ? "" : $" · {entry.Description}"));
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>What an agent is told when a listing could not be compared with the disk in time.</summary>
    internal static string NotLookedThrough(DateTime? since) =>
        "The disk is slow at the moment, so files that commands made, changed or deleted "
        + (since is { } at ? $"after {at:HH:mm} UTC" : "lately") + " may be missing or out of date here.";

    /// <summary>Only for rolling back a failed new-Steward transaction.</summary>
    public void RollbackStewardInitialization(string stewardID)
    {
        ValidateStewardID(stewardID);
        var gate = Gate("steward:" + stewardID);
        gate.Wait();
        try
        {
            string root = StewardRoot(stewardID);
            dueManifests.TryRemove(stewardID, out _);
            foreach (var looked in lookedThrough.Keys.Where(key => key.StewardID == stewardID)) lookedThrough.TryRemove(looked, out _);
            var manifest = Gate("manifest:" + stewardID);
            manifest.Wait();
            try
            {
                currentManifests.TryRemove(stewardID, out _);
                if (Directory.Exists(root)) ChangeFolder(stewardID, () => Directory.Delete(root, recursive: true));
            }
            finally { manifest.Release(); }
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            foreach (string table in new[] { "file_entries", "file_events" })
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"DELETE FROM {table} WHERE steward_id=$steward";
                command.Parameters.AddWithValue("$steward", stewardID);
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        finally { gate.Release(); }
    }

    public IReadOnlyList<StewardFileEvent> ListAudit(string stewardID, int limit = 200, long? beforeEventID = null)
    {
        ValidateStewardID(stewardID);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT event_id,steward_id,operation,path,previous_path,timestamp_utc,
                                       actor_type,actor_id,actor_name,batch_id,size,detail
                                FROM file_events WHERE steward_id=$steward
                                  AND ($before IS NULL OR event_id < $before)
                                ORDER BY event_id DESC LIMIT $limit";
        command.Parameters.AddWithValue("$steward", stewardID);
        command.Parameters.AddWithValue("$before", (object?)beforeEventID ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));
        using var reader = command.ExecuteReader();
        var results = new List<StewardFileEvent>();
        while (reader.Read())
        {
            results.Add(new StewardFileEvent
            {
                EventID = reader.GetInt64(0), StewardID = reader.GetString(1), Operation = (StewardFileOperation)reader.GetInt32(2),
                Path = reader.GetString(3), PreviousPath = NullableString(reader, 4), TimestampUtc = ParseTime(reader.GetString(5)),
                Actor = ReadActor(reader, 6), BatchID = NullableString(reader, 9), Size = reader.IsDBNull(10) ? null : reader.GetInt64(10),
                Detail = NullableString(reader, 11),
            });
        }
        return results;
    }

    public string NormalizeRelativePath(string? path, bool allowRoot = false, bool allowManagedMetadata = false)
        => NormalizeRelativePath(path, allowRoot, allowManagedMetadata, stewardAlias: true);

    private string NormalizeRelativePath(string? path, bool allowRoot, bool allowManagedMetadata, bool stewardAlias)
    {
        string value = (path ?? "").Trim().Replace('\\', '/').Normalize(NormalizationForm.FormC);

        // `/project` is the single path agents see inside every desktop. Accept that exact virtual
        // mount everywhere the host-side file API accepts a relative path. Also translate the
        // common drive-qualified compatibility spelling (`D:/project/...`) into the same safe
        // namespace; the suffix is still resolved under this Steward's real volume root.
        var driveSteward = Regex.Match(value, "^[A-Za-z]:/project(?:/(.*))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (driveSteward.Success) value = driveSteward.Groups[1].Success ? driveSteward.Groups[1].Value : "";
        else if (value.Equals("/project", StringComparison.OrdinalIgnoreCase)) value = "";
        else if (value.StartsWith("/project/", StringComparison.OrdinalIgnoreCase)) value = value[9..];
        // A model that has been told its files live at /project routinely drops the leading slash
        // and writes "steward/work/x.md". Left alone that silently forks the workspace into a second
        // tree, so a teammate reading "work/x.md" gets "not found" and redoes delivered work. The
        // Steward root is never itself named "Steward"; but once a real top-level "steward" entry
        // exists (a shell made it), the spelling names that entry and is left alone.
        else if (stewardAlias && value.Equals("steward", StringComparison.OrdinalIgnoreCase)) value = "";
        else if (stewardAlias && value.StartsWith("steward/", StringComparison.OrdinalIgnoreCase)) value = value[8..];

        if (value.Length == 0 || value == ".")
        {
            if (allowRoot) return "";
            throw new StewardFileException("A non-empty Steward-relative path is required.");
        }
        if (value.StartsWith('/') || value.StartsWith("//") || Path.IsPathRooted(value) || Regex.IsMatch(value, "^[A-Za-z]:"))
            throw new StewardFileException("Absolute, drive-qualified and UNC paths are not allowed.");
        string[] segments = value.Split('/', StringSplitOptions.None);
        if (segments.Any(s => s.Length == 0 || s is "." or ".."))
            throw new StewardFileException("Path traversal and empty path segments are not allowed.");
        foreach (string segment in segments)
        {
            if (segment.Length > 200) throw new StewardFileException("Path segments cannot exceed 200 characters.");
            if (segment.EndsWith(' ') || segment.EndsWith('.')) throw new StewardFileException("Path segments cannot end with a space or dot.");
            if (segment.Any(c => c < 32 || c is '<' or '>' or ':' or '"' or '|' or '?' or '*' or '\0'))
                throw new StewardFileException("Path contains characters that are unsafe on the Steward host.");
            string stem = segment.Split('.')[0];
            if (WindowsReservedNames.Contains(stem)) throw new StewardFileException($"'{segment}' is a reserved host filename.");
        }
        if (!allowManagedMetadata && segments[0].Equals(".klive", StringComparison.OrdinalIgnoreCase))
            throw new StewardFileException(".klive is managed Steward metadata: it is readable but cannot be changed directly.");
        string normalized = string.Join('/', segments);
        if (normalized.Length > 1024) throw new StewardFileException("Path is too long.");
        return normalized;
    }

    /// <summary>
    /// Normalizes every path spelling exposed by the Steward harness: Steward-relative,
    /// container-mounted (/project/...), compatibility drive-mounted (D:/project/...), or the
    /// exact host path belonging to this Steward's own volume. An absolute path outside that one
    /// volume remains invalid, preserving Steward isolation.
    /// </summary>
    public string NormalizeStewardPath(string stewardID, string? path, bool allowRoot = false,
        bool allowManagedMetadata = false)
    {
        ValidateStewardID(stewardID);
        string supplied = (path ?? "").Trim();
        if (Path.IsPathRooted(supplied))
        {
            string root = EnsureStewardRoot(stewardID);
            string full = Path.GetFullPath(supplied);
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase))
                supplied = "";
            else if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                supplied = Path.GetRelativePath(root, full);
        }
        string realSteward = Path.Combine(StewardRoot(stewardID), "steward");
        bool stewardAlias = !Directory.Exists(realSteward) && !File.Exists(realSteward);
        return NormalizeRelativePath(supplied, allowRoot, allowManagedMetadata, stewardAlias);
    }

    private StewardFileEntry CreateDirectoryCore(string stewardID, string normalized, StewardFileActor actor)
    {
        string physical = ResolvePhysicalPath(stewardID, normalized, allowMissingLeaf: true);
        if (File.Exists(physical)) throw new StewardFileConflictException(normalized);
        Directory.CreateDirectory(physical);
        EnsureNoReparsePoints(EnsureStewardRoot(stewardID), physical);
        StewardFileEntry entry;
        using (var connection = OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            var prior = LoadEntry(connection, stewardID, normalized, transaction);
            DateTime now = UtcNow();
            entry = new StewardFileEntry
            {
                FileID = prior?.FileID ?? Guid.NewGuid().ToString("N"), StewardID = stewardID, Path = normalized,
                Kind = StewardFileKind.Directory, Size = 0, MimeType = "inode/directory", FileSystemModifiedUtc = Directory.GetLastWriteTimeUtc(physical),
                CreatedUtc = prior?.CreatedUtc ?? now, ModifiedUtc = now, CreatedBy = prior?.CreatedBy ?? actor, ModifiedBy = actor,
                Origin = prior?.Origin ?? OriginFor(actor), Description = prior?.Description, Important = prior?.Important ?? false,
            };
            UpsertEntry(connection, transaction, entry);
            TouchParentEntries(connection, transaction, stewardID, normalized, actor);
            if (prior == null) InsertAudit(connection, transaction, stewardID, StewardFileOperation.CreateDirectory, normalized, actor, null, 0, null);
            transaction.Commit();
        }
        ManifestChanged(stewardID);
        return entry;
    }

    private void EnsureParentEntries(SqliteConnection connection, SqliteTransaction transaction, string stewardID,
        string childPath, StewardFileActor actor, StewardFileOrigin origin, string? batchID)
    {
        int slash = childPath.LastIndexOf('/');
        if (slash < 0) return;
        string current = "";
        foreach (string segment in childPath[..slash].Split('/'))
        {
            current = current.Length == 0 ? segment : current + "/" + segment;
            if (LoadEntry(connection, stewardID, current, transaction) != null) continue;
            string physical = ResolvePhysicalPath(stewardID, current);
            if (!Directory.Exists(physical)) throw new StewardFileException($"Parent directory '{current}' is missing.");
            DateTime now = UtcNow();
            var entry = new StewardFileEntry
            {
                FileID = Guid.NewGuid().ToString("N"), StewardID = stewardID, Path = current,
                Kind = StewardFileKind.Directory, Size = 0, MimeType = "inode/directory",
                FileSystemModifiedUtc = Directory.GetLastWriteTimeUtc(physical), CreatedUtc = now, ModifiedUtc = now,
                CreatedBy = actor, ModifiedBy = actor, Origin = origin,
            };
            UpsertEntry(connection, transaction, entry);
            InsertAudit(connection, transaction, stewardID, StewardFileOperation.CreateDirectory,
                current, actor, batchID, 0, "created implicitly");
        }
    }

    private void TouchParentEntries(SqliteConnection connection, SqliteTransaction transaction,
        string stewardID, string childPath, StewardFileActor actor)
    {
        int slash = childPath.LastIndexOf('/');
        if (slash < 0) return;
        string current = "";
        foreach (string segment in childPath[..slash].Split('/'))
        {
            current = current.Length == 0 ? segment : current + "/" + segment;
            var existing = LoadEntry(connection, stewardID, current, transaction);
            if (existing?.Kind != StewardFileKind.Directory) continue;
            string physical = ResolvePhysicalPath(stewardID, current);
            if (!Directory.Exists(physical)) continue;
            UpsertEntry(connection, transaction, CloneEntry(existing,
                fileSystemModifiedUtc: Directory.GetLastWriteTimeUtc(physical),
                modifiedUtc: UtcNow(), modifiedBy: actor));
        }
    }

    private void RetouchParents(string stewardID, IEnumerable<string> childPaths, StewardFileActor actor)
    {
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            foreach (string path in childPaths.Distinct(StringComparer.OrdinalIgnoreCase))
                TouchParentEntries(connection, transaction, stewardID, path, actor);
            transaction.Commit();
        }
        catch (Exception ex) { log($"Steward file parent metadata refresh failed for {stewardID}: {ex.Message}"); }
    }

    /// <summary>What the disk says of one path, asked itself; null when nothing is there. A link counts as nothing: it is
    /// not the Steward's file. False when the disk could not say, and then what is recorded stays.</summary>
    internal static bool TryState(string physical, out DiskState? state)
    {
        state = null;
        try
        {
            var info = new FileInfo(physical);
            FileAttributes attributes = info.Attributes; // one request to the disk, which the rest is read from
            if ((int)attributes == -1 || (attributes & FileAttributes.ReparsePoint) != 0) return true;
            state = (attributes & FileAttributes.Directory) != 0
                ? new DiskState(StewardFileKind.Directory, 0, info.LastWriteTimeUtc)
                : new DiskState(StewardFileKind.File, info.Length, info.LastWriteTimeUtc);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private ReaderWriterLockSlim FolderTurn(string stewardID) => folderTurns.GetOrAdd(stewardID, _ => new ReaderWriterLockSlim());

    /// <summary><see cref="TryState"/> for a caller without the Steward's gate.</summary>
    private static bool TryStateInTurn(ReaderWriterLockSlim turn, string physical, out DiskState? state)
    {
        turn.EnterReadLock();
        try { return TryState(physical, out state); }
        finally { turn.ExitReadLock(); }
    }

    /// <summary>Renames or deletes a folder of the Steward while no look has anything in it open.</summary>
    private void ChangeFolder(string stewardID, Action change)
    {
        var turn = FolderTurn(stewardID);
        turn.EnterWriteLock();
        try { change(); }
        finally { turn.ExitWriteLock(); }
    }

    /// <summary>The name of an entry as the disk has it, or null when no entry has that name.</summary>
    private static string? NameOnDisk(string physical)
    {
        try
        {
            string? found = Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(physical)!, Path.GetFileName(physical), new EnumerationOptions
            {
                MatchType = MatchType.Simple, MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = true, AttributesToSkip = 0,
            }).FirstOrDefault();
            return found == null ? null : Path.GetFileName(found);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string PhysicalPath(string root, string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));

    private static string ParentOf(string path) => path.LastIndexOf('/') is > 0 and var slash ? path[..slash] : "";

    private static bool IsSame(StewardFileEntry record, DiskState state) =>
        record.Kind == state.Kind && record.Size == state.Size && record.FileSystemModifiedUtc == state.Modified;

    /// <summary>Whether a path is one of these or lies below one.</summary>
    private static bool IsAtOrBelow(HashSet<string> paths, string path)
    {
        if (paths.Count == 0) return false;
        for (; path.Length > 0; path = ParentOf(path))
            if (paths.Contains(path)) return true;
        return false;
    }

    /// <summary>A path whose record is not what is on disk: what was found there, and the record it was compared with.</summary>
    private readonly record struct Difference(string Path, DiskState? Found, StewardFileEntry? Known);

    private string Compare(string stewardID, string path)
    {
        var gate = Gate("steward:" + stewardID);
        gate.Wait();
        try { return CompareLocked(stewardID, path); }
        finally { gate.Release(); }
    }

    private string CompareLocked(string stewardID, string path) => CompareLocked(stewardID, [path])[path];

    /// <summary>Brings the records of these paths, and of the folders they are in, in line with the disk. An operation needs
    /// no more than that: comparing the whole volume before each one cost a request to the disk for every file in it.
    /// Under the Steward's gate. Returns each path as it is recorded: the caller may have spelled it in another case.</summary>
    private Dictionary<string, string> CompareLocked(string stewardID, IEnumerable<string> paths)
    {
        string root = EnsureStewardRoot(stewardID);
        EnsureNoReparsePoints(root, root);
        var differences = new List<Difference>();
        var asked = new Dictionary<string, (string Path, bool IsFolder)>(StringComparer.OrdinalIgnoreCase);
        var recorded = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var connection = OpenConnection())
            foreach (string path in paths.Distinct(StringComparer.Ordinal))
            {
                string current = "";
                string[] segments = path.Split('/');
                for (int i = 0; i < segments.Length; i++)
                {
                    current = current.Length == 0 ? segments[i] : current + "/" + segments[i];
                    if (asked.TryGetValue(current, out var before))
                    {
                        current = before.Path;
                        if (!before.IsFolder) break;
                        continue;
                    }
                    string physical = PhysicalPath(root, current);
                    if (!TryState(physical, out DiskState? state)) break;
                    var record = LoadEntry(connection, stewardID, current);
                    // Recorded under the name it has on disk, however the caller spelled it.
                    string? name = state == null ? null : record != null ? Path.GetFileName(record.Path) : NameOnDisk(physical);
                    if (record == null && name != null) record = LoadEntry(connection, stewardID, ParentOf(current) is { Length: > 0 } folder ? folder + "/" + name : name);
                    if (state is not { } found || name == null)
                    {
                        differences.AddRange(LoadEntriesByPrefix(connection, stewardID, current).Select(gone => new Difference(gone.Path, null, gone)));
                        asked[current] = (current, false);
                        break;
                    }
                    bool last = i == segments.Length - 1, isFolder = found.Kind == StewardFileKind.Directory;
                    string named = record?.Path ?? (ParentOf(current) is { Length: > 0 } parent ? parent + "/" + name : name);
                    if (record == null || record.Kind != found.Kind || last && !IsSame(record, found))
                        differences.Add(new Difference(named, found, record));
                    if (!isFolder && (!last || record?.Kind == StewardFileKind.Directory))
                        differences.AddRange(LoadEntriesByPrefix(connection, stewardID, current)
                            .Where(below => below.Path.Length > current.Length).Select(gone => new Difference(gone.Path, null, gone)));
                    asked[current] = (named, isFolder);
                    current = named;
                    if (!isFolder) break;
                }
                // What follows a part that is not there, or is no folder, stays as it was asked for.
                recorded[path] = current.Length == path.Length ? current : current + path[current.Length..];
            }
        Apply(stewardID, differences);
        return recorded;
    }

    /// <summary>
    /// Compares a folder with the disk, or everything below it. The disk is read without the Steward's gate, so whatever
    /// else the Steward does with its files goes on meanwhile; only what differs is recorded under it. Sizes and times
    /// come with the folder, one request for many files. Windows leaves that copy behind for an open or hard-linked
    /// file, so a file is asked itself where the copy is older than the record.
    /// </summary>
    private StewardFileReconcileResult Look(string stewardID, string folder, bool recursive)
    {
        string root = EnsureStewardRoot(stewardID);
        EnsureNoReparsePoints(root, root);
        if (folder.Length > 0)
        {
            folder = Compare(stewardID, folder);
            using var connection = OpenConnection();
            if (LoadEntry(connection, stewardID, folder) is not { Kind: StewardFileKind.Directory } recorded) return new StewardFileReconcileResult();
            folder = recorded.Path;
        }
        long audited = LastAudit(stewardID);
        var turn = FolderTurn(stewardID);
        var onDisk = new List<(string Path, DiskState State)>();
        var folders = new Queue<string>([folder]);
        while (folders.TryDequeue(out string? next))
        {
            turn.EnterReadLock();
            try
            {
                foreach (var (name, state) in new FileSystemEnumerable<(string Name, DiskState State)>(next.Length == 0 ? root : PhysicalPath(root, next),
                    (ref FileSystemEntry entry) => (entry.FileName.ToString(), entry.IsDirectory
                        ? new DiskState(StewardFileKind.Directory, 0, entry.LastWriteTimeUtc.UtcDateTime)
                        : new DiskState(StewardFileKind.File, entry.Length, entry.LastWriteTimeUtc.UtcDateTime)),
                    new EnumerationOptions { IgnoreInaccessible = true, ReturnSpecialDirectories = false, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    // .klive is left out rather than walked and skipped: it holds every agent's runtimes, package
                    // trees and browser profiles, none of which is a Steward file.
                    string path = next.Length == 0 ? name : next + "/" + name;
                    if (IsManagedPath(path)) continue;
                    onDisk.Add((path, state));
                    if (recursive && state.Kind == StewardFileKind.Directory) folders.Enqueue(path);
                }
            }
            catch (DirectoryNotFoundException) when (next == folder) { return new StewardFileReconcileResult(); } // gone since it was asked
            catch (IOException) when (next != folder) { } // what is recorded in it is asked itself before it counts as gone
            finally { turn.ExitReadLock(); }
        }

        // Read after the disk: what was recorded meanwhile and is missing above is asked itself before it counts as gone.
        // One file has two records when it was once written under a name that differs in the case of a letter SQLite does not fold.
        var records = new Dictionary<string, StewardFileEntry>(StringComparer.OrdinalIgnoreCase);
        var twice = new List<(StewardFileEntry Kept, StewardFileEntry Second)>();
        var names = new Lazy<HashSet<string>>(() => onDisk.Select(e => e.Path).ToHashSet(StringComparer.Ordinal));
        foreach (var record in LoadEntriesIn(stewardID, folder, recursive))
        {
            if (records.TryAdd(record.Path, record)) continue;
            // The one of who made it stays, under the name on the disk: the other came from a look that did not find it.
            bool better = names.Value.Contains(record.Path);
            var (kept, second) = better ? (record, records[record.Path]) : (records[record.Path], record);
            twice.Add((kept, second));
            records[record.Path] = kept;
        }
        var differences = new List<Difference>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stirred = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // the folders something came to or went from
        foreach (var (path, state) in onDisk)
        {
            seen.Add(path);
            if (!records.TryGetValue(path, out var record))
            {
                differences.Add(new Difference(path, Own(path, state), null));
                stirred.Add(ParentOf(path));
                continue;
            }
            if (IsSame(record, state)) continue;
            DiskState found = state;
            if (record.Kind == state.Kind && state.Modified <= record.FileSystemModifiedUtc)
            {
                if (state.Kind == StewardFileKind.Directory) continue;
                if (!TryStateInTurn(turn, PhysicalPath(root, path), out DiskState? itself) || itself is not { } answer || IsSame(record, answer)) continue;
                found = answer;
            }
            else found = Own(path, state);
            differences.Add(new Difference(record.Path, found, record));
        }
        // The time of a folder that is new or has changed reaches that copy late as well: what is in it came just now.
        DiskState Own(string path, DiskState state) => state.Kind == StewardFileKind.Directory && TryStateInTurn(turn, PhysicalPath(root, path), out DiskState? own)
            && own is { Kind: StewardFileKind.Directory } now ? now : state;
        foreach (var record in records.Values.Where(r => !seen.Contains(r.Path)).OrderBy(r => r.Path.Length))
        {
            differences.Add(new Difference(record.Path, null, record));
            stirred.Add(ParentOf(record.Path));
        }
        if (differences.Count == 0 && twice.Count == 0) return new StewardFileReconcileResult();
        var already = differences.Select(d => d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string parent in stirred)
            if (!already.Contains(parent) && records.TryGetValue(parent, out var record)
                && TryStateInTurn(turn, PhysicalPath(root, parent), out DiskState? now) && now is { Kind: StewardFileKind.Directory } state && !IsSame(record, state))
                differences.Add(new Difference(record.Path, state, record));

        var gate = Gate("steward:" + stewardID);
        gate.Wait();
        try
        {
            if (twice.Count > 0) MergeLocked(stewardID, twice);
            return Apply(stewardID, StillTrue(stewardID, root, differences, audited));
        }
        finally { gate.Release(); }
    }

    /// <summary>Makes one record of two of the same file. Who made it, and what was noted of it, comes from the one that says so.</summary>
    private void MergeLocked(string stewardID, List<(StewardFileEntry Kept, StewardFileEntry Second)> twice)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var (kept, second) in twice)
        {
            if (LoadEntry(connection, stewardID, kept.Path, transaction) is not { } one || one.FileID != kept.FileID
                || LoadEntry(connection, stewardID, second.Path, transaction) is not { } other || other.FileID != second.FileID) continue;
            DeleteEntry(connection, transaction, stewardID, other.Path);
            bool known = one.CreatedBy.Type != StewardFileActorType.Unknown || other.CreatedBy.Type == StewardFileActorType.Unknown;
            UpsertEntry(connection, transaction, CloneEntry(one, createdBy: known ? null : other.CreatedBy, createdUtc: known ? null : other.CreatedUtc,
                modifiedBy: one.ModifiedBy.Type == StewardFileActorType.Unknown ? other.ModifiedBy : null, origin: known ? null : other.Origin,
                description: string.IsNullOrWhiteSpace(one.Description) ? other.Description : null, important: one.Important || other.Important));
            InsertAudit(connection, transaction, stewardID, StewardFileOperation.Metadata, one.Path, StewardFileActor.System, null, one.Size, "two records of one file became one");
        }
        transaction.Commit();
        ManifestChanged(stewardID);
    }

    // The names a managed operation gives a file for as long as it holds the gate.
    private static readonly Regex OwnTemporaryName = new(@"\.[0-9a-f]{32}\.(tmp|replaced|uploading|deleting)(/|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>What was seen without the gate and still holds under it. An entry counts as gone only when the disk says so
    /// now. Where the Steward did something itself since the look began, the disk is asked again: a copy keeps the time of its
    /// source, so a file that replaced another may look older than what was seen before.</summary>
    private List<Difference> StillTrue(string stewardID, string root, List<Difference> differences, long audited)
    {
        // An event of a folder says something of what is in it only when all of it came or went at once. Asked about each file
        // in a folder that was merely made or noticed meanwhile, a slow disk holds up every other operation for hours.
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cameOrWent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var connection = OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT path,operation,previous_path FROM file_events WHERE steward_id=$steward AND event_id > $after";
            command.Parameters.AddWithValue("$steward", stewardID);
            command.Parameters.AddWithValue("$after", audited);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                touched.Add(reader.GetString(0));
                if ((StewardFileOperation)reader.GetInt32(1) is not (StewardFileOperation.Delete or StewardFileOperation.Move
                    or StewardFileOperation.Copy or StewardFileOperation.ReconcileDelete)) continue;
                cameOrWent.Add(reader.GetString(0));
                if (NullableString(reader, 2) is { } previous) cameOrWent.Add(previous);
            }
        }
        var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<Difference>(differences.Count);
        foreach (var difference in differences)
        {
            if (difference.Found == null)
            {
                if (!IsAtOrBelow(gone, difference.Path))
                {
                    if (!TryState(PhysicalPath(root, difference.Path), out DiskState? now) || now != null) continue;
                    gone.Add(difference.Path);
                }
            }
            else if (touched.Contains(difference.Path) || IsAtOrBelow(cameOrWent, difference.Path) || difference.Known == null && OwnTemporaryName.IsMatch(difference.Path))
            {
                if (!TryState(PhysicalPath(root, difference.Path), out DiskState? now) || now is not { } state
                    || difference.Known is { } known && IsSame(known, state)) continue;
                result.Add(difference with { Found = state });
                continue;
            }
            result.Add(difference);
        }
        return result;
    }

    private long LastAudit(string stewardID)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(event_id),0) FROM file_events WHERE steward_id=$steward";
        command.Parameters.AddWithValue("$steward", stewardID);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    /// <summary>Records what was found on disk as changes by an unknown hand. An entry whose record changed since it was
    /// compared is left alone: the record is the newer of the two. Under the Steward's gate.</summary>
    private StewardFileReconcileResult Apply(string stewardID, IReadOnlyCollection<Difference> differences)
    {
        // Nothing to write (the usual case) must not take the shared database's write lock.
        if (differences.Count == 0) return new StewardFileReconcileResult();
        int created = 0, modified = 0, deleted = 0;
        using (var connection = OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            foreach (var (path, state, known) in differences)
            {
                var old = LoadEntry(connection, stewardID, path, transaction);
                if (old?.FileID != known?.FileID || old != null && !IsSame(old, new DiskState(known!.Kind, known.Size, known.FileSystemModifiedUtc))) continue;
                if (state is not { } found)
                {
                    if (old == null) continue;
                    DeleteEntry(connection, transaction, stewardID, old.Path);
                    InsertAudit(connection, transaction, stewardID, StewardFileOperation.ReconcileDelete, old.Path, StewardFileActor.Unknown, null, old.Size, null);
                    deleted++;
                }
                else if (old == null)
                {
                    DateTime now = UtcNow();
                    UpsertEntry(connection, transaction, new StewardFileEntry
                    {
                        FileID = Guid.NewGuid().ToString("N"), StewardID = stewardID, Path = path, Kind = found.Kind,
                        Size = found.Size, MimeType = found.Kind == StewardFileKind.Directory ? "inode/directory" : GuessMimeType(path),
                        FileSystemModifiedUtc = found.Modified, CreatedUtc = found.Modified == default ? now : found.Modified,
                        ModifiedUtc = now, CreatedBy = StewardFileActor.Unknown, ModifiedBy = StewardFileActor.Unknown,
                        Origin = StewardFileOrigin.Filesystem,
                    });
                    InsertAudit(connection, transaction, stewardID, StewardFileOperation.ReconcileCreate, path, StewardFileActor.Unknown, null, found.Size, null);
                    created++;
                }
                else
                {
                    UpsertEntry(connection, transaction, new StewardFileEntry
                    {
                        FileID = old.FileID, StewardID = old.StewardID, Path = old.Path, Kind = found.Kind, Size = found.Size,
                        MimeType = found.Kind == StewardFileKind.Directory ? "inode/directory" : old.MimeType,
                        Sha256 = null, FileSystemModifiedUtc = found.Modified, CreatedUtc = old.CreatedUtc, ModifiedUtc = UtcNow(),
                        CreatedBy = old.CreatedBy, ModifiedBy = StewardFileActor.Unknown, Origin = old.Origin,
                        Description = old.Description, Important = old.Important,
                    });
                    InsertAudit(connection, transaction, stewardID, StewardFileOperation.ReconcileModify, old.Path, StewardFileActor.Unknown, null, found.Size, null);
                    modified++;
                }
            }
            transaction.Commit();
        }
        if (created + modified + deleted > 0) ManifestChanged(stewardID);
        return new StewardFileReconcileResult { Created = created, Modified = modified, Deleted = deleted };
    }

    /// <summary>
    /// Compares everything below a folder with the disk, starting after this call. Callers who arrive while a look is under
    /// way share the one after it: theirs may already have passed what they changed.
    /// </summary>
    internal Task<StewardFileReconcileResult> LookBelowAsync(string stewardID, string folder)
    {
        var key = (stewardID, folder.ToLowerInvariant());
        lock (walkLines)
        {
            if (!walkLines.TryGetValue(key, out var line)) walkLines[key] = line = new WalkLine();
            if (line.Next != null) return line.Next;
            if (line.Running == null)
                return line.Running = Task.Factory.StartNew(() => Walk(afterAnother: false), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return line.Next = line.Running.ContinueWith(_ => Walk(afterAnother: true), CancellationToken.None, TaskContinuationOptions.LongRunning, TaskScheduler.Default);

            StewardFileReconcileResult Walk(bool afterAnother)
            {
                if (afterAnother)
                    lock (walkLines) (line.Running, line.Next) = (line.Next, null);
                DateTime began = UtcNow();
                var watch = Stopwatch.StartNew();
                try
                {
                    var result = Look(stewardID, folder, recursive: true);
                    lookedThrough[key] = new LookedThrough(began, watch.Elapsed, Environment.TickCount64);
                    return result;
                }
                finally
                {
                    lock (walkLines)
                        if (line.Next == null) walkLines.Remove(key);
                }
            }
        }
    }

    /// <summary>Looks through everything below a folder and waits for it. False when that takes longer than the wait: it
    /// goes on by itself, and what it finds is in the next listing.</summary>
    private bool LookBelow(string stewardID, string folder, TimeSpan? wait)
    {
        TimeSpan longest = wait ?? options.LookWait;
        // On a volume that lately took longer than that, nobody waits in vain and the disk is left alone for a while.
        if (lookedThrough.TryGetValue((stewardID, folder.ToLowerInvariant()), out var last) && last.Took > longest
            && Environment.TickCount64 - last.EndedAt < 4 * last.Took.TotalMilliseconds) return false;
        var look = LookBelowAsync(stewardID, folder);
        if (Task.WaitAny([look], longest) < 0)
        {
            _ = look.ContinueWith(t => log($"Steward files could not be compared with the disk for {stewardID}: {t.Exception!.GetBaseException().Message}"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return false;
        }
        look.GetAwaiter().GetResult();
        return true;
    }

    /// <summary>When the last complete look at everything below a folder began, whether at that folder or one above it.</summary>
    private DateTime? LookedThroughSince(string stewardID, string folder)
    {
        DateTime? latest = null;
        for (string current = folder.ToLowerInvariant(); ; current = ParentOf(current))
        {
            if (lookedThrough.TryGetValue((stewardID, current), out var look) && (latest == null || look.Began > latest)) latest = look.Began;
            if (current.Length == 0) return latest;
        }
    }

    /// <summary>One page of a listing with its files asked themselves, as far as that is quick: the size of a file a program
    /// still has open is not in its folder yet.</summary>
    private List<StewardFileEntry> AsOnDisk(string stewardID, List<StewardFileEntry> page)
    {
        string root = StewardRoot(stewardID);
        var turn = FolderTurn(stewardID);
        long audited = LastAudit(stewardID);
        var watch = Stopwatch.StartNew();
        var differences = new List<Difference>();
        foreach (var entry in page.Where(e => e.Kind == StewardFileKind.File))
        {
            if (watch.Elapsed > options.PageWait) break;
            if (TryStateInTurn(turn, PhysicalPath(root, entry.Path), out DiskState? state) && (state == null || state is { Kind: StewardFileKind.File } now && !IsSame(entry, now)))
                differences.Add(new Difference(entry.Path, state, entry));
        }
        if (differences.Count == 0) return page;
        var gate = Gate("steward:" + stewardID);
        gate.Wait();
        try { Apply(stewardID, StillTrue(stewardID, root, differences, audited)); }
        finally { gate.Release(); }
        var changed = differences.Select(d => d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var connection = OpenConnection();
        return page.Select(entry => changed.Contains(entry.Path) ? LoadEntry(connection, stewardID, entry.Path) : entry).OfType<StewardFileEntry>().ToList();
    }

    /// <summary>The manifest mirrors the entries. It is written a while after they changed, once for all changes until
    /// then, and at once when somebody asks for it through the file tools: thousands of files make it several MB.</summary>
    private void ManifestChanged(string stewardID)
    {
        currentManifests.TryRemove(stewardID, out _);
        if (!dueManifests.TryAdd(stewardID, true)) return;
        _ = Task.Delay(options.ManifestDelay).ContinueWith(_ =>
        {
            if (dueManifests.TryRemove(stewardID, out bool _) && !currentManifests.ContainsKey(stewardID))
                WriteManifest(stewardID, onlyInAVolume: true);
        }, CancellationToken.None, TaskContinuationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Brings the manifest up to date when this is it, or the folder it is in. Below that folder are the agents' saved
    /// outputs as well, and reading one of those must not write several MB first.</summary>
    private void EnsureManifest(string stewardID, string asked)
    {
        if (!asked.Equals(".klive", StringComparison.OrdinalIgnoreCase) && !asked.Equals(".klive/manifest.json", StringComparison.OrdinalIgnoreCase)) return;
        if (!currentManifests.ContainsKey(stewardID) || !File.Exists(Path.Combine(StewardRoot(stewardID), ".klive", "manifest.json")))
            WriteManifest(stewardID);
    }

    private void WriteManifest(string stewardID, bool onlyInAVolume = false)
    {
        var gate = Gate("manifest:" + stewardID);
        gate.Wait();
        try
        {
            if (onlyInAVolume && !Directory.Exists(StewardRoot(stewardID))) return; // rolled back meanwhile
            string root = EnsureStewardRoot(stewardID);
            string managed = Path.Combine(root, ".klive");
            Directory.CreateDirectory(managed);
            string path = Path.Combine(managed, "manifest.json");
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            currentManifests[stewardID] = true; // before the entries are read: a change from here on takes it back
            var entries = LoadEntries(stewardID).OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToList();
            // Streamed: as one string, the manifest of a few thousand files is several MB on every write.
            var serializer = JsonSerializer.CreateDefault();
            serializer.Formatting = Formatting.Indented;
            try
            {
                using (var writer = new StreamWriter(temp))
                    serializer.Serialize(writer, new
                    {
                        generatedUtc = UtcNow(),
                        note = "Derived metadata. Use Steward file tools/API to make managed changes.",
                        entries,
                    });
                File.Move(temp, path, overwrite: true);
            }
            catch { TryDeleteFile(temp); throw; }
        }
        catch (Exception ex)
        {
            currentManifests.TryRemove(stewardID, out _);
            log($"Steward file manifest generation failed for {stewardID}: {ex.Message}");
        }
        finally { gate.Release(); }
    }

    private void InitializeSchema()
    {
        using var connection = OpenConnection();
        RenameLegacySchema(connection);
        using var command = connection.CreateCommand();
        command.CommandText = @"
CREATE TABLE IF NOT EXISTS file_entries (
    file_id TEXT PRIMARY KEY,
    steward_id TEXT NOT NULL,
    path TEXT NOT NULL COLLATE NOCASE,
    kind INTEGER NOT NULL,
    size INTEGER NOT NULL,
    mime_type TEXT NOT NULL,
    sha256 TEXT NULL,
    fs_modified_utc TEXT NOT NULL,
    created_utc TEXT NOT NULL,
    modified_utc TEXT NOT NULL,
    created_actor_type INTEGER NOT NULL,
    created_actor_id TEXT NOT NULL,
    created_actor_name TEXT NOT NULL,
    modified_actor_type INTEGER NOT NULL,
    modified_actor_id TEXT NOT NULL,
    modified_actor_name TEXT NOT NULL,
    origin INTEGER NOT NULL,
    description TEXT NULL,
    important INTEGER NOT NULL DEFAULT 0,
    UNIQUE(steward_id,path)
);
CREATE INDEX IF NOT EXISTS idx_steward_files_path ON file_entries(steward_id,path);
CREATE INDEX IF NOT EXISTS idx_steward_files_modified ON file_entries(steward_id,modified_utc DESC);
CREATE TABLE IF NOT EXISTS file_events (
    event_id INTEGER PRIMARY KEY AUTOINCREMENT,
    steward_id TEXT NOT NULL,
    operation INTEGER NOT NULL,
    path TEXT NOT NULL,
    previous_path TEXT NULL,
    timestamp_utc TEXT NOT NULL,
    actor_type INTEGER NOT NULL,
    actor_id TEXT NOT NULL,
    actor_name TEXT NOT NULL,
    batch_id TEXT NULL,
    size INTEGER NULL,
    detail TEXT NULL
);
CREATE INDEX IF NOT EXISTS idx_steward_file_events ON file_events(steward_id,event_id DESC);
CREATE TABLE IF NOT EXISTS upload_sessions (
    session_id TEXT PRIMARY KEY,
    steward_id TEXT NULL,
    purpose INTEGER NOT NULL,
    status INTEGER NOT NULL,
    actor_type INTEGER NOT NULL,
    actor_id TEXT NOT NULL,
    actor_name TEXT NOT NULL,
    created_utc TEXT NOT NULL,
    expires_utc TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS upload_items (
    upload_file_id TEXT PRIMARY KEY,
    session_id TEXT NOT NULL,
    path TEXT NOT NULL COLLATE NOCASE,
    expected_size INTEGER NOT NULL,
    received_size INTEGER NOT NULL,
    mime_type TEXT NOT NULL,
    sha256 TEXT NULL,
    UNIQUE(session_id,path)
);
CREATE INDEX IF NOT EXISTS idx_upload_items_session ON upload_items(session_id,path);
";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// A database created before Projects became Demiurge names the owner column project_id and its
    /// indexes idx_project_*. The column is renamed in place (SQLite rewrites the UNIQUE constraint
    /// with it) and the old indexes are dropped for the schema below to rebuild under today's names,
    /// all in one transaction, so a crash leaves either the old schema or the new one.
    /// </summary>
    internal static void RenameLegacySchema(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        foreach (string table in new[] { "file_entries", "file_events", "upload_sessions" })
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var info = connection.CreateCommand())
            {
                info.Transaction = transaction;
                info.CommandText = $"PRAGMA table_info({table})";
                using var reader = info.ExecuteReader();
                while (reader.Read()) columns.Add(reader.GetString(1));
            }
            if (!columns.Contains("project_id") || columns.Contains("steward_id")) continue;
            using var rename = connection.CreateCommand();
            rename.Transaction = transaction;
            rename.CommandText = $"ALTER TABLE {table} RENAME COLUMN project_id TO steward_id";
            rename.ExecuteNonQuery();
        }
        foreach (string index in new[] { "idx_project_files_path", "idx_project_files_modified", "idx_project_file_events" })
        {
            using var drop = connection.CreateCommand();
            drop.Transaction = transaction;
            drop.CommandText = $"DROP INDEX IF EXISTS {index}";
            drop.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private SqliteConnection OpenConnection()
    {
        // Private cache: a shared one reintroduces table-level locks between connections, so file
        // listings queued behind every write despite WAL.
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
        }.ToString());
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    /// <summary>The files marked important, newest first, without loading every other entry.</summary>
    public List<StewardFileEntry> ListImportantFiles(string stewardID, int limit = 100)
    {
        ValidateStewardID(stewardID);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = SelectEntrySql + " WHERE steward_id=$steward AND important=1 ORDER BY created_utc DESC";
        command.Parameters.AddWithValue("$steward", stewardID);
        using var reader = command.ExecuteReader();
        var entries = new List<StewardFileEntry>();
        while (entries.Count < limit && reader.Read())
            if (ReadEntry(reader) is { Kind: StewardFileKind.File } entry) entries.Add(entry);
        return entries;
    }

    private List<StewardFileEntry> LoadEntries(string stewardID) => LoadEntriesIn(stewardID, "", recursive: true);

    /// <summary>The entries of a folder, or of everything below it. The folder itself is not among them.</summary>
    private List<StewardFileEntry> LoadEntriesIn(string stewardID, string folder, bool recursive)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        // A range of the index on the path: '0' is the character after '/'.
        command.CommandText = SelectEntrySql + " WHERE steward_id=$steward"
            + (folder.Length == 0 ? "" : " AND path > $from AND path < $to")
            + (recursive ? "" : folder.Length == 0 ? " AND instr(path, '/') = 0" : " AND instr(substr(path, length($from) + 1), '/') = 0") + " ORDER BY path COLLATE NOCASE";
        command.Parameters.AddWithValue("$steward", stewardID);
        if (folder.Length > 0)
        {
            command.Parameters.AddWithValue("$from", folder + "/");
            command.Parameters.AddWithValue("$to", folder + "0");
        }
        using var reader = command.ExecuteReader();
        var entries = new List<StewardFileEntry>();
        while (reader.Read()) entries.Add(ReadEntry(reader));
        return entries;
    }

    private const string SelectEntrySql = @"SELECT file_id,steward_id,path,kind,size,mime_type,sha256,fs_modified_utc,
        created_utc,modified_utc,created_actor_type,created_actor_id,created_actor_name,
        modified_actor_type,modified_actor_id,modified_actor_name,origin,description,important FROM file_entries";

    private static StewardFileEntry? LoadEntry(SqliteConnection connection, string stewardID, string path, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SelectEntrySql + " WHERE steward_id=$steward AND path=$path COLLATE NOCASE";
        command.Parameters.AddWithValue("$steward", stewardID);
        command.Parameters.AddWithValue("$path", path);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadEntry(reader) : null;
    }

    private static List<StewardFileEntry> LoadEntriesByPrefix(SqliteConnection connection, string stewardID, string path, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SelectEntrySql + " WHERE steward_id=$steward AND (path=$path COLLATE NOCASE OR path LIKE $prefix ESCAPE '\\') ORDER BY length(path)";
        command.Parameters.AddWithValue("$steward", stewardID);
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$prefix", EscapeLike(path) + "/%");
        using var reader = command.ExecuteReader();
        var entries = new List<StewardFileEntry>();
        while (reader.Read()) entries.Add(ReadEntry(reader));
        return entries;
    }

    private static StewardFileEntry ReadEntry(SqliteDataReader reader) => new()
    {
        FileID = reader.GetString(0), StewardID = reader.GetString(1), Path = reader.GetString(2),
        Kind = (StewardFileKind)reader.GetInt32(3), Size = reader.GetInt64(4), MimeType = reader.GetString(5),
        Sha256 = NullableString(reader, 6), FileSystemModifiedUtc = ParseTime(reader.GetString(7)),
        CreatedUtc = ParseTime(reader.GetString(8)), ModifiedUtc = ParseTime(reader.GetString(9)),
        CreatedBy = ReadActor(reader, 10), ModifiedBy = ReadActor(reader, 13), Origin = (StewardFileOrigin)reader.GetInt32(16),
        Description = NullableString(reader, 17), Important = reader.GetInt32(18) != 0,
    };

    private static StewardFileUploadSession? LoadUploadSession(SqliteConnection connection, string sessionID)
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT session_id,steward_id,purpose,status,actor_type,actor_id,actor_name,created_utc,expires_utc
                                FROM upload_sessions WHERE session_id=$id";
        command.Parameters.AddWithValue("$id", sessionID);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new StewardFileUploadSession
        {
            SessionID = reader.GetString(0), StewardID = NullableString(reader, 1), Purpose = (StewardUploadPurpose)reader.GetInt32(2),
            Status = (StewardUploadStatus)reader.GetInt32(3), Actor = ReadActor(reader, 4), CreatedUtc = ParseTime(reader.GetString(7)),
            ExpiresUtc = ParseTime(reader.GetString(8)),
        };
    }

    private StewardFileUploadSession RequireOpenOwnedSession(SqliteConnection connection, string sessionID, StewardFileActor actor)
    {
        var session = LoadUploadSession(connection, sessionID) ?? throw new StewardFileException("Unknown upload session.");
        RequireSameActor(session.Actor, actor);
        if (session.ExpiresUtc <= UtcNow()) throw new StewardFileException("Upload session expired.");
        if (session.Status != StewardUploadStatus.Open) throw new StewardFileException($"Upload session is {session.Status}.");
        return session;
    }

    private static StewardFileUploadItem ReadUploadItem(SqliteDataReader reader) => new()
    {
        UploadFileID = reader.GetString(0), SessionID = reader.GetString(1), Path = reader.GetString(2),
        ExpectedSize = reader.GetInt64(3), ReceivedSize = reader.GetInt64(4), MimeType = reader.GetString(5),
        Sha256 = NullableString(reader, 6),
    };

    private void UpsertEntry(SqliteConnection connection, SqliteTransaction transaction, StewardFileEntry entry)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"INSERT INTO file_entries
            (file_id,steward_id,path,kind,size,mime_type,sha256,fs_modified_utc,created_utc,modified_utc,
             created_actor_type,created_actor_id,created_actor_name,modified_actor_type,modified_actor_id,modified_actor_name,
             origin,description,important)
            VALUES($file,$steward,$path,$kind,$size,$mime,$sha,$fsModified,$created,$modified,
                   $createdType,$createdId,$createdName,$modifiedType,$modifiedId,$modifiedName,$origin,$description,$important)
            ON CONFLICT(steward_id,path) DO UPDATE SET
                file_id=excluded.file_id,kind=excluded.kind,size=excluded.size,mime_type=excluded.mime_type,sha256=excluded.sha256,
                fs_modified_utc=excluded.fs_modified_utc,created_utc=excluded.created_utc,modified_utc=excluded.modified_utc,
                created_actor_type=excluded.created_actor_type,created_actor_id=excluded.created_actor_id,created_actor_name=excluded.created_actor_name,
                modified_actor_type=excluded.modified_actor_type,modified_actor_id=excluded.modified_actor_id,modified_actor_name=excluded.modified_actor_name,
                origin=excluded.origin,description=excluded.description,important=excluded.important";
        command.Parameters.AddWithValue("$file", entry.FileID);
        command.Parameters.AddWithValue("$steward", entry.StewardID);
        command.Parameters.AddWithValue("$path", entry.Path);
        command.Parameters.AddWithValue("$kind", (int)entry.Kind);
        command.Parameters.AddWithValue("$size", entry.Size);
        command.Parameters.AddWithValue("$mime", entry.MimeType);
        command.Parameters.AddWithValue("$sha", (object?)entry.Sha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$fsModified", Iso(entry.FileSystemModifiedUtc));
        command.Parameters.AddWithValue("$created", Iso(entry.CreatedUtc));
        command.Parameters.AddWithValue("$modified", Iso(entry.ModifiedUtc));
        command.Parameters.AddWithValue("$createdType", (int)entry.CreatedBy.Type);
        command.Parameters.AddWithValue("$createdId", entry.CreatedBy.ID);
        command.Parameters.AddWithValue("$createdName", entry.CreatedBy.DisplayName);
        command.Parameters.AddWithValue("$modifiedType", (int)entry.ModifiedBy.Type);
        command.Parameters.AddWithValue("$modifiedId", entry.ModifiedBy.ID);
        command.Parameters.AddWithValue("$modifiedName", entry.ModifiedBy.DisplayName);
        command.Parameters.AddWithValue("$origin", (int)entry.Origin);
        command.Parameters.AddWithValue("$description", (object?)entry.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("$important", entry.Important ? 1 : 0);
        command.ExecuteNonQuery();
    }

    private void DeleteEntry(SqliteConnection connection, SqliteTransaction transaction, string stewardID, string path)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM file_entries WHERE steward_id=$steward AND path=$path COLLATE NOCASE";
        command.Parameters.AddWithValue("$steward", stewardID);
        command.Parameters.AddWithValue("$path", path);
        command.ExecuteNonQuery();
    }

    private void InsertAudit(SqliteConnection connection, SqliteTransaction transaction, string stewardID,
        StewardFileOperation operation, string path, StewardFileActor actor, string? batchID, long? size, string? detail)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"INSERT INTO file_events
            (steward_id,operation,path,previous_path,timestamp_utc,actor_type,actor_id,actor_name,batch_id,size,detail)
            VALUES($steward,$operation,$path,$previous,$timestamp,$actorType,$actorId,$actorName,$batch,$size,$detail)";
        command.Parameters.AddWithValue("$steward", stewardID);
        command.Parameters.AddWithValue("$operation", (int)operation);
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$previous", operation is StewardFileOperation.Move or StewardFileOperation.Copy ? (object?)detail ?? DBNull.Value : DBNull.Value);
        command.Parameters.AddWithValue("$timestamp", Iso(UtcNow()));
        AddActor(command, "actor", actor);
        command.Parameters.AddWithValue("$batch", (object?)batchID ?? DBNull.Value);
        command.Parameters.AddWithValue("$size", (object?)size ?? DBNull.Value);
        command.Parameters.AddWithValue("$detail", operation is StewardFileOperation.Move or StewardFileOperation.Copy ? DBNull.Value : (object?)detail ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static StewardFileEntry EntryForFile(string stewardID, string path, string physical, string mimeType, string hash,
        StewardFileActor actor, StewardFileOrigin origin, StewardFileEntry? prior, DateTime? timestamp = null)
    {
        DateTime now = timestamp ?? DateTime.UtcNow;
        var info = new FileInfo(physical);
        return new StewardFileEntry
        {
            FileID = prior?.FileID ?? Guid.NewGuid().ToString("N"), StewardID = stewardID, Path = path, Kind = StewardFileKind.File,
            Size = info.Length, MimeType = mimeType, Sha256 = hash, FileSystemModifiedUtc = info.LastWriteTimeUtc,
            CreatedUtc = prior?.CreatedUtc ?? now, ModifiedUtc = now, CreatedBy = prior?.CreatedBy ?? actor, ModifiedBy = actor,
            Origin = prior?.Origin ?? origin, Description = prior?.Description, Important = prior?.Important ?? false,
        };
    }

    private static StewardFileEntry CloneEntry(StewardFileEntry source,
        string? path = null, StewardFileKind? kind = null, long? size = null, string? mimeType = null,
        string? sha256 = null, DateTime? fileSystemModifiedUtc = null, DateTime? createdUtc = null, DateTime? modifiedUtc = null,
        StewardFileActor? createdBy = null, StewardFileActor? modifiedBy = null, StewardFileOrigin? origin = null,
        string? description = null, bool? important = null) => new()
    {
        FileID = source.FileID, StewardID = source.StewardID, Path = path ?? source.Path, Kind = kind ?? source.Kind,
        Size = size ?? source.Size, MimeType = mimeType ?? source.MimeType, Sha256 = sha256 ?? source.Sha256,
        FileSystemModifiedUtc = fileSystemModifiedUtc ?? source.FileSystemModifiedUtc,
        CreatedUtc = createdUtc ?? source.CreatedUtc, ModifiedUtc = modifiedUtc ?? source.ModifiedUtc,
        CreatedBy = createdBy ?? source.CreatedBy, ModifiedBy = modifiedBy ?? source.ModifiedBy,
        Origin = origin ?? source.Origin, Description = description ?? source.Description, Important = important ?? source.Important,
    };

    /// <summary>Host path of an already normalized path. The "steward/" alias is not applied again:
    /// here "steward/x" always means the real folder.</summary>
    private string ResolvePhysicalPath(string stewardID, string path, bool allowMissingLeaf = false, bool allowManagedMetadata = false)
    {
        ValidateStewardID(stewardID);
        string normalized = NormalizeRelativePath(path, allowRoot: false, allowManagedMetadata, stewardAlias: false);
        string root = EnsureStewardRoot(stewardID);
        string physical = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        string relative = Path.GetRelativePath(root, physical);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new StewardFileException("Path escapes the Steward volume.");
        string check = allowMissingLeaf ? Path.GetDirectoryName(physical)! : physical;
        EnsureNoReparsePoints(root, check);
        return physical;
    }

    /// <summary>Entries under the managed .klive path <paramref name="path"/> (its children, or its
    /// whole subtree when recursive, plus the path itself when asked). Only that part of .klive is
    /// walked: the rest holds every agent's runtimes and browser profiles.</summary>
    private List<StewardFileEntry> LoadManagedMetadataEntries(string stewardID, string path, bool recursive,
        bool includeSelf = false)
    {
        string root = EnsureStewardRoot(stewardID);
        string start = Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
        if (!Directory.Exists(start) && !File.Exists(start)) return new();
        EnsureNoReparsePoints(root, start);
        var results = new List<StewardFileEntry>();
        IEnumerable<string> paths = includeSelf ? new[] { start } : Array.Empty<string>();
        if (Directory.Exists(start))
            paths = paths.Concat(Directory.EnumerateFileSystemEntries(start, "*", new EnumerationOptions
            {
                RecurseSubdirectories = recursive,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }));
        foreach (string physical in paths)
        {
            string relative = Path.GetRelativePath(root, physical).Replace('\\', '/');
            // What was deleted, and what agents make and delete in here all the time, is not there any more.
            if (relative.StartsWith(".klive/trash", StringComparison.OrdinalIgnoreCase) || !TryState(physical, out DiskState? found) || found is not { } state) continue;
            bool directory = state.Kind == StewardFileKind.Directory;
            DateTime modified = state.Modified;
            results.Add(new StewardFileEntry
            {
                FileID = "managed:" + relative.ToLowerInvariant(),
                StewardID = stewardID,
                Path = relative,
                Kind = directory ? StewardFileKind.Directory : StewardFileKind.File,
                Size = state.Size,
                MimeType = directory ? "inode/directory" : "application/json",
                FileSystemModifiedUtc = modified,
                CreatedUtc = modified,
                ModifiedUtc = modified,
                CreatedBy = StewardFileActor.System,
                ModifiedBy = StewardFileActor.System,
                Origin = StewardFileOrigin.System,
                Description = "Read-only derived Steward metadata.",
            });
        }
        return results;
    }

    private static string NormalizeUnixText(string path, string content)
    {
        string fileName = Path.GetFileName(path);
        string extension = Path.GetExtension(path);
        bool unixExecutedText = UnixTextExtensions.Contains(extension)
            || fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase);
        return unixExecutedText ? content.Replace("\r\n", "\n").Replace('\r', '\n') : content;
    }

    private static void EnsureNoReparsePoints(string root, string candidate)
    {
        string current = Path.GetFullPath(root);
        string target = Path.GetFullPath(candidate);
        string relative = Path.GetRelativePath(current, target);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new StewardFileException("Path escapes the Steward volume.");
        if (File.Exists(current) || Directory.Exists(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new StewardFileException("Steward volume cannot be a symlink or junction.");
        foreach (string segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!File.Exists(current) && !Directory.Exists(current)) break;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new StewardFileException("Symlink and junction paths are not allowed in managed steward-file operations.");
        }
    }

    private string EnsureStewardRoot(string stewardID)
    {
        string root = StewardRoot(stewardID);
        Directory.CreateDirectory(root);
        return root;
    }

    private string StewardRoot(string stewardID)
    {
        ValidateStewardID(stewardID);
        string root = Path.GetFullPath(Path.Combine(volumesRoot, stewardID));
        if (!string.Equals(Path.GetDirectoryName(root), volumesRoot, StringComparison.OrdinalIgnoreCase))
            throw new StewardFileException("Invalid Steward ID.");
        return root;
    }

    private string SessionDirectory(string sessionID)
    {
        if (!Regex.IsMatch(sessionID ?? "", "^[a-fA-F0-9]{32}$")) throw new StewardFileException("Invalid upload session ID.");
        string directory = Path.GetFullPath(Path.Combine(stagingRoot, sessionID!));
        if (!string.Equals(Path.GetDirectoryName(directory), stagingRoot, StringComparison.OrdinalIgnoreCase))
            throw new StewardFileException("Invalid upload session path.");
        return directory;
    }

    private string StagingFilePath(string sessionID, string uploadFileID)
    {
        if (!Regex.IsMatch(uploadFileID ?? "", "^[a-fA-F0-9]{32}$")) throw new StewardFileException("Invalid upload file ID.");
        return Path.Combine(SessionDirectory(sessionID), uploadFileID + ".part");
    }

    private string FindKeepBothPath(string stewardID, string requested, HashSet<string> claimed)
    {
        string directory = Path.GetDirectoryName(requested.Replace('/', Path.DirectorySeparatorChar))?.Replace('\\', '/') ?? "";
        string fileName = Path.GetFileNameWithoutExtension(requested);
        string extension = Path.GetExtension(requested);
        for (int n = 2; n < 100_000; n++)
        {
            string candidateName = $"{fileName} ({n}){extension}";
            string candidate = directory.Length == 0 ? candidateName : directory + "/" + candidateName;
            string physical = ResolvePhysicalPath(stewardID, candidate, allowMissingLeaf: true);
            if (!File.Exists(physical) && !Directory.Exists(physical) && !claimed.Contains(candidate)) return candidate;
        }
        throw new StewardFileException("Could not choose an unused keep-both filename.");
    }

    private static StewardFileConflictPolicy PolicyFor(StewardFileCommitOptions options, string uploadPath, string destinationPath)
    {
        if (options.PathPolicies != null)
            foreach (var pair in options.PathPolicies)
                if (string.Equals(pair.Key, uploadPath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(pair.Key, destinationPath, StringComparison.OrdinalIgnoreCase)) return pair.Value;
        return options.ConflictPolicy;
    }

    private void EnsureFreeDiskSpace(long incomingBytes)
    {
        try
        {
            string root = Path.GetPathRoot(volumesRoot) ?? volumesRoot;
            long available = new DriveInfo(root).AvailableFreeSpace;
            if (available - Math.Max(0, incomingBytes) < options.MinimumFreeDiskBytes)
                throw new StewardFileException($"Upload would breach the configured free-disk reserve of {options.MinimumFreeDiskBytes} bytes.");
        }
        catch (StewardFileException) { throw; }
        catch (Exception ex)
        {
            throw new StewardFileException("Could not verify free disk space for the Steward volume.", ex);
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        var sourceInfo = new DirectoryInfo(source);
        if ((sourceInfo.Attributes & FileAttributes.ReparsePoint) != 0) throw new StewardFileException("Cannot copy a symlink or junction.");
        Directory.CreateDirectory(destination);
        foreach (var file in sourceInfo.EnumerateFiles())
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new StewardFileException("Cannot copy a symlink or junction.");
            try { file.CopyTo(Path.Combine(destination, file.Name)); }
            catch (FileNotFoundException) when (!File.Exists(file.FullName)) { } // a program at work in the folder took it away
        }
        foreach (var directory in sourceInfo.EnumerateDirectories())
        {
            string to = Path.Combine(destination, directory.Name);
            try { CopyDirectory(directory.FullName, to); }
            catch (DirectoryNotFoundException) when (!Directory.Exists(directory.FullName)) { TryDeleteDirectory(to); }
        }
    }

    private static long CalculateDirectorySize(string source)
    {
        var sourceInfo = new DirectoryInfo(source);
        if ((sourceInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new StewardFileException("Cannot copy a symlink or junction.");
        long total = 0;
        foreach (var file in sourceInfo.EnumerateFiles())
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new StewardFileException("Cannot copy a symlink or junction.");
            total = checked(total + file.Length);
        }
        foreach (var directory in sourceInfo.EnumerateDirectories())
            total = checked(total + CalculateDirectorySize(directory.FullName));
        return total;
    }

    /// <summary>Length of <paramref name="bytes"/>[0..length) without a trailing UTF-8 sequence
    /// that the cut left incomplete. Anything else, valid or not, is left for the decoder.</summary>
    internal static int CompleteUtf8Length(byte[] bytes, int length)
    {
        int lead = length - 1;
        while (lead >= 0 && length - lead <= 4 && (bytes[lead] & 0xC0) == 0x80) lead--;
        if (lead < 0 || length - lead > 4) return length;
        byte b = bytes[lead];
        int needed = b >= 0xF0 && b <= 0xF7 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 1;
        if (b >= 0xF8) return length;
        return length - lead < needed ? lead : length;
    }

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool GlobMatches(string pattern, string value)
    {
        string glob = pattern.Trim().Replace('\\', '/');
        var builder = new StringBuilder("^");
        for (int i = 0; i < glob.Length; i++)
        {
            if (glob[i] == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                i++;
                if (i + 1 < glob.Length && glob[i + 1] == '/')
                {
                    i++;
                    builder.Append("(?:.*/)?"); // **/ also matches the current directory
                }
                else builder.Append(".*");
            }
            else if (glob[i] == '*') builder.Append("[^/]*");
            else if (glob[i] == '?') builder.Append("[^/]");
            else builder.Append(Regex.Escape(glob[i].ToString()));
        }
        builder.Append('$');
        string regex = builder.ToString();
        return Regex.IsMatch(value.Replace('\\', '/'), regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));
    }

    private static string GuessMimeType(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".txt" or ".md" or ".csv" or ".log" => "text/plain",
            ".json" => "application/json", ".html" or ".htm" => "text/html", ".css" => "text/css",
            ".js" => "text/javascript", ".xml" => "application/xml", ".pdf" => "application/pdf",
            ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif",
            ".svg" => "image/svg+xml", ".webp" => "image/webp", ".zip" => "application/zip",
            ".mp4" => "video/mp4", ".mp3" => "audio/mpeg", ".wav" => "audio/wav",
            _ => "application/octet-stream",
        };
    }

    private static string NormalizeMimeType(string? mimeType)
    {
        string value = string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType.Trim();
        if (value.Length > 200 || value.Any(c => c is '\r' or '\n' or '\0')) return "application/octet-stream";
        return value;
    }

    private static string? NormalizeDescription(string description)
    {
        string value = Regex.Replace(description.Trim(), @"\s+", " ");
        if (value.Length == 0) return null;
        return value.Length <= 1000 ? value : value[..1000];
    }

    private static void RequireSameActor(StewardFileActor owner, StewardFileActor actor)
    {
        if (owner.Type != actor.Type || !string.Equals(owner.ID, actor.ID, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Upload session belongs to another user.");
    }

    private static void ValidateStewardID(string stewardID)
    {
        if (string.IsNullOrWhiteSpace(stewardID) || stewardID.Length > 100 ||
            stewardID.IndexOfAny(['/', '\\', ':', '\0']) >= 0 || stewardID is "." or "..")
            throw new StewardFileException("Invalid Steward ID.");
    }

    private static void AddActor(SqliteCommand command, string prefix, StewardFileActor actor)
    {
        command.Parameters.AddWithValue("$" + prefix + "Type", (int)actor.Type);
        command.Parameters.AddWithValue("$" + prefix + "Id", actor.ID ?? "");
        command.Parameters.AddWithValue("$" + prefix + "Name", actor.DisplayName ?? "");
    }

    private static StewardFileActor ReadActor(SqliteDataReader reader, int start) =>
        new((StewardFileActorType)reader.GetInt32(start), reader.GetString(start + 1), reader.GetString(start + 2));

    private static string? NullableString(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    private static string Iso(DateTime value) => value.ToUniversalTime().ToString("O");
    private static DateTime ParseTime(string value) => DateTime.Parse(value, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
    private DateTime UtcNow() => options.TimeProvider.GetUtcNow().UtcDateTime;
    private SemaphoreSlim Gate(string key) => operationGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
    private static int AcquireAllUploadSlots(UploadConcurrency concurrency)
    {
        int held = 0;
        try
        {
            while (held < UploadConcurrency.ParallelFiles) { concurrency.Slots.Wait(); held++; }
            return held;
        }
        catch
        {
            if (held > 0) concurrency.Slots.Release(held);
            throw;
        }
    }
    private static void ReleaseUploadSlots(UploadConcurrency concurrency, int held)
    {
        if (held > 0) concurrency.Slots.Release(held);
    }
    private static string EscapeLike(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
    private static StewardFileOrigin OriginFor(StewardFileActor actor) => actor.Type switch
    {
        StewardFileActorType.Commander or StewardFileActorType.Agent => StewardFileOrigin.AgentTool,
        StewardFileActorType.User => StewardFileOrigin.UserUpload,
        StewardFileActorType.System => StewardFileOrigin.System,
        _ => StewardFileOrigin.Filesystem,
    };
    private static DateTime FileSystemTime(string physicalRoot, StewardFileKind kind) => kind == StewardFileKind.Directory
        ? Directory.GetLastWriteTimeUtc(physicalRoot) : File.GetLastWriteTimeUtc(physicalRoot);
    private static void TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            // Windows deletes no file that is read-only.
            try { File.Delete(path); }
            catch (UnauthorizedAccessException) { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); }
        }
        catch { }
    }
    private static void TryDeleteDirectory(string path)
    {
        for (int attempt = 1; ; attempt++)
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                return;
            }
            catch (Exception ex) when (attempt == 1 && ex is UnauthorizedAccessException or IOException)
            {
                // Windows deletes nothing that is read-only, as git makes its own files. Of a folder it says that the disk failed.
                try
                {
                    var everything = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                    foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*", everything).Prepend(new DirectoryInfo(path)))
                        if ((entry.Attributes & FileAttributes.ReadOnly) != 0) entry.Attributes &= ~FileAttributes.ReadOnly;
                }
                catch { }
            }
            catch { return; }
    }
}
