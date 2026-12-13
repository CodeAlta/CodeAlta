using CodeAlta.Agent.OpenAI.Codex;
using CodeAlta.Catalog;
using CodeAlta.Hosting;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodexSubscriptionAuthenticationTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Projection_ContainsOnlyDisplayMetadataAndPermission(bool permitted)
    {
        var credential = new OpenAICodexSubscriptionCredential
        {
            AccountLabel = "Workspace", Subject = "subject", ClientId = "issued-client",
            AccessToken = "must-not-escape", RefreshToken = "must-not-escape", IdToken = "must-not-escape",
            Scopes = permitted ? [OpenAICodexSubscriptionOAuthDefaults.DirectTokenScope, "resource.invoke"] : [],
        };

        var metadata = ConfiguredCodexAuthentication.Project(credential);

        Assert.AreEqual(new CodexAccountMetadata("Workspace", "subject", "issued-client", permitted), metadata);
        Assert.IsFalse(metadata.ToString().Contains("must-not-escape", StringComparison.Ordinal));
    }

    [TestMethod]
    public void LoginStatus_IsSignedInOnlyWhileTheRegistrationHoldsTokens()
    {
        var credential = new OpenAICodexSubscriptionCredential
        {
            AccountLabel = "Workspace", Subject = "subject", ClientId = "issued-client",
            AccessToken = "must-not-escape", RefreshToken = "must-not-escape",
            Scopes = [OpenAICodexSubscriptionOAuthDefaults.DirectTokenScope, "resource.invoke"],
        };

        var signedIn = ConfiguredProviderLogin.FromCodex(credential);
        Assert.AreEqual(new ProviderLoginStatus(true, "Workspace", null, null) { Renews = true }, signedIn);
        Assert.IsFalse(signedIn.ToString().Contains("must-not-escape", StringComparison.Ordinal));

        // Sign-out keeps the registration and clears its tokens.
        credential.AccessToken = string.Empty;
        credential.RefreshToken = null;
        Assert.AreEqual(new ProviderLoginStatus(false, null, null, null), ConfiguredProviderLogin.FromCodex(credential));
        Assert.IsFalse(ConfiguredProviderLogin.FromCodex((OpenAICodexSubscriptionCredential?)null).SignedIn);
    }
}
