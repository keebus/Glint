using System.Text.Json;
using System.Text.RegularExpressions;

namespace Glint.Services;

internal static partial class SkillStore
{
    internal const int MaxDescription = 200;
    internal const int MaxInstructions = 16_000;
    private static readonly object Gate = new();
    internal sealed record Skill(string Name, string Description, string Path);

    internal static string DirectoryPath => Path.Combine(BuiltinTools.DataDirectory, "skills");

    internal static Skill Create(string name, string description, string instructions)
    {
        var path = SkillPath(name);
        description = description.Trim();
        instructions = instructions.Trim();
        if (description.Length is 0 or > MaxDescription || description.IndexOfAny(['\r', '\n']) >= 0)
            throw new ArgumentException($"Enter a one-line description up to {MaxDescription} characters.");
        if (instructions.Length is 0 or > MaxInstructions)
            throw new ArgumentException($"Enter instructions up to {MaxInstructions} characters.");

        lock (Gate)
        {
            Directory.CreateDirectory(DirectoryPath);
            if (File.Exists(path)) throw new IOException($"A user skill named '{name}' already exists.");
            var pending = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(pending, $"---\nname: {name}\ndescription: {JsonSerializer.Serialize(description)}\n---\n\n{instructions}\n");
                File.Move(pending, path);
            }
            finally { File.Delete(pending); }
        }
        return new(name, description, path);
    }

    internal static bool Delete(string name)
    {
        var path = SkillPath(name);
        lock (Gate)
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
    }

    internal static IReadOnlyList<Skill> List()
    {
        lock (Gate)
        {
            if (!Directory.Exists(DirectoryPath)) return [];
            var skills = new List<Skill>();
            foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.md").Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (!ValidName(name)) continue;
                try
                {
                    var file = new FileInfo(path);
                    if (file.Length > MaxInstructions * 4 + 4096 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    using var reader = File.OpenText(path);
                    if (reader.ReadLine() != "---" || reader.ReadLine() != $"name: {name}" ||
                        reader.ReadLine() is not { } line || !line.StartsWith("description: ", StringComparison.Ordinal) ||
                        reader.ReadLine() != "---") continue;
                    if (JsonSerializer.Deserialize<string>(line[13..]) is { Length: > 0 and <= MaxDescription } description &&
                        description.IndexOfAny(['\r', '\n']) < 0)
                        skills.Add(new(name, description, path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            }
            return skills;
        }
    }

    private static string SkillPath(string name)
    {
        if (!ValidName(name)) throw new ArgumentException("Use a skill name such as 'my-workflow' (lowercase letters, digits and hyphens, up to 64 characters).");
        return Path.Combine(DirectoryPath, name + ".md");
    }

    private static bool ValidName(string name) => NamePattern().IsMatch(name) && name is not ("create-skill" or "delete-skill");

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
