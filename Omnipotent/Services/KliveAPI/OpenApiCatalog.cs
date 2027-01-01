using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Services.KliveAPI
{
    /// <summary>
    /// Renders the LIVE KliveAPI route table as machine-readable documents: an OpenAPI 3.1.0
    /// document (GET /openapi.json) and a compact agent-facing manifest (GET /api-catalog).
    /// Both are built from <see cref="KliveAPI.DescribeRoutes"/> so they can never go stale.
    ///
    /// Pure and deterministic: no service, no HttpListener, no clock. The same route list always
    /// produces byte-identical output (paths sorted ordinally, operations in a fixed method order,
    /// no timestamp anywhere in the body), so the answer is cacheable and diffable.
    ///
    /// Honest about what the route table does NOT hold: there are no parameter names, no request
    /// body shape and no response type per route, so no operation declares a requestBody, a
    /// parameters array or a typed response. Every operation carries
    /// <c>x-kliveapi-schema-status: "undeclared"</c> instead of an invented schema.
    /// </summary>
    internal static class OpenApiCatalog
    {
        public const string OpenApiVersion = "3.1.0";
        public const string ApiTitle = "KliveAPI";
        public const string ApiVersion = "1.0.0";
        public const string ServerUrl = "https://klive.dev";
        public const string SecuritySchemeName = "kliveAuth";
        public const string SchemaStatusUndeclared = "undeclared";
        public const string WebSocketExtension = "x-kliveapi-websockets";
        public const string PermissionExtension = "x-kliveapi-permission";
        public const string KindExtension = "x-kliveapi-kind";
        public const string SchemaStatusExtension = "x-kliveapi-schema-status";

        private const string PublicPermissionKey = "public";

        private static readonly string[] MethodOrder = { "GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS", "HEAD" };

        /// <summary>True for a WebSocket route descriptor (<c>Method "WS"</c>, <c>Kind "websocket"</c>).</summary>
        public static bool IsWebSocket(KliveAPI.RouteDescriptor route)
            => string.Equals(route.Method, "WS", StringComparison.OrdinalIgnoreCase)
               || string.Equals(route.Kind, "websocket", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The route's operationId: the lowercased method, an underscore, then the path with every
        /// character outside [A-Za-z0-9_] folded to '_' and runs of '_' collapsed
        /// (GET /allRoutes -> "get_allRoutes", GET / -> "get_root", GET /api/x/{id} -> "get_api_x_id").
        /// </summary>
        public static string OperationId(string? method, string? path)
        {
            string m = (method ?? string.Empty).Trim().ToLowerInvariant();
            string p = path ?? "/";
            if (p.Length == 0) p = "/";
            if (p == "/")
            {
                return (m.Length == 0 ? "op" : m) + "_root";
            }

            var sb = new StringBuilder(m.Length + p.Length + 2);
            if (m.Length > 0) sb.Append(m).Append('_');
            foreach (char c in p)
            {
                bool keep = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
                sb.Append(keep ? c : '_');
            }

            // Collapse runs of '_' and trim the ends so "get" + "_" + "/a" cannot become "get__a".
            var collapsed = new StringBuilder(sb.Length);
            char previous = '\0';
            foreach (char c in sb.ToString())
            {
                if (c == '_' && previous == '_') continue;
                collapsed.Append(c);
                previous = c;
            }
            string id = collapsed.ToString().Trim('_');
            if (id.Length == 0) id = "op";
            if (id[0] >= '0' && id[0] <= '9') id = "op_" + id;
            return id;
        }

        /// <summary>
        /// The OpenAPI 3.1.0 document for the given route list. WebSocket routes are NOT operations
        /// (OpenAPI 3.1 has no websocket operation): they are listed under
        /// <c>x-kliveapi-websockets</c> with their permission so no route is lost.
        /// </summary>
        public static string BuildOpenApi(IReadOnlyList<KliveAPI.RouteDescriptor> routes)
        {
            var all = Clean(routes);
            var http = all.Where(r => !IsWebSocket(r)).ToList();
            var sockets = all.Where(IsWebSocket).ToList();

            var byPath = new SortedDictionary<string, List<KliveAPI.RouteDescriptor>>(StringComparer.Ordinal);
            foreach (var r in http)
            {
                string key = string.IsNullOrEmpty(r.Path) ? "/" : r.Path;
                if (!byPath.TryGetValue(key, out var list)) { list = new List<KliveAPI.RouteDescriptor>(); byPath[key] = list; }
                list.Add(r);
            }

            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            var paths = new JObject();
            foreach (var entry in byPath)
            {
                var pathItem = new JObject();
                foreach (var r in entry.Value
                             .OrderBy(x => MethodRank(x.Method))
                             .ThenBy(x => x.Method ?? string.Empty, StringComparer.Ordinal))
                {
                    string methodKey = (r.Method ?? string.Empty).Trim().ToLowerInvariant();
                    if (methodKey.Length == 0) methodKey = "get";
                    string id = UniqueId(usedIds, OperationId(r.Method, entry.Key));
                    if (pathItem.Property(methodKey) != null) continue; // a duplicate path+method pair: first wins
                    pathItem[methodKey] = BuildOperation(r, id);
                }
                paths[entry.Key] = pathItem;
            }

            var socketList = new JArray();
            foreach (var r in sockets.OrderBy(x => x.Path ?? string.Empty, StringComparer.Ordinal))
            {
                var entry = new JObject
                {
                    ["path"] = r.Path ?? string.Empty,
                    [PermissionExtension] = PermissionObject(r.Permission),
                };
                socketList.Add(entry);
            }

            var doc = new JObject
            {
                ["openapi"] = OpenApiVersion,
                ["info"] = new JObject
                {
                    ["title"] = ApiTitle,
                    ["version"] = ApiVersion,
                    ["description"] = "Machine-readable catalog of every route registered in the live KliveAPI route table. Request and response schemas are not declared by the route table; see x-kliveapi-schema-status.",
                },
                ["servers"] = new JArray(new JObject { ["url"] = ServerUrl }),
                ["components"] = new JObject
                {
                    ["securitySchemes"] = new JObject
                    {
                        [SecuritySchemeName] = new JObject
                        {
                            ["type"] = "apiKey",
                            ["in"] = "header",
                            ["name"] = "Authorization",
                            ["description"] = "Profile session token or API credential, sent as the raw Authorization header value.",
                        },
                    },
                },
                ["paths"] = paths,
                ["x-kliveapi-route-count"] = paths.Count,
                ["x-kliveapi-operation-count"] = paths.Properties().Sum(p => p.Value is JObject o ? o.Count : 0),
                [WebSocketExtension] = socketList,
                [SchemaStatusExtension] = SchemaStatusUndeclared,
            };
            return JsonConvert.SerializeObject(doc, Formatting.None);
        }

        /// <summary>
        /// The compact agent-facing manifest: one row per registered route (HTTP and WebSocket),
        /// sorted by path then method: { path, method, kind, permission, permissionTitle, tier, sensitive }.
        /// </summary>
        public static string BuildManifest(IReadOnlyList<KliveAPI.RouteDescriptor> routes)
        {
            var rows = new JArray();
            foreach (var r in Clean(routes)
                         .OrderBy(x => x.Path ?? string.Empty, StringComparer.Ordinal)
                         .ThenBy(x => MethodRank(x.Method))
                         .ThenBy(x => x.Method ?? string.Empty, StringComparer.Ordinal))
            {
                var permission = r.Permission;
                rows.Add(new JObject
                {
                    ["path"] = r.Path ?? string.Empty,
                    ["method"] = r.Method ?? string.Empty,
                    ["kind"] = r.Kind ?? string.Empty,
                    ["permission"] = permission?.Key ?? string.Empty,
                    ["permissionTitle"] = permission?.Title ?? string.Empty,
                    ["tier"] = permission != null ? permission.Tier.ToString() : string.Empty,
                    ["sensitive"] = permission?.Sensitive ?? false,
                });
            }
            return rows.ToString(Formatting.None);
        }

        private static JObject BuildOperation(KliveAPI.RouteDescriptor route, string operationId)
        {
            var permission = route.Permission;
            var op = new JObject
            {
                ["operationId"] = operationId,
                ["summary"] = permission?.Title ?? string.Empty,
            };
            if (!string.IsNullOrEmpty(permission?.Description)) op["description"] = permission!.Description;
            op["tags"] = new JArray(permission?.Area ?? "API");
            op["security"] = IsPublic(permission)
                ? new JArray()
                : new JArray(new JObject { [SecuritySchemeName] = new JArray() });
            op[PermissionExtension] = PermissionObject(permission);
            op[KindExtension] = route.Kind ?? "route";
            op[SchemaStatusExtension] = SchemaStatusUndeclared;
            op["responses"] = new JObject
            {
                ["default"] = new JObject
                {
                    ["description"] = "Answer. This route does not declare a response shape in the route table (x-kliveapi-schema-status: undeclared).",
                },
            };
            return op;
        }

        private static JObject PermissionObject(PermissionDef? permission)
        {
            var o = new JObject();
            if (permission == null)
            {
                o["key"] = string.Empty;
                return o;
            }
            o["key"] = permission.Key;
            o["title"] = permission.Title;
            if (!string.IsNullOrEmpty(permission.Description)) o["description"] = permission.Description;
            o["service"] = permission.Service;
            o["area"] = permission.Area;
            o["tier"] = permission.Tier.ToString();
            o["kind"] = permission.Kind.ToString();
            o["sensitive"] = permission.Sensitive;
            if (permission.Implies != null && permission.Implies.Count > 0) o["implies"] = new JArray(permission.Implies.ToArray());
            if (permission.Refines != null && permission.Refines.Count > 0) o["refines"] = new JArray(permission.Refines.ToArray());
            return o;
        }

        private static bool IsPublic(PermissionDef? permission)
            => permission != null
               && (permission.Kind == PermissionKind.Public
                   || string.Equals(permission.Key, PublicPermissionKey, StringComparison.OrdinalIgnoreCase));

        private static int MethodRank(string? method)
        {
            string m = (method ?? string.Empty).Trim().ToUpperInvariant();
            for (int i = 0; i < MethodOrder.Length; i++)
                if (string.Equals(MethodOrder[i], m, StringComparison.Ordinal)) return i;
            return MethodOrder.Length;
        }

        private static string UniqueId(HashSet<string> used, string candidate)
        {
            if (used.Add(candidate)) return candidate;
            for (int n = 2; ; n++)
            {
                string next = candidate + "_" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (used.Add(next)) return next;
            }
        }

        private static List<KliveAPI.RouteDescriptor> Clean(IReadOnlyList<KliveAPI.RouteDescriptor>? routes)
            => routes == null ? new List<KliveAPI.RouteDescriptor>() : routes.Where(r => r != null).ToList();
    }
}
