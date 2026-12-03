using OpenParrot.Shared.Security;

namespace OpenParrot.Tests;

internal sealed class TestUserLifecycle(bool active = true) : IUserLifecycleClient
{
    public Task<bool> IsActiveAsync(string userId, CancellationToken ct) => Task.FromResult(active);
}
