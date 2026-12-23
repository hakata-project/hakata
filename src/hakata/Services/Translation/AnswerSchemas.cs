using System.Collections.Generic;

namespace Hakata.Services;

/// <summary>JSON schemas of the answers <see cref="Prompts"/> ask for. With a schema the provider itself keeps
/// the JSON valid, while a model on its own often forgets to escape a quote or a line break.</summary>
internal static class AnswerSchemas
{
    static readonly object Text = new { type = "string" };

    static readonly object Alternative = ObjectOf(new() { ["text"] = Text, ["explanation"] = Text });

    internal static readonly object Detection = ObjectOf(new()
    {
        ["iso"] = Text,
        ["label"] = Text,
        ["is_mixed"] = new { type = "boolean" },
    });

    internal static readonly object Alternatives = ObjectOf(new()
    {
        ["original_description"] = Text,
        ["alternatives"] = ListOf(Alternative),
    });

    internal static readonly object Insights = ObjectOf(new()
    {
        ["insights"] = ListOf(ObjectOf(new()
        {
            ["word"] = Text,
            ["current"] = Text,
            ["kind"] = Text,
            ["note"] = Text,
            ["alternatives"] = ListOf(Alternative),
        })),
    });

    internal static readonly object AppliedInsight = ObjectOf(new() { ["translation"] = Text });

    internal static readonly object Transliteration = ObjectOf(new() { ["source"] = Text, ["translation"] = Text });

    internal static readonly object BackTranslation = ObjectOf(new() { ["back_translation"] = Text });

    // OpenAI's strict mode accepts only objects that require every property and allow no others
    static object ObjectOf(Dictionary<string, object> properties) =>
        new { type = "object", properties, required = properties.Keys, additionalProperties = false };

    static object ListOf(object items) => new { type = "array", items };
}
