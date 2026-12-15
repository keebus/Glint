using System.Text.Json.Nodes;

namespace Glint.Services;

public static partial class BuiltinTools
{
    internal const string CreateSkillName = "create_skill";
    internal const string DeleteSkillName = "delete_skill";

    private static ToolSpec CreateSkill() => new()
    {
        Name = CreateSkillName,
        Description = "Save a reusable user skill only when the user explicitly requests one. Write standalone instructions for future runs. Existing skills cannot be overwritten. Keep secrets out of skills.",
        Parameters = JsonNode.Parse("""
            {"type":"object","required":["name","description","instructions"],"additionalProperties":false,"properties":{
              "name":{"type":"string","description":"Lowercase letters, digits and hyphens, such as boot-dexter-1"},
              "description":{"type":"string","description":"One line describing when the skill applies"},
              "instructions":{"type":"string","description":"Reusable step-by-step Markdown instructions"}
            }}
            """)!,
        Describe = args => $"Creating skill: {Arg(args, "name")}",
        Run = (args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var skill = SkillStore.Create(StrArg(args, "name") ?? "", StrArg(args, "description") ?? "",
                StrArg(args, "instructions") ?? "");
            return Task.FromResult(new ToolResult($"Created {skill.Name}. Find it in Settings → Skills."));
        },
    };

    private static ToolSpec DeleteSkill() => new()
    {
        Name = DeleteSkillName,
        Description = "Delete exactly one saved user skill by name. Call only when the user explicitly asks to delete that skill.",
        Parameters = JsonNode.Parse("""
            {"type":"object","required":["name"],"additionalProperties":false,"properties":{
              "name":{"type":"string","description":"Exact saved user skill name"}
            }}
            """)!,
        Describe = args => $"Deleting skill: {Arg(args, "name")}",
        Run = (args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var name = StrArg(args, "name") ?? "";
            return Task.FromResult(SkillStore.Delete(name)
                ? new ToolResult($"Deleted {name}.")
                : new ToolResult($"No user skill named '{name}' was found.", true));
        },
    };
}
