namespace Omnipotent.Profiles.Permissions
{
    /// <summary>
    /// Permission keys for the platform scheduler. The area reuses the existing System
    /// "Scheduler" area (SystemPerms.SchedulerRead / SchedulerRun already gate
    /// /timemanager/getalltasks and /timemanager/prefiretask, CorePerms.cs:94-101), so a profile
    /// that may already read the scheduler may already read this one, while changing a schedule
    /// needs its own Manage key.
    /// </summary>
    [PermissionSet]
    public static class SchedulerPerms
    {
        private static readonly PermissionGroup G = new("system", "System");

        public static readonly PermissionDef TasksRead = G.Define("scheduler.tasks.read", "Scheduler", PermissionTier.Read,
            "View schedules", "Every cron schedule on the platform, when it next fires and its recent runs.",
            ProfileRank.Klives, implies: new[] { "scheduler.read" });

        public static readonly PermissionDef TasksManage = G.Define("scheduler.tasks.manage", "Scheduler", PermissionTier.Manage,
            "Manage schedules", "Create, edit, pause, resume and delete cron schedules, and fire one now.",
            ProfileRank.Klives, implies: new[] { "scheduler.tasks.read", "scheduler.run" });
    }
}
