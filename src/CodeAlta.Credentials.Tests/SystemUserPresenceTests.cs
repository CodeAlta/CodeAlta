using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CodeAlta.Credentials.Tests;

[TestClass]
public sealed class SystemUserPresenceTests
{
    [TestMethod]
    public void The_interface_id_of_a_parameterized_interface_is_the_one_of_the_Windows_Runtime()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            Assert.Inconclusive("Windows 11 only.");
            return;
        }

        // IAsyncOperation<bool>, as the Windows SDK names it.
        Assert.AreEqual(new Guid("cdb5efb3-5788-509d-9be1-71ccb8a3362a"), WindowsHelloVerifier.ParameterizedId("pinterface({9fc2b0bb-e446-44e2-aa61-9cab8f636af2};b1)"));
    }

    [TestMethod]
    public async Task The_verification_of_the_system_says_why_it_cannot_ask()
    {
        var verifier = SystemUserPresence.ForThisSystem(() => 0);
        var availability = await verifier.GetAvailabilityAsync(CancellationToken.None);
        Assert.IsTrue(availability.Available || availability.Reason is { Length: > 0 }, "an availability that is not, says why");
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            // Probe Hello itself: fallback or a missing HWND must not hide E_NOINTERFACE.
            var hello = await WindowsHelloVerifier.GetHelloAvailabilityAsync(default);
            Assert.IsFalse(hello.Reason?.Contains("0x80004002", StringComparison.Ordinal) == true, hello.Reason);
        }
        if (OperatingSystem.IsWindows()) Assert.AreEqual(UserPresenceResult.Unavailable, await verifier.VerifyAsync("x", CancellationToken.None), "without a window, nothing is asked");
    }

    [TestMethod]
    public void Windows_credential_prompt_reads_current_user_sid_and_sanitizes_messages()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows only.");
            return;
        }

        Assert.IsTrue(WindowsCredentialVerifier.TryReadCurrentUserSid(out var currentSid), "current process token SID should be readable");
        Assert.IsNotEmpty(currentSid);
        Assert.IsTrue(WindowsCredentialVerifier.SidsEqual(currentSid, [.. currentSid]), "identical SID bytes must match");
        var mutated = (byte[])currentSid.Clone();
        mutated[^1] ^= 0xFF;
        Assert.IsFalse(WindowsCredentialVerifier.SidsEqual(currentSid, mutated), "different SID bytes must not match");
        Assert.IsFalse(WindowsCredentialVerifier.SidsEqual(currentSid, []), "empty SID must not match");

        Assert.IsFalse(WindowsCredentialVerifier.SidsEqual(currentSid, [.. currentSid, 0]), "a SID must have its exact encoded length");
        Assert.IsFalse(WindowsCredentialVerifier.SidsEqual(currentSid, currentSid[..^1]), "never pass truncated SIDs to EqualSid");
        Assert.IsFalse(WindowsCredentialVerifier.SidsEqual([1], [1]));

        var availability = WindowsCredentialVerifier.CheckAvailability();
        if (Environment.UserInteractive)
        {
            Assert.IsTrue(availability.Available, availability.Reason);
            Assert.IsNull(availability.Reason);
        }
        else
        {
            Assert.IsFalse(availability.Available);
            StringAssert.Contains(availability.Reason, "interactive");
        }

        Assert.AreEqual("Verify your Windows account to continue.", WindowsCredentialVerifier.SanitizePromptMessage("  \0  "));
        Assert.AreEqual("Install plugin", WindowsCredentialVerifier.SanitizePromptMessage("Install\0 plugin"));
        var longMessage = new string('a', 2000);
        var sanitized = WindowsCredentialVerifier.SanitizePromptMessage(longMessage);
        Assert.AreEqual(1024, sanitized.Length);
        Assert.IsTrue(sanitized.EndsWith('…'));
        Assert.AreEqual("Install plugin", WindowsCredentialVerifier.SanitizePromptMessage("Install\r\n\u202eplugin"));
        Assert.AreEqual(new string('a', 1022) + "…", WindowsCredentialVerifier.SanitizePromptMessage(new string('a', 1022) + "🔑abc"));
    }

    [TestMethod]
    public void Windows_password_unpacking_handles_protected_and_plain_buffers_without_a_logon()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows only.");
            return;
        }
        foreach (var flags in new uint[] { 0, 1 })
        {
            foreach (var sample in new[] { "synthetic input", "" })
            {
                var packed = new byte[4096];
                var user = new char[128];
                var domain = new char[128];
                var password = new char[128];
                try
                {
                    uint size = (uint)packed.Length;
                    Assert.AreNotEqual(0, CredPackAuthenticationBufferW(flags, @"EXAMPLE\sample", sample, packed, ref size));
                    var input = packed.AsSpan(0, (int)size);
                    Assert.AreEqual(sample.Length == 0 ? 1327u : 0u, WindowsCredentialVerifier.UnpackPassword(input, user, domain, password),
                        "A blank password is an account restriction, even when protected.");
                    Assert.IsTrue(password.AsSpan(0, Array.IndexOf(password, '\0')).SequenceEqual(sample));
                    if (sample.Length > 0)
                        Assert.AreNotEqual(0u, WindowsCredentialVerifier.UnpackPassword(input, user, domain, password.AsSpan(0, 1)));
                    // Only a password typed on the secure desktop counts as verified without being read: not one this session protected.
                    Assert.IsFalse(WindowsCredentialVerifier.IsTrustedProtectedPassword(input, user, domain, password),
                        $"pack flags {flags}: a plain or user-protected password is not a trusted one");
                    var garbage = new byte[input.Length];
                    input.CopyTo(garbage);
                    garbage[0] = 0xFF;
                    Assert.AreNotEqual(0u, WindowsCredentialVerifier.UnpackPassword(garbage, user, domain, password), "a buffer of another format is not read");
                    Assert.IsFalse(WindowsCredentialVerifier.IsTrustedProtectedPassword(garbage, user, domain, password));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(packed);
                    CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(password.AsSpan()));
                    Array.Clear(domain);
                    Array.Clear(user);
                }
            }
        }
    }

    [DllImport("credui.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int CredPackAuthenticationBufferW(uint flags, string user, string sample, [Out] byte[] packed, ref uint size);

    [TestMethod]
    [DataRow("alice", "", "alice", ".")]
    [DataRow(@"EXAMPLE\alice", "", "alice", "EXAMPLE")]
    [DataRow("alice", "EXAMPLE", "alice", "EXAMPLE")]
    [DataRow("alice@example.test", "", "alice@example.test", "")]
    [DataRow(@"MicrosoftAccount\alice@example.test", "", "alice@example.test", "MicrosoftAccount")]
    [DataRow("alice@example.test", "AzureAD", "alice@example.test", "AzureAD")]
    public void Windows_account_names_preserve_authority(string name, string authority, string expectedName, string expectedDomain)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows only.");
            return;
        }
        var user = (name + '\0').ToCharArray();
        var domain = new char[128];
        authority.CopyTo(domain);
        Assert.IsTrue(WindowsCredentialVerifier.NormalizeAccount(user, domain));
        Assert.AreEqual(expectedName, new string(user, 0, Array.IndexOf(user, '\0')));
        Assert.AreEqual(expectedDomain, new string(domain, 0, Array.IndexOf(domain, '\0')));
    }

    [TestMethod]
    public void Windows_denials_never_replay_a_password_and_restrictions_keep_the_specific_error()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows only.");
            return;
        }
        Assert.IsTrue(WindowsCredentialVerifier.CanTryPassword(unchecked((int)0xC00000A7))); // Bad validation class
        foreach (var denial in new uint[] { 0xC0000022, 0xC000006A, 0xC000006D, 0xC000006E, 0xC000015B, 0xC0000234 })
            Assert.IsFalse(WindowsCredentialVerifier.CanTryPassword((int)denial));
        // Only a logon denied by its type alone (STATUS_LOGON_TYPE_NOT_GRANTED), and only in a Remote Desktop session, is tried
        // again as a remote interactive logon: never a wrong password, and never on the console.
        Assert.IsTrue(WindowsCredentialVerifier.RetriesAsRemoteInteractive(unchecked((int)0xC000015B), remoteSession: true));
        Assert.IsFalse(WindowsCredentialVerifier.RetriesAsRemoteInteractive(unchecked((int)0xC000015B), remoteSession: false));
        foreach (var status in new uint[] { 0, 0xC000006A, 0xC000006D, 0xC000006E, 0xC0000234 })
            Assert.IsFalse(WindowsCredentialVerifier.RetriesAsRemoteInteractive((int)status, remoteSession: true));
        Assert.AreEqual(1331u, WindowsCredentialVerifier.MapNtStatusToWin32Error(unchecked((int)0xC000006E), unchecked((int)0xC0000072)));
        Assert.AreEqual(1326u, WindowsCredentialVerifier.MapNtStatusToWin32Error(unchecked((int)0xC000006D), unchecked((int)0xC0000064)));
    }

    [TestMethod]
    public async Task Remote_desktop_falls_back_to_windows_credential_prompt_when_windows_hello_is_unavailable()
    {
        var helloVerifyCalls = 0;
        var credentialVerifyCalls = 0;
        var coordinator = new WindowsUserPresenceCoordinator(
            () => (nint)42,
            supportsWindowsHello: true,
            isRemoteSession: () => true,
            checkHello: _ => ValueTask.FromResult(new WindowsHelloAvailability(false, "No device of Windows Hello is present.")),
            verifyHello: (_, _, _) =>
            {
                helloVerifyCalls++;
                return ValueTask.FromResult(UserPresenceResult.Unavailable);
            },
            checkCredential: _ => ValueTask.FromResult(new UserPresenceAvailability(true, null)),
            verifyCredential: (handle, message, _) =>
            {
                Assert.AreEqual((nint)42, handle);
                Assert.AreEqual("Install plugin", message);
                credentialVerifyCalls++;
                return ValueTask.FromResult(UserPresenceResult.Verified);
            });

        var availability = await coordinator.GetAvailabilityAsync(CancellationToken.None);
        Assert.IsTrue(availability.Available, availability.Reason);
        Assert.IsNull(availability.Reason);

        var result = await coordinator.VerifyAsync("Install plugin", CancellationToken.None);
        Assert.AreEqual(UserPresenceResult.Verified, result);
        Assert.AreEqual(0, helloVerifyCalls, "unavailable Windows Hello should not be invoked over Remote Desktop");
        Assert.AreEqual(1, credentialVerifyCalls, "Windows credential prompt should handle verification");
    }

    [TestMethod]
    public async Task Remote_desktop_explains_why_when_both_windows_hello_and_credential_prompt_are_unavailable()
    {
        var coordinator = new WindowsUserPresenceCoordinator(
            () => (nint)42,
            supportsWindowsHello: true,
            isRemoteSession: () => true,
            checkHello: _ => ValueTask.FromResult(new WindowsHelloAvailability(false, "No device of Windows Hello is present.")),
            verifyHello: (_, _, _) => ValueTask.FromResult(UserPresenceResult.Unavailable),
            checkCredential: _ => ValueTask.FromResult(new UserPresenceAvailability(false, "This Windows session is not interactive.")),
            verifyCredential: (_, _, _) => ValueTask.FromResult(UserPresenceResult.Unavailable));

        var availability = await coordinator.GetAvailabilityAsync(CancellationToken.None);
        Assert.IsFalse(availability.Available);
        Assert.IsNotNull(availability.Reason);
        StringAssert.Contains(availability.Reason, "Remote Desktop");
        StringAssert.Contains(availability.Reason, "not interactive");
    }

    [TestMethod]
    public async Task Local_windows_hello_cancellation_does_not_open_credential_fallback_but_mid_flight_unavailability_does()
    {
        var helloAnswer = UserPresenceResult.Canceled;
        var credentialCalls = 0;
        var coordinator = new WindowsUserPresenceCoordinator(
            () => (nint)7,
            supportsWindowsHello: true,
            isRemoteSession: () => false,
            checkHello: _ => ValueTask.FromResult(new WindowsHelloAvailability(true, null)),
            verifyHello: (_, _, _) => ValueTask.FromResult(helloAnswer),
            checkCredential: _ => ValueTask.FromResult(new UserPresenceAvailability(true, null)),
            verifyCredential: (_, _, _) =>
            {
                credentialCalls++;
                return ValueTask.FromResult(UserPresenceResult.Verified);
            });

        Assert.AreEqual(UserPresenceResult.Canceled, await coordinator.VerifyAsync("Inspect", CancellationToken.None));
        Assert.AreEqual(0, credentialCalls, "explicit cancellation of Windows Hello must not re-prompt with CredUI");

        helloAnswer = UserPresenceResult.Unavailable;
        Assert.AreEqual(UserPresenceResult.Verified, await coordinator.VerifyAsync("Inspect", CancellationToken.None));
        Assert.AreEqual(1, credentialCalls, "mid-flight Windows Hello unavailability should fall back to CredUI");
    }

    [TestMethod]
    public async Task Cancellation_during_a_windows_challenge_never_grants_access_or_opens_another_prompt()
    {
        foreach (var answer in new[] { UserPresenceResult.Verified, UserPresenceResult.Unavailable })
        {
            using var stop = new CancellationTokenSource();
            var coordinator = new WindowsUserPresenceCoordinator(
                () => 1, true, () => false,
                _ => ValueTask.FromResult(new WindowsHelloAvailability(true, null)),
                (_, _, _) => { stop.Cancel(); return ValueTask.FromResult(answer); },
                _ => throw new AssertFailedException("Unexpected fallback check."),
                (_, _, _) => throw new AssertFailedException("Unexpected fallback prompt."));
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await coordinator.VerifyAsync("Approve", stop.Token));
        }
    }

    [TestMethod]
    public async Task Windows_10_and_zero_window_handle_follow_expected_paths()
    {
        var helloChecks = 0;
        var credentialCalls = 0;
        nint hwnd = 99;
        var coordinator = new WindowsUserPresenceCoordinator(
            () => hwnd,
            supportsWindowsHello: false,
            isRemoteSession: () => false,
            checkHello: _ =>
            {
                helloChecks++;
                return ValueTask.FromResult(new WindowsHelloAvailability(false, "No Hello"));
            },
            verifyHello: (_, _, _) => ValueTask.FromResult(UserPresenceResult.Unavailable),
            checkCredential: _ => ValueTask.FromResult(new UserPresenceAvailability(true, null)),
            verifyCredential: (_, _, _) =>
            {
                credentialCalls++;
                return ValueTask.FromResult(UserPresenceResult.Verified);
            });

        Assert.IsTrue((await coordinator.GetAvailabilityAsync(CancellationToken.None)).Available);
        Assert.AreEqual(UserPresenceResult.Verified, await coordinator.VerifyAsync("Approve", CancellationToken.None));
        Assert.AreEqual(0, helloChecks, "Windows 10 should not query Windows 11 Hello WinRT");
        Assert.AreEqual(1, credentialCalls);

        hwnd = 0;
        var unavailable = await coordinator.GetAvailabilityAsync(default);
        Assert.IsFalse(unavailable.Available);
        StringAssert.Contains(unavailable.Reason, "window");
        Assert.AreEqual(UserPresenceResult.Unavailable, await coordinator.VerifyAsync("Approve", CancellationToken.None));
        Assert.AreEqual(1, credentialCalls, "without a window handle, nothing should be prompted");
    }
}
