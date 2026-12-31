namespace Omnipotent.Profiles.Permissions
{
    [PermissionSet]
    public static class Cs2Perms
    {
        private static readonly PermissionGroup G = new("cs2", "CS2 Arbitrage");

        public static readonly PermissionDef StatusView = G.Define("status.view", "Overview", PermissionTier.Glance,
            "View bot status", "Whether the arbitrage engine is running and how it is doing.", ProfileRank.Guest);

        public static readonly PermissionDef ScansRead = G.Define("scans.read", "Scans", PermissionTier.Read,
            "View scans and opportunities", "Scan analytics, results, opportunities, the liquidity plan and balance history.",
            ProfileRank.Guest, implies: new[] { "status.view" });

        public static readonly PermissionDef ScansRun = G.Define("scans.run", "Scans", PermissionTier.Act,
            "Trigger scans", "Ask the engine to scan the market now.", ProfileRank.Manager, implies: new[] { "scans.read" });

        public static readonly PermissionDef Manage = G.Define("positions.manage", "Positions", PermissionTier.Manage,
            "Manage positions and the Steam login", "Check a relist on CSFloat, close a position by hand, and ask for a Steam login approval (sent to Klives's Steam app).",
            ProfileRank.Klives, implies: new[] { "scans.run" });

        /// <summary>Its own permission, so that giving someone the positions never gives them this.</summary>
        public static readonly PermissionDef SteamSecret = G.Define("steam.secret", "Steam identity secret", PermissionTier.Critical,
            "Enter or remove the Steam identity secret", "Hand the bot the secret it confirms Steam trades with, or remove it. The secret can't be read back.",
            ProfileRank.Klives, sensitive: true);
    }
}
