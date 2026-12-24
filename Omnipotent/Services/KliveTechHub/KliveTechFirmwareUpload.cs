using Newtonsoft.Json;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.KliveTechHub
{
    public sealed partial class KliveTechHub
    {
        internal const long MaximumFirmwareUploadBytes = 16L * 1024 * 1024;
        /// <summary>Base64 and JSON make the request larger than the files it carries.</summary>
        internal const long MaximumFirmwareUploadRequestBytes = 24L * 1024 * 1024;
        private const int MaximumUploadPathLength = 160;

        private readonly object firmwareUploadLock = new();

        internal sealed class FirmwareUpload
        {
            public string project { get; set; } = string.Empty;
            /// <summary>Whether a project with this name may be replaced.</summary>
            public bool replace { get; set; }
            public List<FirmwareUploadFile> files { get; set; } = new();
        }

        internal sealed class FirmwareUploadFile
        {
            /// <summary>Path inside the project folder, with forward slashes.</summary>
            public string path { get; set; } = string.Empty;
            /// <summary>The file's bytes in base64.</summary>
            public string data { get; set; } = string.Empty;
        }

        /// <summary>The upload was refused because of what is on the server now, not because of its contents.</summary>
        internal sealed class FirmwareUploadConflictException(string message, bool exists) : Exception(message)
        {
            /// <summary>True when sending it again with replace set would be accepted.</summary>
            public bool Exists { get; } = exists;
        }

        internal static FirmwareUpload ReadFirmwareUpload(Stream body)
        {
            using StreamReader text = new(body);
            using JsonTextReader json = new(text);
            return new JsonSerializer().Deserialize<FirmwareUpload>(json)
                ?? throw new InvalidDataException("The upload is empty.");
        }

        /// <summary>Puts an uploaded sketch folder in the inbox. The old folder stays until the new one is complete.</summary>
        internal FirmwareProject SaveFirmwareUpload(FirmwareUpload upload)
        {
            EnsureFirmwareManagerStarted();
            string uploads = Path.GetFullPath(Path.Combine(
                OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveTechHubDirectory), "FirmwareUploads"));
            lock (firmwareUploadLock)
            {
                StoreFirmwareUpload(
                    upload,
                    firmwareInboxDirectory,
                    uploads,
                    project => firmwareJobs.Values.Any(job => !IsTerminalFirmwareState(job.state) &&
                        string.Equals(job.project, project, StringComparison.OrdinalIgnoreCase)));
            }
            string name = upload.project.Trim();
            return GetFirmwareProjects().First(
                project => string.Equals(project.name, name, StringComparison.OrdinalIgnoreCase));
        }

        internal static void StoreFirmwareUpload(
            FirmwareUpload upload,
            string inbox,
            string uploads,
            Func<string, bool> isBuilding)
        {
            ValidateProjectName(upload.project);
            string name = upload.project.Trim();
            // The same rules as a path segment: Windows would silently change "name." and open "NUL".
            ValidateUploadPath(name);
            if (upload.files == null || upload.files.Count == 0)
            {
                throw new InvalidDataException("The upload has no files.");
            }
            if (upload.files.Count > MaximumProjectEntries)
            {
                throw new InvalidDataException($"Firmware projects are limited to {MaximumProjectEntries} files.");
            }

            string destination = Path.GetFullPath(Path.Combine(inbox, name));
            EnsurePathIsWithinDirectory(destination, inbox);
            CheckUploadConflict(upload, destination, name, isBuilding);

            string work = Path.Combine(uploads, Guid.NewGuid().ToString("N"));
            string staged = Path.Combine(work, name);
            string replaced = Path.Combine(work, "replaced");
            try
            {
                Directory.CreateDirectory(staged);
                HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
                long total = 0;
                foreach (FirmwareUploadFile file in upload.files)
                {
                    string relative = file?.path ?? string.Empty;
                    ValidateUploadPath(relative);
                    if (!seen.Add(relative))
                    {
                        throw new InvalidDataException($"The upload contains '{relative}' twice.");
                    }
                    byte[] content;
                    try
                    {
                        content = Convert.FromBase64String(file!.data ?? string.Empty);
                    }
                    catch (FormatException)
                    {
                        throw new InvalidDataException($"'{relative}' did not arrive intact.");
                    }
                    total += content.LongLength;
                    if (total > MaximumFirmwareUploadBytes)
                    {
                        throw new InvalidDataException(
                            $"Uploaded sketches are limited to {MaximumFirmwareUploadBytes / (1024 * 1024)} MB.");
                    }
                    string target = Path.GetFullPath(Path.Combine(staged, relative));
                    EnsurePathIsWithinDirectory(target, staged);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.WriteAllBytes(target, content);
                }
                ValidateFirmwareProjectDirectory(staged);

                // A build may have started while the files were being written.
                CheckUploadConflict(upload, destination, name, isBuilding);
                Directory.CreateDirectory(inbox);
                bool replacing = Directory.Exists(destination);
                if (replacing)
                {
                    Directory.Move(destination, replaced);
                }
                try
                {
                    Directory.Move(staged, destination);
                }
                catch when (replacing)
                {
                    Directory.Move(replaced, destination);
                    throw;
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(work))
                    {
                        Directory.Delete(work, recursive: true);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Left behind outside the inbox, where nothing reads it.
                }
            }
        }

        private static void CheckUploadConflict(
            FirmwareUpload upload,
            string destination,
            string name,
            Func<string, bool> isBuilding)
        {
            if (isBuilding(name))
            {
                throw new FirmwareUploadConflictException(
                    $"'{name}' is being built right now. Upload it again when that finishes.", exists: false);
            }
            if (Directory.Exists(destination) && !upload.replace)
            {
                throw new FirmwareUploadConflictException(
                    $"'{name}' is already in the inbox.", exists: true);
            }
        }

        /// <summary>Accepts only plain relative paths that mean the same thing to every Windows API.</summary>
        internal static void ValidateUploadPath(string path)
        {
            bool valid = path.Length is > 0 and <= MaximumUploadPathLength &&
                path.Split('/').All(segment =>
                    segment.Length > 0 &&
                    segment is not "." and not ".." &&
                    segment.IndexOfAny(UploadForbiddenCharacters) < 0 &&
                    !segment.Any(char.IsControl) &&
                    !segment.EndsWith('.') && !segment.EndsWith(' ') && !segment.StartsWith(' ') &&
                    !IsReservedDeviceName(segment));
            if (!valid)
            {
                string shown = path.Length > 80 ? path[..80] + "…" : path;
                throw new InvalidDataException($"'{shown}' is not a usable file path.");
            }
        }

        private static readonly char[] UploadForbiddenCharacters = { '\\', ':', '*', '?', '"', '<', '>', '|' };

        private static bool IsReservedDeviceName(string segment)
        {
            string stem = segment.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
            return stem is "CON" or "PRN" or "AUX" or "NUL" ||
                (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                    (char.IsDigit(stem[3]) || stem[3] is '¹' or '²' or '³'));
        }
    }
}
