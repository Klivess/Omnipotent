using Omnipotent.Services.OmniscienceV3.Ingest.Media;
using SkiaSharp;

namespace Omnipotent.Tests.AuditFixes.P088
{
    /// <summary>What a cancelled or a slow image does to the OCR engine. The engine is a stand-in that comes back when it is told to.</summary>
    public class OcrEngineTests
    {
        private sealed class Engine : TesseractOcr.IRecogniser
        {
            public readonly ManualResetEventSlim Release = new(false);
            public volatile bool Holds, Disposed;

            public MediaTextResult Read(IReadOnlyList<byte[]> images, CancellationToken ct)
            {
                if (Holds) Release.Wait();
                return new MediaTextResult("SALE", 0.9, "eng");
            }

            public void Dispose() => Disposed = true;
        }

        private readonly List<Engine> engines = new();
        private bool nextHolds = true;

        private TesseractOcr Ocr(TimeSpan limit, TimeSpan rest) => new(null!, new[] { "eng" })
        {
            PerImageLimit = limit, Rest = rest, Loader = () => { var e = new Engine { Holds = nextHolds }; engines.Add(e); return e; },
        };

        private static async Task<MediaTextResult> ReadAsync(TesseractOcr ocr, CancellationToken ct = default)
        {
            using var frame = new SKBitmap(8, 8);
            return await ocr.ReadAsync(new[] { frame }, ct);
        }

        private static async Task WaitUntil(Func<bool> condition)
        {
            for (int i = 0; i < 500 && !condition(); i++) await Task.Delay(20);
            Assert.True(condition());
        }

        [Fact]
        public async Task CancelledImages_AreNotCountedAsHung_AndOcrGoesOn()
        {
            var ocr = Ocr(TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));
            for (int i = 0; i < TesseractOcr.MaxAbandoned + 1; i++)
            {
                using var cts = new CancellationTokenSource(50);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(ocr, cts.Token));
            }
            Assert.Equal(0, ocr.Abandoned);

            nextHolds = false;
            Assert.Equal("SALE", (await ReadAsync(ocr)).Text);
            // An engine that was inside a cancelled image is never used for another one, and is let go of when it comes back.
            Assert.Equal(TesseractOcr.MaxAbandoned + 2, engines.Count);
            foreach (var e in engines) e.Release.Set();
            await WaitUntil(() => engines.Take(engines.Count - 1).All(e => e.Disposed));
            Assert.False(engines[^1].Disposed);
        }

        [Fact]
        public async Task ThreeHungImages_RestOcr_UntilOneComesBack()
        {
            var ocr = Ocr(TimeSpan.FromMilliseconds(60), TimeSpan.FromHours(1));
            for (int i = 0; i < TesseractOcr.MaxAbandoned; i++) await Assert.ThrowsAsync<ImageUnreadableException>(() => ReadAsync(ocr));
            Assert.True(ocr.Resting);
            await Assert.ThrowsAsync<MediaTextUnavailableException>(() => ReadAsync(ocr));

            nextHolds = false;
            engines[0].Release.Set();
            await WaitUntil(() => !ocr.Resting && engines[0].Disposed);
            Assert.Equal("SALE", (await ReadAsync(ocr)).Text);
            foreach (var e in engines) e.Release.Set();
        }

        [Fact]
        public async Task HungImagesThatNeverComeBack_StopOcrForAWhile_NotForGood()
        {
            var ocr = Ocr(TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(300));
            for (int i = 0; i < TesseractOcr.MaxAbandoned; i++) await Assert.ThrowsAsync<ImageUnreadableException>(() => ReadAsync(ocr));
            nextHolds = false;
            await WaitUntil(() => !ocr.Resting);
            Assert.Equal(TesseractOcr.MaxAbandoned, ocr.Abandoned);
            Assert.Equal("SALE", (await ReadAsync(ocr)).Text);
            foreach (var e in engines) e.Release.Set();
        }
    }
}
