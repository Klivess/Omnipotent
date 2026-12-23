using Newtonsoft.Json;
using Omnipotent.Services.KliveAPI.Caching;
using System.Collections.Specialized;
using System.Net;
using UserRequest = Omnipotent.Services.KliveAPI.KliveAPI.UserRequest;

namespace Omnipotent.Services.KliveAPI
{
    /// <summary>
    /// Lets a service register its routes before its data is loaded. Until <see cref="Ready"/> no guarded handler
    /// runs: the request gets a 503 with the "Starting" error the website retries quietly, instead of a 404 for a
    /// route that is about to exist or an answer from half-loaded data.
    /// </summary>
    internal sealed class RouteStartupGate
    {
        private enum State { Loading, Ready, Failed }

        private readonly string service;
        private readonly object gate = new();
        private volatile State state = State.Loading;
        private int start;

        public RouteStartupGate(string service) => this.service = service;

        /// <summary>Test seam: receives the refusal instead of the request.</summary>
        internal Func<string, NameValueCollection, HttpStatusCode, Task>? RefuseForTests;

        /// <summary>Closes the gate (a start, or a restart that loads everything again). Hand the number it returns to
        /// <see cref="Ready"/> or <see cref="Fail"/>: a start that another has overtaken changes nothing any more.</summary>
        public int Begin()
        {
            lock (gate)
            {
                state = State.Loading;
                return ++start;
            }
        }

        /// <summary>Opens the gate. Call it only once everything a handler reads is in place.</summary>
        public void Ready(int begun) => End(begun, State.Ready);

        /// <summary>The load failed: requests are told so instead of to try again.</summary>
        public void Fail(int begun) => End(begun, State.Failed);

        private void End(int begun, State result)
        {
            lock (gate) if (begun == start) state = result;
        }

        public Func<UserRequest, Task> Guard(Func<UserRequest, Task> handler) => req =>
        {
            var now = state;
            return now == State.Ready ? handler(req) : RefuseAsync(req, failed: now == State.Failed);
        };

        private Task RefuseAsync(UserRequest req, bool failed)
        {
            CacheDeps.MarkUncacheable($"{service} is not loaded");
            var headers = new NameValueCollection { ["Cache-Control"] = "no-store" };
            if (!failed) headers["Retry-After"] = "1";
            string body = JsonConvert.SerializeObject(new
            {
                error = failed ? "StartFailed" : "Starting",
                message = failed ? $"{service} could not load its data; see its log." : $"{service} is still loading. Try again in a moment.",
                ready = false,
                failed,
            });
            var code = failed ? HttpStatusCode.InternalServerError : HttpStatusCode.ServiceUnavailable;
            return RefuseForTests != null ? RefuseForTests(body, headers, code) : req.ReturnResponse(body, "application/json", headers, code);
        }
    }
}
