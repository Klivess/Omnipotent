namespace Omnipotent.Profiles.Permissions
{
    [PermissionSet]
    public static class StratumPerms
    {
        private static readonly PermissionGroup G = new("stratum", "Stratum");

        public static readonly PermissionDef ProjectsRead = G.Define("projects.read", "Projects", PermissionTier.Read,
            "View your designs", "Your Stratum projects, runs, artifacts, attachments and chats.", ProfileRank.Guest);

        public static readonly PermissionDef DesignRun = G.Define("design.run", "Design", PermissionTier.Act,
            "Design with Stratum", "Start and cancel runs, resolve gates, chat with the engineer and upload files.",
            ProfileRank.Guest, implies: new[] { "projects.read" });

        // The engineer's own CadQuery scripts, PlatformIO projects and FEA decks run unsandboxed as
        // the server process, so design.run alone only covers the design work around them.
        public static readonly PermissionDef HostCode = G.Define("design.hostcode", "Design", PermissionTier.Critical,
            "Run engineer code on the server",
            "Let the Stratum engineer run the CadQuery scripts, PlatformIO builds and FEA decks it writes during your turns. That code runs on the server without a sandbox.",
            ProfileRank.Klives, implies: new[] { "design.run" }, refines: new[] { "/stratum/conversation/send" }, sensitive: true);

        public static readonly PermissionDef ProjectsManage = G.Define("projects.manage", "Projects", PermissionTier.Manage,
            "Manage your designs", "Create, rename and delete your Stratum projects.", ProfileRank.Guest,
            implies: new[] { "projects.read" });
    }
}
