using System;
using System.Collections.Generic;
using System.Threading;

namespace Omnipotent.Services.Omniscience.Analytics
{
    /// <summary>
    /// One of a person's messages with the messages directly before and after it in the same
    /// conversation. Times are Unix milliseconds.
    /// </summary>
    public readonly record struct PersonTurn(
        string ConversationId, string Facet, long SentAt,
        long? PreviousAt, bool PreviousIsOwn,
        long? NextAt, bool NextIsOwn);

    /// <summary>
    /// Holds the two large reads that most modules share (the person's messages and their
    /// conversational neighbours) for the length of one <see cref="AnalyticsEngine"/> run, so
    /// they are read once per run and not once per module. Modules treat both lists as
    /// read-only. A module called outside a run simply reads for itself.
    /// </summary>
    internal sealed class AnalyticRunScope : IDisposable
    {
        private static readonly AsyncLocal<AnalyticRunScope?> Current = new();

        private readonly string personId;
        private bool disposed;

        internal List<AnalyticMessage>? Messages { get; set; }
        internal List<PersonTurn>? Turns { get; set; }

        private AnalyticRunScope(string personId) { this.personId = personId; }

        internal static AnalyticRunScope Begin(string personId)
        {
            var scope = new AnalyticRunScope(personId);
            Current.Value = scope;
            return scope;
        }

        internal static AnalyticRunScope? For(string personId)
            => Current.Value is { disposed: false } scope && scope.personId == personId ? scope : null;

        public void Dispose()
        {
            // Work started during the run can keep this object alive through its execution context.
            disposed = true;
            Messages = null;
            Turns = null;
            if (Current.Value == this) Current.Value = null;
        }
    }
}
