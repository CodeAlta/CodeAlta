using CodeAlta.Agent;

namespace CodeAlta.Tests;

internal static class TestPermissions
{
    internal static AgentCommandPermissionRequest Request() => new(
        new ModelProviderId("test"), "session", DateTimeOffset.UnixEpoch, new AgentRunId("run"), "interaction",
        null, "echo preview", null, null, "test reason", null, null, null);
}
