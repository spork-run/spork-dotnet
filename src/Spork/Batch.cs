#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Spork
{
    /// <summary>Outcome of one item run by <see cref="SporkBatch.RunSettledAsync{T, TResult}"/>.</summary>
    public sealed class BatchResult<TResult>
    {
        public TResult? Value { get; internal set; }
        public Exception? Error { get; internal set; }
        public bool Succeeded => Error == null;
    }

    /// <summary>Run many Spork calls with bounded concurrency, keeping input order.</summary>
    public static class SporkBatch
    {
        /// <summary>Run <paramref name="worker"/> over items; the first failure cancels the rest and is rethrown.</summary>
        public static async Task<TResult[]> RunAsync<T, TResult>(IEnumerable<T> items, Func<T, CancellationToken, Task<TResult>> worker, int concurrency = 8, CancellationToken cancellationToken = default)
        {
            if (worker == null) throw new ArgumentNullException(nameof(worker));
            var list = items?.ToList() ?? throw new ArgumentNullException(nameof(items));
            var results = new TResult[list.Count];
            if (list.Count == 0) return results;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Exception? first = null;
            await ForEachAsync(list.Count, concurrency, async i =>
            {
                try
                {
                    results[i] = await worker(list[i], cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (Interlocked.CompareExchange(ref first, ex, null) == null) cts.Cancel();
                }
            }, cts.Token).ConfigureAwait(false);
            if (first != null) ExceptionDispatchInfo.Capture(first).Throw(); // keep the worker's stack trace
            cancellationToken.ThrowIfCancellationRequested();
            return results;
        }

        /// <summary>Run <paramref name="worker"/> over every item and collect each success or failure.</summary>
        public static async Task<BatchResult<TResult>[]> RunSettledAsync<T, TResult>(IEnumerable<T> items, Func<T, CancellationToken, Task<TResult>> worker, int concurrency = 8, CancellationToken cancellationToken = default)
        {
            if (worker == null) throw new ArgumentNullException(nameof(worker));
            var list = items?.ToList() ?? throw new ArgumentNullException(nameof(items));
            var results = new BatchResult<TResult>[list.Count];
            for (var i = 0; i < results.Length; i++) results[i] = new BatchResult<TResult>();
            await ForEachAsync(list.Count, concurrency, async i =>
            {
                try
                {
                    results[i].Value = await worker(list[i], cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    results[i].Error = ex;
                }
            }, cancellationToken).ConfigureAwait(false);
            return results;
        }

        private static async Task ForEachAsync(int count, int concurrency, Func<int, Task> body, CancellationToken ct)
        {
            if (concurrency < 1) concurrency = 8;
            concurrency = Math.Min(concurrency, count);
            var next = -1;
            var workers = Enumerable.Range(0, concurrency).Select(async _ =>
            {
                int i;
                while (!ct.IsCancellationRequested && (i = Interlocked.Increment(ref next)) < count)
                {
                    await body(i).ConfigureAwait(false);
                }
            });
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
    }
}
