using System;
using System.Threading;
using System.Threading.Tasks;

namespace TwichNarezki.Services
{
    /// <summary>
    /// Ограничивает тяжёлые фоновые операции приложения.
    /// Запись Streamlink/FFmpeg сюда не передаётся и не ожидает эту очередь.
    /// </summary>
    public static class BackgroundWorkCoordinator
    {
        private static readonly SemaphoreSlim AiGate = new(1, 1);
        private static readonly SemaphoreSlim MediaGate = new(1, 1);

        public static async Task<IDisposable> EnterAiAsync(
            CancellationToken cancellationToken = default)
        {
            await AiGate.WaitAsync(cancellationToken);
            return new Releaser(AiGate);
        }

        public static async Task<IDisposable> EnterMediaAsync(
            CancellationToken cancellationToken = default)
        {
            await MediaGate.WaitAsync(cancellationToken);
            return new Releaser(MediaGate);
        }

        private sealed class Releaser : IDisposable
        {
            private SemaphoreSlim? _semaphore;

            public Releaser(SemaphoreSlim semaphore)
            {
                _semaphore = semaphore;
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref _semaphore, null)?.Release();
            }
        }
    }
}
