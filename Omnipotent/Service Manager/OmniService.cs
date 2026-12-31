using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using Omnipotent.Data_Handling;
using Omnipotent.Logging;
using Omnipotent.Profiles;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveBot_Discord;
using Omnipotent.Services.KliveAPI;
using Omnipotent.Services.KliveAPI.Caching;
using Omnipotent.Services.SeleniumManager;
using Org.BouncyCastle.Asn1.X509.Qualified;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Service_Manager
{

    public class OmniService
    { 
        protected ThreadAnteriority threadAnteriority;
        protected string name;
        public string serviceID;
        private Thread serviceThread;
        private OmniServiceManager serviceManager;
        protected Stopwatch serviceUptime;
        private int fatalExceptionHandled;

        protected event Action ServiceQuitRequest;

        private volatile bool ServiceActive;
        // Counts ServiceStart calls, so a thread left over from an earlier run cannot mark the current one stopped.
        private int serviceGeneration;
        private readonly object runStateLock = new object();
        // Overlapping restarts run one after the other: a second one could interrupt the thread the first had just started.
        private readonly SemaphoreSlim restartGate = new SemaphoreSlim(1, 1);
        protected CancellationTokenSource cancellationToken;
        public void ReplaceDataManager(OmniServiceManager manager)
        {
            serviceManager = manager;
        }
        public string GetName() { return name; }
        public TimeSpan GetServiceUptime()
        {
            // Wall-clock value: a response embedding it can never be safely cached.
            CacheDeps.MarkUncacheable("uptime");
            return serviceUptime.Elapsed;
        }
        public ThreadAnteriority GetThreadAnteriority() { return threadAnteriority; }
        /// <summary>
        /// True for a service that does a finite job and then stops itself. Monitoring reads it so that
        /// "not running" is reported as finished rather than as a failure.
        /// </summary>
        public virtual bool RunsToCompletion => false;
        public bool IsServiceActive() { return ServiceActive; }
        public Thread GetThread()
        {
            return serviceThread;
        }
        public async Task<LoggedMessage> ServiceLog(string message, bool appearInConsole = true)
        {
            return serviceManager.GetLogger().LogStatus(name, message, appearInConsole);
        }
        public async Task<LoggedMessage> ServiceLogError(string error, bool appearInConsole = true)
        {
            return serviceManager.GetLogger().LogError(name, error, appearInConsole);
        }
        public async Task<LoggedMessage> ServiceLogError(Exception error, string specialMessage = "", bool appearInConsole = true)
        {
            return serviceManager.GetLogger().LogError(name, error, specialMessage, appearInConsole);
        }
        public async Task ServiceUpdateLoggedMessage(LoggedMessage message, string newMessage)
        {
            serviceManager.GetLogger().UpdateLogMessage(message, newMessage);
        }
        public async Task ServiceCreateScheduledTask(DateTime duedateTime, string taskname, string topic = "", string reason = "", bool important = true, object PassableData = null)
        {
            serviceManager.GetTimeManager().CreateNewScheduledTask(duedateTime, taskname, topic, this.name, reason, important, PassableData);
        }
        public ref DataUtil GetDataHandler()
        {
            while (serviceManager.fileHandlerService.IsServiceActive() == false) { Task.Delay(100).Wait(); }
            return ref serviceManager.fileHandlerService;
        }

        public async Task<object?> ExecuteServiceMethod<T>(string methodName, params object[] args)
        {
            var service = await serviceManager.GetServiceByClassType<T>();
            if (service == null || service.Count() == 0)
            {
                throw new InvalidOperationException($"Service of type {typeof(T).Name} not found.");
            }
            var bindingFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            System.Reflection.MethodInfo? method;
            // Ensure args is non-null for downstream resolution
            args ??= Array.Empty<object>();

            try
            {
                // Try the simple resolution first
                method = service[0].GetType().GetMethod(methodName, bindingFlags);
            }
            catch (System.Reflection.AmbiguousMatchException)
            {
                // Fall back to robust resolver which handles null args and overloads
                method = ResolveMethod(service[0].GetType(), methodName, bindingFlags, args);
            }

            // If simple lookup didn't find a method (or returned ambiguous), try the resolver
            if (method == null)
            {
                method = ResolveMethod(service[0].GetType(), methodName, bindingFlags, args);
            }
            if (method == null)
            {
                throw new Exception($"Method {methodName} not found in service of type {typeof(T).Name}.");
            }
            var result = method.Invoke(service[0], args.Length > 0 ? args : null);
            if (result is Task task)
            {
                await task;
                var taskType = task.GetType();
                if (taskType.IsGenericType)
                {
                    return taskType.GetProperty("Result")?.GetValue(task);
                }
                return null;
            }
            return result;
        }

        public async Task<object?> GetServiceObject<T>(string objectName)
        {
            var service = await serviceManager.GetServiceByClassType<T>();
            if (service == null || service.Count() == 0)
            {
                throw new InvalidOperationException($"Service of type {typeof(T).Name} not found.");
            }
            var field = service[0].GetType().GetField(objectName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (field != null)
            {
                return field.GetValue(service[0]);
            }
            var property = service[0].GetType().GetProperty(objectName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (property != null)
            {
                return property.GetValue(service[0]);
            }
            throw new MissingMemberException($"Field or property '{objectName}' not found in service of type {typeof(T).Name}.");
        }

        public async Task<SeleniumManager> GetSeleniumManager()
        {
            // An inactive service comes back as an empty array, not null: give a restart time to finish, then fail clearly.
            var deadline = Stopwatch.StartNew();
            while (true)
            {
                var services = await serviceManager.GetServiceByClassType<SeleniumManager>();
                if (services.Length > 0)
                {
                    return (SeleniumManager)services[0];
                }
                if (deadline.Elapsed > TimeSpan.FromSeconds(30))
                {
                    throw new InvalidOperationException("Selenium Manager is not running.");
                }
                await Task.Delay(100);
            }
        }

        // Service manager internal access helpers
        public TimeSpan GetManagerUptime()
        {
            CacheDeps.MarkUncacheable("uptime");
            return serviceManager.GetOverallUptime();
        }
        public ref OmniLogging GetLoggerService() => ref serviceManager.GetLogger();
        public ref OmniServiceMonitor GetServiceMonitor() => ref serviceManager.GetMonitor();
        public List<OmniService> GetActiveServices() => serviceManager.activeServices;
        public ref TimeManager GetTimeManagerService() => ref serviceManager.GetTimeManager();
        public OmniService GetServiceByName(string serviceName) => serviceManager.GetServiceByName(serviceName);
        public bool CreateAndStartService(OmniService service, bool overrideDuplicate = false) => serviceManager.CreateAndStartNewMonitoredOmniService(service, overrideDuplicate);
        public async Task<OmniService[]> GetServicesByType<T>() => await serviceManager.GetServiceByClassType<T>();

        public event EventHandler<OmniSettingsChangedEventArgs> OnOmniSettingsChanged
        {
            add => GetOmniGlobalSettingsManager().GetAwaiter().GetResult().OnSettingsChanged += value;
            remove => GetOmniGlobalSettingsManager().GetAwaiter().GetResult().OnSettingsChanged -= value;
        }

        public async Task<OmniGlobalSettingsManager> GetOmniGlobalSettingsManager()
        {
            var services = await serviceManager.GetServiceByClassType<OmniGlobalSettingsManager>();
            if (services == null || services.Length == 0)
            {
                throw new InvalidOperationException($"Service of type {typeof(OmniGlobalSettingsManager).Name} not found.");
            }

            return (OmniGlobalSettingsManager)services[0];
        }

        // Common cross-service helper for API route creation (wraps ExecuteServiceMethod)
        public async Task CreateAPIRoute(string path, Func<KliveAPI.UserRequest, Task> handler, HttpMethod method, PermissionDef permission)
        {
            await ExecuteServiceMethod<KliveAPI>("CreateRoute", path, handler, method, permission);
        }

        /// <summary>
        /// Creates an API route that consumes the unread request body through
        /// UserRequest.RequestBodyStream instead of buffering it in memory.
        /// </summary>
        public async Task CreateStreamingAPIRoute(string path, Func<KliveAPI.UserRequest, Task> handler, HttpMethod method, PermissionDef permission, long maxBodyBytes)
        {
            await ExecuteServiceMethod<KliveAPI>("CreateStreamingRoute", path, handler, method, permission, maxBodyBytes);
        }

        /// <summary>
        /// Creates a buffered API route with a pipeline-enforced body limit.
        /// </summary>
        public async Task CreateBufferedAPIRoute(string path, Func<KliveAPI.UserRequest, Task> handler, HttpMethod method, PermissionDef permission, long maxBodyBytes)
        {
            await ExecuteServiceMethod<KliveAPI>("CreateBufferedRoute", path, handler, method, permission, maxBodyBytes);
        }

        // Typed shortcuts to get omni settings from the global settings manager
        public async Task<bool> GetBoolOmniSetting(string name, bool defaultValue = false, bool sensitive = false, bool askKlivesForFulfillment = false)
        {
            var res = await ExecuteServiceMethod<OmniGlobalSettingsManager>("GetBoolOmniSetting", name, defaultValue, sensitive, askKlivesForFulfillment, this.serviceID, this.name);
            if (res == null) return defaultValue;
            return (bool)res;
        }

        public async Task<int> GetIntOmniSetting(string name, int defaultValue = 0, bool sensitive = false, bool askKlivesForFulfillment = false)
        {
            var res = await ExecuteServiceMethod<OmniGlobalSettingsManager>("GetIntOmniSetting", name, defaultValue, sensitive, askKlivesForFulfillment, this.serviceID, this.name);
            if (res == null) return defaultValue;
            return (int)res;
        }

        public async Task<string> GetStringOmniSetting(string name, string defaultValue = null, bool sensitive = false, bool askKlivesForFulfillment = false)
        {
            var res = await ExecuteServiceMethod<OmniGlobalSettingsManager>("GetStringOmniSetting", name, defaultValue, sensitive, askKlivesForFulfillment, this.serviceID, this.name);
            return res as string ?? defaultValue;
        }

        public async Task<string> GetDropdownOmniSetting(string name, string defaultValue, IEnumerable<string> dropdownOptions, bool sensitive = false, bool askKlivesForFulfillment = false)
        {
            var res = await ExecuteServiceMethod<OmniGlobalSettingsManager>("GetDropdownOmniSetting", name, defaultValue, dropdownOptions, sensitive, askKlivesForFulfillment, this.serviceID, this.name);
            return res as string ?? defaultValue;
        }

        public async Task<List<string>> GetStringListOmniSetting(string name, IEnumerable<string> defaultValue = null, bool sensitive = false, bool askKlivesForFulfillment = false)
        {
            var res = await ExecuteServiceMethod<OmniGlobalSettingsManager>("GetStringListOmniSetting", name, defaultValue, sensitive, askKlivesForFulfillment, this.serviceID, this.name);
            return res as List<string> ?? (defaultValue?.ToList() ?? new List<string>());
        }

        public async Task<bool> SetStringListOmniSetting(string name, IEnumerable<string> values)
        {
            var res = await ExecuteServiceMethod<OmniGlobalSettingsManager>("SetStringListOmniSetting", name, values, this.serviceID, this.name);
            return res is bool b && b;
        }

        public async Task<bool> AddToStringListOmniSetting(string name, string entry)
        {
            var res = await ExecuteServiceMethod<OmniGlobalSettingsManager>("AddToStringListOmniSetting", name, entry, this.serviceID, this.name);
            return res is bool b && b;
        }

        public async Task<bool> RemoveFromStringListOmniSetting(string name, string entry)
        {
            var res = await ExecuteServiceMethod<OmniGlobalSettingsManager>("RemoveFromStringListOmniSetting", name, entry, this.serviceID, this.name);
            return res is bool b && b;
        }

        // Backwards-compatible generic getter that returns string representation
        public async Task<string> GetOmniSetting(string name, OmniSettingType type, bool sensitive = false, bool askKlivesForFulfillment = false)
        {
            switch (type)
            {
                case OmniSettingType.Bool:
                    var b = await GetBoolOmniSetting(name, defaultValue: false, sensitive: sensitive, askKlivesForFulfillment: askKlivesForFulfillment);
                    return b.ToString();
                case OmniSettingType.Int:
                    var i = await GetIntOmniSetting(name, defaultValue: 0, sensitive: sensitive, askKlivesForFulfillment: askKlivesForFulfillment);
                    return i.ToString();
                case OmniSettingType.Dropdown:
                case OmniSettingType.String:
                default:
                    return await GetStringOmniSetting(name, defaultValue: null, sensitive: sensitive, askKlivesForFulfillment: askKlivesForFulfillment);
            }
        }

        //intialise OmniService, don't actually use this here this class is meant to be a "template" to derive from.
        public OmniService(string name, ThreadAnteriority anteriority) : this()
        {
            this.serviceID = RandomGeneration.GenerateRandomLengthOfNumbers(8);
            this.name = name;
            this.threadAnteriority = anteriority;
        }

        //DO NOT USE THIS (outside of this class)!!
        private Action<object> Convert<T>(Action<T> myActionT)
        {
            if (myActionT == null) return null;
            else return new Action<object>(o => myActionT((T)o));
        }
        public void ServiceStart()
        {
            Interlocked.Exchange(ref fatalExceptionHandled, 0);
            ServiceQuitRequest = new Action(() => { });
            if (string.IsNullOrEmpty(name))
            {
                name = "Deduced Service " + this.GetType().Name;
                threadAnteriority = ThreadAnteriority.Low;
                ServiceLog("Service is unnamed, so filling in deduced name.");
            }
            if (ServiceActive)
            {
                ServiceLog("Service is already active.");
            }
            else
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancellationToken.Dispose();
                    cancellationToken = new CancellationTokenSource();
                }
                //serviceTask = Task.Run(ServiceMain, cancellationToken.Token);
                serviceUptime = Stopwatch.StartNew();
                int generation = serviceGeneration + 1;
                serviceThread = new Thread(() =>
                {
                    var previousContext = SynchronizationContext.Current;
                    var serviceExceptionContext = new ServiceExceptionSynchronizationContext(ex => HandleUnhandledServiceException(ex, generation));
                    SynchronizationContext.SetSynchronizationContext(serviceExceptionContext);
                    // Everything this service goes on to do, on any thread, is counted as its own.
                    WorkMeter.Enter(WorkMeter.TagFor(name));
                    // An agent's script may have restarted it; what a service does from here on is its own work, not the script's.
                    AgentCode.Leave();
                    try
                    {
                        try
                        {
                            ServiceMain(); Task.Delay(-1).Wait();
                        }
                        catch (ThreadInterruptedException)
                        {
                            // A restart may already have started a new thread; only the current run may clear the flag.
                            MarkRunStopped(generation);
                        }
                    }
                    catch (Exception ex)
                    {
                        HandleUnhandledServiceException(ex, generation);
                    }
                    finally
                    {
                        SynchronizationContext.SetSynchronizationContext(previousContext);
                    }
                });
                serviceThread.Name = "OmniServiceThread_" + name;
                // Set ServiceActive = true BEFORE starting the thread.
                // Otherwise a fast-completing ServiceMain (e.g. OmniStartupManager) can call
                // TerminateService() (which sets ServiceActive = false) before this line runs,
                // and we'd then overwrite it back to true permanently, hanging startup.
                lock (runStateLock)
                {
                    serviceGeneration = generation;
                    ServiceActive = true;
                }
                serviceThread.Priority = PriorityOf(threadAnteriority);
                serviceThread.Start();
                ServiceLog("Started service.");
            }
        }

        /// <summary>
        /// The Windows priority of a service's own thread. Low gets the same as Standard: no thread of this process
        /// may run below normal. On a full processor such a thread gets no turn for seconds, and if it was stopped
        /// while running code or holding a lock, every garbage collection, or everyone who needs that lock, waits
        /// for it (measured: 2 to 5 seconds, against at most 0.3 at normal priority).
        /// </summary>
        internal static ThreadPriority PriorityOf(ThreadAnteriority anteriority) => anteriority switch
        {
            ThreadAnteriority.High => ThreadPriority.AboveNormal,
            ThreadAnteriority.Critical => ThreadPriority.Highest,
            _ => ThreadPriority.Normal,
        };

        //Meant to intentionally be overridden by child classes
        protected virtual void ServiceMain() { }

        protected void CatchError(Exception ex)
        {
            //Replace with proper error handling.
            ServiceLogError(new Exception($"ERROR! Task {name} has crashed due to: " + ex.Message.ToString()));
        }

        /// <summary>Marks the service stopped, unless the given run has since been replaced by a restart.</summary>
        private bool MarkRunStopped(int generation)
        {
            lock (runStateLock)
            {
                if (generation != serviceGeneration)
                {
                    return false;
                }
                ServiceActive = false;
                return true;
            }
        }

        private void HandleUnhandledServiceException(Exception ex, int generation)
        {
            if (!MarkRunStopped(generation))
            {
                // Left over from a run that has since been restarted: record it, but leave the current run alone.
                try { ServiceLogError(ex, $"Unhandled error from a previous run of {name} service.").GetAwaiter().GetResult(); } catch { }
                return;
            }

            if (ex is ThreadInterruptedException)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref fatalExceptionHandled, 1, 0) != 0)
            {
                return;
            }

            try
            {
                ServiceLogError(ex, $"Unhandled error caught in {name} service.").GetAwaiter().GetResult();
            }
            catch { }

            try
            {
                var discordService = serviceManager?.GetKliveBotDiscordService().GetAwaiter().GetResult();
                discordService?.SendMessageToKlives(KliveBotDiscord.MakeSimpleEmbed($"Unhandled error caught in {name} service!",
                    new ErrorInformation(ex).FullFormattedMessage, DSharpPlus.Entities.DiscordColor.Red)).GetAwaiter().GetResult();
            }
            catch { }

            // Reporting can take a while; a restart in the meantime means there is nothing left to clean up.
            if (!MarkRunStopped(generation))
            {
                return;
            }

            try
            {
                TerminateService().GetAwaiter().GetResult();
            }
            catch { }

            if (threadAnteriority == ThreadAnteriority.Critical)
            {
                try
                {
                    Task.Run(async () =>
                    {
                        await Task.Delay(2000);
                        await ServiceLog($"Service {name} is Critical, restarting after crash...");
                        ServiceStart();
                    });
                }
                catch { }
            }
        }

        public OmniService()
        {
            cancellationToken = new CancellationTokenSource();
        }

        public async Task<bool> TerminateService()
        {
            try
            {
                if (!ServiceActive && (serviceThread == null || !serviceThread.IsAlive))
                {
                    return true;
                }

                // A restart can replace the thread during the wait below; only this one is to be stopped.
                var stoppingThread = serviceThread;
                ServiceActive = false;
                try { cancellationToken.Cancel(); } catch { }
                ServiceQuitRequest?.Invoke();
                await Task.Delay(500);
                await ServiceLog("Ending " + name + " service.");
                GC.Collect();
                if (stoppingThread != null && stoppingThread.IsAlive && Thread.CurrentThread.ManagedThreadId != stoppingThread.ManagedThreadId)
                {
                    stoppingThread.Interrupt();
                }
                if (ReferenceEquals(stoppingThread, serviceThread))
                {
                    serviceUptime = new Stopwatch();
                }
                return true;
            }
            catch (Exception ex)
            {
                CatchError(ex);
                return false;
            }
        }

        public async Task<bool> RestartService()
        {
            await restartGate.WaitAsync();
            try
            {
                await TerminateService();
                //Bit odd
                ServiceStart();
                return true;
            }
            catch (Exception ex)
            {
                CatchError(ex);
                return false;
            }
            finally
            {
                restartGate.Release();
            }
        }

        MethodInfo? ResolveMethod(Type target, string name, BindingFlags flags, object?[] args)
        {
            var candidates = target.GetMethods(flags).Where(m => m.Name == name && m.GetParameters().Length == args.Length);
            foreach (var m in candidates)
            {
                var ps = m.GetParameters();
                bool ok = true;
                for (int i = 0; i < ps.Length; i++)
                {
                    var pType = ps[i].ParameterType;
                    var a = args[i];
                    if (a == null)
                    {
                        if (pType.IsValueType && Nullable.GetUnderlyingType(pType) == null) { ok = false; break; }
                    }
                    else
                    {
                        if (!pType.IsAssignableFrom(a.GetType()))
                        {
                            ok = false; break;
                        }
                    }
                }
                if (ok) return m;
            }
            return null;
        }

        private sealed class ServiceExceptionSynchronizationContext : SynchronizationContext
        {
            private readonly Action<Exception> exceptionHandler;

            public ServiceExceptionSynchronizationContext(Action<Exception> exceptionHandler)
            {
                this.exceptionHandler = exceptionHandler;
            }

            public override void Post(SendOrPostCallback d, object? state)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        d(state);
                    }
                    catch (Exception ex)
                    {
                        exceptionHandler(ex);
                    }
                });
            }

            public override void Send(SendOrPostCallback d, object? state)
            {
                try
                {
                    d(state);
                }
                catch (Exception ex)
                {
                    exceptionHandler(ex);
                }
            }
        }
    }
}
