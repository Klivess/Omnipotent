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
