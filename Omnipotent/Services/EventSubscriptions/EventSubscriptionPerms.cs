namespace Omnipotent.Profiles.Permissions
{
    [PermissionSet]
    public static class EventSubscriptionPerms
    {
        private static readonly PermissionGroup G = new("eventsubscriptions", "Event Subscriptions");

        public static readonly PermissionDef SubscriptionsRead = G.Define("subscriptions.read", "Subscriptions", PermissionTier.Read,
            "View event subscriptions", "List outbound event subscriptions and their delivery log. Secrets are never returned.", ProfileRank.Klives);

        public static readonly PermissionDef SubscriptionsManage = G.Define("subscriptions.manage", "Subscriptions", PermissionTier.Manage,
            "Manage event subscriptions", "Create and delete outbound event subscriptions (a URL Omnipotent will POST events to).", ProfileRank.Klives,
            implies: new[] { "subscriptions.read" });

        public static readonly PermissionDef DeliveriesRetry = G.Define("deliveries.retry", "Deliveries", PermissionTier.Act,
            "Retry event deliveries", "Retry a dead-lettered event delivery, which also re-enables a subscription that disabled itself.", ProfileRank.Klives,
            implies: new[] { "subscriptions.read" });
    }
}
