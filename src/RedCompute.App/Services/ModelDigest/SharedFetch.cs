namespace RedCompute.App.Services.ModelDigest;

/// <summary>The outcome of one fetch: a value, or the reason there is none. Never an older value.</summary>
internal sealed record FetchResult<T>(T? Value, string? Error, DateTimeOffset FetchedAt) where T : class
{
    public bool Ok => Value is not null;
}

/// <summary>
/// Holds the last result of one fetch in memory only: a value for <c>ttl</c>, a failure for
/// <c>failureTtl</c>. Concurrent callers share one fetch in flight, which runs under its own
/// timeout and is never cancelled by a caller giving up. An expired value is dropped, never
/// served while a fresh fetch fails.
/// </summary>
internal sealed class SharedFetch<T> where T : class
{
    private readonly Func<CancellationToken, Task<T?>> _fetch;
    private readonly TimeSpan _ttl;
    private readonly TimeSpan _failureTtl;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private FetchResult<T>? _last;
    private DateTimeOffset _expiresAt;
    private Task<FetchResult<T>>? _inFlight;

    public SharedFetch(Func<CancellationToken, Task<T?>> fetch, TimeSpan ttl, TimeSpan failureTtl,
        TimeSpan timeout, TimeProvider? time = null)
    {
        _fetch = fetch;
        _ttl = ttl;
        _failureTtl = failureTtl;
        _timeout = timeout;
        _time = time ?? TimeProvider.System;
    }

    public Task<FetchResult<T>> GetAsync(CancellationToken ct = default)
    {
        Task<FetchResult<T>> task;
        lock (_lock)
        {
            if (_last is not null && _time.GetUtcNow() < _expiresAt)
                return Task.FromResult(_last);
            if (_inFlight is not { IsCompleted: false })
                _inFlight = Task.Run(RunAsync, CancellationToken.None);
            task = _inFlight;
        }
        return task.WaitAsync(ct);
    }

    private async Task<FetchResult<T>> RunAsync()
    {
        FetchResult<T> result;
        using (var timeout = new CancellationTokenSource(_timeout, _time))
        {
            try
            {
                var value = await _fetch(timeout.Token).ConfigureAwait(false);
                result = new FetchResult<T>(value, value is null ? "no data" : null, _time.GetUtcNow());
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                result = new FetchResult<T>(null, $"timed out after {_timeout.TotalSeconds:0} s", _time.GetUtcNow());
            }
            catch (Exception ex)
            {
                result = new FetchResult<T>(null, ex.Message, _time.GetUtcNow());
            }
        }

        lock (_lock)
        {
            _last = result;
            _expiresAt = result.FetchedAt + (result.Ok ? _ttl : _failureTtl);
        }
        return result;
    }
}
