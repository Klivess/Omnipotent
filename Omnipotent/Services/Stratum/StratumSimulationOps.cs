using System.Text;

namespace Omnipotent.Services.Stratum
{
    /// <summary>
    /// FEA plumbing (gmsh meshing + CalculiX solving + result summarising) — extracted from
    /// the legacy StratumSimulationAgent so the Stratum Engineer's run_fea tool owns one copy.
    /// </summary>
    public static class StratumSimulationOps
    {
        /// <summary>Meshes a STEP file into a CalculiX-format mesh.inp via gmsh.</summary>
        public static async Task<(bool ok, string meshInpPath, string error)> MeshStepAsync(
            StratumToolManager tools, byte[] stepBytes, string runDir, CancellationToken ct, Action<string>? progress = null)
        {
            if (tools.Status().GmshPath == null)
            {
                progress?.Invoke("Installing gmsh (one-time)…");
                await tools.EnsureGmshAsync(msg => progress?.Invoke(msg), ct);
            }
            string gmshExe = tools.ResolveGmshOrThrow();

            Directory.CreateDirectory(runDir);
            string stepLocal = Path.Combine(runDir, "geom.step");
            File.WriteAllBytes(stepLocal, stepBytes);
            string meshInp = Path.Combine(runDir, "mesh.inp");

            var meshResult = await ProcessRunner.RunAsync(gmshExe, new[]
            {
                stepLocal, "-3", "-format", "inp", "-o", meshInp, "-clmax", "5"
            }, runDir, TimeSpan.FromMinutes(5), null, ct);
            if (meshResult.exit != 0 || !File.Exists(meshInp))
                return (false, meshInp, $"gmsh meshing failed (exit {meshResult.exit}): {Tail(meshResult.stderr, 800)}");
            return (true, meshInp, "");
        }

        /// <summary>Combines the mesh + deck into a job file and runs ccx once.</summary>
        public static async Task<(bool solved, List<FileInfo> outputs, string summary, string combinedLog)> SolveAsync(
            StratumToolManager tools, string runDir, string meshInpPath, string deck, int version,
            TimeSpan timeout, CancellationToken ct, Action<string>? progress = null)
        {
            if (tools.Status().CalculixPath == null)
            {
                progress?.Invoke("Installing CalculiX (one-time)…");
                await tools.EnsureCalculixAsync(msg => progress?.Invoke(msg), ct);
            }
            string ccxExe = tools.ResolveCalculixOrThrow();

            string jobInp = Path.Combine(runDir, $"job_v{version}.inp");
            string includeLine = $"*INCLUDE, INPUT={Path.GetFileName(meshInpPath)}\n";
            File.WriteAllText(jobInp, includeLine + deck);

            string jobName = Path.GetFileNameWithoutExtension(jobInp);
            var r = await ProcessRunner.RunAsync(ccxExe, new[] { "-i", jobName }, runDir, timeout, null, ct);
            string combinedLog = $"--- stdout ---\n{r.stdout}\n--- stderr ---\n{r.stderr}";

            var outputs = Directory.GetFiles(runDir, jobName + ".*")
                .Where(p => Path.GetFileName(p) != Path.GetFileName(jobInp))
                .Select(p => new FileInfo(p))
                .ToList();

            bool solved = r.exit == 0 && outputs.Any(f => f.Extension.Equals(".frd", StringComparison.OrdinalIgnoreCase));
            string summary = solved
                ? SummariseDat(outputs.FirstOrDefault(f => f.Extension.Equals(".dat", StringComparison.OrdinalIgnoreCase)))
                : "";
            return (solved, outputs, summary, combinedLog);
        }

        /// <summary>
        /// Summary of the mesh for deck authoring: node count and bounding box, then every
        /// keyword block (*ELEMENT with its ELSET, *ELSET, *NSET, …) with its entry count. gmsh
        /// writes all node coordinates first, so the set names only appear after the whole
        /// *NODE block and the file has to be read to the end.
        /// </summary>
        public static string ReadMeshIntro(string meshInp)
        {
            const int MaxBlocks = 80;
            try
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                long nodes = 0;
                double[] min = { double.MaxValue, double.MaxValue, double.MaxValue };
                double[] max = { double.MinValue, double.MinValue, double.MinValue };
                var blocks = new List<(string header, long count)>();
                string? header = null;
                bool isNode = false, generate = false;
                long count = 0;

                void Flush()
                {
                    if (header != null && !isNode) blocks.Add((header, count));
                }

                foreach (var raw in File.ReadLines(meshInp))
                {
                    string l = raw.Trim();
                    if (l.Length == 0 || l.StartsWith("**")) continue;
                    if (l.StartsWith("*"))
                    {
                        Flush();
                        header = l.Length > 160 ? l.Substring(0, 160) + "…" : l;
                        string kw = l.Split(',')[0].Trim();
                        isNode = kw.Equals("*NODE", StringComparison.OrdinalIgnoreCase);
                        generate = l.Contains("GENERATE", StringComparison.OrdinalIgnoreCase);
                        count = 0;
                        continue;
                    }
                    if (header == null) continue;
                    var parts = l.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    if (isNode)
                    {
                        nodes++;
                        for (int i = 0; i < 3 && i + 1 < parts.Length; i++)
                            if (double.TryParse(parts[i + 1], System.Globalization.NumberStyles.Float, inv, out var v))
                            { min[i] = Math.Min(min[i], v); max[i] = Math.Max(max[i], v); }
                    }
                    else if (header.StartsWith("*ELEMENT", StringComparison.OrdinalIgnoreCase)) count++;
                    else if (generate && parts.Length >= 2
                        && long.TryParse(parts[0], out var a) && long.TryParse(parts[1], out var b))
                    {
                        long step = parts.Length >= 3 && long.TryParse(parts[2], out var st) && st > 0 ? st : 1;
                        count += b >= a ? (b - a) / step + 1 : 0;
                    }
                    else count += parts.Length;
                }
                Flush();

                var sb = new StringBuilder();
                sb.AppendLine($"mesh.inp: {nodes} nodes (no NSET on *NODE unless listed below).");
                if (nodes > 0 && min[0] <= max[0])
                    sb.AppendLine(string.Format(inv, "Node bounding box (mm): x {0:0.###}..{1:0.###}, y {2:0.###}..{3:0.###}, z {4:0.###}..{5:0.###}",
                        min[0], max[0], min[1], max[1], min[2], max[2]));
                sb.AppendLine("Keyword blocks (set names the deck can target) with entry counts:");
                foreach (var (h, c) in blocks.Take(MaxBlocks))
                    sb.AppendLine($"{h}   [{c}]");
                if (blocks.Count > MaxBlocks) sb.AppendLine($"… {blocks.Count - MaxBlocks} more blocks not shown.");
                return sb.ToString();
            }
            catch { return ""; }
        }

        public static string SummariseDat(FileInfo? dat)
        {
            if (dat == null || !dat.Exists) return "Solve completed; no .dat summary file produced.";
            try
            {
                var lines = File.ReadAllLines(dat.FullName);
                var sb = new StringBuilder();
                sb.AppendLine($"CalculiX solve OK. Result file: {dat.Name} ({dat.Length / 1024} KB).");
                int kept = 0;
                foreach (var ln in lines)
                {
                    if (kept >= 12) break;
                    if (ln.Contains("stress", StringComparison.OrdinalIgnoreCase)
                        || ln.Contains("displacement", StringComparison.OrdinalIgnoreCase)
                        || ln.Contains("maximum", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine(ln.TrimEnd());
                        kept++;
                    }
                }
                if (kept == 0) sb.AppendLine("(.frd written for full field; .dat had no max-stress / max-displacement lines — add *NODE PRINT in the deck for summary metrics.)");
                return sb.ToString();
            }
            catch (Exception ex) { return $"Solve completed; failed to read .dat ({ex.Message})."; }
        }

        private static string Tail(string s, int max) =>
            string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : "…" + s[^max..]);
    }
}
