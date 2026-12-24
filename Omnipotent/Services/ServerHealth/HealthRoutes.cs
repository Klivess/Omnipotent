using System.Globalization;
using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.ServerHealth
{
    /// <summary>Everything the Server Health page and KliveAgent read. All answers come from memory or the service's own file.</summary>
    internal sealed class HealthRoutes
    {
        private readonly ServerHealth service;
        private readonly KliveAPI.KliveAPI? api;

        public HealthRoutes(ServerHealth service, KliveAPI.KliveAPI? api)
        {
            this.service = service;
            this.api = api;
        }

        public async Task RegisterAsync()
        {
            // What the machine is doing now, who is using it, and what is wrong. Renewed every 5 seconds.
            await Add("/serverhealth/now", _ => service.Now);

            // Averages and peaks over time, who used the processor, starts and incidents: ?range=1h|6h|24h|7d|30d|1y (default 24h).
            await Add("/serverhealth/history", req => service.History?.Read(req.userParameters["range"] ?? "24h") ?? new HistoryReport());

            // Disks' health, memory modules, temperatures, Windows errors and crashes, restart pending. Renewed every 30 minutes.
            await Add("/serverhealth/hardware", _ => (object?)service.Hardware ?? new { pending = true });

            // Free space of each drive with its history and forecast, and what each service keeps on disk.
            await Add("/serverhealth/storage", _ => service.ReadStorage());

            // What went wrong and who was behind it, newest first: ?days=1..730 (default 30). sinceMs: when watching began.
            await Add("/serverhealth/incidents", req =>
            {
                int days = int.TryParse(req.userParameters["days"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int asked) ? Math.Clamp(asked, 1, 730) : 30;
                var (incidents, unread) = service.Incidents?.LastDays(days, 500) ?? (new List<Incident>(), null);
                service.History?.NoteRead(HealthHistory.WhatWentWrong, $"the last {days} days", unread);
                // A list with only what memory has would read as if nothing had happened before.
                if (unread != null) throw new UnreadException();
                return new { incidents, sinceMs = service.History?.SinceMs };
            });
        }

        /// <summary>It is logged once, with the other parts of the file that cannot be read. The page asks again every few seconds.</summary>
        private sealed class UnreadException : Exception;

        private async Task Add(string path, Func<KliveAPI.KliveAPI.UserRequest, object> read)
        {
            async Task Handle(KliveAPI.KliveAPI.UserRequest req)
            {
                try
                {
                    // Moves with the clock and has no store behind it that could say when it changed.
                    CacheDeps.MarkUncacheable("live server health");
                    await req.ReturnResponse(ToJson(read(req)));
                }
                catch (Exception ex)
                {
                    if (ex is not UnreadException) await service.ServiceLogError(ex, $"Server Health could not answer {path}.");
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { error = "The reading could not be prepared. The service log has the reason." }), code: HttpStatusCode.InternalServerError);
                }
            }
            if (api != null) await api.CreateRoute(path, Handle, HttpMethod.Get, SystemPerms.HealthView);
            else await service.CreateAPIRoute(path, Handle, HttpMethod.Get, SystemPerms.HealthView);
        }

        internal static string ToJson(object value) => JsonConvert.SerializeObject(value, Settings);

        private static readonly JsonSerializerSettings Settings = new()
        {
            ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy(processDictionaryKeys: false, overrideSpecifiedNames: false) },
            Converters = { new ReadableNumber() },
        };

        /// <summary>Three decimals are more than any figure here deserves, and "not known" is null, which JSON has no other word for.</summary>
        private sealed class ReadableNumber : JsonConverter
        {
            public override bool CanRead => false;
            public override bool CanConvert(Type type) => type == typeof(double) || type == typeof(double?);
            public override object ReadJson(JsonReader reader, Type type, object? existing, JsonSerializer serializer) => throw new NotSupportedException();
            public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
            {
                if (value is not double number || !double.IsFinite(number)) { writer.WriteNull(); return; }
                double rounded = Math.Round(number, 3);
                if (rounded == Math.Truncate(rounded) && Math.Abs(rounded) < 1e15) writer.WriteValue((long)rounded);
                else writer.WriteValue(rounded);
            }
        }
    }
}
