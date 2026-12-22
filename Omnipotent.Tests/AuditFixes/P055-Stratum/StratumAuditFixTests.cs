using Omnipotent.Data_Handling;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.Stratum;

namespace Omnipotent.Tests.AuditFixes.P055_Stratum
{
    public class StratumHostCodePermissionTests
    {
        private static KMProfileManager.KMProfile Profile(params string[] keys) => new()
        {
            UserID = "p1",
            Name = "Guest",
            CanLogin = true,
            Grants = keys.Select(k => new PermissionGrant { Key = k, GrantedUtc = DateTime.UtcNow }).ToList(),
        };

        [Fact]
        public void DesignRunAlone_DoesNotLetTheEngineerRunCodeOnTheServer()
        {
            Assert.False(StratumEngineerTools.CanRunHostCode(Profile(StratumPerms.DesignRun.Key)));
            Assert.False(StratumEngineerTools.CanRunHostCode(null));
        }

        [Fact]
        public void OwnerAndExplicitGrant_MayRunCode_ButNotReadOnly()
        {
            Assert.True(StratumEngineerTools.CanRunHostCode(new KMProfileManager.KMProfile { UserID = "o", CanLogin = true, IsOwner = true }));
            Assert.True(StratumEngineerTools.CanRunHostCode(Profile(StratumPerms.HostCode.Key)));

            var readOnly = Profile(StratumPerms.HostCode.Key);
            readOnly.ReadOnly = true;
            Assert.False(StratumEngineerTools.CanRunHostCode(readOnly));
        }

        [Fact]
        public void HostCodePermission_IsOwnerOnlyByDefault_AndCoversTheCodeRunningTools()
        {
            Assert.Equal(ProfileRank.Klives, StratumPerms.HostCode.LegacyRank);
            Assert.Contains("stratum.design.run", StratumPerms.HostCode.Implies);
            foreach (var tool in new[] { "generate_part", "compile_firmware", "run_fea" })
                Assert.Contains(tool, StratumEngineerTools.HostCodeTools);
            Assert.Contains("Do not retry", StratumEngineerTools.HostCodeRefusal("generate_part"));
        }
    }

    public class StratumGateIdTests
    {
        [Fact]
        public void OnlyGuidGateIdsAreAccepted()
        {
            Assert.True(StratumAgentManager.IsValidGateID(Guid.NewGuid().ToString("N")));
            Assert.False(StratumAgentManager.IsValidGateID(@"..\..\victim\gates\" + Guid.NewGuid().ToString("N")));
            Assert.False(StratumAgentManager.IsValidGateID(@"C:\Windows\win"));
            Assert.False(StratumAgentManager.IsValidGateID(""));
            Assert.False(StratumAgentManager.IsValidGateID(null));
        }
    }

    public class StratumRelativeRotationTests
    {
        private static void AssertSameRotation(double[] world, double[] host)
        {
            var rel = StratumSpatialMath.RelativeRotationDeg(world, host);
            foreach (var v in new[] { new[] { 1.0, 0, 0 }, new[] { 0.0, 1, 0 }, new[] { 0.0, 0, 1 }, new[] { 1.0, -2, 3 } })
            {
                var expected = StratumSpatialMath.RotateEulerXyzInverseDeg(StratumSpatialMath.RotateEulerXyzDeg(v, world), host);
                var actual = StratumSpatialMath.RotateEulerXyzDeg(v, rel);
                for (int i = 0; i < 3; i++) Assert.Equal(expected[i], actual[i], 9);
            }
        }

        [Theory]
        [InlineData(0, 0, 90, 90, 0, 0)]
        [InlineData(30, 45, 60, 10, -20, 70)]
        [InlineData(10, 90, 30, 0, 0, 0)]   // gimbal lock in the result
        [InlineData(0, 0, 0, 45, 90, 0)]
        [InlineData(180, 0, 0, 0, 180, 0)]
        public void RelativeRotation_IsHostInverseTimesWorld(double wx, double wy, double wz, double hx, double hy, double hz)
            => AssertSameRotation(new[] { wx, wy, wz }, new[] { hx, hy, hz });

        [Fact]
        public void SubtractingEulerTriples_WasWrongForMixedAxes()
        {
            // Host (90,0,0) carrying a module rotated (0,0,90): the old subtraction gave (-90,0,90).
            var world = new[] { 0.0, 0, 90 };
            var host = new[] { 90.0, 0, 0 };
            var subtracted = StratumSpatialMath.Subtract(world, host);
            var v = new[] { 1.0, 0, 0 };
            var expected = StratumSpatialMath.RotateEulerXyzInverseDeg(StratumSpatialMath.RotateEulerXyzDeg(v, world), host);
            var wrong = StratumSpatialMath.RotateEulerXyzDeg(v, subtracted);
            Assert.True(Math.Abs(expected[1] - wrong[1]) + Math.Abs(expected[2] - wrong[2]) > 0.5);
            AssertSameRotation(world, host);
        }

        [Fact]
        public void IntegrationFeatures_UseTheNearestInstanceOfAReplicatedHost()
        {
            var bp = new MechanicalBlueprint
            {
                Slots = new List<MechanicalBlueprintSlot>
                {
                    new()
                    {
                        SubtaskTitle = "Pod", Quantity = 2,
                        Instances = new List<double[]> { new[] { 100.0, 0, 0, 0, 0, 90 }, new[] { -100.0, 0, 0, 0, 0, 0 } },
                    },
                },
            };
            var layout = new StratumElectronicsLayout
            {
                Placements = new List<ElectronicsModulePlacement>
                {
                    new()
                    {
                        InstanceId = "s1", ModuleId = "sensor.mpu6050", HostingPart = "Pod",
                        WorldPositionMm = new[] { 100.0, 5, 0 }, WorldRotationDeg = new[] { 90.0, 0, 0 },
                        Footprint = new ModuleFootprint { DxMm = 10, DyMm = 10, DzMm = 2, MountStrategy = "" },
                    },
                },
            };
            StratumContractEngine.AttachIntegrationFeatures(bp, layout, StratumDimensionRegistry.CreateDefault());
            var res = bp.Slots[0].IntegrationFeatures.Single(f => f.FeatureKind == "reservation");

            // Instance at (100,0,0) turned 90° about Z: world +Y 5 mm is local +X 5 mm.
            Assert.Equal(5.0, res.LocalPositionMm[0], 6);
            Assert.Equal(0.0, res.LocalPositionMm[1], 6);
            Assert.Equal(0.0, res.LocalPositionMm[2], 6);
            var v = new[] { 0.0, 1, 0 };
            var expected = StratumSpatialMath.RotateEulerXyzInverseDeg(StratumSpatialMath.RotateEulerXyzDeg(v, new[] { 90.0, 0, 0 }), new[] { 0.0, 0, 90 });
            var actual = StratumSpatialMath.RotateEulerXyzDeg(v, res.LocalRotationDeg);
            for (int i = 0; i < 3; i++) Assert.Equal(expected[i], actual[i], 9);
        }

        [Fact]
        public void ShortConnectorPosition_DoesNotThrow()
        {
            var bp = new MechanicalBlueprint { Slots = new List<MechanicalBlueprintSlot> { new() { SubtaskTitle = "Base" } } };
            var layout = new StratumElectronicsLayout
            {
                Placements = new List<ElectronicsModulePlacement>
                {
                    new()
                    {
                        InstanceId = "u1", ModuleId = "mcu.esp32_devkit", HostingPart = "Base",
                        Footprint = new ModuleFootprint
                        {
                            DxMm = 10, DyMm = 10, DzMm = 2, MountStrategy = "",
                            Connectors = new List<ConnectorAccess> { new() { Kind = "usb-c", LocalPositionMm = new[] { 1.0 } } },
                        },
                    },
                },
            };
            StratumContractEngine.AttachIntegrationFeatures(bp, layout, StratumDimensionRegistry.CreateDefault());
            Assert.Contains(bp.Slots[0].IntegrationFeatures, f => f.FeatureKind == "wall-cutout");
        }
    }

    public class StratumLayoutAndDesignValidationTests
    {
        private static StratumElectronicsDesign Design(params (string id, string module)[] modules) => new()
        {
            Modules = modules.Select(m => new ElectronicsModuleInstance { InstanceId = m.id, ModuleId = m.module, Role = "x" }).ToList(),
        };

        private static ElectronicsWire W(string fi, string fp, string ti, string tp) =>
            new() { FromInstance = fi, FromPin = fp, ToInstance = ti, ToPin = tp, Signal = fp };

        [Fact]
        public void Layout_RejectsUnknownModuleAndUndeclaredInstance_AndChecksDesignModule()
        {
            var design = Design(("u1", "mcu.esp32_devkit"), ("s1", "sensor.mpu6050"));
            var layout = new StratumElectronicsLayout
            {
                Placements = new List<ElectronicsModulePlacement>
                {
                    new() { InstanceId = "u1", ModuleId = "mcu.esp32", HostingPart = "Base" },          // typo
                    new() { InstanceId = "s1", ModuleId = "", HostingPart = "Base" },                   // filled from design
                    new() { InstanceId = "ghost", ModuleId = "sensor.mpu6050", HostingPart = "Base" },  // not in the design
                },
            };
            var errors = StratumElectronicsOps.ValidateAndBackfillLayout(layout, design, new List<string> { "Base" });
            Assert.Contains(errors, e => e.Contains("mcu.esp32'") && e.Contains("unknown moduleId"));
            Assert.Contains(errors, e => e.Contains("mcu.esp32_devkit"));
            Assert.Contains(errors, e => e.Contains("ghost"));
            Assert.Equal("sensor.mpu6050", layout.Placements[1].ModuleId);
            Assert.True(layout.Placements[1].Footprint.DxMm > 0);
            Assert.Equal(0, layout.Placements[0].Footprint.DxMm);
        }

        [Fact]
        public void Design_WithoutPowerOrGroundWiring_IsRejected()
        {
            var design = Design(("u1", "mcu.esp32_devkit"), ("s1", "sensor.mpu6050"));
            var errors = StratumElectronicsOps.ValidateDesign(design);
            Assert.Contains(errors, e => e.Contains("s1.VCC"));
            Assert.Contains(errors, e => e.Contains("Ground of s1"));
        }

        [Fact]
        public void Design_WithPowerAndCommonGround_Passes()
        {
            var design = Design(("u1", "mcu.esp32_devkit"), ("s1", "sensor.mpu6050"), ("s2", "sensor.bmp280"));
            design.Wires = new List<ElectronicsWire>
            {
                W("u1", "3V3", "s1", "VCC"), W("s1", "VCC", "s2", "VCC"),   // daisy-chained rail
                W("u1", "GND", "s1", "GND"), W("s1", "GND", "s2", "GND"),
            };
            Assert.Empty(StratumElectronicsOps.ValidateDesign(design));
        }

        [Fact]
        public void Design_SupplyPassesThroughAHighSideCurrentSensor()
        {
            StratumElectronicsDesign Sensed(params ElectronicsWire[] extra)
            {
                var d = Design(("u1", "mcu.esp32_devkit"), ("b1", "power.battery_lipo_3s"), ("i1", "sensor.ina219"), ("m1", "driver.l298n"));
                d.Wires = new List<ElectronicsWire>
                {
                    W("u1", "3V3", "i1", "VCC"), W("i1", "VIN-", "m1", "VCC"),
                    W("u1", "GND", "i1", "GND"), W("u1", "GND", "m1", "GND"), W("u1", "GND", "b1", "V-"),
                };
                d.Wires.AddRange(extra);
                return d;
            }
            Assert.Empty(StratumElectronicsOps.ValidateDesign(Sensed(W("b1", "V+", "i1", "VIN+"))));
            Assert.Contains(StratumElectronicsOps.ValidateDesign(Sensed()), e => e.Contains("m1.VCC") && e.Contains("reaches no supply"));
            Assert.Contains(StratumElectronicsOps.ValidateDesign(Sensed(W("b1", "V+", "i1", "VIN+"), W("i1", "VIN-", "u1", "GND"))), e => e.Contains("short"));
        }

        [Fact]
        public void Design_PowerToGround_IsAShort_AndSplitGroundsAreRejected()
        {
            var shorted = Design(("u1", "mcu.esp32_devkit"), ("s1", "sensor.mpu6050"));
            shorted.Wires = new List<ElectronicsWire> { W("u1", "3V3", "s1", "GND"), W("u1", "3V3", "s1", "VCC") };
            Assert.Contains(StratumElectronicsOps.ValidateDesign(shorted), e => e.Contains("short"));

            var split = Design(("u1", "mcu.esp32_devkit"), ("b1", "power.battery_lipo_3s"), ("s1", "sensor.mpu6050"));
            split.Wires = new List<ElectronicsWire>
            {
                W("u1", "3V3", "s1", "VCC"), W("u1", "GND", "s1", "GND"),
                W("b1", "V+", "u1", "5V"),   // battery ground never joined
            };
            Assert.Contains(StratumElectronicsOps.ValidateDesign(split), e => e.Contains("Ground of b1"));
        }
    }

    public class StratumScriptInjectionTests
    {
        private const string Evil = "x'+str(__import__('os').system('calc'))+'";

        /// <summary>What a Python line-by-line reader sees outside its string literals and comments.</summary>
        private static string CodeOutsideLiterals(string script)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var line in script.Replace("\r\n", "\n").Split('\n', '\r'))
            {
                char quote = '\0';
                for (int i = 0; i < line.Length; i++)
                {
                    char c = line[i];
                    if (quote != '\0')
                    {
                        if (c == '\\') i++;
                        else if (c == quote) quote = '\0';
                    }
                    else if (c is '\'' or '"') quote = c;
                    else if (c == '#') break;
                    else sb.Append(c);
                }
                Assert.True(quote == '\0', "Unterminated literal: " + line);
                sb.Append('\n');
            }
            return sb.ToString();
        }

        private static void AssertInert(string script)
        {
            Assert.Contains("__import__", script); // the text is there, as data
            Assert.DoesNotContain("__import__", CodeOutsideLiterals(script));
        }

        [Fact]
        public void Reader_SeesCodeThatLeftItsLiteral()
            => Assert.Contains("__import__", CodeOutsideLiterals($"_placed.append(('{Evil}_1', 1))"));

        [Theory]
        [InlineData(Evil)]
        [InlineData("a\\'+__import__('os').system('calc')+'")]
        [InlineData("a\n__import__('os').system('calc')\r#")]
        public void SubtaskTitle_CannotAddPythonToAnyGeometryScript(string title)
        {
            var part = StratumEngineerTools.PlacedPart("a.step", title, new MechanicalBlueprintSlot { SubtaskTitle = title });
            var other = StratumEngineerTools.PlacedPart("b.step", title + "2", null);
            var both = new List<StratumCompositionEntry> { part, other };
            AssertInert(StratumGeometryOps.BuildRenderScript(both, "render.png", title));
            AssertInert(StratumGeometryOps.BuildCompositionScript(both, new MechanicalBlueprint(), null));
            AssertInert(StratumGeometryOps.BuildCollisionScript(part, new List<StratumCompositionEntry> { other }));
            AssertInert(StratumGeometryOps.BuildMeasureDistanceScript(part, other));
        }

        [Fact]
        public void InstanceIdOfAnOldSavedLayout_CannotAddPythonToTheCompositionScript()
        {
            var layout = new StratumElectronicsLayout
            {
                Placements = new List<ElectronicsModulePlacement>
                {
                    new() { InstanceId = Evil, ModuleId = "sensor.mpu6050", Footprint = new ModuleFootprint { DxMm = 1, DyMm = 1, DzMm = 1 } },
                },
            };
            AssertInert(StratumGeometryOps.BuildCompositionScript(
                new List<StratumCompositionEntry> { StratumEngineerTools.PlacedPart("a.step", "Base", null) },
                new MechanicalBlueprint(), StratumEngineerTools.ScriptSafeLayout(layout)));
        }

        [Theory]
        [InlineData(Evil)]
        [InlineData("a b")]
        [InlineData("u1\n")]
        public void DesignAndLayout_RejectUnsafeInstanceIds(string id)
        {
            var design = new StratumElectronicsDesign
            {
                Modules = new List<ElectronicsModuleInstance> { new() { InstanceId = id, ModuleId = "mcu.esp32_devkit", Role = "x" } },
            };
            var layout = new StratumElectronicsLayout
            {
                Placements = new List<ElectronicsModulePlacement> { new() { InstanceId = id, ModuleId = "mcu.esp32_devkit", HostingPart = "Base" } },
            };
            Assert.Contains(StratumElectronicsOps.ValidateDesign(design), e => e.Contains("not allowed"));
            Assert.Contains(StratumElectronicsOps.ValidateAndBackfillLayout(layout, design, new List<string> { "Base" }), e => e.Contains("not allowed"));
        }

        [Fact]
        public void ContractOfATitleWithAnApostrophe_StillExemptsThePair()
        {
            var bp = new MechanicalBlueprint
            {
                Contracts = new List<AssemblyContract> { new() { ContractId = "c1", PartA = "Driver's seat", PartB = "Base" } },
            };
            var pair = new StratumCollisionPair
            {
                A = "a_1", B = "b_1", MinClearanceMm = 0,
                ATask = StratumEngineerTools.PlacedPart("a.step", "Driver's seat", null).SubtaskTitle,
                BTask = "Base",
            };
            Assert.Empty(StratumGeometryOps.EvaluateCollisions(new List<StratumCollisionPair> { pair }, bp, StratumDimensionRegistry.CreateDefault()));
        }
    }

    public class StratumSolveStorageTests
    {
        [Fact]
        public void OneSolvesFiles_StayCurrentTogether_AcrossRestarts()
        {
            string dir = Path.Combine(Path.GetTempPath(), "stratum_solve_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var storage = new StratumStorage(_ => { });
            storage.Load();
            string userID = "test_" + Guid.NewGuid().ToString("N");
            var project = storage.CreateProject(userID, "solve", "");
            string projectID = project.ProjectID, revisionID = project.Revisions[0].RevisionID;

            // As the .frd bucket is ordered by CreatedAt, keep consecutive solves apart.
            void Solve(int n, params string[] extensions)
            {
                Thread.Sleep(30);
                StratumEngineerTools.StoreSolveOutputs(storage, projectID, revisionID, extensions.Select(e =>
                {
                    string path = Path.Combine(dir, "job_v1" + e);
                    File.WriteAllText(path, $"solve {n} {e}");
                    return new FileInfo(path);
                }).ToList(), () => new Dictionary<string, string> { ["solve"] = n.ToString() });
                storage.AddArtifact(projectID, revisionID, StratumArtifactKind.Document, "fea_deck.inp", "text/plain", new byte[] { (byte)n },
                    null, role: StratumArtifactRoles.SimulationResult, subtaskTitle: null);
            }
            void Reload() { storage = new StratumStorage(_ => { }); storage.Load(); }
            string[] Current() => storage.GetProject(projectID)!.Revisions.SelectMany(r => r.Artifacts)
                .Where(a => a.Kind == StratumArtifactKind.SimulationResult && string.IsNullOrEmpty(a.SupersededByArtifactID))
                .Select(a => a.Metadata.GetValueOrDefault("solve", "old") + Path.GetExtension(a.FileName)).OrderBy(s => s, StringComparer.Ordinal).ToArray();

            try
            {
                // A result stored before each file type had its own bucket.
                storage.AddArtifact(projectID, revisionID, StratumArtifactKind.SimulationResult, "job_v1.sta", "text/plain", new byte[] { 9 },
                    null, role: StratumArtifactRoles.SimulationResult, subtaskTitle: null);

                Solve(1, ".cvg", ".12d", ".dat", ".frd", ".sta");
                var first = new[] { "1.12d", "1.cvg", "1.dat", "1.frd", "1.sta" };
                Assert.Equal(first, Current());
                Reload();
                Assert.Equal(first, Current());

                // The second solve has no .12d and no .cvg: the old ones must not come back as current.
                Solve(2, ".dat", ".frd", ".sta");
                var second = new[] { "2.dat", "2.frd", "2.sta" };
                Assert.Equal(second, Current());
                Reload();
                Assert.Equal(second, Current());
                Reload();
                Assert.Equal(second, Current());
            }
            finally
            {
                storage.DeleteProject(projectID, userID);
                Directory.Delete(dir, recursive: true);
                string blobs = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.StratumArtifactsDirectory), userID);
                if (Directory.Exists(blobs)) Directory.Delete(blobs, recursive: true);
            }
        }
    }

    public class StratumWorkDirSweepTests
    {
        [Fact]
        public void Sweep_RemovesOnlyStaleWorkFolders()
        {
            string root = Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.StratumWorkDirectory));
            string runDir = Path.Combine(root, "test_" + Guid.NewGuid().ToString("N"));
            string stale = Path.Combine(runDir, "part_old");
            string fresh = Path.Combine(runDir, "part_new");
            Directory.CreateDirectory(stale);
            Directory.CreateDirectory(fresh);
            File.WriteAllText(Path.Combine(stale, "candidate.step"), "x");
            Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-2));
            try
            {
                StratumEngineerTools.SweepStaleWorkDirs(TimeSpan.FromHours(1));
                Assert.False(Directory.Exists(stale));
                Assert.True(Directory.Exists(fresh));
            }
            finally
            {
                if (Directory.Exists(runDir)) Directory.Delete(runDir, recursive: true);
            }
        }
    }
}
