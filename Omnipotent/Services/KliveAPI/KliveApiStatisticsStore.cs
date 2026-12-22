using Newtonsoft.Json;
using System.Collections.Concurrent;

namespace Omnipotent.Services.KliveAPI
{
    public class KliveApiStatisticsStore
    {
        private readonly object _lifetimeLock = new();
        private readonly string persistencePath;
        private readonly TimeSpan saveInterval;
        private readonly SemaphoreSlim writeGate = new(1, 1);
        private int saveScheduled;
        private int saveDirty;
        private int persistCount;

        private readonly ConcurrentDictionary<string, ApiDailyBucket> _days = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, ApiRouteBucket> _routes = new(StringComparer.OrdinalIgnoreCase);

        // Every save rewrites the whole file: every day and every route ever seen. The delay between
        // saves used to be 750 ms, and since something is always polling the API that meant a full
        // re-serialise and disk write more than once a second for as long as the process lived.
        // These are counters, so losing the last half minute to a hard kill costs nothing that matters.
        public static readonly TimeSpan DefaultSaveInterval = TimeSpan.FromSeconds(30);

        // Route buckets are keyed by verb and route, and the verb is whatever the caller sent. Only the
        // standard verbs get their own bucket, a 405 is not a use of the route, and the count is capped,
        // so invented verbs cannot grow the map and the file it is rewritten into.
        private static readonly HashSet<string> KnownMethods = new(StringComparer.Ordinal)
        {
            "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"
        };
        private const string OtherMethod = "OTHER";
        public const int MaxRouteBuckets = 5000;

        internal static string BucketMethod(string? method)
        {
            string m = string.IsNullOrWhiteSpace(method) ? "GET" : method.Trim().ToUpperInvariant();
            return KnownMethods.Contains(m) ? m : OtherMethod;
        }

        public KliveApiStatisticsStore(string persistencePath, TimeSpan? saveInterval = null)
        {
            this.persistencePath = persistencePath;
            this.saveInterval = saveInterval ?? DefaultSaveInterval;
        }

        /// <summary>How many times the file has been written by this instance.</summary>
        public int PersistCount => Volatile.Read(ref persistCount);

        public long TotalRequests { get; private set; }
        public long SuccessfulRequests { get; private set; }
        public long ClientErrorRequests { get; private set; }
        public long ServerErrorRequests { get; private set; }
        public long NotFoundRequests { get; private set; }
        public long UnauthorizedRequests { get; private set; }
        public double TotalResponseTimeMs { get; private set; }
        public double MaxResponseTimeMs { get; private set; }
        public DateTime? LastRequestAtUtc { get; private set; }

        public async Task InitializeAsync()
        {
            try
            {
                if (!File.Exists(persistencePath))
                {
                    return;
                }

                string json = await File.ReadAllTextAsync(persistencePath);
                var snapshot = JsonConvert.DeserializeObject<ApiStatisticsSnapshot>(json);
                if (snapshot == null)
                {
                    return;
                }

                lock (_lifetimeLock)
                {
                    TotalRequests = snapshot.TotalRequests;
                    SuccessfulRequests = snapshot.SuccessfulRequests;
                    ClientErrorRequests = snapshot.ClientErrorRequests;
                    ServerErrorRequests = snapshot.ServerErrorRequests;
                    NotFoundRequests = snapshot.NotFoundRequests;
                    UnauthorizedRequests = snapshot.UnauthorizedRequests;
                    TotalResponseTimeMs = snapshot.TotalResponseTimeMs;
                    MaxResponseTimeMs = snapshot.MaxResponseTimeMs;
                    LastRequestAtUtc = snapshot.LastRequestAtUtc;
                }

                foreach (var day in snapshot.Days ?? new List<ApiDailyBucket>())
                {
                    if (string.IsNullOrWhiteSpace(day.Date))
                    {
                        continue;
                    }

                    _days[day.Date] = day;
                }

                foreach (var route in snapshot.Routes ?? new List<ApiRouteBucket>())
                {
                    if (string.IsNullOrWhiteSpace(route.RouteKey))
                    {
                        continue;
                    }

                    // Buckets saved before verbs were bounded: fold any invented verb into OTHER.
                    string method = BucketMethod(route.Method);
                    string routePath = string.IsNullOrWhiteSpace(route.Route) ? "/" : route.Route;
                    string key = $"{method} {routePath}";
                    if (_routes.TryGetValue(key, out var existing))
                    {
                        MergeRouteBucket(existing, route);
                        continue;
                    }
                    if (_routes.Count >= MaxRouteBuckets)
                    {
                        continue;
                    }

                    route.RouteKey = key;
                    route.Route = routePath;
                    route.Method = method;
                    _routes[key] = route;
                }
            }
            catch
            {
            }
        }

        public void RecordRequest(string route, string method, int statusCode, TimeSpan duration, bool matchedRoute)
        {
            route = string.IsNullOrWhiteSpace(route) ? "/" : route.Trim();
            method = BucketMethod(method);
            double durationMs = Math.Max(duration.TotalMilliseconds, 0);
            DateTime now = DateTime.UtcNow;

            lock (_lifetimeLock)
            {
                TotalRequests++;
                TotalResponseTimeMs += durationMs;
                MaxResponseTimeMs = Math.Max(MaxResponseTimeMs, durationMs);
                LastRequestAtUtc = now;

                if (statusCode >= 500)
                {
                    ServerErrorRequests++;
                }
                else if (statusCode >= 400)
                {
                    ClientErrorRequests++;
                    if (statusCode == 404)
                    {
                        NotFoundRequests++;
                    }

                    if (statusCode == 401)
                    {
                        UnauthorizedRequests++;
                    }
                }
                else
                {
                    SuccessfulRequests++;
                }
            }

            string dayKey = now.ToString("yyyy-MM-dd");
            var dayBucket = _days.GetOrAdd(dayKey, _ => new ApiDailyBucket { Date = dayKey });
            lock (dayBucket)
            {
                dayBucket.Requests++;
                dayBucket.TotalResponseTimeMs += durationMs;
                dayBucket.MaxResponseTimeMs = Math.Max(dayBucket.MaxResponseTimeMs, durationMs);
                dayBucket.LastRequestAtUtc = now;

                if (statusCode >= 500)
                {
                    dayBucket.ServerErrors++;
                }
                else if (statusCode >= 400)
                {
                    dayBucket.ClientErrors++;
                    if (statusCode == 404)
                    {
                        dayBucket.NotFoundRequests++;
                    }

                    if (statusCode == 401)
                    {
                        dayBucket.UnauthorizedRequests++;
                    }
                }
                else
                {
                    dayBucket.Successes++;
                }
            }

            // A 405 is a verb the route does not serve, so it is counted above but not as a use of the route.
            if (matchedRoute && statusCode != 405)
            {
                string routeKey = $"{method} {route}";
                if (!_routes.TryGetValue(routeKey, out ApiRouteBucket? routeBucket) && _routes.Count < MaxRouteBuckets)
                {
                    routeBucket = _routes.GetOrAdd(routeKey, _ => new ApiRouteBucket
                    {
                        RouteKey = routeKey,
                        Route = route,
                        Method = method
                    });
                }

                if (routeBucket != null)
                {
                    lock (routeBucket)
                    {
                        routeBucket.Requests++;
                        routeBucket.TotalResponseTimeMs += durationMs;
                        routeBucket.MaxResponseTimeMs = Math.Max(routeBucket.MaxResponseTimeMs, durationMs);
                        routeBucket.LastStatusCode = statusCode;
                        routeBucket.LastRequestAtUtc = now;

                        if (statusCode >= 500)
                        {
                            routeBucket.ServerErrors++;
                        }
                        else if (statusCode >= 400)
                        {
                            routeBucket.ClientErrors++;
                        }
                        else
                        {
                            routeBucket.Successes++;
                        }
                    }
                }
            }

            QueueSave();
        }

        private static void MergeRouteBucket(ApiRouteBucket into, ApiRouteBucket from)
        {
            into.Requests += from.Requests;
            into.Successes += from.Successes;
            into.ClientErrors += from.ClientErrors;
            into.ServerErrors += from.ServerErrors;
            into.TotalResponseTimeMs += from.TotalResponseTimeMs;
            into.MaxResponseTimeMs = Math.Max(into.MaxResponseTimeMs, from.MaxResponseTimeMs);
            if (from.LastRequestAtUtc > into.LastRequestAtUtc || into.LastRequestAtUtc == null)
            {
                into.LastRequestAtUtc = from.LastRequestAtUtc;
                into.LastStatusCode = from.LastStatusCode;
            }
        }

        private void QueueSave()
        {
            Volatile.Write(ref saveDirty, 1);
            if (Interlocked.CompareExchange(ref saveScheduled, 1, 0) == 0)
            {
                _ = SaveWhenQuietAsync();
            }
        }

        private async Task SaveWhenQuietAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(saveInterval);
                    Interlocked.Exchange(ref saveDirty, 0);
                    await PersistAsync();
                    if (Volatile.Read(ref saveDirty) == 0) break;
                }
            }
            finally
            {
                Volatile.Write(ref saveScheduled, 0);
                if (Volatile.Read(ref saveDirty) != 0 && Interlocked.CompareExchange(ref saveScheduled, 1, 0) == 0)
                {
                    _ = SaveWhenQuietAsync();
                }
            }
        }

        /// <summary>
        /// Writes the counters as they stand, now, after any write already under way. For an orderly stop,
        /// where waiting out the interval would lose what it is holding.
        /// </summary>
        public async Task FlushAsync()
        {
            Interlocked.Exchange(ref saveDirty, 0);
            await PersistAsync();
        }

        private async Task PersistAsync()
        {
            // One writer at a time: the scheduled save and a flush share the same temp file.
            await writeGate.WaitAsync();
            try
            {
                string? directory = Path.GetDirectoryName(persistencePath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var snapshot = new ApiStatisticsSnapshot
                {
                    TotalRequests = TotalRequests,
                    SuccessfulRequests = SuccessfulRequests,
                    ClientErrorRequests = ClientErrorRequests,
                    ServerErrorRequests = ServerErrorRequests,
                    NotFoundRequests = NotFoundRequests,
                    UnauthorizedRequests = UnauthorizedRequests,
                    TotalResponseTimeMs = TotalResponseTimeMs,
                    MaxResponseTimeMs = MaxResponseTimeMs,
                    LastRequestAtUtc = LastRequestAtUtc,
                    Days = _days.Values.OrderBy(day => day.Date).ToList(),
                    Routes = _routes.Values
                        .OrderByDescending(route => route.Requests)
                        .ThenBy(route => route.RouteKey, StringComparer.OrdinalIgnoreCase)
                        .ToList()
                };

                string tempPath = persistencePath + ".tmp";
                string json = JsonConvert.SerializeObject(snapshot, Formatting.None);
                await File.WriteAllTextAsync(tempPath, json);
                Interlocked.Increment(ref persistCount);

                if (File.Exists(persistencePath))
                {
                    File.Replace(tempPath, persistencePath, null);
                }
                else
                {
                    File.Move(tempPath, persistencePath);
                }
            }
            catch
            {
            }
            finally
            {
                writeGate.Release();
            }
        }

        /// <param name="days">Limits dailyHistory to the most recent N recorded days; null returns every day.</param>
        public object GetSummary(int? days = null)
        {
            double avgResponseMs = TotalRequests > 0 ? TotalResponseTimeMs / TotalRequests : 0;
            IEnumerable<ApiDailyBucket> orderedDays = _days.Values.OrderBy(day => day.Date);
            int recordedDays = _days.Count;
            if (days is int limit && limit > 0 && recordedDays > limit)
            {
                orderedDays = orderedDays.Skip(recordedDays - limit);
            }
            var dailyHistory = orderedDays
                .Select(day => new
                {
                    date = day.Date,
                    requests = day.Requests,
                    successes = day.Successes,
                    clientErrors = day.ClientErrors,
                    serverErrors = day.ServerErrors,
                    notFoundRequests = day.NotFoundRequests,
                    unauthorizedRequests = day.UnauthorizedRequests,
                    avgResponseMs = day.Requests > 0 ? Math.Round(day.TotalResponseTimeMs / day.Requests, 2) : 0,
                    maxResponseMs = Math.Round(day.MaxResponseTimeMs, 2)
                })
                .ToList();

            var topRoutes = _routes.Values
                .OrderByDescending(route => route.Requests)
                .ThenBy(route => route.RouteKey, StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .Select(route => new
                {
                    route = route.Route,
                    method = route.Method,
                    requests = route.Requests,
                    successes = route.Successes,
                    clientErrors = route.ClientErrors,
                    serverErrors = route.ServerErrors,
                    avgResponseMs = route.Requests > 0 ? Math.Round(route.TotalResponseTimeMs / route.Requests, 2) : 0,
                    maxResponseMs = Math.Round(route.MaxResponseTimeMs, 2),
                    lastStatusCode = route.LastStatusCode,
                    lastRequestAt = route.LastRequestAtUtc
                })
                .ToList();

            var slowestRoutes = _routes.Values
                .Where(route => route.Requests > 0)
                .OrderByDescending(route => route.TotalResponseTimeMs / route.Requests)
                .ThenByDescending(route => route.MaxResponseTimeMs)
                .Take(8)
                .Select(route => new
                {
                    route = route.Route,
                    method = route.Method,
                    requests = route.Requests,
                    avgResponseMs = Math.Round(route.TotalResponseTimeMs / route.Requests, 2),
                    maxResponseMs = Math.Round(route.MaxResponseTimeMs, 2),
                    lastRequestAt = route.LastRequestAtUtc
                })
                .ToList();

            return new
            {
                lifetime = new
                {
                    totalRequests = TotalRequests,
                    successfulRequests = SuccessfulRequests,
                    clientErrorRequests = ClientErrorRequests,
                    serverErrorRequests = ServerErrorRequests,
                    notFoundRequests = NotFoundRequests,
                    unauthorizedRequests = UnauthorizedRequests,
                    avgResponseMs = Math.Round(avgResponseMs, 2),
                    maxResponseMs = Math.Round(MaxResponseTimeMs, 2),
                    availabilityPct = TotalRequests > 0 ? Math.Round((double)SuccessfulRequests / TotalRequests * 100, 2) : 100,
                    lastRequestAt = LastRequestAtUtc
                },
                historyWindow = new
                {
                    firstDay = dailyHistory.FirstOrDefault()?.date,
                    lastDay = dailyHistory.LastOrDefault()?.date,
                    totalDays = dailyHistory.Count,
                    recordedDays
                },
                dailyHistory,
                topRoutes,
                slowestRoutes
            };
        }

        private sealed class ApiStatisticsSnapshot
        {
            public long TotalRequests { get; set; }
            public long SuccessfulRequests { get; set; }
            public long ClientErrorRequests { get; set; }
            public long ServerErrorRequests { get; set; }
            public long NotFoundRequests { get; set; }
            public long UnauthorizedRequests { get; set; }
            public double TotalResponseTimeMs { get; set; }
            public double MaxResponseTimeMs { get; set; }
            public DateTime? LastRequestAtUtc { get; set; }
            public List<ApiDailyBucket> Days { get; set; } = new();
            public List<ApiRouteBucket> Routes { get; set; } = new();
        }

        public class ApiDailyBucket
        {
            public string Date { get; set; } = string.Empty;
            public long Requests { get; set; }
            public long Successes { get; set; }
            public long ClientErrors { get; set; }
            public long ServerErrors { get; set; }
            public long NotFoundRequests { get; set; }
            public long UnauthorizedRequests { get; set; }
            public double TotalResponseTimeMs { get; set; }
            public double MaxResponseTimeMs { get; set; }
            public DateTime? LastRequestAtUtc { get; set; }
        }

        public class ApiRouteBucket
        {
            public string RouteKey { get; set; } = string.Empty;
            public string Route { get; set; } = string.Empty;
            public string Method { get; set; } = string.Empty;
            public long Requests { get; set; }
            public long Successes { get; set; }
            public long ClientErrors { get; set; }
            public long ServerErrors { get; set; }
            public double TotalResponseTimeMs { get; set; }
            public double MaxResponseTimeMs { get; set; }
            public int LastStatusCode { get; set; }
            public DateTime? LastRequestAtUtc { get; set; }
        }
    }
}