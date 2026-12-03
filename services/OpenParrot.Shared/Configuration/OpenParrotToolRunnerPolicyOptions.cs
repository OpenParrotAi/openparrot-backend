using Microsoft.Extensions.Configuration;

namespace OpenParrot.Shared.Configuration;

/// <summary>Startup-only limits for the isolated ToolRunner transport and worker.</summary>
public sealed class OpenParrotToolRunnerPolicyOptions
{
    public OpenParrotToolRunnerPolicyOptions(IConfiguration configuration)
    {
        EnvelopeBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:EnvelopeBytes");
        InputArchiveBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:InputArchiveBytes");
        OutputArchiveBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:OutputArchiveBytes");
        ResultJsonBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:ResultJsonBytes");
        ResponseEnvelopeBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:ResponseEnvelopeBytes");
        MultipartOverheadBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:MultipartOverheadBytes");
        ArchiveEntryCount = I(configuration, "OpenParrot:Limits:Tools:Runner:ArchiveEntryCount");
        ArchiveExpandedBytes = L(configuration, "OpenParrot:Limits:Tools:Runner:ArchiveExpandedBytes");
        ArchiveBufferBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:ArchiveBufferBytes");
        DefaultRetainedOutputBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:DefaultRetainedOutputBytes");
        MaximumRetainedOutputBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:MaximumRetainedOutputBytes");
        MaximumEmittedOutputBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:MaximumEmittedOutputBytes");
        MaximumEnvironmentBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:MaximumEnvironmentBytes");
        MaximumArgumentCount = I(configuration, "OpenParrot:Limits:Tools:Runner:MaximumArgumentCount");
        MaximumArgumentBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:MaximumArgumentBytes");
        MaximumConcurrency = I(configuration, "OpenParrot:Limits:Tools:Runner:MaximumConcurrency");
        RetainedExecutionCount = I(configuration, "OpenParrot:Limits:Tools:Runner:RetainedExecutionCount");
        RetainedExecutionCountCeiling = I(configuration, "OpenParrot:Limits:Tools:Runner:RetainedExecutionCountCeiling");
        StateFileBytes = I(configuration, "OpenParrot:Limits:Tools:Runner:StateFileBytes");
        FailureCodeCharacters = I(configuration, "OpenParrot:Limits:Tools:Runner:FailureCodeCharacters");
        SafeMessageCharacters = I(configuration, "OpenParrot:Limits:Tools:Runner:SafeMessageCharacters");

        if (DefaultRetainedOutputBytes > MaximumRetainedOutputBytes)
            throw new InvalidOperationException("ToolRunner default retained output must not exceed its maximum.");
        if (MaximumRetainedOutputBytes > MaximumEmittedOutputBytes)
            throw new InvalidOperationException("ToolRunner retained output must not exceed emitted output.");
        if (InputArchiveBytes > ArchiveExpandedBytes || OutputArchiveBytes > ArchiveExpandedBytes)
            throw new InvalidOperationException("ToolRunner expanded archive limit must cover each transport archive limit.");
        if (ResultJsonBytes > ResponseEnvelopeBytes || OutputArchiveBytes > ResponseEnvelopeBytes)
            throw new InvalidOperationException("ToolRunner response envelope must cover result JSON and output archives.");
        if (RetainedExecutionCount > RetainedExecutionCountCeiling)
            throw new InvalidOperationException("ToolRunner retained execution count must not exceed its safety ceiling.");
        _ = checked(EnvelopeBytes + InputArchiveBytes + MultipartOverheadBytes);
    }

    public int EnvelopeBytes { get; }
    public int InputArchiveBytes { get; }
    public int OutputArchiveBytes { get; }
    public int ResultJsonBytes { get; }
    public int ResponseEnvelopeBytes { get; }
    public int MultipartOverheadBytes { get; }
    public int ArchiveEntryCount { get; }
    public long ArchiveExpandedBytes { get; }
    public int ArchiveBufferBytes { get; }
    public int DefaultRetainedOutputBytes { get; }
    public int MaximumRetainedOutputBytes { get; }
    public int MaximumEmittedOutputBytes { get; }
    public int MaximumEnvironmentBytes { get; }
    public int MaximumArgumentCount { get; }
    public int MaximumArgumentBytes { get; }
    public int MaximumConcurrency { get; }
    public int RetainedExecutionCount { get; }
    public int RetainedExecutionCountCeiling { get; }
    public int StateFileBytes { get; }
    public int FailureCodeCharacters { get; }
    public int SafeMessageCharacters { get; }

    private static int I(IConfiguration configuration, string key) => OpenParrotPolicyConfiguration.RequiredInt32(configuration, key);
    private static long L(IConfiguration configuration, string key) => OpenParrotPolicyConfiguration.RequiredInt64(configuration, key);
}
