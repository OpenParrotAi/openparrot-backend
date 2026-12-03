namespace OpenParrot.Connect.Services;

public sealed class AgentConfigurationConflictException(string message) : Exception(message);