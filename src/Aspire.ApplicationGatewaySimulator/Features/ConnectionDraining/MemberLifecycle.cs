namespace Aspire.ApplicationGatewaySimulator.Features.ConnectionDraining;

// Registration and request acquisition share a lock. A lease belongs to its
// registration generation, so re-registration does not extend an existing drain.
internal sealed class MemberLifecycle(int drainingSeconds) : IDisposable
{
    private readonly object _gate = new();
    private readonly HashSet<Generation> _generations = [];
    private Generation _current = new();
    private bool _disposed;

    internal Lease? Acquire(bool sticky)
    {
        lock (_gate)
        {
            if (_disposed || (_current.Draining && !sticky) || _current.Cancellation.IsCancellationRequested)
                return null;
            _current.Leases++;
            return new(this, _current);
        }
    }

    internal bool SetRegistered(bool registered)
    {
        lock (_gate)
        {
            if (_disposed || registered == !_current.Draining) return false;
            if (!registered)
            {
                _current.Draining = true;
                var delay = drainingSeconds == 0 ? 30 : drainingSeconds;
                _current.Cancellation.CancelAfter(TimeSpan.FromSeconds(delay));
            }
            else
            {
                var old = _current;
                _current = new();
                if (old.Leases == 0) old.Cancellation.Dispose();
                else _generations.Add(old);
            }
            return true;
        }
    }

    private void Release(Generation generation)
    {
        lock (_gate)
        {
            generation.Leases--;
            if (generation.Leases == 0 && !ReferenceEquals(generation, _current) &&
                _generations.Remove(generation))
                generation.Cancellation.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _current.Cancellation.Dispose();
            foreach (var generation in _generations) generation.Cancellation.Dispose();
            _generations.Clear();
        }
    }

    internal sealed class Generation
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal bool Draining;
        internal int Leases;
    }

    internal sealed class Lease : IDisposable
    {
        private readonly MemberLifecycle _owner;
        private readonly Generation _generation;
        private int _released;

        internal Lease(MemberLifecycle owner, Generation generation)
        {
            _owner = owner;
            _generation = generation;
            DrainToken = generation.Cancellation.Token;
        }

        internal CancellationToken DrainToken { get; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) _owner.Release(_generation);
        }
    }
}
