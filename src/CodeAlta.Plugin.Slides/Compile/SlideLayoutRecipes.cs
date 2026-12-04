using CodeAlta.Plugin.Slides.Markdown;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>Declarative description of one built-in slide layout recipe and its named slots.</summary>
public sealed record SlideLayoutRecipe(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Slots,
    string PrimaryBodySlot);

/// <summary>Registry of the 8 built-in slide layout recipes and slot-assignment rules.</summary>
public static class SlideLayoutRecipes
{
    private static readonly System.Collections.Frozen.FrozenDictionary<string, SlideLayoutRecipe> Recipes = System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(
        new KeyValuePair<string, SlideLayoutRecipe>[]
        {
            new("title", new("title", "Title Slide", ["kicker", "title", "subtitle", "meta"], "subtitle")),
            new("section", new("section", "Section Divider", ["kicker", "title", "subtitle"], "subtitle")),
            new("content", new("content", "Title & Content", ["title", "default"], "default")),
            new("two-column", new("two-column", "Two Columns", ["title", "left", "right"], "left")),
            new("content-chart", new("content-chart", "Content & Visual", ["title", "default", "media"], "default")),
            new("table", new("table", "Table", ["title", "default", "caption"], "default")),
            new("quote", new("quote", "Pull Quote", ["quote", "attribution"], "quote")),
            new("blank", new("blank", "Blank Canvas", [], "")),
        },
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets all 8 built-in recipe IDs.</summary>
    public static IReadOnlyList<string> AllIds { get; } = ["title", "section", "content", "two-column", "content-chart", "table", "quote", "blank"];

    /// <summary>Gets all 8 built-in layout recipes.</summary>
    public static IReadOnlyList<SlideLayoutRecipe> All { get; } = [.. AllIds.Select(id => Recipes[id])];

    /// <summary>Resolves a layout name (checking custom frontmatter <c>layouts:</c> first, then built-in recipes).</summary>
    public static (SlideLayoutRecipe Recipe, DeckLayoutVariant? Variant) Resolve(string? layoutName, DeckFrontmatter frontmatter)
    {
        if (!string.IsNullOrWhiteSpace(layoutName))
        {
            if (frontmatter.Layouts.TryGetValue(layoutName, out var variant))
            {
                var baseRecipe = Recipes.TryGetValue(variant.Recipe, out var r) ? r : Recipes["content"];
                return (baseRecipe, variant);
            }

            if (Recipes.TryGetValue(layoutName, out var direct))
            {
                return (direct, null);
            }
        }

        return (Recipes["content"], null);
    }

    /// <summary>
    /// Assigns top-level slide AST nodes into the target recipe's named slots, pinned frames, and any unmapped slots
    /// (which remain preserved in Markdown and surfaced in diagnostics without rendering onto the audience slide).
    /// </summary>
    public static SlideSlotAssignment Assign(SlideLayoutRecipe recipe, IReadOnlyList<SlideNodeAst> nodes)
    {
        var slotMap = new Dictionary<string, List<SlideNodeAst>>(StringComparer.OrdinalIgnoreCase);
        var slotClasses = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var slot in recipe.Slots) slotMap[slot] = [];

        var frames = new List<SlideNodeAst>();
        var shaders = new List<SlideNodeAst>();
        var unmapped = new List<(string SlotName, SlideNodeAst Node)>();
        var titleFilled = false;

        foreach (var node in nodes)
        {
            if (node.Kind == SlideNodeKind.Shader)
            {
                shaders.Add(node);
                continue;
            }

            if (node.Kind == SlideNodeKind.Frame)
            {
                frames.Add(node);
                continue;
            }

            if (node.Kind == SlideNodeKind.Slot)
            {
                var requested = string.IsNullOrWhiteSpace(node.SlotName) ? recipe.PrimaryBodySlot : node.SlotName!;
                if (!slotMap.ContainsKey(requested))
                {
                    if ((string.Equals(requested, "body", StringComparison.OrdinalIgnoreCase) || string.Equals(requested, "content", StringComparison.OrdinalIgnoreCase))
                        && slotMap.ContainsKey("default"))
                    {
                        requested = "default";
                    }
                    else if ((string.Equals(requested, "chart", StringComparison.OrdinalIgnoreCase) || string.Equals(requested, "visual", StringComparison.OrdinalIgnoreCase))
                             && slotMap.ContainsKey("media"))
                    {
                        requested = "media";
                    }
                }
                if (slotMap.TryGetValue(requested, out var bucket))
                {
                    if (node.Children is { Count: > 0 } children)
                        bucket.AddRange(children);
                    if (node.Classes is { Count: > 0 } clsList)
                    {
                        if (!slotClasses.TryGetValue(requested, out var existingCls))
                        {
                            existingCls = [];
                            slotClasses[requested] = existingCls;
                        }
                        foreach (var c in clsList)
                        {
                            if (!existingCls.Contains(c, StringComparer.Ordinal))
                                existingCls.Add(c);
                        }
                    }
                    if (string.Equals(requested, "title", StringComparison.OrdinalIgnoreCase))
                        titleFilled = true;
                }
                else
                {
                    unmapped.Add((requested, node));
                }

                continue;
            }

            if (recipe.Id == "blank")
            {
                // On blank canvas, unslotted flow blocks are still placed in default overflow tracking unless framed.
                unmapped.Add(("default", node));
                continue;
            }

            if (node.Kind == SlideNodeKind.Heading && !titleFilled && slotMap.TryGetValue("title", out var titleBucket))
            {
                titleBucket.Add(node);
                titleFilled = true;
                continue;
            }

            if (!string.IsNullOrEmpty(recipe.PrimaryBodySlot) && slotMap.TryGetValue(recipe.PrimaryBodySlot, out var bodyBucket))
            {
                bodyBucket.Add(node);
            }
            else
            {
                unmapped.Add(("default", node));
            }
        }

        return new SlideSlotAssignment(slotMap, frames, unmapped, shaders, slotClasses);
    }
}

/// <summary>Result of assigning slide AST nodes to layout recipe slots, pinned frames, shader backgrounds, and unmapped overflow.</summary>
public sealed record SlideSlotAssignment(
    IReadOnlyDictionary<string, List<SlideNodeAst>> Slots,
    IReadOnlyList<SlideNodeAst> Frames,
    IReadOnlyList<(string SlotName, SlideNodeAst Node)> UnmappedSlots,
    IReadOnlyList<SlideNodeAst>? Shaders = null,
    IReadOnlyDictionary<string, List<string>>? SlotClasses = null);
