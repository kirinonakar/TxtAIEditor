using System;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Controls
{
    // A tool call holds its workspace/file lease while it runs. Waiting for a user approval
    // prompt must not keep other sessions blocked on that lease, so the lease can be
    // temporarily released and re-acquired after the prompt is answered.
    internal sealed class AgentToolLeaseSuspension : IDisposable
    {
        private static readonly AsyncLocal<AgentToolLeaseSuspension?> _current = new();

        private readonly Func<CancellationToken, Task<IDisposable>> _acquire;
        private readonly AgentToolLeaseSuspension? _previous;
        private CancellationToken _cancellationToken;
        private IDisposable? _lease;
        private bool _suspended;
        private bool _disposed;

        public AgentToolLeaseSuspension(Func<CancellationToken, Task<IDisposable>> acquire)
        {
            _acquire = acquire;
            _previous = _current.Value;
            _current.Value = this;
        }

        public static AgentToolLeaseSuspension? Current => _current.Value;

        public async Task AcquireAsync(CancellationToken cancellationToken)
        {
            _cancellationToken = cancellationToken;
            _lease = await _acquire(cancellationToken);
        }

        public void Suspend()
        {
            if (_disposed || _suspended)
            {
                return;
            }

            _suspended = true;
            IDisposable? lease = _lease;
            _lease = null;
            lease?.Dispose();
        }

        public async Task ResumeAsync()
        {
            if (_disposed || !_suspended)
            {
                return;
            }

            _lease = await _acquire(_cancellationToken);
            _suspended = false;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _suspended = false;
            IDisposable? lease = _lease;
            _lease = null;
            lease?.Dispose();
            if (ReferenceEquals(_current.Value, this))
            {
                _current.Value = _previous;
            }
        }
    }
}
