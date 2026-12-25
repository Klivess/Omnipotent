using Newtonsoft.Json;
using Omnipotent.Service_Manager;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Klives_Management.General_Analytics
{
    public class GeneralBotStatisticsServiceRoutes
    {
        private GeneralBotStatisticsService g;
        public GeneralBotStatisticsServiceRoutes(GeneralBotStatisticsService generalBotStatisticsService)
        {
            this.g = generalBotStatisticsService;
            CreateRoutes();
        }

        private static string GetRequestedServiceName(string requestBody)
        {
            if (string.IsNullOrWhiteSpace(requestBody))
            {
                return string.Empty;
            }

            try
            {
                var body = JsonConvert.DeserializeObject<dynamic>(requestBody);
                return body?.serviceName?.ToString()?.Trim()
                    ?? body?.ServiceName?.ToString()?.Trim()
                    ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool GetOnlyIfInactive(string requestBody)
        {
            if (string.IsNullOrWhiteSpace(requestBody)) return false;

            try
            {
                var body = Newtonsoft.Json.Linq.JObject.Parse(requestBody);
                return body.Value<bool?>("onlyIfInactive")
                    ?? body.Value<bool?>("OnlyIfInactive")
                    ?? false;
            }
            catch
            {
                return false;
            }
        }

        private async Task HandleServiceAction(Omnipotent.Services.KliveAPI.KliveAPI.UserRequest req, string actionName, Func<OmniService, Task<bool>> action)
        {
            try
            {
                string requestedServiceName = GetRequestedServiceName(req.userMessageContent);
                if (string.IsNullOrWhiteSpace(requestedServiceName))
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { Success = false, Error = "A serviceName is required." }), code: System.Net.HttpStatusCode.BadRequest);
                    return;
                }

                var service = g.GetServiceByName(requestedServiceName);
                if (service == null)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { Success = false, Error = $"Service '{requestedServiceName}' was not found." }), code: System.Net.HttpStatusCode.NotFound);
                    return;
                }

                string resolvedServiceName = service.GetName();
                string actionDisplay = actionName.Equals("restart", StringComparison.OrdinalIgnoreCase) ? "Restart" : "Quit";
                bool onlyIfInactive = actionName.Equals("restart", StringComparison.OrdinalIgnoreCase)
                    && GetOnlyIfInactive(req.userMessageContent);

                if (onlyIfInactive && service.IsServiceActive())
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Error = $"Service '{resolvedServiceName}' is already active."
                    }), code: System.Net.HttpStatusCode.Conflict);
                    return;
                }

                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Action = actionName,
                    ServiceName = resolvedServiceName,
                    Message = $"{actionDisplay} scheduled for {resolvedServiceName}."
                }));

                string requesterName = req.user?.Name ?? "Unknown User";
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await g.ServiceLog($"{requesterName} requested {actionName} for service {resolvedServiceName}.");
                        if (onlyIfInactive && service.IsServiceActive())
                        {
                            await g.ServiceLog($"Skipped dashboard restart for {resolvedServiceName} because it recovered before execution.");
                            return;
                        }
                        bool succeeded = await action(service);
                        if (!succeeded)
                        {
                            await g.ServiceLogError($"Failed to {actionName} service {resolvedServiceName}.");
                        }
                    }
                    catch (Exception ex)
                    {
                        await g.ServiceLogError(ex, $"Failed to {actionName} service {resolvedServiceName}.");
                    }
                });
            }
            catch (Exception ex)
            {
                await req.ReturnResponse(new ErrorInformation(ex).FullFormattedMessage, code: System.Net.HttpStatusCode.InternalServerError);
            }
        }

        public async void CreateRoutes()
        {
            // Full statistics snapshot (all data in one call – ideal for the 5-second dashboard refresh)
            await g.CreateAPIRoute("/GeneralBotStatistics/GetFrontpageStats", async (req) =>
            {
                try
                {
                    // Not awaited: the answer is in a later snapshot.
                    _ = g.Master.RefreshIfOld(DateTime.UtcNow);
                    await req.ReturnResponse(JsonConvert.SerializeObject(g.fpstats));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(new ErrorInformation(ex).FullFormattedMessage, code: System.Net.HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, SystemPerms.StatusView);

            // The last hour of the same vitals, for trend lines: ?minutes=1..60 (default 60).
            await g.CreateAPIRoute("/GeneralBotStatistics/History", async (req) =>
            {
                try
                {
                    // Wall-clock data with no store behind it: never a candidate for the response cache.
                    Omnipotent.Services.KliveAPI.Caching.CacheDeps.MarkUncacheable("vitals history");
                    int minutes = int.TryParse(req.userParameters["minutes"], out int parsed) ? Math.Clamp(parsed, 1, 60) : 60;
                    var series = g.History.Read(TimeSpan.FromMinutes(minutes), DateTime.UtcNow);
                    await req.ReturnResponse(JsonConvert.SerializeObject(series));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(new ErrorInformation(ex).FullFormattedMessage, code: System.Net.HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, SystemPerms.StatusView);

            // Lightweight hardware-only summary (CPU, RAM, disks, network)
            await g.CreateAPIRoute("/GeneralBotStatistics/GetHardwareStats", async (req) =>
            {
                try
                {
                    var stats = g.fpstats;
                    var hw = new
                    {
                        stats?.OSVersion,
                        stats?.MachineName,
                        stats?.ProcessorName,
                        stats?.ProcessorCount,
                        stats?.CpuUsagePercentage,
                        stats?.RamTotalGB,
                        stats?.RamUsedGB,
                        stats?.RamUsagePercentage,
                        stats?.DiskStatistics,
                        stats?.NetworkInterfaces
                    };
                    await req.ReturnResponse(JsonConvert.SerializeObject(hw));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(new ErrorInformation(ex).FullFormattedMessage, code: System.Net.HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, SystemPerms.ResourcesRead);

            // Services overview
            await g.CreateAPIRoute("/GeneralBotStatistics/GetServicesStats", async (req) =>
            {
                try
                {
                    var stats = g.fpstats;
                    var svc = new
                    {
                        stats?.TotalServicesRegistered,
                        stats?.TotalServicesActive,
                        stats?.Services
                    };
                    await req.ReturnResponse(JsonConvert.SerializeObject(svc));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(new ErrorInformation(ex).FullFormattedMessage, code: System.Net.HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, SystemPerms.ResourcesRead);

            await g.CreateAPIRoute("/GeneralBotStatistics/RestartService", async (req) =>
            {
                await HandleServiceAction(req, "restart", service => service.RestartService());
            }, HttpMethod.Post, SystemPerms.ServicesControl);

            await g.CreateAPIRoute("/GeneralBotStatistics/QuitService", async (req) =>
            {
                await HandleServiceAction(req, "quit", service => service.TerminateService());
            }, HttpMethod.Post, SystemPerms.ServicesControl);

            // Process / GC diagnostics
            await g.CreateAPIRoute("/GeneralBotStatistics/GetProcessStats", async (req) =>
            {
                try
                {
                    var stats = g.fpstats;
                    var proc = new
                    {
                        stats?.ProcessMemoryMB,
                        stats?.ProcessThreadCount,
                        stats?.GCTotalMemoryMB,
                        stats?.GCGen0Collections,
                        stats?.GCGen1Collections,
                        stats?.GCGen2Collections
                    };
                    await req.ReturnResponse(JsonConvert.SerializeObject(proc));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(new ErrorInformation(ex).FullFormattedMessage, code: System.Net.HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, SystemPerms.ResourcesRead);

            // Trigger bot update – launches SyncAndStartOmnipotent.bat, which pulls origin/master, asks this process
            // for a clean stop, rebuilds and restarts. It runs on after this process ends, so its outcome is only
            // known later: it is recorded as LastDeploy in the statistics and a failure is sent to Discord.
            await g.CreateAPIRoute("/GeneralBotStatistics/UpdateBot", async (req) =>
            {
                try
                {
                    string scriptPath;
                    try
                    {
                        scriptPath = ExistentialBotUtilities.GetUpdateBotScriptPath();
                    }
                    catch (FileNotFoundException)
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { Success = false, Error = "Update script SyncAndStartOmnipotent.bat could not be found." }), code: System.Net.HttpStatusCode.InternalServerError);
                        return;
                    }

                    if (!DeployHandshake.TryBeginLaunch(DateTime.UtcNow))
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { Success = false, Error = "An update is already under way." }), code: System.Net.HttpStatusCode.Conflict);
                        return;
                    }

                    g.ServiceLog($"Bot update requested by {req.user.Name}. Launching update script...");

                    if (ExistentialBotUtilities.LaunchUpdateBotProcess(scriptPath) == null)
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { Success = false, Error = "The update script could not be started." }), code: System.Net.HttpStatusCode.InternalServerError);
                        return;
                    }

                    await req.ReturnResponse(JsonConvert.SerializeObject(new { Success = true, Message = "Update script launched. If the pull fails the server keeps running, and if the build fails it starts again on the build it has; either way the reason is sent to Discord." }));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(new ErrorInformation(ex).FullFormattedMessage, code: System.Net.HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, SystemPerms.UpdateDeploy);
        }
    }
}
