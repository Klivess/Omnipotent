namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// Host-level container plumbing. Per-Steward behavior (whether a Steward uses containers,
    /// which image) lives in StewardSettings — NOT here and NOT in OmniSettings. The only thing
    /// here is the single Docker daemon endpoint (there is exactly one daemon on the host), which
    /// is host infrastructure, resolved from an env var with a sensible default.
    /// </summary>
    public static class StewardContainerConfig
    {
        public const string DockerUriDefault = "npipe://./pipe/docker_engine";
        public const int DefaultStreamFps = 6;

        // Desktop framebuffer geometry. Full-HD by default so agents (and Klives' live view) see
        // far more of a real desktop than the former 1280x800. Host-overridable without a rebuild.
        public const int DefaultDesktopWidth = 1920;
        public const int DefaultDesktopHeight = 1080;

        /// <summary>The Docker daemon endpoint, overridable via the DEMIURGE_DOCKER_URI env var (or its pre-rename PROJECTS_DOCKER_URI).</summary>
        public static string ResolveDockerUri()
        {
            string? fromEnv = DemiurgeLegacyNames.Environment("DOCKER_URI");
            return string.IsNullOrWhiteSpace(fromEnv) ? DockerUriDefault : fromEnv;
        }

        /// <summary>Desktop width in pixels, overridable via DEMIURGE_DESKTOP_WIDTH (clamped 640–3840).</summary>
        public static int ResolveDesktopWidth() => ResolveDimension("DESKTOP_WIDTH", DefaultDesktopWidth, 640, 3840);

        /// <summary>Desktop height in pixels, overridable via DEMIURGE_DESKTOP_HEIGHT (clamped 480–2160).</summary>
        public static int ResolveDesktopHeight() => ResolveDimension("DESKTOP_HEIGHT", DefaultDesktopHeight, 480, 2160);

        /// <summary>DEMIURGE_<paramref name="suffix"/>, else the PROJECTS_ name it had before the rename,
        /// clamped to this axis's bounds; unset or unparsable falls back to the default.</summary>
        private static int ResolveDimension(string suffix, int fallback, int min, int max)
        {
            string? fromEnv = DemiurgeLegacyNames.Environment(suffix);
            return ClampDimension(fromEnv, fallback, min, max);
        }

        internal static int ClampDimension(string? value, int fallback, int min, int max) =>
            int.TryParse(value, out int px) ? Math.Clamp(px, min, max) : fallback;
    }
}
