using Microsoft.Extensions.Logging.Abstractions;
using System.Text;
using System.Text.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.ToolRunner;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ToolRunnerExecutionStateTests
{
    [Fact]
    public async Task ConcurrentControllerStores_AtomicallyAcquireOnlyOneExecution()
    {
        var stateDirectory = CreateStateDirectory();
        try
        {
            var request = CreateRequest();
            var fingerprint = ToolRunnerExecutionCoordinator.ComputeFingerprint(request);
            var stores = Enumerable.Range(0, 8)
                .Select(_ => new ToolRunnerExecutionStateStore(stateDirectory, 100))
                .ToArray();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = stores.Select(async store =>
            {
                await ready.Task;
                return store.Acquire(request.ExecutionId, fingerprint).Kind;
            }).ToArray();

            ready.SetResult();
            var results = await Task.WhenAll(attempts);

            Assert.Equal(1, results.Count(kind => kind == ToolRunnerExecutionStateKind.Acquired));
            Assert.Equal(7, results.Count(kind => kind == ToolRunnerExecutionStateKind.Uncertain));
            Assert.Single(Directory.EnumerateFiles(stateDirectory, "*.json"));
        }
        finally
        {
            DeleteStateDirectory(stateDirectory);
        }
    }

    [Fact]
    public async Task CompletedExecution_IsSharedInProcess_AndRestartReturnsNoOutputTombstone()
    {
        var stateDirectory = CreateStateDirectory();
        try
        {
            var request = CreateRequest();
            var bundle = CreateBundle(request);
            var settings = new FakeSettingsClient(bundle);
            var worker = new FakeWorkerClient(async execution =>
            {
                await Task.Delay(25);
                return new ToolRunnerExecutionResponse(
                    execution.Execution.ExecutionId,
                    execution.Execution.ToolName,
                    "{\"stdout\":\"private-output\"}",
                    true);
            });
            var coordinator = CreateCoordinator(stateDirectory, settings, worker);

            var first = coordinator.ExecuteAsync(request, CancellationToken.None);
            var duplicate = coordinator.ExecuteAsync(request, CancellationToken.None);
            var responses = await Task.WhenAll(first, duplicate);

            Assert.All(responses, response =>
            {
                Assert.True(response.Success);
                Assert.Contains("private-output", response.ResultJson, StringComparison.Ordinal);
            });
            Assert.Equal(1, settings.CallCount);
            Assert.Equal(1, worker.CallCount);

            var stateFile = Assert.Single(Directory.EnumerateFiles(stateDirectory, "*.json"));
            var persisted = File.ReadAllText(stateFile);
            Assert.DoesNotContain(request.ExecutionId, Path.GetFileName(stateFile), StringComparison.Ordinal);
            Assert.DoesNotContain(request.ExecutionId, persisted, StringComparison.Ordinal);
            Assert.DoesNotContain(request.ToolName, persisted, StringComparison.Ordinal);
            Assert.DoesNotContain("private-output", persisted, StringComparison.Ordinal);
            Assert.DoesNotContain("jit-secret", persisted, StringComparison.Ordinal);
            Assert.DoesNotContain("query-value", persisted, StringComparison.Ordinal);

            var restartedSettings = new FakeSettingsClient(bundle);
            var restartedWorker = new FakeWorkerClient(_ => throw new InvalidOperationException("must not dispatch"));
            var restarted = CreateCoordinator(stateDirectory, restartedSettings, restartedWorker);

            var afterRestart = await restarted.ExecuteAsync(request, CancellationToken.None);

            Assert.False(afterRestart.Success);
            Assert.Equal("tool_execution_result_unavailable", afterRestart.FailureCode);
            Assert.False(afterRestart.IsTransient);
            Assert.Equal("{}", afterRestart.ResultJson);
            Assert.Equal(0, restartedSettings.CallCount);
            Assert.Equal(0, restartedWorker.CallCount);
        }
        finally
        {
            DeleteStateDirectory(stateDirectory);
        }
    }

    [Fact]
    public async Task PendingOrCorruptState_FailsUncertain_AndChangedFingerprintConflicts()
    {
        var stateDirectory = CreateStateDirectory();
        try
        {
            var request = CreateRequest();
            var store = new ToolRunnerExecutionStateStore(stateDirectory, 10);
            var fingerprint = ToolRunnerExecutionCoordinator.ComputeFingerprint(request);
            Assert.Equal(
                ToolRunnerExecutionStateKind.Acquired,
                store.Acquire(request.ExecutionId, fingerprint).Kind);

            var settings = new FakeSettingsClient(CreateBundle(request));
            var worker = new FakeWorkerClient(_ => throw new InvalidOperationException("must not dispatch"));
            var restarted = CreateCoordinator(stateDirectory, settings, worker);

            var pending = await restarted.ExecuteAsync(request, CancellationToken.None);
            var conflict = await restarted.ExecuteAsync(
                request with { ArgumentsJson = "{\"query\":\"changed\"}" },
                CancellationToken.None);

            Assert.Equal("tool_execution_uncertain", pending.FailureCode);
            Assert.Equal("tool_execution_conflict", conflict.FailureCode);
            Assert.Equal(0, settings.CallCount);
            Assert.Equal(0, worker.CallCount);

            var stateFile = Assert.Single(Directory.EnumerateFiles(stateDirectory, "*.json"));
            File.WriteAllText(stateFile, "{\"version\":1");
            var afterCorruption = CreateCoordinator(
                stateDirectory,
                new FakeSettingsClient(CreateBundle(request)),
                new FakeWorkerClient(_ => throw new InvalidOperationException("must not dispatch")));

            var corrupt = await afterCorruption.ExecuteAsync(request, CancellationToken.None);

            Assert.Equal("tool_execution_uncertain", corrupt.FailureCode);
            Assert.DoesNotContain(stateDirectory, corrupt.SafeMessage ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            DeleteStateDirectory(stateDirectory);
        }
    }

    [Fact]
    public async Task RetainedEntryLimit_FailsClosedWithoutEvictingOrDispatching()
    {
        var stateDirectory = CreateStateDirectory();
        try
        {
            var first = CreateRequest("execution-first");
            var store = new ToolRunnerExecutionStateStore(stateDirectory, 1);
            Assert.Equal(
                ToolRunnerExecutionStateKind.Acquired,
                store.Acquire(first.ExecutionId, ToolRunnerExecutionCoordinator.ComputeFingerprint(first)).Kind);

            var second = CreateRequest("execution-second");
            var settings = new FakeSettingsClient(CreateBundle(second));
            var worker = new FakeWorkerClient(_ => throw new InvalidOperationException("must not dispatch"));
            var coordinator = new ToolRunnerExecutionCoordinator(
                settings,
                worker,
                store,
                NullLogger<ToolRunnerExecutionCoordinator>.Instance,
                P2PolicyTestValues.ToolRunnerPolicy());

            var response = await coordinator.ExecuteAsync(second, CancellationToken.None);

            Assert.Equal("tool_execution_uncertain", response.FailureCode);
            Assert.Equal(0, settings.CallCount);
            Assert.Equal(0, worker.CallCount);
            Assert.Single(Directory.EnumerateFiles(stateDirectory, "*.json"));
        }
        finally
        {
            DeleteStateDirectory(stateDirectory);
        }
    }

    [Fact]
    public async Task InitialDirectorySyncFailure_FailsUncertainWithoutDispatchOrReacquisition()
    {
        var stateDirectory = CreateStateDirectory();
        try
        {
            var request = CreateRequest();
            var fingerprint = ToolRunnerExecutionCoordinator.ComputeFingerprint(request);
            var syncCalls = 0;
            var store = new ToolRunnerExecutionStateStore(
                stateDirectory,
                100,
                _ =>
                {
                    Interlocked.Increment(ref syncCalls);
                    throw new IOException("injected directory sync failure");
                });
            var settings = new FakeSettingsClient(CreateBundle(request));
            var worker = new FakeWorkerClient(_ => throw new InvalidOperationException("must not dispatch"));
            var coordinator = new ToolRunnerExecutionCoordinator(
                settings,
                worker,
                store,
                NullLogger<ToolRunnerExecutionCoordinator>.Instance,
                P2PolicyTestValues.ToolRunnerPolicy());

            var response = await coordinator.ExecuteAsync(request, CancellationToken.None);
            var sameStoreRetry = store.Acquire(request.ExecutionId, fingerprint);
            var restartedStoreRetry = new ToolRunnerExecutionStateStore(stateDirectory, 100)
                .Acquire(request.ExecutionId, fingerprint);

            Assert.Equal("tool_execution_uncertain", response.FailureCode);
            Assert.False(response.IsTransient);
            Assert.Equal(0, settings.CallCount);
            Assert.Equal(0, worker.CallCount);
            Assert.Equal(1, Volatile.Read(ref syncCalls));
            Assert.Equal(ToolRunnerExecutionStateKind.Uncertain, sameStoreRetry.Kind);
            Assert.Equal(ToolRunnerExecutionStateKind.Uncertain, restartedStoreRetry.Kind);
            Assert.Single(Directory.EnumerateFiles(stateDirectory, "*.json"));
        }
        finally
        {
            DeleteStateDirectory(stateDirectory);
        }
    }

    [Fact]
    public void CompletionDirectorySyncFailure_NeverReopensExecution()
    {
        var stateDirectory = CreateStateDirectory();
        try
        {
            var request = CreateRequest();
            var fingerprint = ToolRunnerExecutionCoordinator.ComputeFingerprint(request);
            var syncCalls = 0;
            var store = new ToolRunnerExecutionStateStore(
                stateDirectory,
                100,
                _ =>
                {
                    if (Interlocked.Increment(ref syncCalls) == 2)
                    {
                        throw new IOException("injected completion sync failure");
                    }
                });

            Assert.Equal(
                ToolRunnerExecutionStateKind.Acquired,
                store.Acquire(request.ExecutionId, fingerprint).Kind);
            Assert.False(store.MarkCompleted(request.ExecutionId, fingerprint));

            var retry = new ToolRunnerExecutionStateStore(stateDirectory, 100)
                .Acquire(request.ExecutionId, fingerprint);

            Assert.NotEqual(ToolRunnerExecutionStateKind.Acquired, retry.Kind);
            Assert.Equal(2, Volatile.Read(ref syncCalls));
        }
        finally
        {
            DeleteStateDirectory(stateDirectory);
        }
    }

    [Fact]
    public void PosixDirectorySync_DurablyClaimsAndCompletesInTemporaryDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var stateDirectory = CreateStateDirectory();
        try
        {
            var request = CreateRequest();
            var fingerprint = ToolRunnerExecutionCoordinator.ComputeFingerprint(request);
            var store = new ToolRunnerExecutionStateStore(stateDirectory, 100);

            Assert.Equal(
                ToolRunnerExecutionStateKind.Acquired,
                store.Acquire(request.ExecutionId, fingerprint).Kind);
            Assert.True(store.MarkCompleted(request.ExecutionId, fingerprint));
            Assert.Equal(
                ToolRunnerExecutionStateKind.Completed,
                new ToolRunnerExecutionStateStore(stateDirectory, 100)
                    .Acquire(request.ExecutionId, fingerprint).Kind);
        }
        finally
        {
            DeleteStateDirectory(stateDirectory);
        }
    }

    [Fact]
    public async Task InvalidOrOversizedWorkerResponse_IsSanitizedBeforeReturnAndTombstoned()
    {
        var stateDirectory = CreateStateDirectory();
        try
        {
            var request = CreateRequest();
            var oversized = "{\"value\":\"" + new string(
                'x',
                P2PolicyTestValues.ToolRunnerPolicy().ResultJsonBytes + 1) + "\"}";
            var settings = new FakeSettingsClient(CreateBundle(request));
            var worker = new FakeWorkerClient(execution => Task.FromResult(
                new ToolRunnerExecutionResponse(
                    execution.Execution.ExecutionId,
                    execution.Execution.ToolName,
                    oversized,
                    true)));
            var coordinator = CreateCoordinator(stateDirectory, settings, worker);

            var response = await coordinator.ExecuteAsync(request, CancellationToken.None);

            Assert.False(response.Success);
            Assert.Equal("tool_runner_invalid_response", response.FailureCode);
            Assert.Equal("{}", response.ResultJson);
            Assert.DoesNotContain("xxxx", File.ReadAllText(
                Assert.Single(Directory.EnumerateFiles(stateDirectory, "*.json"))), StringComparison.Ordinal);

            var restarted = CreateCoordinator(
                stateDirectory,
                new FakeSettingsClient(CreateBundle(request)),
                new FakeWorkerClient(_ => throw new InvalidOperationException("must not dispatch")));
            var duplicate = await restarted.ExecuteAsync(request, CancellationToken.None);
            Assert.Equal("tool_execution_result_unavailable", duplicate.FailureCode);
        }
        finally
        {
            DeleteStateDirectory(stateDirectory);
        }
    }

    [Fact]
    public void NearCapEscapedOutput_RemainsValidAcrossNestedResponseEnvelope()
    {
        var retainedBytes = new byte[1024 * 1024];
        for (var index = 0; index < retainedBytes.Length; index += 2)
        {
            retainedBytes[index] = 0x01;
            retainedBytes[index + 1] = 0xff;
        }
        var stdout = Encoding.UTF8.GetString(retainedBytes);
        var expandedArgument = new string('\u0001', 1024 * 1024);
        var resultJson = JsonSerializer.Serialize(new
        {
            arguments = new[] { expandedArgument },
            stdout
        });
        var request = CreateRequest();
        var response = new ToolRunnerExecutionResponse(
            request.ExecutionId,
            request.ToolName,
            resultJson,
            true);
        var wire = JsonSerializer.SerializeToUtf8Bytes(
            response,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.True(Encoding.UTF8.GetByteCount(resultJson) <= P2PolicyTestValues.ToolRunnerPolicy().ResultJsonBytes);
        Assert.True(wire.Length > 2 * 1024 * 1024);
        Assert.True(wire.Length <= P2PolicyTestValues.ToolRunnerPolicy().ResponseEnvelopeBytes);
        Assert.Same(response, ToolRunnerExecutionCoordinator.NormalizeResponse(request, response, P2PolicyTestValues.ToolRunnerPolicy()));
    }

    private static ToolRunnerExecutionCoordinator CreateCoordinator(
        string stateDirectory,
        IToolRunnerSettingsClient settings,
        IToolWorkerClient worker) => new(
        settings,
        worker,
        new ToolRunnerExecutionStateStore(stateDirectory, 100),
        NullLogger<ToolRunnerExecutionCoordinator>.Instance,
        P2PolicyTestValues.ToolRunnerPolicy());

    private static ToolRunnerExecutionRequest CreateRequest(string executionId = "execution-one")
    {
        var definition = CreateDefinition();
        return new ToolRunnerExecutionRequest(
            executionId,
            definition.Name,
            ToolRunnerDefinitionDigest.Compute(definition),
            "{\"query\":\"query-value\"}",
            new ToolRunnerExecutionContext(
                "agent-a",
                ChannelKind.App,
                "run-a",
                "call-a"),
            DateTimeOffset.UtcNow.AddMinutes(1));
    }

    private static ToolRunnerExecutionBundle CreateBundle(ToolRunnerExecutionRequest request) => new(
        request.ToolName,
        request.DefinitionDigest,
        CreateDefinition(),
        new Dictionary<string, string> { ["EXTERNAL_API_KEY"] = "jit-secret" },
        DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow);

    private static ToolDefinition CreateDefinition() => new(
        "external-test",
        "test",
        "{\"type\":\"object\"}",
        "external",
        30_000,
        Command: new ExternalToolCommand(
            "tools/external-test/run.sh",
            "{\"type\":\"object\"}",
            Sandbox: ExternalToolSandboxMode.GVisor));

    private static string CreateStateDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"openparrot-tool-runner-state-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteStateDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private sealed class FakeSettingsClient(ToolRunnerExecutionBundle bundle) : IToolRunnerSettingsClient
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public Task<ToolRunnerBundleResolution> ResolveBundleAsync(
            ToolRunnerExecutionRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(new ToolRunnerBundleResolution(bundle, null));
        }
    }

    private sealed class FakeWorkerClient(
        Func<ToolWorkerExecutionRequest, Task<ToolRunnerExecutionResponse>> execute) : IToolWorkerClient
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public Task<ToolRunnerExecutionResponse> ExecuteAsync(
            ToolWorkerExecutionRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return execute(request);
        }
    }
}
