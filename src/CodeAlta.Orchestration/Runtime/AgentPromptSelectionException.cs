namespace CodeAlta.Orchestration.Runtime;

/// <summary>A requested agent prompt cannot be used for the session. On creation this is checked before anything is written.</summary>
public sealed class AgentPromptSelectionException(string message) : ArgumentException(message);
