using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System.Threading;

namespace Omnipotent.Services.KliveAgent.Models
{
    [JsonConverter(typeof(StringEnumConverter))]
    public enum AgentMessageRole
    {
        User,
        Agent,
        System,
        Script
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum AgentSourceChannel
    {
        API,
        Discord
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum AgentTaskStatus
    {
        Running,
        Completed,
        Cancelled,
        Failed,
        /// <summary>A process restart interrupted work whose side effects cannot be replayed safely.</summary>
        Interrupted
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum AgentCapabilityPermissionTier
    {
        Safe,
        Moderate,
        Dangerous
    }

    public class AgentCapabilityParameterDefinition
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("type")]
        public string Type { get; set; } = "string";

        [JsonProperty("description")]
        public string Description { get; set; } = string.Empty;

        [JsonProperty("required")]
        public bool Required { get; set; }

        [JsonProperty("defaultValue")]
        public object? DefaultValue { get; set; }
    }

    public class AgentCapabilityDefinition
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("displayName")]
        public string DisplayName { get; set; } = string.Empty;

        [JsonProperty("category")]
        public string Category { get; set; } = string.Empty;

        [JsonProperty("description")]
        public string Description { get; set; } = string.Empty;

        [JsonProperty("permissionTier")]
        public AgentCapabilityPermissionTier PermissionTier { get; set; }

        [JsonProperty("requiresConfirmation")]
        public bool RequiresConfirmation { get; set; }

        [JsonProperty("confirmationMessage")]
        public string? ConfirmationMessage { get; set; }

        [JsonProperty("parameters")]
        public List<AgentCapabilityParameterDefinition> Parameters { get; set; } = new();

        [JsonProperty("tags")]
        public List<string> Tags { get; set; } = new();

        [JsonProperty("exampleInvocation")]
        public string? ExampleInvocation { get; set; }
    }

    public class AgentCapabilityInvocationRequest
    {
        [JsonProperty("capability")]
        public string Capability { get; set; } = string.Empty;

        [JsonProperty("arguments")]
        public Dictionary<string, object?> Arguments { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        [JsonProperty("confirmed")]
        public bool Confirmed { get; set; }
    }

    public class AgentCapabilityExecutionRequest : AgentCapabilityInvocationRequest
    {
        [JsonProperty("capabilityName")]
        public string CapabilityName
        {
            get => Capability;
            set => Capability = value;
        }
    }

    public class AgentCapabilityExecutionContext
    {
        [JsonProperty("conversationId")]
        public string? ConversationId { get; set; }

        [JsonProperty("senderName")]
        public string? SenderName { get; set; }

        [JsonProperty("sourceChannel")]
        public AgentSourceChannel SourceChannel { get; set; } = AgentSourceChannel.API;

        [JsonProperty("confirmed")]
        public bool Confirmed { get; set; }

        [JsonProperty("hasElevatedPermissions")]
        public bool HasElevatedPermissions { get; set; }
    }

    public class AgentCapabilityInvocationResult
    {
        [JsonProperty("capability")]
        public string Capability { get; set; } = string.Empty;

        [JsonProperty("success")]
        public bool Success { get; set; }

        [JsonProperty("message")]
        public string Message { get; set; } = string.Empty;

        [JsonProperty("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonProperty("permissionTier")]
        public AgentCapabilityPermissionTier PermissionTier { get; set; }

        [JsonProperty("requiresConfirmation")]
        public bool RequiresConfirmation { get; set; }

        [JsonProperty("confirmationMessage")]
        public string? ConfirmationMessage { get; set; }

        [JsonProperty("data")]
        public object? Data { get; set; }

        [JsonProperty("durationMs")]
        public long DurationMs { get; set; }
    }

    public class AgentCapabilityExecutionResult : AgentCapabilityInvocationResult
    {
    }

    public class AgentCapabilityInvocationContext
    {
        [JsonProperty("conversationId")]
        public string? ConversationId { get; set; }

        [JsonProperty("senderName")]
        public string? SenderName { get; set; }

        [JsonProperty("sourceChannel")]
        public AgentSourceChannel SourceChannel { get; set; }

        [JsonProperty("confirmed")]
        public bool Confirmed { get; set; }

        [JsonProperty("hasElevatedPermissions")]
        public bool HasElevatedPermissions { get; set; }
    }

    public class AgentServiceStatusSummary
    {
        [JsonProperty("serviceName")]
        public string ServiceName { get; set; } = string.Empty;

        [JsonProperty("serviceType")]
        public string ServiceType { get; set; } = string.Empty;

        [JsonProperty("isActive")]
        public bool IsActive { get; set; }

        [JsonProperty("uptime")]
        public TimeSpan Uptime { get; set; }

        [JsonProperty("uptimeHumanized")]
        public string UptimeHumanized { get; set; } = string.Empty;
    }

    public class AgentMessage
    {
        [JsonProperty("messageId")]
        public string MessageId { get; set; } = Guid.NewGuid().ToString("N");

        /// <summary>The durable chat run that produced/accepted this message. Null on legacy history.</summary>
        [JsonProperty("requestId")]
        public string? RequestId { get; set; }

        [JsonProperty("role")]
        public AgentMessageRole Role { get; set; }

        [JsonProperty("content")]
        public string Content { get; set; }

        [JsonProperty("attachments")]
        public List<AgentAttachment> Attachments { get; set; } = new();

        [JsonProperty("timestamp")]
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;

        /// <summary>Legacy single-script slot. Kept for back-compat deserialization of older
        /// conversation files; new turns populate <see cref="ScriptResults"/> instead.</summary>
        [JsonProperty("scriptResult")]
        public AgentScriptResult ScriptResult { get; set; }

        /// <summary>Every script the agent wrote+ran while producing this turn (in order), with
        /// their outputs/errors. Lets the agent see its own prior code+outputs on later turns and
        /// lets the UI replay them when a past conversation is reloaded.</summary>
        [JsonProperty("scriptResults")]
        public List<AgentScriptResult> ScriptResults { get; set; }

        [JsonProperty("senderName")]
        public string SenderName { get; set; }

        /// <summary>running | completed | cancelled | failed | interrupted. Primarily useful on the
        /// user message, which is persisted before the agent starts so a reload never loses it.</summary>
        [JsonProperty("deliveryStatus")]
        public string? DeliveryStatus { get; set; }

        /// <summary>On an agent message from a v2 run: how the goal ended (done, partial, blocked, failed,
        /// needs_you, stopped). Kept here so a conversation opened later still shows it after the run record is gone.</summary>
        [JsonProperty("outcome", NullValueHandling = NullValueHandling.Ignore)]
        public string? Outcome { get; set; }
    }

    public class AgentConversation
    {
        [JsonIgnore]
        public object SyncRoot { get; } = new();

        [JsonProperty("conversationId")]
        public string ConversationId { get; set; } = Guid.NewGuid().ToString("N");

        [JsonProperty("messages")]
        public List<AgentMessage> Messages { get; set; } = new();

        [JsonProperty("lastUpdated")]
        public DateTime LastUpdated { get; set; } = DateTime.UtcNow;

        [JsonProperty("sourceChannel")]
        public AgentSourceChannel SourceChannel { get; set; }

        /// <summary>The engine this conversation's turns run on: "v1", "v2", or null for the KliveAgent_Engine
        /// setting. Lets Klives try v2 in one chat (and the goal suite run each engine) without switching all of them.</summary>
        [JsonProperty("engine", NullValueHandling = NullValueHandling.Ignore)]
        public string? Engine { get; set; }
    }

    public class AgentScriptResult
    {
        [JsonProperty("code")]
        public string Code { get; set; }

        [JsonProperty("output")]
        public string Output { get; set; }

        [JsonProperty("success")]
        public bool Success { get; set; }

        [JsonProperty("errorMessage")]
        public string ErrorMessage { get; set; }

        [JsonProperty("executionTimeMs")]
        public long ExecutionTimeMs { get; set; }

        /// <summary>Whether the result may hold text other people wrote (<see cref="KliveAgentOutsideContent.ShowedOutsideText"/>).</summary>
        [JsonProperty("outsideText", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool OutsideText { get; set; }

        /// <summary>How long compiling took, repairs included. Null on records from before 2026-11-11.</summary>
        [JsonProperty("compileMs", NullValueHandling = NullValueHandling.Ignore)]
        public long? CompileMs { get; set; }

        /// <summary>How long the script waited for the script engine to finish starting (first scripts after a
        /// restart only), kept out of <see cref="CompileMs"/>. Null when the engine was already up.</summary>
        [JsonProperty("hostWaitMs", NullValueHandling = NullValueHandling.Ignore)]
        public long? HostWaitMs { get; set; }

        /// <summary>How long the compiled script ran. Null when nothing ran.</summary>
        [JsonProperty("runMs", NullValueHandling = NullValueHandling.Ignore)]
        public long? RunMs { get; set; }

        /// <summary>How long the script waited for its session (an earlier script still holding it). Null when
        /// it did not wait, or on records from before 2026-11-29.</summary>
        [JsonProperty("queueMs", NullValueHandling = NullValueHandling.Ignore)]
        public long? QueueMs { get; set; }

        /// <summary>How long describing the result or the error took after the run. Null on records from before
        /// 2026-11-29. On 29 Nov one error took 147 s here while the script itself ran 325 ms.</summary>
        [JsonProperty("formatMs", NullValueHandling = NullValueHandling.Ignore)]
        public long? FormatMs { get; set; }

        /// <summary>True for the first script a session compiled (the one that used to be slow).</summary>
        [JsonProperty("coldStart", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool ColdStart { get; set; }

        /// <summary>"compile" | "runtime" | "timeout" | "compile-timeout" | "stopped"; null on success.</summary>
        [JsonProperty("failureKind", NullValueHandling = NullValueHandling.Ignore)]
        public string? FailureKind { get; set; }

        /// <summary>Fixes the engine made before running (see KliveAgentScriptRepair). <see cref="Code"/>
        /// stays what the model wrote; <see cref="ExecutedCode"/> is what ran.</summary>
        [JsonProperty("repairs", NullValueHandling = NullValueHandling.Ignore)]
        public List<string>? Repairs { get; set; }

        [JsonProperty("executedCode", NullValueHandling = NullValueHandling.Ignore)]
        public string? ExecutedCode { get; set; }

        /// <summary>What this script left in the session ("new variables: …"), for the model's next step
        /// only. Not stored: it describes a session that is gone by the time history is read back.</summary>
        [JsonIgnore]
        public string? SessionNote { get; set; }
    }

    /// <summary>
    /// Flat, scalar-only snapshot of KliveAgent's own run statistics. Every field is a primitive, so it
    /// serializes cleanly at any JSON depth (no object cycles / depth-exhaustion, unlike the nested
    /// GetAgentStats() shape) and can be dot-accessed directly. Returned by GetAgentStatsSummary().
    /// </summary>
    public class AgentStatsSummary
    {
        public string TodayUtcDate { get; set; } = "";
        public long LifetimeScriptsRun { get; set; }
        public long LifetimeScriptFailures { get; set; }
        public double LifetimeScriptFailureRatePct { get; set; }
        public double LifetimeScriptSuccessRatePct { get; set; }
        public long TodayScriptsRun { get; set; }
        public long TodayScriptFailures { get; set; }
        public long TodayMessages { get; set; }
        public long TodayPromptTokens { get; set; }
        public long TodayCompletionTokens { get; set; }
        public long TodayTotalTokens { get; set; }
        public long TodayIterations { get; set; }
        public double TodayEstimatedCostUsd { get; set; }
        public long LifetimeMessages { get; set; }
        public long LifetimeIterations { get; set; }
        public double AvgIterationsPerMessage { get; set; }
        public long LifetimePromptTokens { get; set; }
        public long LifetimeCompletionTokens { get; set; }
        public double EstimatedCostUsd { get; set; }
        public long CapabilityCalls { get; set; }
        public double CapabilitySuccessRatePct { get; set; }
        public long MemorySaves { get; set; }
        public long MemoryRecalls { get; set; }
    }

    /// <summary>Flat failure breakdown for the agent's own script runs. TopErrorCodes is a shallow list
    /// of {Code, Count} pairs (depth 2), safe to JSON-serialize. Returned by GetScriptFailureBreakdown().</summary>
    public class AgentScriptFailureBreakdown
    {
        public long TotalScripts { get; set; }
        public long TotalFailures { get; set; }
        public double FailureRatePct { get; set; }
        public long CompileFailures { get; set; }
        public long RuntimeFailures { get; set; }
        /// <summary>Failures counted in TotalFailures that carry no error code.</summary>
        public long UncategorizedFailures { get; set; }
        public List<ErrorCodeCount> TopErrorCodes { get; set; } = new();
    }

    public class ErrorCodeCount
    {
        public string Code { get; set; } = "";
        public long Count { get; set; }
    }

    public class AgentTypeSchema
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("fullName")]
        public string? FullName { get; set; }

        [JsonProperty("baseType")]
        public string? BaseType { get; set; }

        [JsonProperty("interfaces")]
        public List<string> Interfaces { get; set; } = new();

        [JsonProperty("methods")]
        public List<AgentTypeMethodSchema> Methods { get; set; } = new();

        [JsonProperty("properties")]
        public List<AgentTypePropertySchema> Properties { get; set; } = new();

        [JsonProperty("fields")]
        public List<AgentTypeFieldSchema> Fields { get; set; } = new();
    }

    public class AgentTypeMethodSchema
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("declaringType")]
        public string DeclaringType { get; set; } = string.Empty;

        [JsonProperty("returnType")]
        public string ReturnType { get; set; } = string.Empty;

        /// <summary>Full, ready-to-call signature, e.g.
        /// "SendMessageToChannel(ulong guildId, ulong channelId, DiscordMessageBuilder builder) -> Task&lt;DiscordMessage&gt;".
        /// Reachable directly from GetTypeSchema so callers never need a per-method GetMethodDocumentation round-trip.</summary>
        [JsonProperty("signature")]
        public string Signature { get; set; } = string.Empty;

        [JsonProperty("isStatic")]
        public bool IsStatic { get; set; }

        [JsonProperty("parameters")]
        public List<AgentTypeParameterSchema> Parameters { get; set; } = new();
    }

    public class AgentTypeParameterSchema
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("type")]
        public string Type { get; set; } = string.Empty;

        /// <summary>Alias for <see cref="Type"/>. Lets scripts that naturally reach for
        /// <c>p.ParameterType</c> compile (a common, previously-fatal guess). Not serialized.</summary>
        [JsonIgnore]
        public string ParameterType => Type;

        [JsonProperty("hasDefaultValue")]
        public bool HasDefaultValue { get; set; }

        [JsonProperty("defaultValue")]
        public string? DefaultValue { get; set; }
    }

    public class AgentTypePropertySchema
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("declaringType")]
        public string DeclaringType { get; set; } = string.Empty;

        [JsonProperty("type")]
        public string Type { get; set; } = string.Empty;

        [JsonProperty("canRead")]
        public bool CanRead { get; set; }

        [JsonProperty("canWrite")]
        public bool CanWrite { get; set; }

        [JsonProperty("isStatic")]
        public bool IsStatic { get; set; }
    }

    public class AgentTypeFieldSchema
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("declaringType")]
        public string DeclaringType { get; set; } = string.Empty;

        [JsonProperty("type")]
        public string Type { get; set; } = string.Empty;

        [JsonProperty("isStatic")]
        public bool IsStatic { get; set; }
    }

    /// <summary>A single member (field/property/method) of a live object, returned by
    /// GetObjectMembers so scripts can LINQ over it inline (filter, pick, call) without
    /// JSON-serializing-and-splitting a string blob.</summary>
    public class AgentObjectMember
    {
        /// <summary>"field" | "property" | "method"</summary>
        [JsonProperty("kind")]
        public string Kind { get; set; } = string.Empty;

        /// <summary>Compatibility alias retained for scripts that use the conventional reflection name.</summary>
        [JsonProperty("memberType")]
        public string MemberType => Kind;

        /// <summary>"public" | "private"</summary>
        [JsonProperty("visibility")]
        public string Visibility { get; set; } = string.Empty;

        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Field/property type, or a method's return type.</summary>
        [JsonProperty("type")]
        public string Type { get; set; } = string.Empty;

        /// <summary>Compatibility alias for the declared field/property/return type.</summary>
        [JsonProperty("typeName")]
        public string TypeName => Type;

        /// <summary>For methods: the full callable signature. Null for fields/properties.</summary>
        [JsonProperty("signature")]
        public string? Signature { get; set; }

        [JsonProperty("isStatic")]
        public bool IsStatic { get; set; }

        /// <summary>For FIELDS read off a live object: whether the current value is null. Null = not probed
        /// (methods, and properties — whose getters are skipped to avoid side effects).</summary>
        [JsonProperty("isNull")]
        public bool? IsNull { get; set; }

        /// <summary>For FIELDS with a non-null live value whose runtime type differs from the declared type:
        /// the actual runtime type name. Null otherwise.</summary>
        [JsonProperty("runtimeType")]
        public string? RuntimeType { get; set; }

        /// <summary>Best-effort string of the member's live VALUE at discovery time (fields and simple
        /// parameterless property getters; truncated, side-effect-guarded). Null = method, unreadable, or a
        /// getter that threw. Lets a script read <c>m.Value</c> directly instead of a follow-up
        /// CallObjectMethod("get_X") per member — which is exactly the pattern that bloated long runs.</summary>
        [JsonProperty("value")]
        public string? Value { get; set; }

        public override string ToString()
        {
            if (Signature != null) return Signature;
            var state = Value != null ? $" = {Value}"
                : IsNull == true ? " = null"
                : (RuntimeType != null ? $" = {RuntimeType}" : string.Empty);
            return $"{Kind} {Type} {Name}{state}";
        }
    }

    /// <summary>A single entry from ListDataDirectory — a file or folder in a runtime data directory.
    /// Scalars only, safe to serialize.</summary>
    public class AgentFileEntry
    {
        public string Name { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public bool IsDirectory { get; set; }
        public long SizeBytes { get; set; }
        public DateTime LastModifiedUtc { get; set; }

        public override string ToString() =>
            IsDirectory ? $"[DIR]  {Name}/" : $"[FILE] {Name} ({SizeBytes:N0} bytes, {LastModifiedUtc:yyyy-MM-dd})";
    }

    public class ServiceInfo
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("typeName")]
        public string TypeName { get; set; } = string.Empty;

        [JsonProperty("uptime")]
        public string Uptime { get; set; } = string.Empty;

        public override string ToString() => $"{TypeName} (\"{Name}\", uptime: {Uptime})";
    }

    public class ProjectClassInfo
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("fullName")]
        public string FullName { get; set; } = string.Empty;

        [JsonProperty("namespace")]
        public string Namespace { get; set; } = string.Empty;

        [JsonProperty("relativePath")]
        public string RelativePath { get; set; } = string.Empty;

        [JsonProperty("lineNumber")]
        public int LineNumber { get; set; }

        [JsonProperty("kind")]
        public string Kind { get; set; } = "class";

        [JsonProperty("summary")]
        public string? Summary { get; set; }

        public override string ToString() => $"{FullName} ({RelativePath}:{LineNumber})";
    }

    public class ProjectParameterDocumentation
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("type")]
        public string Type { get; set; } = string.Empty;

        [JsonProperty("hasDefaultValue")]
        public bool HasDefaultValue { get; set; }

        [JsonProperty("defaultValue")]
        public string? DefaultValue { get; set; }

        [JsonProperty("documentation")]
        public string? Documentation { get; set; }
    }

    public class ProjectMethodDocumentation
    {
        [JsonProperty("typeName")]
        public string TypeName { get; set; } = string.Empty;

        [JsonProperty("methodName")]
        public string MethodName { get; set; } = string.Empty;

        [JsonProperty("signature")]
        public string Signature { get; set; } = string.Empty;

        [JsonProperty("summary")]
        public string? Summary { get; set; }

        [JsonProperty("returns")]
        public string? Returns { get; set; }

        [JsonProperty("relativePath")]
        public string RelativePath { get; set; } = string.Empty;

        [JsonProperty("lineNumber")]
        public int LineNumber { get; set; }

        [JsonProperty("parameters")]
        public List<ProjectParameterDocumentation> Parameters { get; set; } = new();

        public override string ToString() => Signature;
    }

    public class AgentBackgroundTaskInfo
    {
        [JsonProperty("taskId")]
        public string TaskId { get; set; } = Guid.NewGuid().ToString("N");

        [JsonProperty("description")]
        public string Description { get; set; }

        [JsonProperty("code")]
        public string Code { get; set; }

        [JsonProperty("status")]
        public AgentTaskStatus Status { get; set; } = AgentTaskStatus.Running;

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [JsonProperty("completedAt")]
        public DateTime? CompletedAt { get; set; }

        [JsonProperty("result")]
        public string Result { get; set; }

        [JsonProperty("errorMessage")]
        public string ErrorMessage { get; set; }
    }

    /// <summary>
    /// A future intention — KliveAgent's prospective memory. At the due time the scheduler fires a
    /// FULL agent turn carrying <see cref="Instruction"/>, so the agent acts (with all its tools)
    /// rather than merely being reminded. One-shot tasks keep their record after firing (Enabled
    /// false) as an audit trail; recurring tasks advance DueAtUtc past now after each firing.
    /// </summary>
    public class AgentScheduledTask
    {
        [JsonProperty("id")]
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        /// <summary>What to do when the task fires — phrased as an instruction to the agent's future self.</summary>
        [JsonProperty("instruction")]
        public string Instruction { get; set; } = "";

        [JsonProperty("dueAtUtc")]
        public DateTime DueAtUtc { get; set; }

        /// <summary>Null = one-shot. Otherwise the task re-fires every interval (min 5 minutes).</summary>
        [JsonProperty("repeatEvery")]
        public TimeSpan? RepeatEvery { get; set; }

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        /// <summary>Conversation the task was scheduled from; the firing turn runs there for continuity.</summary>
        [JsonProperty("conversationId")]
        public string ConversationId { get; set; }

        /// <summary>False once a one-shot has fired or the task was cancelled.</summary>
        [JsonProperty("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonProperty("lastFiredAt")]
        public DateTime? LastFiredAt { get; set; }

        [JsonProperty("firedCount")]
        public int FiredCount { get; set; }

        /// <summary>Truncated final answer of the most recent firing (or "cancelled").</summary>
        [JsonProperty("lastOutcome")]
        public string LastOutcome { get; set; }

        /// <summary>Who asked for the task: the sender of the run that scheduled it (a profile name, or a
        /// channel such as "Klives" on Discord). Null on tasks saved before this was recorded.</summary>
        [JsonProperty("createdBy")]
        public string? CreatedBy { get; set; }

        /// <summary>The profile behind <see cref="CreatedBy"/>, when it is one. The task is switched off at
        /// fire time once that profile is gone or no longer has kliveagent.chat.use.</summary>
        [JsonProperty("createdByProfileId")]
        public string? CreatedByProfileId { get; set; }

        /// <summary>A recurring task stops after this instant (null = no end date).</summary>
        [JsonProperty("endsAtUtc")]
        public DateTime? EndsAtUtc { get; set; }

        /// <summary>A recurring task stops after this many firings (null = no limit).</summary>
        [JsonProperty("maxFires")]
        public int? MaxFires { get; set; }

        /// <summary>The kinds of action (delete, money, message, cancel) it may take when it fires, given when it was
        /// made by whoever made it; its text is never read for permission. Null only on tasks saved before this was
        /// recorded, which keep what their words allowed then.</summary>
        [JsonProperty("allowedActions")]
        public List<string>? AllowedActions { get; set; }

        /// <summary>Whether Klives wrote the instruction himself, rather than an agent run putting it in its own words.</summary>
        [JsonProperty("writtenByKlives")]
        public bool WrittenByKlives { get; set; }
    }

    public class AgentMemoryEntry
    {
        [JsonProperty("id")]
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        [JsonProperty("content")]
        public string Content { get; set; }

        /// <summary>"general" (default) or "shortcut" (reusable how-to recipe)</summary>
        [JsonProperty("memoryType")]
        public string MemoryType { get; set; } = "general";

        /// <summary>Short human-readable title, mainly used for shortcuts.</summary>
        [JsonProperty("title")]
        public string Title { get; set; }

        [JsonProperty("tags")]
        public List<string> Tags { get; set; } = new();

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [JsonProperty("source")]
        public string Source { get; set; } // "agent" or "user"

        [JsonProperty("importance")]
        public int Importance { get; set; } = 1; // 1-5 scale
    }

    public class AgentChatRequest
    {
        [JsonProperty("message")]
        public string Message { get; set; }

        [JsonProperty("conversationId")]
        public string ConversationId { get; set; }

        /// <summary>Stable ID generated once by the client. Retrying an ambiguous POST with the same
        /// value returns the original run instead of executing the message twice.</summary>
        [JsonProperty("clientMessageId")]
        public string? ClientMessageId { get; set; }

        [JsonProperty("attachmentIds")]
        public List<string> AttachmentIds { get; set; } = new();

        /// <summary>The page's per-chat engine switch: "v1", "v2" or "default". Pins the conversation (a new one
        /// included) before the message runs; absent leaves the conversation's choice as it is.</summary>
        [JsonProperty("engine")]
        public string? Engine { get; set; }
    }

    public class AgentAttachment
    {
        [JsonProperty("id")] public string Id { get; set; } = "";
        [JsonProperty("conversationId")] public string ConversationId { get; set; } = "";
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("mimeType")] public string MimeType { get; set; } = "application/octet-stream";
        [JsonProperty("size")] public long Size { get; set; }
        [JsonProperty("createdAt")] public DateTime CreatedAt { get; set; }
    }

    public class AgentChatResponse
    {
        [JsonProperty("response")]
        public string Response { get; set; }

        [JsonProperty("conversationId")]
        public string ConversationId { get; set; }

        [JsonProperty("clientMessageId")]
        public string? ClientMessageId { get; set; }

        [JsonProperty("scriptsExecuted")]
        public List<AgentScriptResult> ScriptsExecuted { get; set; } = new();

        /// <summary>How a v2 run ended: done | partial | blocked | failed | needs_you | stopped. Null from the v1
        /// engine, where a reply was the end whatever it said. <see cref="Success"/> is true only for done.</summary>
        [JsonProperty("outcome", NullValueHandling = NullValueHandling.Ignore)]
        public string? Outcome { get; set; }

        [JsonProperty("success")]
        public bool Success { get; set; }

        [JsonProperty("errorMessage")]
        public string ErrorMessage { get; set; }

        [JsonProperty("promptTokens")]
        public int PromptTokens { get; set; }

        [JsonProperty("completionTokens")]
        public int CompletionTokens { get; set; }

        [JsonProperty("iterations")]
        public int Iterations { get; set; }

        [JsonProperty("isPending")]
        public bool IsPending { get; set; }

        [JsonProperty("pendingRequestId")]
        public string PendingRequestId { get; set; }

        /// <summary>True when this message was attached to the already-running turn as steering rather
        /// than starting a second, conflicting run in the same conversation.</summary>
        [JsonProperty("wasSteering")]
        public bool WasSteering { get; set; }

        /// <summary>A scheduled task or a research run was not started because its conversation has a run working in it.</summary>
        [JsonIgnore]
        public bool ConversationBusy { get; set; }

        [JsonProperty("acceptedMessageId")]
        public string? AcceptedMessageId { get; set; }

        /// <summary>A copy carrying every field (the lists are shared), so a copy cannot miss one added later.</summary>
        public AgentChatResponse ShallowCopy() => (AgentChatResponse)MemberwiseClone();
    }

    public class AgentSteeringMessage
    {
        [JsonProperty("messageId")]
        public string MessageId { get; set; } = Guid.NewGuid().ToString("N");

        [JsonProperty("message")]
        public string Message { get; set; } = string.Empty;

        [JsonProperty("senderName")]
        public string SenderName { get; set; } = "API";

        [JsonProperty("clientMessageId")]
        public string? ClientMessageId { get; set; }

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [JsonProperty("appliedAt")]
        public DateTime? AppliedAt { get; set; }

        /// <summary>queued | applied | rejected.</summary>
        [JsonProperty("status")]
        public string Status { get; set; } = "queued";
    }

    public class AgentSteeringResult
    {
        [JsonProperty("accepted")]
        public bool Accepted { get; set; }

        [JsonProperty("requestId")]
        public string? RequestId { get; set; }

        [JsonProperty("conversationId")]
        public string? ConversationId { get; set; }

        [JsonProperty("messageId")]
        public string? MessageId { get; set; }

        [JsonProperty("reason")]
        public string? Reason { get; set; }
    }

    public class AgentPendingChatResponse
    {
        private TaskCompletionSource<long> progressChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Called while holding this run's lock. Wake every waiting client on the same
        /// revision; a fresh signal makes reconnects race-free.</summary>
        internal void AdvanceRevision()
        {
            Sequence++;
            var changed = progressChanged;
            progressChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            changed.TrySetResult(Sequence);
        }

        internal async Task WaitForChangeAsync(long afterSequence, int waitMs, CancellationToken cancellationToken = default)
        {
            Task changed;
            lock (this)
            {
                if (Sequence > afterSequence || Status != AgentTaskStatus.Running || CompletedAt != null || waitMs <= 0) return;
                changed = progressChanged.Task;
            }
            try { await changed.WaitAsync(TimeSpan.FromMilliseconds(Math.Clamp(waitMs, 1, 20_000)), cancellationToken); }
            catch (TimeoutException) { }
        }

        [JsonProperty("requestId")]
        public string RequestId { get; set; } = Guid.NewGuid().ToString("N");

        [JsonProperty("conversationId")]
        public string ConversationId { get; set; }

        [JsonProperty("clientMessageId")]
        public string? ClientMessageId { get; set; }

        [JsonProperty("status")]
        public AgentTaskStatus Status { get; set; } = AgentTaskStatus.Running;

        /// <summary>How a v2 run ended: done, partial, blocked, failed, needs_you or stopped (null while it runs,
        /// and on v1 runs). Status says whether the run itself finished; this says whether the goal did.</summary>
        [JsonProperty("outcome", NullValueHandling = NullValueHandling.Ignore)]
        public string? Outcome { get; set; }

        /// <summary>The user's original message for this turn. Carried here so a page that reloads
        /// mid-run can render the prompt+streaming-answer pair before the turn is persisted to the
        /// conversation file.</summary>
        [JsonProperty("userMessage")]
        public string UserMessage { get; set; }

        [JsonProperty("attachments")]
        public List<AgentAttachment> Attachments { get; set; } = new();

        [JsonProperty("senderName")]
        public string? SenderName { get; set; }

        /// <summary>Which tools the run may use. Kept with the run, so its continuation after a restart gets no more.</summary>
        [JsonProperty("toolProfile", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public KliveAgentToolProfile ToolProfile { get; set; }

        [JsonProperty("response")]
        public string Response { get; set; }

        /// <summary>Scripts run so far this turn, streamed live so the UI shows code as it executes
        /// (before the final response is ready).</summary>
        [JsonProperty("scriptsExecuted")]
        public List<AgentScriptResult> ScriptsExecuted { get; set; } = new();

        // ── Live transparency (streamed to the UI between polls) ──

        /// <summary>1-based index of the agent's current Think→Script→Observe iteration.</summary>
        [JsonProperty("iteration")]
        public int Iteration { get; set; }

        /// <summary>Coarse phase label: "thinking" | "running" | "observing" | "final".</summary>
        [JsonProperty("phase")]
        public string Phase { get; set; }

        /// <summary>Short human-readable note about what the agent is doing right now.</summary>
        [JsonProperty("statusNote")]
        public string StatusNote { get; set; }

        /// <summary>Running prompt-token total for the turn so far.</summary>
        [JsonProperty("promptTokens")]
        public int PromptTokens { get; set; }

        /// <summary>Running completion-token total for the turn so far.</summary>
        [JsonProperty("completionTokens")]
        public int CompletionTokens { get; set; }

        /// <summary>Append-only timeline of what the agent has done this turn (for the UI activity log).</summary>
        [JsonProperty("activity")]
        public List<AgentActivityEvent> Activity { get; set; } = new();

        /// <summary>User guidance accepted while this run was active. It is durable and each entry says
        /// whether the brain has consumed it yet, so reconnecting clients can render an honest timeline.</summary>
        [JsonProperty("steeringMessages")]
        public List<AgentSteeringMessage> SteeringMessages { get; set; } = new();

        /// <summary>Latest annotated screenshot from a computer-use action (base64 JPEG), streamed to the
        /// website so the page can render a live video of what the agent is doing on the host machine.</summary>
        [JsonProperty("latestFrame")]
        public string LatestFrame { get; set; }

        /// <summary>The revision at which <see cref="LatestFrame"/> last changed. A poll that has
        /// already seen that revision gets the snapshot without re-downloading the same image —
        /// liveness pulses advance the revision every few seconds while the frame stays put.</summary>
        [JsonIgnore]
        public long LatestFrameSequence { get; set; }

        /// <summary>Set while a computer-use action is blocked awaiting Klive's approval (the website renders
        /// an inline approve/deny card with the target screenshot). Null when nothing is pending.</summary>
        [JsonProperty("pendingApproval")]
        public PendingApproval PendingApproval { get; set; }

        [JsonProperty("finalResponse")]
        public AgentChatResponse FinalResponse { get; set; }

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [JsonProperty("completedAt")]
        public DateTime? CompletedAt { get; set; }

        [JsonProperty("updatedAt")]
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        /// <summary>Monotonically increasing revision used by polling/WebSocket clients to ignore
        /// duplicate snapshots and resume after a disconnect.</summary>
        [JsonProperty("sequence")]
        public long Sequence { get; set; } = 1;

        /// <summary>Last moment the run made real progress (LLM reply, token, iteration, or script
        /// result). The stall watchdog cancels a run only when this stops advancing — so a slow but
        /// progressing task is never aborted, while a truly hung one is.</summary>
        [JsonIgnore]
        public DateTime LastProgressAt { get; set; } = DateTime.UtcNow;

        /// <summary>Cancellation source for this run. A manual Stop or the stall watchdog cancels it,
        /// which unwinds the LLM HTTP call, the agent loop, and any running script.</summary>
        [JsonIgnore]
        public CancellationTokenSource CancellationSource { get; set; }

        /// <summary>Atomic steering/completion gate. Not persisted; reconstructed for a live run.</summary>
        [JsonIgnore]
        internal AgentChatRunControl? Control { get; set; }

        [JsonProperty("errorMessage")]
        public string ErrorMessage { get; set; }

        /// <summary>Why a stopped run stopped: user | stall | shutdown (null while running or when it
        /// finished on its own). Lets the website label the outcome instead of calling it "Done".</summary>
        [JsonProperty("stopReason")]
        public string? StopReason { get; set; }

        /// <summary>The container desktop this run drives, when its computer is a KliveAgent desktop,
        /// so the website can stream it live and hand control to Klives.</summary>
        [JsonProperty("computerContainerId")]
        public string? ComputerContainerId { get; set; }

        /// <summary>For a run that continues one interrupted by a restart: the interrupted run's id.</summary>
        [JsonProperty("resumedFromRequestId")]
        public string? ResumedFromRequestId { get; set; }

        /// <summary>How many automatic continuations led to this run (0 for a run Klives started).
        /// Bounds the resume chain so a crash loop cannot keep restarting the same work.</summary>
        [JsonProperty("resumeCount")]
        public int ResumeCount { get; set; }

        /// <summary>Interrupted (process restart or service shutdown) and not yet considered for an
        /// automatic continuation. The first start that considers it clears it, so a later restart
        /// never continues the same work twice.</summary>
        [JsonProperty("autoResumePending")]
        public bool AutoResumePending { get; set; }

        /// <summary>Whether this run may be continued automatically if a restart cuts it off, decided when it
        /// was accepted (the run control's ResumesAfterShutdown, saved so a hard kill honours it too). Null on
        /// runs saved before it existed.</summary>
        [JsonProperty("autoResumeAllowed", NullValueHandling = NullValueHandling.Ignore)]
        public bool? AutoResumeAllowed { get; set; }

        /// <summary>Nobody is waiting on this run: another service started it (OmniTrader's Alpha Lab,
        /// a scheduled task). It queues behind live chat for a model slot, a clean finish is not news,
        /// and a failure is.</summary>
        [JsonProperty("background", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool Background { get; set; }

        /// <summary>The run's working notes as last published (a copy, never the live object).</summary>
        [JsonProperty("ledger", NullValueHandling = NullValueHandling.Ignore)]
        public AgentRunLedger? Ledger { get; set; }

        /// <summary>Whether text other people may have written had reached the run, which its continuation goes by
        /// (<see cref="AgentChatRunControl.ReadOutside"/>). Null on runs saved before it existed.</summary>
        [JsonProperty("readOutside", NullValueHandling = NullValueHandling.Ignore)]
        public bool? ReadOutside { get => Control?.ReadOutside ?? savedReadOutside; set => savedReadOutside = value; }
        private bool? savedReadOutside;

        /// <summary>Last time a client polled this run. A run that finishes while someone is watching
        /// does not need an unread "finished" notification.</summary>
        [JsonIgnore]
        public DateTime LastObservedAt { get; set; } = DateTime.MinValue;
    }

    /// <summary>
    /// Coordinates steering with finalization. TryEnqueue and TrySeal share a lock, so a message can
    /// never be acknowledged into the tiny gap after the brain's final steering check.
    /// </summary>
    public sealed class AgentChatRunControl
    {
        public const string StopReasonUser = "user";
        public const string StopReasonStall = "stall";
        public const string StopReasonShutdown = "shutdown";

        private readonly object sync = new();
        private readonly Queue<AgentSteeringMessage> queued = new();
        private readonly HashSet<string> reservations = new(StringComparer.Ordinal);
        private bool accepting = true;
        private string? stopReason;
        private string? stopDetail;

        /// <summary>The owning service's token. Runs are cancelled through it when the service itself
        /// stops or restarts, which nobody records beforehand — so it is read as the reason.</summary>
        public CancellationToken ServiceToken { get; init; }

        /// <summary>Whether a run interrupted by a shutdown will be continued automatically at the
        /// next start (the setting is on and the resume chain is not exhausted).</summary>
        public bool ResumesAfterShutdown { get; init; }

        /// <summary>The run's working notes (plan, done steps, facts). A continuation starts with the
        /// notes of the run it continues.</summary>
        public AgentRunLedger Ledger { get; init; } = new();

        /// <summary>Whether text other people may have written has reached the run, or the run it continues.</summary>
        internal bool ReadOutside { get => readOutside; set => readOutside = value; }
        private volatile bool readOutside;

        /// <summary>The scheduled task this run carries out; what it may do is stored there.</summary>
        internal AgentScheduledTask? FiredTask { get; init; }

        /// <summary>Why the run's token was cancelled (user | stall | shutdown), recorded BEFORE the
        /// cancellation so the brain's closing message can say what actually happened.</summary>
        public string? StopReason
        {
            get { lock (sync) return stopReason ?? (ServiceToken.IsCancellationRequested ? StopReasonShutdown : null); }
        }
        public string? StopDetail { get { lock (sync) return stopDetail; } }

        /// <summary>Records the first stop reason; a later one (e.g. the watchdog after a manual
        /// Stop) never overwrites it.</summary>
        public void RecordStop(string reason, string? detail = null)
        {
            lock (sync)
            {
                if (stopReason != null || ServiceToken.IsCancellationRequested) return;
                stopReason = reason;
                stopDetail = detail;
            }
        }

        public bool TryEnqueue(AgentSteeringMessage message)
        {
            lock (sync)
            {
                if (!accepting) return false;
                queued.Enqueue(message);
                return true;
            }
        }

        /// <summary>Reserves the completion gate without making guidance visible to the brain.
        /// The coordinator persists it first, then calls <see cref="Commit"/>.</summary>
        public bool TryReserve(AgentSteeringMessage message)
        {
            lock (sync)
            {
                if (!accepting) return false;
                return reservations.Add(message.MessageId);
            }
        }

        public bool Commit(AgentSteeringMessage message)
        {
            lock (sync)
            {
                if (!reservations.Remove(message.MessageId) || !accepting) return false;
                queued.Enqueue(message);
                return true;
            }
        }

        public void Reject(AgentSteeringMessage message)
        {
            lock (sync) reservations.Remove(message.MessageId);
        }

        public List<AgentSteeringMessage> Drain()
        {
            lock (sync)
            {
                var result = new List<AgentSteeringMessage>(queued.Count);
                while (queued.Count > 0) result.Add(queued.Dequeue());
                return result;
            }
        }

        /// <summary>Seals only when no queued steering exists. False means the caller must apply
        /// <paramref name="pending"/> and take another iteration before trying to complete again.</summary>
        public bool TrySeal(out List<AgentSteeringMessage> pending)
        {
            lock (sync)
            {
                pending = new List<AgentSteeringMessage>(queued.Count);
                while (queued.Count > 0) pending.Add(queued.Dequeue());
                if (pending.Count > 0 || reservations.Count > 0) return false;
                accepting = false;
                return true;
            }
        }

        public void Seal()
        {
            lock (sync)
            {
                accepting = false;
                reservations.Clear();
            }
        }
    }

    /// <summary>Reload-safe conversation response. Existing message fields remain at the top level for
    /// backwards compatibility; recentRuns rediscovers active work without browser-local state.</summary>
    public class AgentConversationView
    {
        [JsonProperty("conversationId")]
        public string ConversationId { get; set; } = string.Empty;

        [JsonProperty("messages")]
        public List<AgentMessage> Messages { get; set; } = new();

        [JsonProperty("lastUpdated")]
        public DateTime LastUpdated { get; set; }

        [JsonProperty("sourceChannel")]
        public AgentSourceChannel SourceChannel { get; set; }

        [JsonProperty("recentRuns")]
        public List<AgentPendingChatResponse> RecentRuns { get; set; } = new();

        /// <summary>The conversation's own engine choice ("v1" / "v2"), null when it follows the setting.</summary>
        [JsonProperty("engine", NullValueHandling = NullValueHandling.Ignore)]
        public string? Engine { get; set; }
    }

    public class AgentLongTermJobRequest
    {
        /// <summary>Stable client-generated ID. Retrying a lost create response returns the same job.</summary>
        [JsonProperty("clientJobId")]
        public string? ClientJobId { get; set; }

        [JsonProperty("name")]
        public string? Name { get; set; }

        [JsonProperty("goal")]
        public string Goal { get; set; } = string.Empty;

        [JsonProperty("conversationId")]
        public string? ConversationId { get; set; }

        [JsonProperty("originatingMessageId")]
        public string? OriginatingMessageId { get; set; }

        [JsonProperty("tokenBudgetUsd")]
        public double TokenBudgetUsd { get; set; } = 10;

        [JsonProperty("moneyBudgetUsd")]
        public double MoneyBudgetUsd { get; set; }

        [JsonProperty("moneyAutonomousThresholdUsd")]
        public double MoneyAutonomousThresholdUsd { get; set; }

        [JsonProperty("subAgentCap")]
        public int SubAgentCap { get; set; } = 10;

        [JsonProperty("expectedArtifactPaths")]
        public List<string> ExpectedArtifactPaths { get; set; } = new();
    }

    public class AgentLongTermJobLink
    {
        [JsonProperty("jobId")]
        public string JobId { get; set; } = Guid.NewGuid().ToString("N");

        [JsonProperty("clientJobId")]
        public string? ClientJobId { get; set; }

        [JsonProperty("stewardId")]
        public string StewardId { get; set; } = string.Empty;

        /// <summary>Reads links saved before Projects became Demiurge (written as "projectId").</summary>
        [JsonProperty("projectId")]
        private string? LegacyProjectId { set { if (!string.IsNullOrEmpty(value) && string.IsNullOrEmpty(StewardId)) StewardId = value; } }

        [JsonProperty("directiveId")]
        public string DirectiveId { get; set; } = string.Empty;

        [JsonProperty("conversationId")]
        public string? ConversationId { get; set; }

        [JsonProperty("originatingMessageId")]
        public string? OriginatingMessageId { get; set; }

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [JsonProperty("lastObservedStatus")]
        public string? LastObservedStatus { get; set; }

        [JsonProperty("completionNotifiedAt")]
        public DateTime? CompletionNotifiedAt { get; set; }

        [JsonProperty("lastAttentionKey")]
        public string? LastAttentionKey { get; set; }
    }

    public class AgentLongTermJobView
    {
        [JsonProperty("jobId")]
        public string JobId { get; set; } = string.Empty;

        [JsonProperty("clientJobId")]
        public string? ClientJobId { get; set; }

        [JsonProperty("stewardId")]
        public string StewardId { get; set; } = string.Empty;

        /// <summary>Reads links saved before Projects became Demiurge (written as "projectId").</summary>
        [JsonProperty("projectId")]
        private string? LegacyProjectId { set { if (!string.IsNullOrEmpty(value) && string.IsNullOrEmpty(StewardId)) StewardId = value; } }

        [JsonProperty("directiveId")]
        public string DirectiveId { get; set; } = string.Empty;

        [JsonProperty("conversationId")]
        public string? ConversationId { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("goal")]
        public string Goal { get; set; } = string.Empty;

        [JsonProperty("status")]
        public string Status { get; set; } = string.Empty;

        [JsonProperty("requiresPlanApproval")]
        public bool RequiresPlanApproval { get; set; }

        [JsonProperty("attentionRequired")]
        public bool AttentionRequired { get; set; }

        [JsonProperty("attentionMessage")]
        public string? AttentionMessage { get; set; }

        [JsonProperty("attentionKey")]
        public string? AttentionKey { get; set; }

        [JsonProperty("result")]
        public string? Result { get; set; }

        [JsonProperty("artifactPaths")]
        public List<string> ArtifactPaths { get; set; } = new();

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; }

        [JsonProperty("completedAt")]
        public DateTime? CompletedAt { get; set; }

        [JsonProperty("lastUpdated")]
        public DateTime LastUpdated { get; set; }
    }

    public class AgentNotification
    {
        [JsonProperty("notificationId")]
        public string NotificationId { get; set; } = Guid.NewGuid().ToString("N");

        [JsonProperty("kind")]
        public string Kind { get; set; } = string.Empty;

        [JsonProperty("title")]
        public string Title { get; set; } = string.Empty;

        [JsonProperty("body")]
        public string Body { get; set; } = string.Empty;

        [JsonProperty("conversationId")]
        public string? ConversationId { get; set; }

        [JsonProperty("requestId")]
        public string? RequestId { get; set; }

        [JsonProperty("jobId")]
        public string? JobId { get; set; }

        [JsonProperty("stewardId")]
        public string? StewardId { get; set; }

        /// <summary>Reads links saved before Projects became Demiurge (written as "projectId").</summary>
        [JsonProperty("projectId")]
        private string? LegacyProjectId { set { if (!string.IsNullOrEmpty(value) && string.IsNullOrEmpty(StewardId)) StewardId = value; } }

        [JsonProperty("artifactPaths")]
        public List<string> ArtifactPaths { get; set; } = new();

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [JsonProperty("readAt")]
        public DateTime? ReadAt { get; set; }
    }

    /// <summary>A human-in-the-loop approval request for an irreversible computer-use action. Surfaced to
    /// the website (inline approve/deny card with the target screenshot) and resolved via the
    /// /kliveagent/chat/approve route. The action blocks until Status leaves "pending".</summary>
    public class PendingApproval
    {
        [JsonProperty("approvalId")]
        public string ApprovalId { get; set; } = string.Empty;

        [JsonProperty("message")]
        public string Message { get; set; } = string.Empty;

        /// <summary>Annotated screenshot of exactly what is about to happen (base64 JPEG), or null.</summary>
        [JsonProperty("frameBase64")]
        public string FrameBase64 { get; set; }

        /// <summary>"pending" | "approved" | "denied".</summary>
        [JsonProperty("status")]
        public string Status { get; set; } = "pending";

        /// <summary>"approval" (irreversible-action approve/deny) or "intervention" (human takeover: captcha
        /// /login/2FA). The website renders an approve/deny card for the former and an "Open Remote Desktop"
        /// launcher for the latter.</summary>
        [JsonProperty("kind")]
        public string Kind { get; set; } = "approval";

        /// <summary>For an intervention: the token-scoped remote-desktop solve URL the operator opens to take
        /// over. Null for a plain approval.</summary>
        [JsonProperty("solveUrl")]
        public string SolveUrl { get; set; }

        /// <summary>For an intervention on a KliveAgent container desktop: the container Klives takes
        /// over in the page itself (live stream + input), instead of opening a separate solve link.</summary>
        [JsonProperty("containerId")]
        public string? ContainerId { get; set; }
    }

    /// <summary>One entry in a run's live activity timeline.</summary>
    public class AgentActivityEvent
    {
        [JsonProperty("timestamp")]
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;

        [JsonProperty("iteration")]
        public int Iteration { get; set; }

        /// <summary>Kind of event: "think" | "script" | "tool" | "observe" | "final" | "error".</summary>
        [JsonProperty("kind")]
        public string Kind { get; set; }

        [JsonProperty("text")]
        public string Text { get; set; }
    }

    /// <summary>Structured progress carrier the brain pushes to its host (replaces the old
    /// (text, scripts) callback) so the UI can show iteration, phase, running token counts and a
    /// per-step activity timeline — not just accumulated prose.</summary>
    public class AgentProgressUpdate
    {
        public string Text { get; set; }
        public List<AgentScriptResult> Scripts { get; set; }
        public int Iteration { get; set; }
        public string Phase { get; set; }
        public string StatusNote { get; set; }
        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
        /// <summary>A new activity event to append, if this update introduces one.</summary>
        public AgentActivityEvent NewActivity { get; set; }

        /// <summary>Latest annotated computer-use frame (JPEG bytes) for the website video stream, if any.</summary>
        public byte[] Frame { get; set; }

        /// <summary>A computer-use approval request/resolution to surface to the website, if any.</summary>
        public PendingApproval Approval { get; set; }

        /// <summary>The container desktop the run is driving, once known (null = unchanged).</summary>
        public string? ComputerContainerId { get; set; }

        /// <summary>A copy of the run's ledger, when it changed since the last update (null = unchanged).</summary>
        public AgentRunLedger? Ledger { get; set; }
    }
}
