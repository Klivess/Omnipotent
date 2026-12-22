using System;
using System.Threading.Tasks;

namespace Omnipotent.Services.KliveRAG
{
    /// <summary>
    /// Counts the calls that are using the embedder, so that a stop releases it only once the last of them has
    /// returned. Its ONNX session is native memory: released while a batch is still being computed in it, it takes the
    /// whole process down, and .NET cannot catch that.
    /// </summary>
    public sealed class RagEmbedGate
    {
        private readonly object sync = new();
        private int running;
        private bool closed;
        private Action? release;

        /// <summary>Runs one call that uses the embedder; refused (as cancelled) once the gate is closed.</summary>
        public async Task<T> RunAsync<T>(Func<Task<T>> call)
        {
            lock (sync)
            {
                if (closed) throw new OperationCanceledException("The embedder has been stopped.");
                running++;
            }
            try { return await call().ConfigureAwait(false); }
            finally
            {
                Action? last = null;
                lock (sync)
                {
                    if (--running == 0 && closed) (last, release) = (release, null);
                }
                last?.Invoke();
            }
        }

        /// <summary>Refuses new calls and runs <paramref name="onIdle"/> once, when none is left: now, or as the last returns.</summary>
        public void Close(Action onIdle)
        {
            lock (sync)
            {
                if (closed) return;
                closed = true;
                if (running > 0)
                {
                    release = onIdle;
                    return;
                }
            }
            onIdle();
        }
    }
}
