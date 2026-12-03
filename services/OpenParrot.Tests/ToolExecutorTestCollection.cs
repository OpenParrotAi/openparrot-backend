using Xunit;

namespace OpenParrot.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ToolExecutorTestCollection
{
    public const string Name = "ToolExecutor serial";
}
