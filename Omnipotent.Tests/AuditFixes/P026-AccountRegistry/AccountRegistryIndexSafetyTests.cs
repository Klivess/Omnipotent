using Omnipotent.Services.AccountRegistry;
using Omnipotent.Tests.Demiurge;

namespace Omnipotent.Tests.AccountRegistry.AuditFixes
{
    /// <summary>
    /// A failed read of accounts.json used to come back as an empty registry, and the next
    /// account_register saved that one-account list over every stored account and secret. These
    /// run against a private index so the file's bytes can be compared before and after.
    /// </summary>
    [Collection("AccountRegistrySerial")]
    public sealed class AccountRegistryIndexSafetyTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "account-index-" + Guid.NewGuid().ToString("N"));
        private readonly string index;
        private readonly string key;

        public AccountRegistryIndexSafetyTests()
        {
            Directory.CreateDirectory(dir);
            index = Path.Combine(dir, "accounts.json");
            key = Path.Combine(dir, "root.key");
        }

        public void Dispose()
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        private AccountRegistryStore NewStore() => new(_ => { }, index, key);

        private static AccountRegistryStore.RegisterResult Register(AccountRegistryStore store, string service, string password) =>
            store.Register(service, "bot", null, new() { ["password"] = password }, null, "test", null, false, null);

        [Fact]
        public void DamagedIndex_RefusesEveryWrite_AndLeavesTheFileAsItWas()
        {
            Register(NewStore(), "first.test", "secret-1");
            string damaged = File.ReadAllText(index)[..^5];
            File.WriteAllText(index, damaged);

            var store = NewStore();
            Assert.Throws<InvalidOperationException>(() => Register(store, "second.test", "secret-2"));
            Assert.Throws<InvalidOperationException>(() => store.List());
            Assert.Equal(damaged, File.ReadAllText(index));
        }

        [Theory]
        [InlineData("")]
        [InlineData(" \r\n")]
        [InlineData("\0\0\0\0\0\0\0\0")]
        [InlineData("null")]
        public void EmptyOrBlankIndex_IsDamage_NotAnEmptyRegistry(string content)
        {
            Register(NewStore(), "first.test", "secret-1");
            File.WriteAllText(index, content);
            byte[] before = File.ReadAllBytes(index);

            var store = NewStore();
            Assert.Throws<InvalidOperationException>(() => store.List());
            Assert.Throws<InvalidOperationException>(() => Register(store, "second.test", "secret-2"));
            Assert.Equal(before, File.ReadAllBytes(index));
        }

        [Fact]
        public void EmptyIndexWithAnUnusableRootKey_LeavesBothFilesAsTheyWere()
        {
            Register(NewStore(), "first.test", "secret-1");
            File.WriteAllText(index, "");
            File.WriteAllBytes(key, new byte[] { 1, 2, 3 });

            Assert.Throws<InvalidDataException>(() => Register(NewStore(), "second.test", "secret-2"));
            Assert.Equal(0, new FileInfo(index).Length);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(key));
        }

        [Fact]
        public void SavedEmptyRegistry_StillLoadsAsEmpty()
        {
            File.WriteAllText(index, "[]");
            var store = NewStore();
            Assert.Empty(store.List());
            Assert.True(Register(store, "first.test", "secret-1").Created);
        }

        [Fact]
        public void IndexWithAValueThisBuildDoesNotKnow_IsNotOverwritten()
        {
            Register(NewStore(), "first.test", "secret-1");
            string future = File.ReadAllText(index).Replace("\"Status\": \"Active\"","\"Status\": \"SomeFutureStatus\"");
            Assert.Contains("SomeFutureStatus", future);
            File.WriteAllText(index, future);

            Assert.Throws<InvalidOperationException>(() => Register(NewStore(), "second.test", "secret-2"));
            Assert.Equal(future, File.ReadAllText(index));
        }

        [Fact]
        public void LockedIndex_RefusesTheWrite_ThenWorksOnceReleased()
        {
            var first = Register(NewStore(), "first.test", "secret-1").Account!;
            string before = File.ReadAllText(index);
            var store = NewStore();

            using (new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Throws<InvalidOperationException>(() => Register(store, "second.test", "secret-2"));
            Assert.Equal(before, File.ReadAllText(index));

            Assert.True(Register(store, "second.test", "secret-2").Created);
            Assert.Equal(2, store.List().Count);
            Assert.Equal("secret-1", store.GetDecryptedSecret(first.AccountID, "password"));
        }

        [Fact]
        public void MissingIndex_StillStartsEmpty()
        {
            var store = NewStore();
            Assert.Empty(store.List());
            Assert.True(Register(store, "first.test", "secret-1").Created);
            Assert.Single(store.List());
        }

        [Fact]
        public void RevealListing_DecryptsEverySecretFromOneRead_InOrder()
        {
            var store = NewStore();
            var a = store.Register("a.test", "bot", null, new() { ["password"] = "pa", ["pin"] = "1111" },
                null, "test", null, false, null).Account!;
            var b = Register(store, "b.test", "pb").Account!;

            var revealed = store.ListWithDecryptedSecrets();

            var ra = revealed.Single(r => r.Account.AccountID == a.AccountID);
            Assert.Equal(ra.Account.Secrets.Select(s => s.Name == "pin" ? "1111" : "pa"), ra.SecretValues);
            Assert.Equal(new[] { "pb" }, revealed.Single(r => r.Account.AccountID == b.AccountID).SecretValues);
        }

        [Fact]
        public void CachedListing_IsInvalidatedByAWrite()
        {
            var store = NewStore();
            var account = Register(store, "first.test", "secret-1").Account!;

            var fill = CacheFillProbe.Fill(() => store.List());
            Assert.True(fill.WouldBeCached());
            Assert.True(fill.StillValid());

            store.SetSecret(account.AccountID, "password", "rotated");
            Assert.False(fill.StillValid());
        }
    }
}
