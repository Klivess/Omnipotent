namespace Omnipotent.Tests.AuditFixes.P104
{
    public sealed class FixtureFolderTests : IDisposable
    {
        private readonly string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fixture-folder-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose() => Directory.Delete(root, recursive: true);

        private string FileIn(params string[] folders)
        {
            string dir = Directory.CreateDirectory(Path.Combine(folders.Prepend(root).ToArray())).FullName;
            string file = Path.Combine(dir, "keep.txt");
            File.WriteAllText(file, "x");
            return file;
        }

        [Fact]
        public void TheFixturesFolder_IsEmptied_AndNothingBesideIt()
        {
            string stale = FileIn("site", "tests", "e2e", "fixtures", "omniblox", "render");
            string beside = FileIn("site", "tests", "e2e", "fixtures", "memescraper");
            string output = Path.Combine(root, "site", "tests", "e2e", "fixtures", "omniblox");

            Assert.Equal(output, FixtureFolder.Recreate(output + Path.DirectorySeparatorChar, "omniblox"));
            Assert.False(File.Exists(stale));
            Assert.True(File.Exists(beside));
            Assert.Empty(Directory.EnumerateFileSystemEntries(output));
        }

        [Theory]
        [InlineData("site")]                                     // the website's root
        [InlineData("site/tests/e2e/fixtures")]                  // every system's fixtures
        [InlineData("site/tests/e2e/fixtures/memescraper")]      // another system's
        [InlineData("site/omniblox")]                            // the right name in the wrong place
        [InlineData("site/tests/e2e/fixtures/omniblox/..")]      // resolves to the parent
        public void AnyOtherFolder_IsLeftAlone(string relative)
        {
            string output = Path.Combine(root, relative);
            Directory.CreateDirectory(output);
            string file = Path.Combine(output, "keep.txt");
            File.WriteAllText(file, "x");

            Assert.Throws<InvalidOperationException>(() => FixtureFolder.Recreate(output, "omniblox"));
            Assert.True(File.Exists(file));
        }
    }
}
