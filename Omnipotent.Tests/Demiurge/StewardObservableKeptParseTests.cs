using System.Reflection;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

/// <summary>Reads answered from the kept parse must be what parsing the file would have given.</summary>
[Collection("DemiurgeSerial")]
public sealed class StewardObservableKeptParseTests
{
    private readonly string pid = "test_" + Guid.NewGuid().ToString("N");

    private static StewardObservableStore NewStore(bool keep = true) => new(_ => { }) { KeepParsedEnabled = keep };
    private static string Json(object? value) => JsonConvert.SerializeObject(value);

    private string PathOf(StewardObservableStore store) =>
        (string)typeof(StewardObservableStore).GetMethod("PathFor", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(store, new object[] { pid })!;

    /// <summary>Puts the last write far enough back for the parse to be kept, then reads twice.</summary>
    private void Settle(StewardObservableStore store, int minutesAgo = 10)
    {
        File.SetLastWriteTimeUtc(PathOf(store), DateTime.UtcNow.AddMinutes(-minutesAgo));
        store.List(pid);
        Assert.True(IsKept(store));
        store.List(pid);
    }

    private bool IsKept(StewardObservableStore store)
    {
        object parsed = typeof(StewardObservableStore).GetField("parsed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        return (bool)parsed.GetType().GetMethod("ContainsKey")!.Invoke(parsed, new object[] { pid })!;
    }

    private StewardObservableStore Filled()
    {
        var store = NewStore();
        store.Set(pid, "revenue", 10.25, null, ObservableFormat.Currency, "GBP", "Money in", "commander",
            staleAfter: TimeSpan.FromHours(3), validity: ObservableValidity.Valid, evidenceEventSequence: 7,
            evidenceArtifactIDs: new[] { "a1", "a2" });
        store.Adjust(pid, "revenue", "add", 0.1, "worker");
        store.Set(pid, "phase", null, "building", null, null, null, "commander");
        return store;
    }

    [Fact]
    public void KeptReadsEqualParsedReads()
    {
        var store = Filled();
        Settle(store);
        var plain = NewStore(keep: false);
        Assert.Equal(Json(plain.List(pid)), Json(store.List(pid)));
        Assert.Equal(Json(plain.Get(pid, "REVENUE")), Json(store.Get(pid, "REVENUE")));
        Assert.Null(store.Get(pid, "none"));
        Assert.False(IsKept(plain));
    }

    [Fact]
    public void ACopySharesNoListOrObjectWithItsSource()
    {
        var source = Filled().Get(pid, "revenue")!;
        var copy = source.Copy();
        Assert.Equal(Json(source), Json(copy));
        foreach (var type in new[] { typeof(StewardObservable), typeof(ObservableSample) })
            foreach (var property in type.GetProperties())
            {
                var t = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                Assert.True(t.IsValueType || t == typeof(string)
                    || property.Name is nameof(StewardObservable.History) or nameof(StewardObservable.EvidenceArtifactIDs),
                    $"{type.Name}.{property.Name} must be copied in Copy()");
            }
        Assert.NotSame(source.History, copy.History);
        Assert.NotSame(source.History[0], copy.History[0]);
        Assert.NotSame(source.EvidenceArtifactIDs, copy.EvidenceArtifactIDs);
    }

    [Fact]
    public void ChangingWhatAReadReturned_DoesNotReachTheNextRead()
    {
        var store = Filled();
        Settle(store);
        string before = Json(store.List(pid));
        var list = store.List(pid);
        list[0].Name = "changed";
        list[0].History[0].NumericValue = 99;
        list[0].History.Clear();
        list[0].EvidenceArtifactIDs.Add("a3");
        list.Clear();
        store.Get(pid, "revenue")!.NumericValue = 99;
        Assert.Equal(before, Json(store.List(pid)));
    }

    [Fact]
    public void EveryWriteShowsInTheNextRead_InThisStoreAndAnother()
    {
        var store = Filled();
        var other = NewStore();
        Settle(store);
        other.List(pid);

        store.Set(pid, "revenue", 20, null, null, null, null, "commander");
        Assert.Equal(20, store.Get(pid, "revenue")!.NumericValue);
        Assert.Equal(20, other.Get(pid, "revenue")!.NumericValue);
        Settle(store, 9);
        store.Adjust(pid, "revenue", "add", 1, "commander");
        Assert.Equal(21, store.Get(pid, "revenue")!.NumericValue);
        Settle(store, 8);
        Assert.True(store.Delete(pid, "revenue"));
        Assert.Null(store.Get(pid, "revenue"));
        Assert.Equal(Json(store.List(pid)), Json(NewStore().List(pid)));
    }

    [Fact]
    public void AnOutsideChangeIsSeen()
    {
        var store = Filled();
        Settle(store);
        string path = PathOf(store);
        File.WriteAllText(path, File.ReadAllText(path).Replace("building", "shipping"));
        Assert.Equal("shipping", store.Get(pid, "phase")!.TextValue);
    }

    [Fact]
    public void AFreshlyWrittenFileIsNotKept()
    {
        var store = Filled();
        File.SetLastWriteTimeUtc(PathOf(store), DateTime.UtcNow.AddMinutes(5));
        store.List(pid);
        Assert.False(IsKept(store));
    }

    [Fact]
    public void ADamagedOrMissingFileIsStillRestoredFromItsBackup()
    {
        var store = Filled();
        Settle(store);
        string path = PathOf(store), good = Json(store.List(pid));

        File.WriteAllText(path, "[{");
        Assert.Equal(good, Json(store.List(pid)));
        Assert.Equal(good, Json(JsonConvert.DeserializeObject<List<StewardObservable>>(File.ReadAllText(path))));

        Settle(store);
        File.Delete(path);
        Assert.Equal(good, Json(store.List(pid)));
        Assert.True(File.Exists(path));

        Settle(store);
        File.Delete(path + ".bak");
        Assert.Equal(good, Json(store.List(pid)));
        Assert.True(File.Exists(path + ".bak"));

        File.Delete(path);
        File.Delete(path + ".bak");
        Assert.Empty(store.List(pid));
    }

    [Fact]
    public void AReadThatFailedIsNotKept()
    {
        Filled();
        var store = NewStore();
        string path = PathOf(store);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-10));
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Empty(store.List(pid));
            Assert.False(IsKept(store));
        }
        Assert.Equal(2, store.List(pid).Count);
    }

    [Fact]
    public void NullsInTheFileReadAsBefore()
    {
        var store = NewStore();
        string path = PathOf(store);
        File.WriteAllText(path, "[null,{\"Name\":\"x\",\"History\":null,\"EvidenceArtifactIDs\":null}]");
        var list = store.List(pid);
        Assert.Null(list[0]);
        Assert.Null(list[1].History);
        Assert.Null(list[1].EvidenceArtifactIDs);
    }

    [Fact]
    public async Task ReadersAndWritersAtOnce_LoseNoWriteAndNeverGoBack()
    {
        var store = NewStore();
        store.Set(pid, "count", 0, null, null, null, null, "commander");
        var writers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 10; i++) store.Adjust(pid, "count", "add", 1, "worker");
        }));
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            double last = 0;
            for (int i = 0; i < 100; i++)
            {
                var o = store.Get(pid, "count")!;
                Assert.True(o.NumericValue >= last);
                Assert.Equal(o.NumericValue, o.History[^1].NumericValue);
                last = o.NumericValue!.Value;
                o.History.Clear();
            }
        }));
        await Task.WhenAll(writers.Concat(readers));
        Assert.Equal(40, store.Get(pid, "count")!.NumericValue);
        Assert.Equal(41, NewStore().Get(pid, "count")!.History.Count);
    }
}
