using OpenParrot.Shared.Skills;

namespace OpenParrot.Route.Services;

public sealed class SettingsBackedSkillRegistry(RouteSettingsClient settingsClient, ILogger<SettingsBackedSkillRegistry> logger) : ISkillRegistry
{
    public SkillRegistrySnapshot GetSnapshot()
    {
        var skills = settingsClient.ListSkills();
        var result = new Dictionary<string, SkillDefinition>(StringComparer.OrdinalIgnoreCase);
        var issues = new List<SkillRegistryIssue>();
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var skill in skills.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (result.ContainsKey(skill.Name))
            {
                var issue = new SkillRegistryIssue($"Duplicate skill name '{skill.Name}' returned by settings service.", skill.Name);
                issues.Add(issue);
                logger.LogWarning("Skill registry issue: {Message}", issue.Message);
                continue;
            }

            result[skill.Name] = new SkillDefinition(
                skill.Name,
                skill.Description,
                skill.OwnerAgentId,
                skill.OwnerUserId,
                skill.ShortName,
                SkillLoadKind.SettingsSkill,
                skill.Synonyms,
                skill.Availability,
                skill.AgentAllowance,
                skill.SkillType);

            foreach (var synonym in skill.Synonyms ?? [])
            {
                if (result.ContainsKey(synonym))
                {
                    var issue = new SkillRegistryIssue($"Skill synonym '{synonym}' for skill '{skill.Name}' conflicts with an existing skill name.", skill.Name);
                    issues.Add(issue);
                    logger.LogWarning("Skill registry issue: {Message}", issue.Message);
                    continue;
                }

                if (aliases.TryGetValue(synonym, out var existingSkillName))
                {
                    var issue = new SkillRegistryIssue($"Duplicate skill synonym '{synonym}' found for skills '{existingSkillName}' and '{skill.Name}'.", skill.Name);
                    issues.Add(issue);
                    logger.LogWarning("Skill registry issue: {Message}", issue.Message);
                    continue;
                }

                aliases[synonym] = skill.Name;
            }
        }

        return new SkillRegistrySnapshot(result, aliases, issues);
    }
}
