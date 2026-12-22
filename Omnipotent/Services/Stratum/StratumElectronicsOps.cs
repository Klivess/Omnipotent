using Newtonsoft.Json;

namespace Omnipotent.Services.Stratum
{
    /// <summary>
    /// Deterministic electronics validation + BOM/wiring plumbing, extracted from the legacy
    /// StratumElectronicsAgent so the Stratum Engineer's tools and any remaining callers share
    /// one implementation. No LLM calls in here.
    /// </summary>
    public static class StratumElectronicsOps
    {
        // Instance ids end up as names inside generated Python scripts and in 3D node names.
        private static readonly System.Text.RegularExpressions.Regex InstanceIdRx = new(@"^[A-Za-z0-9_-]{1,64}\z");
        private const string InstanceIdRule = "Use 1-64 letters, digits, '_' or '-' (e.g. drv_left).";

        /// <summary>
        /// Validates a deserialized design against the curated module library: every moduleId
        /// must exist, instanceIds unique, every wire endpoint must reference a declared
        /// instance and a real pin, at least one MCU must be present, and power and ground must
        /// be wired explicitly (see <see cref="ValidatePowerAndGround"/>).
        /// </summary>
        public static List<string> ValidateDesign(StratumElectronicsDesign design)
        {
            var errors = new List<string>();
            var instanceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var instanceModules = new Dictionary<string, ModuleSpec>(StringComparer.OrdinalIgnoreCase);
            foreach (var inst in design.Modules ?? new List<ElectronicsModuleInstance>())
            {
                if (string.IsNullOrWhiteSpace(inst.InstanceId)) { errors.Add("Module entry missing instanceId."); continue; }
                if (!InstanceIdRx.IsMatch(inst.InstanceId)) errors.Add($"instanceId '{inst.InstanceId}' is not allowed. {InstanceIdRule}");
                if (!instanceIds.Add(inst.InstanceId)) { errors.Add($"Duplicate instanceId '{inst.InstanceId}'."); continue; }
                var mod = StratumModuleLibrary.Find(inst.ModuleId);
                if (mod == null) { errors.Add($"Instance '{inst.InstanceId}' references unknown moduleId '{inst.ModuleId}'. Use search_module_library to find valid ids."); continue; }
                instanceModules[inst.InstanceId] = mod;
            }

            bool hasMcu = instanceModules.Values.Any(m => string.Equals(m.Category, "MCU", StringComparison.OrdinalIgnoreCase));
            if (!hasMcu)
                errors.Add("Design must include at least one MCU module instance.");

            foreach (var w in design.Wires ?? new List<ElectronicsWire>())
            {
                if (!instanceModules.TryGetValue(w.FromInstance ?? "", out var fromMod))
                { errors.Add($"Wire references undeclared FromInstance '{w.FromInstance}'."); continue; }
                if (!instanceModules.TryGetValue(w.ToInstance ?? "", out var toMod))
                { errors.Add($"Wire references undeclared ToInstance '{w.ToInstance}'."); continue; }
                if (!fromMod.Pins.Any(p => string.Equals(p.Name, w.FromPin, StringComparison.OrdinalIgnoreCase)))
                    errors.Add($"Module '{fromMod.Id}' (instance '{w.FromInstance}') has no pin '{w.FromPin}'. Valid pins: {string.Join(",", fromMod.Pins.Select(p => p.Name))}");
                if (!toMod.Pins.Any(p => string.Equals(p.Name, w.ToPin, StringComparison.OrdinalIgnoreCase)))
                    errors.Add($"Module '{toMod.Id}' (instance '{w.ToInstance}') has no pin '{w.ToPin}'. Valid pins: {string.Join(",", toMod.Pins.Select(p => p.Name))}");
            }
            if (errors.Count == 0) errors.AddRange(ValidatePowerAndGround(design, instanceModules));
            return errors;
        }

        /// <summary>
        /// Power and ground checks over the wire nets (pins joined by wires; a module's own ground
        /// pins count as one node, and so do its series sense pins, which pass the supply through).
        /// Every power input of a non-MCU module must share a net with a supply (any power output,
        /// or an MCU power pin, since an MCU may run from USB); no net may
        /// join ground to a power pin; and in a multi-module design every module with a ground pin
        /// must have it wired, all on one common ground.
        /// </summary>
        private static List<string> ValidatePowerAndGround(StratumElectronicsDesign design, Dictionary<string, ModuleSpec> instanceModules)
        {
            var errors = new List<string>();
            var parent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string Key(string inst, string pin) => inst + "\u0001" + pin;
            string Find(string k)
            {
                if (!parent.TryGetValue(k, out var p)) { parent[k] = k; return k; }
                if (string.Equals(p, k, StringComparison.OrdinalIgnoreCase)) return k;
                string root = Find(p);
                parent[k] = root;
                return root;
            }
            void Union(string x, string y)
            {
                string rx = Find(x), ry = Find(y);
                if (!string.Equals(rx, ry, StringComparison.OrdinalIgnoreCase)) parent[rx] = ry;
            }
            static bool Is(PinSpec p, string kind) => string.Equals(p.Kind, kind, StringComparison.OrdinalIgnoreCase);
            static bool IsMcu(ModuleSpec m) => string.Equals(m.Category, "MCU", StringComparison.OrdinalIgnoreCase);

            // Every pin of every instance is a node; ground pins of one module are joined internally,
            // and so are its sense pins: a shunt sensor's VIN+ and VIN- sit in series with the load.
            foreach (var (inst, mod) in instanceModules)
            {
                string? firstGnd = null, firstSense = null;
                foreach (var pin in mod.Pins)
                {
                    Find(Key(inst, pin.Name));
                    if (Is(pin, "sense_in"))
                    {
                        if (firstSense == null) firstSense = Key(inst, pin.Name);
                        else Union(firstSense, Key(inst, pin.Name));
                    }
                    if (!Is(pin, "gnd")) continue;
                    if (firstGnd == null) firstGnd = Key(inst, pin.Name);
                    else Union(firstGnd, Key(inst, pin.Name));
                }
            }
            var wiredPins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in design.Wires ?? new List<ElectronicsWire>())
            {
                var fromPin = instanceModules[w.FromInstance].Pins.First(p => string.Equals(p.Name, w.FromPin, StringComparison.OrdinalIgnoreCase));
                var toPin = instanceModules[w.ToInstance].Pins.First(p => string.Equals(p.Name, w.ToPin, StringComparison.OrdinalIgnoreCase));
                string a = Key(w.FromInstance, fromPin.Name), b = Key(w.ToInstance, toPin.Name);
                wiredPins.Add(a);
                wiredPins.Add(b);
                Union(a, b);
            }

            // What each net holds.
            var netHasGround = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var netHasSupply = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var netPowerPins = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (inst, mod) in instanceModules)
                foreach (var pin in mod.Pins)
                {
                    string k = Key(inst, pin.Name);
                    if (!wiredPins.Contains(k) && !Is(pin, "gnd")) continue;
                    string net = Find(k);
                    if (Is(pin, "gnd")) { netHasGround.Add(net); continue; }
                    bool power = Is(pin, "power_out") || Is(pin, "power_in");
                    if (!power) continue;
                    if (Is(pin, "power_out") || IsMcu(mod)) netHasSupply.Add(net);
                    if (!netPowerPins.TryGetValue(net, out var list)) netPowerPins[net] = list = new List<string>();
                    list.Add($"{inst}.{pin.Name}");
                }
            foreach (var (net, pins) in netPowerPins)
                if (netHasGround.Contains(net))
                    errors.Add($"Power pin(s) {string.Join(", ", pins)} are wired to ground — that is a short (or leaves them unpowered). Fix the wire list.");

            foreach (var (inst, mod) in instanceModules)
            {
                if (IsMcu(mod)) continue;
                foreach (var pin in mod.Pins.Where(p => Is(p, "power_in")))
                {
                    string k = Key(inst, pin.Name);
                    if (!wiredPins.Contains(k))
                        errors.Add($"Power input {inst}.{pin.Name} ({mod.Id}) is not wired. Wire it to a supply (a power output such as an MCU 3V3/5V, a regulator VOUT+ or a battery V+).");
                    else if (!netHasSupply.Contains(Find(k)))
                        errors.Add($"Power input {inst}.{pin.Name} ({mod.Id}) is wired, but its net reaches no supply (power output or MCU power pin).");
                }
            }

            if (instanceModules.Count > 1)
            {
                var groundNets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (inst, mod) in instanceModules)
                {
                    var gnds = mod.Pins.Where(p => Is(p, "gnd")).ToList();
                    if (gnds.Count == 0) continue;
                    if (!gnds.Any(p => wiredPins.Contains(Key(inst, p.Name))))
                    {
                        errors.Add($"Ground of {inst} ({mod.Id}) is not wired. Wire {string.Join("/", gnds.Select(p => p.Name))} to the common ground.");
                        continue;
                    }
                    groundNets.Add(Find(Key(inst, gnds[0].Name)));
                }
                if (groundNets.Count > 1)
                    errors.Add($"The design has {groundNets.Count} separate ground nets. Join every module's GND into one common ground so signals share a reference.");
            }
            return errors;
        }

        /// <summary>
        /// Validates a 3D layout against the design + hosting parts and overwrites every
        /// placement's footprint with the library's authoritative copy. Each placement must name a
        /// design instance, and its moduleId (filled from the design when omitted) must match it.
        /// </summary>
        public static List<string> ValidateAndBackfillLayout(
            StratumElectronicsLayout layout, StratumElectronicsDesign design, List<string> hostingParts)
        {
            var errors = new List<string>();
            var designInstances = new Dictionary<string, ElectronicsModuleInstance>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in design.Modules ?? new List<ElectronicsModuleInstance>())
                if (!string.IsNullOrWhiteSpace(m.InstanceId)) designInstances.TryAdd(m.InstanceId, m);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in layout.Placements ?? new List<ElectronicsModulePlacement>())
            {
                if (!InstanceIdRx.IsMatch(p.InstanceId ?? ""))
                    errors.Add($"Placement instanceId '{p.InstanceId}' is not allowed. {InstanceIdRule} Rename it in the design with update_electronics_design first.");
                if (!designInstances.TryGetValue(p.InstanceId ?? "", out var inst))
                    errors.Add($"Placement '{p.InstanceId}' is not an instance of the electronics design. Design instances: {string.Join(", ", designInstances.Keys)}.");
                else
                {
                    if (!seen.Add(inst.InstanceId)) errors.Add($"Instance '{inst.InstanceId}' is placed more than once.");
                    if (string.IsNullOrWhiteSpace(p.ModuleId)) p.ModuleId = inst.ModuleId;
                    else if (!string.Equals(p.ModuleId, inst.ModuleId, StringComparison.OrdinalIgnoreCase))
                        errors.Add($"Placement '{p.InstanceId}' says moduleId '{p.ModuleId}', but the design makes that instance a '{inst.ModuleId}'.");
                }

                // Never keep a model-supplied footprint: it decides the hosting part's reservation, bosses and cutouts.
                var mod = StratumModuleLibrary.Find(p.ModuleId);
                if (mod == null)
                {
                    errors.Add($"Placement '{p.InstanceId}' references unknown moduleId '{p.ModuleId}'. Use search_module_library for valid ids.");
                    p.Footprint = new ModuleFootprint { MountStrategy = "" };
                }
                else if (mod.Footprint == null)
                {
                    p.Footprint = new ModuleFootprint { MountStrategy = "" };
                }
                else
                {
                    p.Footprint = new ModuleFootprint
                    {
                        DxMm = mod.Footprint.DxMm,
                        DyMm = mod.Footprint.DyMm,
                        DzMm = mod.Footprint.DzMm,
                        MountStrategy = mod.Footprint.MountStrategy,
                        MountHolesMm = mod.Footprint.MountHolesMm.Select(h => (double[])h.Clone()).ToList(),
                        Connectors = mod.Footprint.Connectors.Select(c => new ConnectorAccess
                        {
                            Kind = c.Kind,
                            LocalPositionMm = (double[])c.LocalPositionMm.Clone(),
                            Direction = c.Direction,
                            CutoutSizeMm = (double[])c.CutoutSizeMm.Clone(),
                        }).ToList(),
                    };
                }
                if (!hostingParts.Any(h => string.Equals(h, p.HostingPart, StringComparison.OrdinalIgnoreCase)))
                    errors.Add($"Placement '{p.InstanceId}' has hostingPart '{p.HostingPart}' which is not a mechanical subtask title. Allowed: {string.Join(", ", hostingParts)}.");
            }
            var placedIds = new HashSet<string>((layout.Placements ?? new()).Select(p => p.InstanceId), StringComparer.OrdinalIgnoreCase);
            var missing = (design.Modules ?? new()).Where(m => !placedIds.Contains(m.InstanceId)).Select(m => m.InstanceId).ToList();
            if (missing.Count > 0)
                errors.Add($"Missing placements for instances: {string.Join(", ", missing)}.");
            return errors;
        }

        /// <summary>Builds a BOM from a design, optionally enriched with live Mouser candidates.</summary>
        public static async Task<StratumBom> BuildBomAsync(StratumPartsCatalog catalog, StratumElectronicsDesign design, CancellationToken ct)
        {
            var bom = new StratumBom();
            var groups = design.Modules.GroupBy(m => m.ModuleId, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var g in groups)
            {
                var line = new BomLine
                {
                    ModuleId = g.Key,
                    Quantity = g.Count(),
                    Role = g.Select(x => x.Role).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r)) ?? "",
                };
                var spec = StratumModuleLibrary.Find(g.Key);
                if (spec != null)
                    line.DistributorCandidates = await catalog.LookupAsync(spec, maxResults: 3, ct: ct);
                bom.Lines.Add(line);
            }
            bom.Notes = catalog.MouserEnabled
                ? "Distributor candidates fetched live from Mouser Search API."
                : "MouserAPIKey not configured — distributor candidates omitted.";
            return bom;
        }

        /// <summary>Layout-agnostic node/edge wiring graph (frontend renders it as SVG).</summary>
        public static object BuildWiringGraph(StratumElectronicsDesign design)
        {
            var nodes = design.Modules.Select(m =>
            {
                var spec = StratumModuleLibrary.Find(m.ModuleId);
                return new
                {
                    id = m.InstanceId,
                    moduleId = m.ModuleId,
                    label = $"{m.InstanceId}\n{m.ModuleId}",
                    role = m.Role,
                    category = spec?.Category ?? "Unknown",
                    pins = spec?.Pins.Select(p => new { name = p.Name, kind = p.Kind }).ToList(),
                };
            }).ToList();

            var edges = design.Wires.Select((w, i) => new
            {
                id = $"e{i}",
                source = w.FromInstance,
                sourcePin = w.FromPin,
                target = w.ToInstance,
                targetPin = w.ToPin,
                signal = w.Signal,
            }).ToList();

            return new { nodes, edges, summary = design.Summary };
        }
    }
}
