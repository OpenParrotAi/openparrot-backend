using OpenParrot.Shared.Contracts;

namespace OpenParrot.Shared.Skills;

public sealed record SkillDefinition(
    string Name,
    string Description,
    string? OwnerAgentId = null,
    string? OwnerUserId = null,
    string? ShortName = null,
    SkillLoadKind LoadKind = SkillLoadKind.SettingsSkill,
    IReadOnlyList<string>? Synonyms = null,
    SkillAvailability Availability = SkillAvailability.Global,
    SkillAgentAllowance AgentAllowance = SkillAgentAllowance.AlwaysAllowed,
    SkillType SkillType = SkillType.AgentSkill)
{
    public bool IsCustom => !string.IsNullOrWhiteSpace(OwnerAgentId);
    public bool IsUserOwned => !string.IsNullOrWhiteSpace(OwnerUserId);
}

public enum SkillLoadKind
{
    SettingsSkill
}

public sealed record SkillRegistryIssue(
    string Message,
    string? SkillName = null
);

public sealed record SkillRegistrySnapshot(
    IReadOnlyDictionary<string, SkillDefinition> Skills,
    IReadOnlyDictionary<string, string>? Aliases,
    IReadOnlyList<SkillRegistryIssue> Issues
);

public interface ISkillRegistry
{
    SkillRegistrySnapshot GetSnapshot();
}
