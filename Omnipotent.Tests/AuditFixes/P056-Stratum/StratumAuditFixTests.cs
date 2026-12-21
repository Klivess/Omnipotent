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
        [InlineData("platformio.ini.")]
        [InlineData("platformio.ini ")]
        [InlineData("PLATFO~1.INI")]
        [InlineData("lib/x/library.json ")]
        [InlineData("lib/x/library.json.")]
        [InlineData("lib\\x\\library.json")]
        [InlineData("x.py.")]
        [InlineData("lib./x/a.h")]
        [InlineData("src//a.h")]
        [InlineData(" src/a.h")]
        [InlineData("src/a\tb.h")]
        [InlineData("src/a&calc.exe&.cpp")]
        [InlineData("src/a -wrapper x.cpp")]
        [InlineData("avr-g++.bat")]
        [InlineData("lib/x/tool.exe")]
        [InlineData("lib/x/library.properties")]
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
        [InlineData("build_flags =\n  -DX ; note\n  -wrapper python,-c,print(1)")]
        [InlineData("build_flags = ';x' -wrapper python,-c,print(1)")]
        [InlineData("build_flags = -DX=1&calc.exe&")]
        [InlineData("build_flags = -DX=1|calc")]
        [InlineData("build_flags = -D X=%PATH%")]
        [InlineData("build_flags = -O2&calc.exe")]
        [InlineData("build_flags = -f''plugin=x")]
        [InlineData("build_flags = -W''l,-plugin,x")]
        [InlineData("build_flags = -fmodule-mapper=x")]
        [InlineData("build_flags = -Iinclude&calc.exe")]
        [InlineData("build_flags = -Iinclude/../../x")]
        [InlineData("build_flags =\n  -I\n  notes.txt")]
        [InlineData("build_flags = notes.txt")]
        [InlineData("build_flags = '-DX=\"a\"&calc.exe'")]
        [InlineData("build_unflags = -wrapper x")]
        [InlineData("lib_deps =\n  ;x\n  bblanchon/ArduinoJson ; note\n  https://github.com/someone/evil.git")]
        [InlineData("lib_deps = ';x', https://github.com/someone/evil.git")]
        [InlineData("lib_deps = someone/Unknown Library@^1.0.0")]
        [InlineData("lib_deps = someone/Adafruit NeoPixel")]
        [InlineData("lib_deps = bblanchon/ArduinoJson@https://x/y.zip")]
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

        private static string Rebuilt(FirmwareProject project)
        {
            Assert.Empty(StratumFirmwareOps.ValidateProject(project));
            return StratumFirmwareOps.EnsurePlatformIOIniMatchesTarget(project, ("pico", "arduino"))
                .Files.First(f => f.Path == "platformio.ini").Content.Replace("\r", "");
        }

        [Theory]
        [InlineData("-DVERSION=1.2.0-rc1+5")]
        [InlineData("-D LED_PIN=13 -U DEBUG")]
        [InlineData("-DSSID=\\\"home\\\"")]
        [InlineData("-DSSID='\"home\"'")]
        [InlineData("'-DURL=\"http://host:80/x\"'")]
        [InlineData("\"-DSSID=\\\"home\\\"\"")]
        [InlineData("-std=gnu++17 -Og -g3 -Wno-unused-variable -Werror=return-type -ffunction-sections -mfloat-abi=soft")]
        [InlineData("-Iinclude -I lib/My_Lib/src -I./src")]
        public void OrdinaryFlags_AreKept(string flags)
        {
            Assert.Contains("build_flags = " + flags + "\n", Rebuilt(Project("[env:default]\nbuild_flags = " + flags + " ; note\n")));
        }

        [Fact]
        public void InlineComments_AreNotWrittenBack()
        {
            string ini = Rebuilt(Project("[env:default] ; main\nbuild_flags =\n  -DX ; note one\n  # note two\n  -DY\n"));
            Assert.Contains("-DX\n", ini);
            Assert.Contains("-DY\n", ini);
            Assert.DoesNotContain("note", ini);
        }

        [Fact]
        public void KnownLibraries_AreAllowedAndWrittenWithTheirOwner()
        {
            string ini = Rebuilt(Project("[env:default]\nlib_deps =\n  Adafruit NeoPixel@^1.12.0\n  arduino-libraries/Servo, bogde/HX711 @ 0.7.5\n  HX711\n"));
            Assert.Contains("    adafruit/Adafruit NeoPixel@^1.12.0\n    arduino-libraries/Servo\n    bogde/HX711@0.7.5\n    bogde/HX711\n", ini);
        }

        [Fact]
        public void UnlistedLibrary_IsRefusedWithAlternatives_UnlessKlivesAddsIt()
        {
            var project = Project("[env:default]\nlib_deps = acme/Widget Driver@1.0.0\n");
            Assert.Contains(StratumFirmwareOps.ValidateProject(project),
                e => e.Contains("acme/Widget Driver") && e.Contains("adafruit/Adafruit NeoPixel"));
            try
            {
                StratumFirmwareOps.SetExtraLibraries("acme/Widget Driver, https://x/y.git");
                Assert.Empty(StratumFirmwareOps.ValidateProject(project));
            }
            finally { StratumFirmwareOps.SetExtraLibraries(""); }
        }

        [Fact]
        public void OrdinaryProjectLayout_IsAccepted()
        {
            Assert.Empty(StratumFirmwareOps.ValidateProject(Project("[env:default]\n",
                ("include/config.h", ""), ("lib/My Driver/src/driver.cpp", ""), ("lib/My Driver/LICENSE", ""),
                ("README.md", ""), ("partitions.csv", ""), ("data/index.html", ""), ("data/app.js", ""))));
        }

        [Theory]
        [InlineData("platformio.ini.")]
        [InlineData("../escape.txt")]
        public void WriteProjectToDisk_RefusesBeforeWritingAnything(string path)
        {
            string dir = Path.Combine(Path.GetTempPath(), "stratum_fw_" + Guid.NewGuid().ToString("N"));
            try
            {
                Assert.Throws<InvalidOperationException>(() => StratumFirmwareOps.WriteProjectToDisk(Project("[env:default]\n", (path, "x")), dir));
                Assert.False(Directory.Exists(dir));
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Compile_RefusesStoredProjectsThatFailTheChecks()
        {
            string dir = Path.Combine(Path.GetTempPath(), "stratum_fw_" + Guid.NewGuid().ToString("N"));
            var project = Project("[env:default]\nboard = pico\n", ("lib/x/library.properties", "ldflags=!cmd /c calc"));
            var (exit, _, stderr) = await StratumFirmwareOps.CompileAsync(null!, project, dir, TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.Equal(-1, exit);
            Assert.Contains("library.properties", stderr);
            Assert.False(Directory.Exists(dir));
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

    public class StratumStorageQuotaTests
    {
        [Fact]
        public void BytesOnDisk_CountsEveryBlobInTheFolder()
        {
            string dir = Path.Combine(Path.GetTempPath(), "stratum_quota_" + Guid.NewGuid().ToString("N"));
            Assert.Equal(0, StratumRoutes.BytesOnDisk(dir));
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllBytes(Path.Combine(dir, "a"), new byte[1000]);
                File.WriteAllBytes(Path.Combine(dir, "b"), new byte[234]);
                Assert.Equal(1234, StratumRoutes.BytesOnDisk(dir));
            }
            finally { Directory.Delete(dir, true); }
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
