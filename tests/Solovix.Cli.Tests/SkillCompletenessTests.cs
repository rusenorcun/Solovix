using Solovix.Cli;
using Solovix.Cli.Commands;
using Xunit;

namespace Solovix.Cli.Tests;

public sealed class SkillCompletenessTests
{
    [Fact]
    public void EveryCommandIsDocumented()
    {
        var skill = OtherCommands.SkillText();
        var root = CliApp.BuildTree(new CliContext { IsTty = false });
        var missing = CliApp.CommandPaths(root).Where(p => !skill.Contains("solovix " + p, StringComparison.Ordinal)).ToList();
        Assert.True(missing.Count == 0, "SKILL.md does not mention: " + string.Join(", ", missing));
    }

    [Fact]
    public void Skill_HasFrontmatter_AndMatchesTheRepoFile()
    {
        var skill = OtherCommands.SkillText();
        Assert.StartsWith("---", skill);
        Assert.Contains("name: solovix", skill);
        Assert.Contains("description:", skill);
        Assert.Equal(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SKILL.md")), skill);
    }

    [Fact]
    public void EveryConfigKeyIsDocumented()
    {
        var skill = OtherCommands.SkillText();
        foreach (var k in Solovix.Core.Config.ConfigKeys.All) Assert.Contains(k.Name, skill);
    }
}
