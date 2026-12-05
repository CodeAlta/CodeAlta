namespace CodeAlta.SignInClients;

/// <summary>
/// The clients the CodeAlta project registers with Microsoft and Google, as source compiled into what uses them: the
/// server, which signs its people in with them, and the drive plugin, which asks them for the files the user gives it.
/// Both are clients of an installed application: at Microsoft Entra a multitenant and personal-accounts application
/// on the platform "Mobile and desktop applications" with a loopback redirect and public client flows on; at Google a
/// "Desktop app" client. What Google gives is not in the source: the build writes it (<c>RegisteredClients.targets</c>),
/// and a build without it has placeholders (<see cref="PlaceholderPrefix"/>), which offer nothing of Google.
/// </summary>
internal static class RegisteredClients
{
    /// <summary>The prefix of a placeholder.</summary>
    public const string PlaceholderPrefix = "codealta-register-";

    /// <summary>The application (client) id of the CodeAlta application in Microsoft Entra.</summary>
    public const string MicrosoftClientId = "8d3b8e84-8200-4fff-9272-cc4e01f075b1";

    /// <summary>The OAuth client id of the CodeAlta "Desktop app" client in Google Cloud, from <c>CODEALTA_SIGNIN_GOOGLE_CLIENT_ID</c> at build.</summary>
    public const string GoogleClientId = RegisteredClientsBuild.GoogleClientId;

    /// <summary>
    /// The client "secret" Google gives a desktop client, from <c>CODEALTA_SIGNIN_GOOGLE_CLIENT_SECRET</c> at build: Google
    /// requires it at the token endpoint, and documents that it is not secret for an installed application (the code is
    /// still bound to its PKCE verifier).
    /// </summary>
    public const string GoogleClientSecret = RegisteredClientsBuild.GoogleClientSecret;

    /// <summary>
    /// The API key of the Google Picker in the Google Cloud project of that client, from <c>CODEALTA_GOOGLE_PICKER_API_KEY</c>
    /// at build. It names the project to the Picker and gives no access: a file is reached with the token of the user.
    /// </summary>
    public const string GooglePickerApiKey = RegisteredClientsBuild.GooglePickerApiKey;

    /// <summary>Gets whether a value is a placeholder (or missing).</summary>
    /// <param name="value">A client id, or a key.</param>
    /// <returns>Whether what it is for cannot be used.</returns>
    public static bool IsPlaceholder(string? value) => string.IsNullOrWhiteSpace(value) || value.StartsWith(PlaceholderPrefix, StringComparison.Ordinal);
}
