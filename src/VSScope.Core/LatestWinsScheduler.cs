namespace VSScope.Core;

public sealed class LatestWinsScheduler<T> : IDisposable
{
    private readonly Func<T, CancellationToken, Task> _handler;
    private readonly Action<Exception>? _onError;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private T? _pending;
    private bool _hasPending;
    private bool _running;
    private bool _disposed;
    private bool _ctsDisposed;

    public LatestWinsScheduler(Func<T, CancellationToken, Task> handler, Action<Exception>? onError = null)
    {
        _handler = handler;
        _onError = onError;
    }

    public void Schedule(T item)
    {
        bool startPump;
        lock (_lock)
        {
            if (_disposed) return;
            _pending = item;
            _hasPending = true;
            startPump = !_running;
            if (startPump) _running = true;
        }

        if (startPump)
        {
            _ = PumpAsync();
        }
    }

    public void ClearPending()
    {
        lock (_lock)
        {
            _hasPending = false;
            _pending = default;
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            while (true)
            {
                T next;
                CancellationToken token;
                lock (_lock)
                {
                    if (!_hasPending || _disposed)
                    {
                        _running = false;
                        return;
                    }
                    next = _pending!;
                    _pending = default;
                    _hasPending = false;
                    token = _cts.Token;
                }

                try
                {
                    await _handler(next, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    try { _onError?.Invoke(ex); } catch { }
                }
            }
        }
        finally
        {
            bool disposeCts;
            lock (_lock)
            {
                _running = false;
                disposeCts = _disposed && !_ctsDisposed;
                if (disposeCts) _ctsDisposed = true;
            }
            if (disposeCts)
            {
                _cts.Dispose();
            }
        }
    }

    public void Dispose()
    {
        bool disposeNow;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _hasPending = false;
            _pending = default;
            _cts.Cancel();
            disposeNow = !_running && !_ctsDisposed;
            if (disposeNow) _ctsDisposed = true;
        }
        if (disposeNow)
        {
            _cts.Dispose();
        }
    }
}
