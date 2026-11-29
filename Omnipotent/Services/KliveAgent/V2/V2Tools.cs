using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>
/// The v2 tool list: 17 tools in a fixed order, so the definitions (which render before the system prompt) are
/// byte-identical on every request and cache. v1 offered about 80 (18-22 K tokens of definitions, over half of a
/// "hello"); a small model picks better from few, each with one clear job.
/// </summary>
internal static class V2Tools
{
    internal const string Find = "find";
    internal const string Describe = "describe";
    internal const string CallRoute = "call_route";
    internal const string ServiceOp = "service_op";
    internal const string RunCSharp = "run_csharp";
    internal const string Inspect = "inspect";
    internal const string ReadResult = "read_result";
    internal const string Shell = "shell";
    internal const string Computer = "computer";
    internal const string Web = "web";
    internal const string Memory = "memory";
    internal const string Plan = "plan";
    internal const string Step = "step";
    internal const string AgentTool = "agent_tool";
    internal const string AskKlives = "ask_klives";
    internal const string Finish = "finish";

    /// <summary>KliveAgent's own helpers reached through agent_tool (each is a v1 native tool, run unchanged).</summary>
    internal static readonly string[] AgentToolNames =
    {
        "schedule_task", "list_scheduled_tasks", "cancel_scheduled_task", "notify_klives",
        "klivemail_create_mailbox", "klivemail_wait_for_email", "klivemail_list_messages", "klivemail_get_message",
        "account_list", "account_register", "account_update",
        "search_knowledge", "read_knowledge_doc", "read_file", "list_directory", "grep", "find_files",
        "list_data_directory", "read_data_file", "get_global_path",
    };

    private static HFWrapper.HFTool Tool(string name, string description, object properties, params string[] required) => new()
    {
        function = new HFWrapper.HFFunctionDefinition
        {
            name = name,
            description = description,
            parameters = new { type = "object", properties, required },
        },
    };

    private static object Str(string description) => new { type = "string", description };
    private static object Int(string description) => new { type = "integer", description };
    private static object Bool(string description) => new { type = "boolean", description };
    private static object Obj(string description) => new { type = "object", description };
    private static object Enum(string description, params string[] values) => new { type = "string", description, @enum = values };

    public static List<HFWrapper.HFTool> Definitions { get; } = new()
    {
        Tool(Find, "Search everything you can act through: every HTTP route of Omnipotent, every running service and its members, " +
                   "types in the loaded assemblies (extension methods included, e.g. DSharpPlus.VoiceNext), and saved facts and recipes. " +
                   "Use it FIRST when you don't know how something is done. Returns ids for describe.",
            new { query = Str("What you want to do or find, in plain words: \"join discord voice channel\", \"omnitrader deployments\"."),
                  kinds = Str("Optional comma list: route, service, member, extension, type, fact, recipe.") }, "query"),
        Tool(Describe, "One item in full, by the id find returned: a route's parameters, body and handler source; a service's or type's members and " +
                       "extension methods with signatures; a recipe's code. Paged with page.",
            new { id = Str("route:GET /path, service:Name, type:Full.Name or member:Type.Member."), page = Int("Page, from 1.") }, "id"),
        Tool(CallRoute, "Call any Omnipotent HTTP route as Klives (the same routes the website uses). The full response is stored; you see a view " +
                        "with its size and an id for read_result. Deleting data, moving money and messaging someone not named in the request are held for Klives.",
            new { method = Enum("HTTP method.", "GET", "POST", "PUT", "DELETE", "PATCH"), path = Str("Route path, e.g. /api/omnitrader/deployments."),
                  query = Obj("Query parameters as an object."), body = Obj("JSON body for POST/PUT/PATCH.") }, "method", "path"),
        Tool(ServiceOp, "Call a typed operation of a running service (the omniservice registry). describe service:<Name> lists its operations; " +
                        "describe op:<tool>.<op> gives one operation's arguments.",
            new { service = Str("Service key (omnitrader) or the operation's tool as a brief names it (omnitrader_research)."), op = Str("Operation name, e.g. paper_get."),
                  args = Obj("The operation's arguments.") }, "service", "op"),
        Tool(RunCSharp, "Run C# inside Omnipotent against the live objects: Service<KliveBotDiscord>().Client, Service<OmniTrader>()..., " +
                        "Route(\"GET\", \"/path\") for any route, Log(x) to print, Ct for cancellation, Private(obj, \"member\") for non-public members. " +
                        "Every referenced package compiles (DSharpPlus.VoiceNext included). compileOnly:true checks it in under a second. " +
                        "Use this whenever no route or op does the job: anything Omnipotent can do at runtime, you can do here.",
            new { code = Str("C# script (top-level statements, await allowed)."), compileOnly = Bool("Only compile and report errors."),
                  timeoutSeconds = Int("Run limit (default 60, max 900).") }, "code"),
        Tool(Inspect, "Look at a live object without writing a script: its members and current values, paged. " +
                      "target is service:<Name> (or a previous result id), path walks members: \"Client.Guilds\".",
            new { target = Str("service:Name, or rN of an earlier result."), path = Str("Dotted member path."), page = Int("Page, from 1.") }, "target"),
        Tool(ReadResult, "Read more of a stored result (rN): page through items or lines, filter with where (regex, or field=value), " +
                         "project with select (\"id,name\" or a JSON path like $.items[*].id).",
            new { id = Str("Result id, e.g. r7."), select = Str("Fields or a JSON path."), where = Str("Regex or field=value."),
                  page = Int("Page, from 1."), pageSize = Int("Items per page (default 50).") }, "id"),
        Tool(Shell, "Run a command. target host = PowerShell on the server KLIVESHOMESERVE (Windows, admin); desktop = bash in your own Linux " +
                    "desktop container. Use it for system work (disk usage, processes, files, installs).",
            new { target = Enum("Where to run it.", "host", "desktop"), command = Str("The command."), timeoutSeconds = Int("Limit (default 120, max 900).") }, "target", "command"),
        Tool(Computer, "Drive your own desktop: the browser (open, read, click, type, upload) and any app. tool is one of your computer_* tools " +
                       "(describe id:computer lists them); args are that tool's arguments.",
            new { tool = Str("e.g. computer_browser_action, computer_navigate, computer_screenshot, computer_click."), args = Obj("The tool's arguments.") }, "tool"),
        Tool(Web, "The public internet: search or fetch a page.",
            new { action = Enum("search or fetch.", "search", "fetch"), query = Str("Search words."), url = Str("Page to fetch.") }, "action"),
        Tool(Memory, "Your long-term memory. remember a fact or a working recipe (with the names it is about), recall by words, forget by id.",
            new { action = Enum("What to do.", "remember", "recall", "forget"), text = Str("The fact, or what to recall."),
                  about = Str("Comma list of names it concerns (services, routes, people)."), id = Str("Memory id, to forget.") }, "action"),
        Tool(Plan, "Write the run's checklist: the steps that will get Klives's request done. Shown to you every step; finish needs every step done or blocked.",
            new { steps = new { type = "array", items = new { type = "string" }, description = "Steps in order." } }, "steps"),
        Tool(Step, "Mark a checklist step: done, blocked (say why), or skipped (say why), with a note of what you found.",
            new { number = Int("Step number, from 1."), status = Enum("New status.", "done", "blocked", "skipped"), note = Str("What happened.") }, "number", "status"),
        Tool(AgentTool, "KliveAgent's own helpers: " + string.Join(", ", AgentToolNames) + ". name is the helper, args its arguments.",
            new { name = Str("Helper name."), args = Obj("Its arguments.") }, "name"),
        Tool(AskKlives, "Ask Klives something and wait. ONLY for: delete (before deleting data he didn't ask to delete), spend (money or trades he didn't ask for), " +
                        "message_unnamed (messaging someone he didn't name), human_check (a CAPTCHA or login only he can pass), credential (a code or password only he has). " +
                        "For anything else his request is your approval: decide and act.",
            new { question = Str("The question."), reason = Enum("Why only he can answer.", ActionPolicy.AskReasons) }, "question", "reason"),
        Tool(Finish, "End the run. done = everything asked is done (cite the result ids that show it); blocked = it cannot be done (say what blocks it and what you tried); " +
                     "failed = something broke. learned = facts worth remembering for next time.",
            new { outcome = Enum("How it ended.", "done", "blocked", "failed"), summary = Str("What you did and found, for Klives."),
                  evidence = new { type = "array", items = new { type = "string" }, description = "Result ids (rN) that show it." },
                  learned = new { type = "array", items = new { type = "string" }, description = "Facts for next time." } }, "outcome", "summary"),
    };
}
