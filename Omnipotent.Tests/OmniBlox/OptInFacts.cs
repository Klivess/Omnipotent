namespace Omnipotent.Tests.OmniBlox
{
    /// <summary>
    /// What the OmniBlox tests that need something outside the repository look for. Each answers null when it is there,
    /// else why the test is skipped, so a run says what it did not cover.
    /// </summary>
    internal static class OptIn
    {
        private static string? Env(string name) => Environment.GetEnvironmentVariable(name);

        public static string? Live() => Env("OMNIBLOX_LIVE") == "1" ? null : "Live Roblox test; set OMNIBLOX_LIVE=1 (needs internet).";

        public static string? Lune() => File.Exists(Env("OMNIBLOX_LUNE")) ? null : "Needs Lune; set OMNIBLOX_LUNE to its executable.";

        public static string? LuauLsp() => File.Exists(Env("OMNIBLOX_LUAU_LSP")) && File.Exists(Env("OMNIBLOX_LUAU_DEFS"))
            ? null : "Needs luau-lsp; set OMNIBLOX_LUAU_LSP to its executable and OMNIBLOX_LUAU_DEFS to Roblox's type definitions.";

        public static string? LiveExport(string file) => Env("OMNIBLOX_LIVE_DIR") is { Length: > 0 } dir && Directory.Exists(dir) && (file.Length == 0 || File.Exists(Path.Combine(dir, file)))
            ? null : $"Needs an export of the live studio{(file.Length == 0 ? "" : " with " + file)}; set OMNIBLOX_LIVE_DIR to it.";

        public static string? InstalledRoblox(string file) => (file.Length == 0 ? RbxFormatTests.InstalledRobloxFiles().Count > 0 : RbxFormatTests.FindInstalled(file) != null)
            ? null : $"Needs a local Roblox install{(file.Length == 0 ? "" : " with " + file)}.";
    }

    /// <summary>Runs only with OMNIBLOX_LIVE=1.</summary>
    public sealed class RobloxLiveFactAttribute : FactAttribute
    {
        public RobloxLiveFactAttribute() => Skip = OptIn.Live();
    }

    /// <summary>Runs only with OMNIBLOX_LUNE naming lune's executable.</summary>
    public sealed class LuneFactAttribute : FactAttribute
    {
        public LuneFactAttribute() => Skip = OptIn.Lune();
    }

    /// <summary>Runs only with OMNIBLOX_LUNE naming lune's executable.</summary>
    public sealed class LuneTheoryAttribute : TheoryAttribute
    {
        public LuneTheoryAttribute() => Skip = OptIn.Lune();
    }

    /// <summary>Runs only with OMNIBLOX_LUAU_LSP and OMNIBLOX_LUAU_DEFS set.</summary>
    public sealed class LuauLspFactAttribute : FactAttribute
    {
        public LuauLspFactAttribute() => Skip = OptIn.LuauLsp();
    }

    /// <summary>Runs only with OMNIBLOX_LUAU_LSP and OMNIBLOX_LUAU_DEFS set.</summary>
    public sealed class LuauLspTheoryAttribute : TheoryAttribute
    {
        public LuauLspTheoryAttribute() => Skip = OptIn.LuauLsp();
    }

    /// <summary>Runs only with OMNIBLOX_LIVE_DIR naming an export of the live studio (that holds the file, when one is given).</summary>
    public sealed class LiveExportFactAttribute : FactAttribute
    {
        public LiveExportFactAttribute(string file = "") => Skip = OptIn.LiveExport(file);
    }

    /// <summary>Runs only where Roblox is installed (with the file, when one is given).</summary>
    public sealed class InstalledRobloxFactAttribute : FactAttribute
    {
        public InstalledRobloxFactAttribute(string file = "") => Skip = OptIn.InstalledRoblox(file);
    }
}
