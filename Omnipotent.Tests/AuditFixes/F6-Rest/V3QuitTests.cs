using Omnipotent.Logging;
using Omnipotent.Service_Manager;
using System.Reflection;
using System.Runtime.CompilerServices;
using V3Service = Omnipotent.Services.OmniscienceV3.OmniscienceV3;

namespace Omnipotent.Tests.AuditFixes.F6Rest;

public class V3QuitTests
{
    private static FieldInfo Field(string name) =>
        typeof(OmniService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;

    [Fact(Timeout = 60_000)]
    public async Task StoppingTheService_StopsItsEngine_OnEveryRun()
    {
        var logger = new OmniLogging();
        Field("ServiceActive").SetValue(logger, true);
        var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
        typeof(OmniServiceManager).GetField("logger", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(manager, logger);
        var service = new V3Service();
        Field("serviceManager").SetValue(service, manager);

        int Handlers() => ((Action?)Field("ServiceQuitRequest").GetValue(service))?.GetInvocationList().Count(d => d.Method.Name == "OnQuit") ?? 0;
        for (int run = 1; run <= 2; run++)
        {
            service.ServiceStart();
            for (int i = 0; i < 200 && Handlers() == 0; i++) await Task.Delay(25);
            Assert.Equal(1, Handlers());
            // Without the other services this start fails and stops by itself. An engine that is up is what has to be stopped.
            await Task.Delay(500);
            service.Host.Begin(0);
            var stopping = service.Host.Stopping;
            Assert.False(stopping.IsCancellationRequested);
            await service.TerminateService();
            Assert.True(stopping.IsCancellationRequested);
        }
    }
}
