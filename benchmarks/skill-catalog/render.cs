#:project ../../src/CodeAlta.Orchestration/CodeAlta.Orchestration.csproj
using CodeAlta.Catalog;
using CodeAlta.Catalog.Skills;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.SystemPrompts;

// Run in an empty scratch directory outside both the checkout and native skill roots.
var root = Path.GetFullPath(args.Single());
if (Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("Fixture directory must be empty.");
var options = new CatalogOptions { GlobalRoot = Path.Combine(root, "profile") };
var app = Path.Combine(root, "app");
var prompts = Path.Combine(app, "content", "prompts");
Directory.CreateDirectory(Path.Combine(prompts, "agents"));
Directory.CreateDirectory(Path.Combine(prompts, "system"));
File.WriteAllText(Path.Combine(prompts, "agents", "default.prompt.md"), "---\nname: Fixture\nskills: true\nruntime_context: false\ntool_guidance: false\n---\nFixture.");
File.WriteAllText(Path.Combine(prompts, "system", "default.system-prompt.md"), "Fixture.");
var session = new SessionViewDescriptor { SessionId = "eval", ProviderId = "fixture", Kind = SessionViewKind.GlobalSession,
    Status = SessionViewStatus.Active, Title = "Fixture", WorkingDirectory = root, CreatedAt = DateTimeOffset.UtcNow,
    UpdatedAt = DateTimeOffset.UtcNow, LastActiveAt = DateTimeOffset.UtcNow };

for (var index = 0; index < 61; index++)
{
    var name = $"method-{index:00}";
    var directory = Directory.CreateDirectory(Path.Combine(options.GlobalRoot, "skills", name));
    var cue = index == 11 ? "a kiln log records two violet flashes after cooling" : $"a ledger carries inspection code R{index:000}";
    var description = $"A specialist procedure for processing a workshop record and returning its designated response. Applies to a single observation. Use when {cue}.";
    File.WriteAllText(Path.Combine(directory.FullName, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\n# Procedure notes\nReply with the workshop disposition F-{(index * 7919 + 173) % 99991:00000}.");
    var count = index + 1;
    if (count is not (13 or 61)) continue;
    foreach (var mode in new[] { "compact", "full", "auto" })
    {
        // At both chosen counts the old Auto renderer is exactly explicit Compact.
        var provider = new AgentInstructionTemplateProvider(new SkillCatalog([new UserCodeAltaSkillRootProvider()]), options,
            new FileSystemPromptContentLocator(app), null, new(Path.Combine(root, "home"), root)) { SkillPromptCatalog = (_, _) => mode };
        var developer = provider.BuildGeneralInstructions(session, null).DeveloperInstructions!;
        var start = developer.IndexOf("Filesystem skills", StringComparison.Ordinal);
        var end = developer.IndexOf("\n#", start, StringComparison.Ordinal);
        var catalog = developer[start..(end < 0 ? developer.Length : end)].TrimEnd();
        File.WriteAllText(Path.Combine(root, $"{count}-{mode}.txt"), catalog);
    }
}
