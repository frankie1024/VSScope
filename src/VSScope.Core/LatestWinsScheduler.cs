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
            if (_cts.IsCancellationRequested) return;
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
        while (true)
        {
            T next;
            lock (_lock)
            {
                if (!_hasPending || _cts.IsCancellationRequested)
                {
                    _running = false;
                    return;
                }
                next = _pending!;
                _pending = default;
                _hasPending = false;
            }

            try
            {
                await _handler(next, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                lock (_lock) { _running = false; }
                return;
            }
            catch (Exception ex)
            {
                _onError?.Invoke(ex);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _hasPending = false;
            _pending = default;
        }
        _cts.Cancel();
        _cts.Dispose();
    }
}
