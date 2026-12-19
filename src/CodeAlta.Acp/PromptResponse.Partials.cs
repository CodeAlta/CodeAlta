using System.Text.Json.Serialization;

namespace CodeAlta.Acp;

public sealed partial record PromptResponse
{
    /// <summary>
    /// Legacy unstable token usage returned on <c>session/prompt</c> responses by ACP agents targeting
    /// schema versions prior to v1.39.0 (replaced by <c>token_usage</c> session updates in v1.39.0).
    /// </summary>
    [JsonPropertyName("usage")]
    public Usage? Usage { get; set; }
}
