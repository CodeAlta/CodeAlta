namespace CodeAlta.Agent;

/// <summary>Storage of a CLI conversation created for a hidden fork, outside the CodeAlta journal.</summary>
public interface IAgentSideForkStorage
{
    /// <summary>Deletes just the provider copy of a side fork. The identifier must be a UUID, not a path.</summary>
    void DeleteSideFork(Guid conversation, string workingDirectory);
}
