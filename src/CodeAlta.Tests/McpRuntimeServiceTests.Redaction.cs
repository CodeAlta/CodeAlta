using System.Text.Json;
using CodeAlta.Plugin.Mcp;

namespace CodeAlta.Tests;

// What a failure of a server says of the definition it was started with: the references its file writes, never the values
// they gave.
public sealed partial class McpRuntimeServiceTests
{
    [TestMethod]
    public async Task AFailureOfAServer_QuotesItsAddressAsItsFileWritesIt_WithoutTheSecretsOfItsPathAndQuery()
    {
        using var project = TempDirectory.Create();
        var path = McpConfigDiscovery.GetProjectConfigPath(project.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // An address that is refused once its references are resolved: what refuses it quotes it.
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object> { ["remote"] = new { url = "ftp://example.test/tenants/${secret:MCP_TENANT}/mcp?team=${secret:MCP_TEAM}" } },
        }));
        var store = new CodeAlta.Catalog.Secrets.LocalSecretStore(Path.Combine(_home.Path, ".alta"));
        store.SetSecret("MCP_TENANT", "tenant-value-1234", "tests");
        store.SetSecret("MCP_TEAM", "team value/5678", "tests");
        try
        {
            await using var service = new McpRuntimeService(_home.Path);

            var search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, serverFilter: "remote", query: null, CancellationToken.None);

            var diagnostic = search.Diagnostics.Single();
            Assert.AreEqual("invalid_http_url", diagnostic.Code);
            Assert.IsFalse(diagnostic.Message.Contains("tenant-value-1234", StringComparison.Ordinal), diagnostic.Message);
            Assert.IsFalse(diagnostic.Message.Contains("5678", StringComparison.Ordinal), diagnostic.Message);
            StringAssert.Contains(diagnostic.Message, "ftp://example.test/tenants/${secret:MCP_TENANT}/mcp?team=${secret:MCP_TEAM}", "The address is quoted as the file writes it.");
        }
        finally
        {
            store.Delete();
        }
    }

    [TestMethod]
    public void TheReferencesOfAServer_GoBackInThePlaceOfTheValuesTheyGave_AsTheyAreAndPercentEncoded()
    {
        KeyValuePair<string, string?>[] given =
        [
            new("secret:TENANT", "acme-tenant"), new("secret:TOKEN", "acme-tenant-token/with space"), new("PORT", "80"), new("var:REGION", "west"), new("secret:UNSET", null),
        ];

        // The path, the query and a header of a request that failed, as an exception quotes them.
        Assert.AreEqual(
            "GET https://example.test/${secret:TENANT}/mcp?key=${secret:TOKEN}&again=${secret:TOKEN}&region=${var:REGION} failed on port 80 with Bearer ${secret:TOKEN}",
            McpRedactor.RestoreReferences(
                "GET https://example.test/acme-tenant/mcp?key=acme-tenant-token%2Fwith%20space&again=acme-tenant-token%2fwith%20space&region=west failed on port 80 with Bearer acme-tenant-token/with space",
                given),
            "A value that holds another one is replaced whole, the percent-encoded one in either case of its digits, and a value too short to hide is left.");
        // An address encodes the space of a path and leaves its separator, and a form writes the space as a plus.
        Assert.AreEqual(
            "GET /${secret:TOKEN}/mcp?q=${secret:TOKEN} and ${secret:TOKEN}",
            McpRedactor.RestoreReferences("GET /acme-tenant-token/with%20space/mcp?q=acme-tenant-token/with+space and acme-tenant-token%2fwith space", given));
        Assert.AreEqual("nothing of it here", McpRedactor.RestoreReferences("nothing of it here", given));
        Assert.AreEqual(string.Empty, McpRedactor.RestoreReferences(string.Empty, given));
    }
}
