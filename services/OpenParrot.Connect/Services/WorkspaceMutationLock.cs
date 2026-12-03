namespace OpenParrot.Connect.Services;

// Bounded stripes synchronize API writes against optimistic version checks without
// retaining user paths in a process-wide dictionary. Workspace owns the mounted root.
internal static class WorkspaceMutationLock
{
    private static readonly SemaphoreSlim[] Stripes = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static SemaphoreSlim For(string user, string workspace) => Stripes[(uint)HashCode.Combine(user, workspace) % (uint)Stripes.Length];
    public static IDisposable Enter(string user, string workspace)
    {
        var gate = For(user, workspace); gate.Wait(); return new Lease(gate);
    }
    public static async Task<IDisposable> EnterAsync(string user, string workspace, CancellationToken ct)
    {
        var gate = For(user, workspace); await gate.WaitAsync(ct); return new Lease(gate);
    }
    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private bool disposed;
        public void Dispose() { if (!disposed) { disposed = true; gate.Release(); } }
    }
}
