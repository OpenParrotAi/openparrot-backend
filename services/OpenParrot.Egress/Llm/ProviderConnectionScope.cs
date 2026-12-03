using System.Threading;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Egress.Llm;

public interface IProviderOutboundClientFactory
{
    HttpClient CreateClient(LlmProviderKind provider, string targetUrl);
}

/// <summary>
/// Carries the single, atomically-read provider connection through an Egress
/// request without placing credentials or target URLs on the serialized turn.
/// </summary>
public sealed class ProviderConnectionScope
{
    private readonly AsyncLocal<ProviderRuntimeConnectionRecord?> _current = new();

    public ProviderConnectionScope(ProviderRuntimeConnectionRecord? initialConnection = null)
    {
        _current.Value = initialConnection;
    }

    public ProviderRuntimeConnectionRecord? Current => _current.Value;

    public IDisposable Push(ProviderRuntimeConnectionRecord connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var previous = _current.Value;
        _current.Value = connection;
        return new PopScope(this, previous);
    }

    private sealed class PopScope(
        ProviderConnectionScope owner,
        ProviderRuntimeConnectionRecord? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            owner._current.Value = previous;
            _disposed = true;
        }
    }
}
