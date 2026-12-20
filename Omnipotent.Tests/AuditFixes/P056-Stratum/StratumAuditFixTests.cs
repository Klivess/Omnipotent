using Omnipotent.Services.Stratum;

namespace Omnipotent.Tests.Stratum.AuditFixes
{
    public class StratumFirmwareHostSafetyTests
    {
        private static FirmwareProject Project(string ini, params (string path, string content)[] extra)
        {
            var p = new FirmwareProject();
            p.Files.Add(new FirmwareFile { Path = "platformio.ini", Content = ini });
            p.Files.Add(new FirmwareFile { Path = "src/main.cpp", Content = "void setup(){} void loop(){}" });
            foreach (var (path, content) in extra) p.Files.Add(new FirmwareFile { Path = path, Content = content });
            return p;
        }

        [Fact]
        public void ExtraScripts_AreRejected()
        {
            var errors = StratumFirmwareOps.ValidateProject(Project(
                "[env:default]\nplatform = espressif32\nboard = esp32doit-devkit-v1\nframework = arduino\nextra_scripts = pre:stamp.py\n"));
            Assert.Contains(errors, e => e.Contains("extra_scripts"));
        }

        [Theory]
        [InlineData("stamp.py")]
        [InlineData("lib/evil/library.json")]
        [InlineData("boards/esp32doit-devkit-v1.json")]
        [InlineData(".pio/libdeps/default/x/library.properties")]
        [InlineData("SConstruct")]
        [InlineData("extra.ini")]
        public void HostRunnableFiles_AreRejected(string path)
        {
            var errors = StratumFirmwareOps.ValidateProject(Project("[env:default]\n", (path, "x")));
            Assert.Contains(errors, e => e.Contains(path) && e.Contains("not allowed"));
        }

        [Theory]
        [InlineData("build_flags = !python make_flags.py")]
        [InlineData("build_flags = -wrapper python,-c,print(1)")]
        [InlineData("build_flags = \\-wrapper python")]
        [InlineData("build_flags = -specs=evil.specs")]
        [InlineData("build_flags = -Wl,-plugin,x")]
        [InlineData("build_flags = -fplugin=x.so")]
        [InlineData("build_flags = @flags.txt")]
        [InlineData("build_flags = -I/etc")]
        [InlineData("build_flags = -DX=${sysenv.SECRET}")]
        [InlineData("lib_deps = https://github.com/someone/evil.git")]
        [InlineData("lib_deps = symlink://../x")]
        [InlineData("lib_deps = file:///tmp/x")]
        [InlineData("extends = other")]
        public void DangerousIniSettings_AreRejected(string line)
        {
            var errors = StratumFirmwareOps.ValidateProject(Project("[env:default]\nboard = pico\n" + line + "\n"));
            Assert.Contains(errors, e => e.StartsWith("platformio.ini:"));
        }

        [Fact]
        public void OrdinaryIni_PassesAndIsRebuiltFromTarget()
        {
            string ini = "[platformio]\ndefault_envs = uno\nextra_configs = x.ini\n\n[env:uno]\nplatform = atmelavr\nboard = uno\nframework = arduino\n"
                + "build_flags =\n    -DLED_PIN=13\n    -Os -Wall -I include\nlib_deps =\n    adafruit/Adafruit NeoPixel@^1.12.0\nmonitor_speed = 9600\n";
            var project = Project(ini);
            Assert.Empty(StratumFirmwareOps.ValidateProject(project));

            var fixedIni = StratumFirmwareOps.EnsurePlatformIOIniMatchesTarget(project, ("esp32doit-devkit-v1", "arduino"))
                .Files.First(f => f.Path == "platformio.ini").Content;
            Assert.Contains("board = esp32doit-devkit-v1", fixedIni);
            Assert.Contains("platform = espressif32", fixedIni);
            Assert.DoesNotContain("board = uno", fixedIni);
            Assert.DoesNotContain("extra_configs", fixedIni);
            Assert.Contains("-DLED_PIN=13", fixedIni);
            Assert.Contains("adafruit/Adafruit NeoPixel@^1.12.0", fixedIni);
            Assert.Contains("monitor_speed = 9600", fixedIni);
        }

        [Fact]
        public void EnsureIni_DropsDangerousSettingsEvenWhenBoardAndFrameworkArePresent()
        {
            var project = Project("[env:default]\nboard = pico\nframework = arduino\nextra_scripts = post:x.py\n");
            var fixedIni = StratumFirmwareOps.EnsurePlatformIOIniMatchesTarget(project, ("pico", "arduino"))
                .Files.First(f => f.Path == "platformio.ini").Content;
            foreach (var line in fixedIni.Split('\n').Where(l => !l.TrimStart().StartsWith(";")))
                Assert.DoesNotContain("extra_scripts", line);
        }
    }

    public class StratumMeshSummaryTests
    {
        [Fact]
        public void ReadMeshIntro_ListsSetNamesThatComeAfterTheNodes()
        {
            string path = Path.Combine(Path.GetTempPath(), "stratum_mesh_" + Guid.NewGuid().ToString("N") + ".inp");
            var lines = new List<string> { "*Heading", " mesh.inp", "*NODE" };
            for (int i = 1; i <= 500; i++) lines.Add($"{i}, {i * 0.1:0.0}, 0, {i * 0.2:0.0}");
            lines.Add("******* E L E M E N T S *************");
            lines.Add("*ELEMENT, type=C3D4, ELSET=Volume1");
            lines.Add("1, 1, 2, 3, 4");
            lines.Add("2, 2, 3, 4, 5");
            lines.Add("*NSET,NSET=Fixed");
            lines.Add("1, 2, 3,");
            lines.Add("4");
            lines.Add("*ELSET,ELSET=Range,GENERATE");
            lines.Add("1, 9, 2");
            File.WriteAllLines(path, lines);
            try
            {
                string summary = StratumSimulationOps.ReadMeshIntro(path);
                Assert.Contains("500 nodes", summary);
                Assert.Contains("ELSET=Volume1   [2]", summary);
                Assert.Contains("NSET=Fixed   [4]", summary);
                Assert.Contains("ELSET=Range,GENERATE   [5]", summary);
                Assert.Contains("z 0.2..100", summary);
            }
            finally { File.Delete(path); }
        }
    }

    public class StratumGeometryQuotingTests
    {
        [Fact]
        public void ApostropheInSubtaskTitle_StaysInsidePythonStrings()
        {
            var entry = new StratumCompositionEntry { StagedFileName = "a.step", SubtaskTitle = "Driver's panel" };
            string script = StratumGeometryOps.BuildCollisionScript(entry, new List<StratumCompositionEntry>());
            Assert.Contains("'Driver_s_panel_1'", script);
            Assert.Contains("'Driver\\'s panel'", script);
            Assert.DoesNotContain("'Driver's", script);
        }
    }
}
