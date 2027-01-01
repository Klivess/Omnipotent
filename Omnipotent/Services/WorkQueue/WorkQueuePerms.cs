namespace Omnipotent.Profiles.Permissions
{
    /// <summary>
    /// Permission keys for the platform work queue.
    ///
    /// Why its own group instead of an existing SystemPerms key: the System "Scheduler" keys
    /// (CorePerms.cs:94-101) gate the time manager's two timer routes and mean "tasks waiting in
    /// the time manager"; a queue item is a different object with a different lifecycle
    /// (queued - leased - succeeded / dead) and a different caller (a service or profile handing
    /// off work). Reading a queue is therefore Admin, handing work off is Admin, and withdrawing
    /// or purging what is already queued stays owner-only.
    /// </summary>
    [PermissionSet]
    public static class WorkQueuePerms
    {
        private static readonly PermissionGroup G = new("workqueue", "Work Queue");

        public static readonly PermissionDef ItemsRead = G.Define("items.read", "Items", PermissionTier.Read,
            "View the work queue", "List queued, leased and finished work items, their attempts and last error, and the handler names this build allows.",
            ProfileRank.Admin);

        public static readonly PermissionDef ItemsSubmit = G.Define("items.submit", "Items", PermissionTier.Act,
            "Submit work", "Hand a unit of work to the queue: a queue name, an allow-listed handler and a text payload.",
            ProfileRank.Admin, implies: new[] { "items.read" });

        public static readonly PermissionDef ItemsManage = G.Define("items.manage", "Items", PermissionTier.Manage,
            "Withdraw, retry and purge work", "Cancel a queued item, put a dead-lettered item back in the queue, and remove finished items.",
            ProfileRank.Klives, implies: new[] { "items.submit" });
    }
}
