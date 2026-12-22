using System.Runtime.CompilerServices;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>
    /// Drives a store read the way KliveAPI's dispatcher does — inside a dependency scope, sealed
    /// afterwards, then offered to a real <see cref="ResponseCache"/> — so a test can assert what a
    /// cached response would do rather than only what the store returns. Every /demiurge/* GET resolves
    /// its Steward through StewardStore (which notes `demiurge:index`), so these fills are cacheable
    /// whether or not the store being read is instrumented; that is exactly what makes an uninstrumented
    /// store serve stale data.
    /// </summary>
    internal static class CacheFillProbe
    {
        private const string Key = "GET|/probe||anon";

        private sealed record Filled(ResponseCache Cache, bool Stored);
        private static readonly ConditionalWeakTable<DependencyScope, Filled> Fills = new();

        /// <summary>Runs <paramref name="read"/> as a cache fill and returns the recorded scope.</summary>
        public static DependencyScope Fill(Action read)
        {
            var scope = CacheDeps.OpenScope();
            try { read(); }
            finally { CacheDeps.Seal(scope); }
            var cache = new ResponseCache();
            bool stored = cache.TryStoreFromParts(Key, 200, "application/json", null, "{}"u8.ToArray(), false, scope);
            Fills.Add(scope, new Filled(cache, stored));
            return scope;
        }

        /// <summary>Whether the response cache kept this fill.</summary>
        public static bool WouldBeCached(this DependencyScope scope) => Of(scope).Stored;

        /// <summary>Whether the response cache would still serve this fill now. A fill it never kept is
        /// an error rather than "not valid", so a test cannot pass on a response that was never cached.</summary>
        public static bool StillValid(this DependencyScope scope)
        {
            var fill = Of(scope);
            Assert.True(fill.Stored, "The response cache never stored this fill, so it has no validity to ask about.");
            return fill.Cache.TryGetValid(Key) != null;
        }

        private static Filled Of(DependencyScope scope) =>
            Fills.TryGetValue(scope, out var fill) ? fill : throw new InvalidOperationException("Not a scope returned by Fill.");
    }
}
