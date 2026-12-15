using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace CodeAlta.Credentials;

/// <summary>
/// Creates the verification of the user of this system: Windows Hello with Windows account-credential fallback on Windows,
/// Touch ID or the account password on macOS.
/// </summary>
public static class SystemUserPresence
{
    /// <summary>Creates the verifier of this system.</summary>
    /// <param name="window">Gives the native handle of the window the prompt belongs to (a HWND on Windows); 0 when there is none.</param>
    /// <returns>The verifier; one that is never available on a system without a verification CodeAlta knows (Linux).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="window"/> is null.</exception>
    public static IUserPresenceVerifier ForThisSystem(Func<nint> window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (OperatingSystem.IsWindows()) return WindowsUserPresenceCoordinator.ForWindows(window);
        if (OperatingSystem.IsMacOS()) return new MacLocalAuthenticationVerifier();
        return new Unavailable("This system has no verification of the user CodeAlta can ask.");
    }

    private sealed class Unavailable(string reason) : IUserPresenceVerifier
    {
        public ValueTask<UserPresenceAvailability> GetAvailabilityAsync(CancellationToken cancellationToken) => ValueTask.FromResult(new UserPresenceAvailability(false, reason));

        public ValueTask<UserPresenceResult> VerifyAsync(string message, CancellationToken cancellationToken) => ValueTask.FromResult(UserPresenceResult.Unavailable);
    }

    [SupportedOSPlatform("windows")]
    internal static void BringCredentialDialogForward(nint owner, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 100 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            var dialog = FindWindowW("Credential Dialog Xaml Host", null);
            // A class name alone could belong to an unrelated prompt or another application.
            if (dialog != 0 && GetWindow(dialog, 4 /* GW_OWNER */) == owner && !cancellationToken.IsCancellationRequested)
            {
                _ = SetForegroundWindow(dialog);
                return;
            }

            Thread.Sleep(50);
        }
    }

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? className, string? windowName);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetForegroundWindow(nint window);
}

internal readonly record struct WindowsHelloAvailability(bool Available, string? Reason);

/// <summary>
/// Coordinates Windows Hello (Windows 11) with the native Windows account-credential prompt (<c>CredUIPromptForWindowsCredentialsW</c>
/// validated against the current user's SID) when Windows Hello is unavailable, such as over Remote Desktop or on machines without Hello.
/// </summary>
internal sealed class WindowsUserPresenceCoordinator : IUserPresenceVerifier
{
    private readonly Func<nint> _window;
    private readonly bool _supportsWindowsHello;
    private readonly Func<bool> _isRemoteSession;
    private readonly Func<CancellationToken, ValueTask<WindowsHelloAvailability>> _checkHello;
    private readonly Func<nint, string, CancellationToken, ValueTask<UserPresenceResult>> _verifyHello;
    private readonly Func<CancellationToken, ValueTask<UserPresenceAvailability>> _checkCredential;
    private readonly Func<nint, string, CancellationToken, ValueTask<UserPresenceResult>> _verifyCredential;

    internal WindowsUserPresenceCoordinator(
        Func<nint> window,
        bool supportsWindowsHello,
        Func<bool> isRemoteSession,
        Func<CancellationToken, ValueTask<WindowsHelloAvailability>> checkHello,
        Func<nint, string, CancellationToken, ValueTask<UserPresenceResult>> verifyHello,
        Func<CancellationToken, ValueTask<UserPresenceAvailability>> checkCredential,
        Func<nint, string, CancellationToken, ValueTask<UserPresenceResult>> verifyCredential)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(isRemoteSession);
        ArgumentNullException.ThrowIfNull(checkHello);
        ArgumentNullException.ThrowIfNull(verifyHello);
        ArgumentNullException.ThrowIfNull(checkCredential);
        ArgumentNullException.ThrowIfNull(verifyCredential);
        _window = window;
        _supportsWindowsHello = supportsWindowsHello;
        _isRemoteSession = isRemoteSession;
        _checkHello = checkHello;
        _verifyHello = verifyHello;
        _checkCredential = checkCredential;
        _verifyCredential = verifyCredential;
    }

    [SupportedOSPlatform("windows")]
    internal static WindowsUserPresenceCoordinator ForWindows(Func<nint> window)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return ForWindows11(window);

        return new WindowsUserPresenceCoordinator(
            window,
            supportsWindowsHello: false,
            WindowsCredentialVerifier.IsRemoteSession,
            static _ => ValueTask.FromResult(new WindowsHelloAvailability(false, null)),
            static (_, _, _) => ValueTask.FromResult(UserPresenceResult.Unavailable),
            WindowsCredentialVerifier.GetAvailabilityAsync,
            WindowsCredentialVerifier.VerifyWindowAsync);
    }

    [SupportedOSPlatform("windows10.0.22000")]
    private static WindowsUserPresenceCoordinator ForWindows11(Func<nint> window)
        => new(
            window,
            supportsWindowsHello: true,
            WindowsCredentialVerifier.IsRemoteSession,
            WindowsHelloVerifier.GetHelloAvailabilityAsync,
            WindowsHelloVerifier.VerifyWindowAsync,
            WindowsCredentialVerifier.GetAvailabilityAsync,
            WindowsCredentialVerifier.VerifyWindowAsync);

    public async ValueTask<UserPresenceAvailability> GetAvailabilityAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_window() == 0) return new(false, "There is no Windows application window for verification.");
        var remote = _isRemoteSession();
        string? helloReason = null;
        if (_supportsWindowsHello)
        {
            var hello = await _checkHello(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (hello.Available) return new UserPresenceAvailability(true, null);
            helloReason = hello.Reason;
        }

        var credential = await _checkCredential(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (credential.Available) return new UserPresenceAvailability(true, null);

        var detail = credential.Reason ?? "Windows credential verification is unavailable.";
        if (remote)
        {
            return new UserPresenceAvailability(false, $"Windows Hello is not available in a Remote Desktop session, and Windows credential verification is unavailable: {detail}");
        }

        return helloReason is { Length: > 0 }
            ? new UserPresenceAvailability(false, $"{helloReason} Windows credential verification is also unavailable: {detail}")
            : new UserPresenceAvailability(false, $"Windows credential verification is unavailable: {detail}");
    }

    public async ValueTask<UserPresenceResult> VerifyAsync(string message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        var handle = _window();
        if (handle == 0) return UserPresenceResult.Unavailable;

        if (_supportsWindowsHello)
        {
            var hello = await _checkHello(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (_window() != handle) return UserPresenceResult.Unavailable;
            if (hello.Available)
            {
                var answer = await _verifyHello(handle, message, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (_window() != handle) return UserPresenceResult.Unavailable;
                if (answer is UserPresenceResult.Verified or UserPresenceResult.Canceled) return answer;
            }
        }

        var result = await _verifyCredential(handle, message, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return _window() == handle ? result : UserPresenceResult.Unavailable;
    }
}

/// <summary>
/// Windows Hello through <c>IUserConsentVerifierInterop.RequestVerificationForWindowAsync</c> (Windows 11): the PIN, a
/// fingerprint or the face of the user, in a dialog that belongs to the window of CodeAlta. It is a prompt, not a key.
/// </summary>
[SupportedOSPlatform("windows10.0.22000")]
internal static class WindowsHelloVerifier
{
    private const string ClassName = "Windows.Security.Credentials.UI.UserConsentVerifier";
    private static readonly Guid InteropId = new("39E050C3-4E74-441A-8DC0-B81104DF949C");
    private static readonly Guid StaticsId = new("AF4F3F91-564C-4DDC-B8B5-973447627C65");
    private static readonly Guid AsyncInfoId = new("00000036-0000-0000-C000-000000000046");
    private const string AsyncOperation = "{9fc2b0bb-e446-44e2-aa61-9cab8f636af2}";
    private static readonly Guid VerificationOperationId = ParameterizedId($"pinterface({AsyncOperation};enum(Windows.Security.Credentials.UI.UserConsentVerificationResult;i4))");
    private static readonly Guid AvailabilityOperationId = ParameterizedId($"pinterface({AsyncOperation};enum(Windows.Security.Credentials.UI.UserConsentVerifierAvailability;i4))");

    internal static async ValueTask<WindowsHelloAvailability> GetHelloAvailabilityAsync(CancellationToken cancellationToken)
    {
        try
        {
            var availability = await Task.Run(() => CheckAvailability(cancellationToken), cancellationToken).ConfigureAwait(false);
            return availability switch
            {
                0 => new WindowsHelloAvailability(true, null),
                1 => new WindowsHelloAvailability(false, "No device of Windows Hello is present."),
                2 => new WindowsHelloAvailability(false, "Windows Hello is not set up for you: set up a PIN or a fingerprint in the Settings of Windows."),
                3 => new WindowsHelloAvailability(false, "Windows Hello is turned off by a policy of this computer."),
                _ => new WindowsHelloAvailability(false, "Windows Hello is busy."),
            };
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return new WindowsHelloAvailability(false, $"Windows Hello cannot be asked (0x{exception.HResult:X8}).");
        }
    }

    internal static async ValueTask<UserPresenceResult> VerifyWindowAsync(nint handle, string message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (handle == 0) return UserPresenceResult.Unavailable;
        try
        {
            // The dialog of Windows Hello can open behind the window of an application that is not packaged: it is brought forward.
            using var forward = new CancellationTokenSource();
            var forwardToken = forward.Token;
            _ = Task.Run(() => SystemUserPresence.BringCredentialDialogForward(handle, forwardToken), CancellationToken.None);
            try
            {
                var result = await Task.Run(() => RequestVerification(handle, message, cancellationToken), cancellationToken).ConfigureAwait(false);
                return result switch
                {
                    0 => UserPresenceResult.Verified,
                    5 or 6 => UserPresenceResult.Canceled,
                    _ => UserPresenceResult.Unavailable,
                };
            }
            finally
            {
                await forward.CancelAsync().ConfigureAwait(false);
            }
        }
        catch (COMException exception) when (exception.HResult is unchecked((int)0x800704C7) or unchecked((int)0x80004004))
        {
            // HRESULT_FROM_WIN32(ERROR_CANCELLED) or E_ABORT is not a request for a second prompt.
            return UserPresenceResult.Canceled;
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return UserPresenceResult.Unavailable;
        }
    }

    private static unsafe int CheckAvailability(CancellationToken cancellationToken)
    {
        Check(RoInitialize(1));
        nint statics = 0;
        try
        {
            statics = Factory(StaticsId);
            nint operation;
            // IUserConsentVerifierStatics.CheckAvailabilityAsync, after the six methods of IInspectable.
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(statics, 6))(statics, &operation));
            return Await(operation, AvailabilityOperationId, cancellationToken);
        }
        finally
        {
            Release(statics);
            RoUninitialize();
        }
    }

    private static unsafe int RequestVerification(nint handle, string message, CancellationToken cancellationToken)
    {
        Check(RoInitialize(1));
        nint interop = 0, text = 0;
        try
        {
            interop = Factory(InteropId);
            text = HString(message);
            nint operation;
            var id = VerificationOperationId;
            // IUserConsentVerifierInterop.RequestVerificationForWindowAsync, after the six methods of IInspectable.
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, Guid*, nint*, int>)Method(interop, 6))(interop, handle, text, &id, &operation));
            return Await(operation, VerificationOperationId, cancellationToken);
        }
        finally
        {
            WindowsDeleteString(text);
            Release(interop);
            RoUninitialize();
        }
    }

    // Waits for an IAsyncOperation<enum> to end, and gives its result.
    private static unsafe int Await(nint operation, Guid operationId, CancellationToken cancellationToken)
    {
        try
        {
            nint info;
            var asyncInfoId = AsyncInfoId;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Method(operation, 0))(operation, &asyncInfoId, &info));
            try
            {
                while (true)
                {
                    int status;
                    // IAsyncInfo.Status: 0 started, 1 completed, 2 canceled, 3 error.
                    Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Method(info, 7))(info, &status));
                    if (status == 1) break;
                    if (status == 2) return 6;
                    if (status == 3)
                    {
                        int error;
                        Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Method(info, 8))(info, &error));
                        throw new COMException("Windows Hello failed.", error);
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        _ = ((delegate* unmanaged[Stdcall]<nint, int>)Method(info, 9))(info);
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    Thread.Sleep(50);
                }
            }
            finally
            {
                Release(info);
            }

            nint typed;
            var id = operationId;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Method(operation, 0))(operation, &id, &typed));
            try
            {
                int result;
                // IAsyncOperation<T>.GetResults, after IInspectable, put_Completed and get_Completed.
                Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Method(typed, 8))(typed, &result));
                return result;
            }
            finally
            {
                Release(typed);
            }
        }
        finally
        {
            Release(operation);
        }
    }

    private static unsafe nint Factory(Guid interfaceId)
    {
        var name = HString(ClassName);
        try
        {
            nint factory;
            Check(RoGetActivationFactory(name, &interfaceId, &factory));
            return factory;
        }
        finally
        {
            WindowsDeleteString(name);
        }
    }

    private static unsafe nint HString(string text)
    {
        nint result;
        fixed (char* chars = text)
        {
            Check(WindowsCreateString(chars, (uint)text.Length, &result));
        }

        return result;
    }

    private static unsafe void* Method(nint instance, int slot) => (*(void***)instance)[slot];

    private static unsafe void Release(nint instance)
    {
        if (instance != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Method(instance, 2))(instance);
    }

    private static void Check(int result)
    {
        if (result < 0) throw new COMException($"Windows answered 0x{result:X8}.", result);
    }

    // The interface id of a parameterized interface of the Windows Runtime: a version 5 UUID of its signature.
    internal static Guid ParameterizedId(string signature)
    {
        byte[] space = [0x11, 0xf4, 0x7a, 0xd5, 0x7b, 0x73, 0x42, 0xc0, 0xab, 0xae, 0x87, 0x8b, 0x1e, 0x16, 0xad, 0xee];
        var hash = SHA1.HashData([.. space, .. Encoding.UTF8.GetBytes(signature)]);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(int type);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern void RoUninitialize();

    [DllImport("combase.dll", ExactSpelling = true)]
    private static unsafe extern int RoGetActivationFactory(nint activatableClassId, Guid* iid, nint* factory);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static unsafe extern int WindowsCreateString(char* sourceString, uint length, nint* result);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint text);
}

/// <summary>
/// Windows OS credential prompt through <c>CredUIPromptForWindowsCredentialsW</c> (with <c>CREDUIWIN_ENUMERATE_CURRENT_USER</c>),
/// validated through Windows LSA (<c>LsaLogonUser</c>) or <c>LogonUserW</c> and strictly checked against the current process user SID.
/// Works over Remote Desktop and on Windows systems without Windows Hello.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsCredentialVerifier
{
    private const int SmRemoteSession = 0x1000;
    private const uint CredUiWinEnumerateCurrentUser = 0x00000200;
    private const uint CredUiWinPack32Wow = 0x10000000;
    private const uint CredPackProtectedCredentials = 0x00000001;
    private const int MaxAttempts = 5;
    private const int MaxMessageLength = 1024;
    private const int MaxCredentialFieldChars = 4096;
    private const uint TokenQuery = 0x0008;
    private const int TokenInformationClassUser = 1;
    private const uint SecurityMaxSidSize = 68;
    private const int SecurityLogonTypeInteractive = 2;
    private const int SecurityLogonTypeRemoteInteractive = 10;
    private const uint Logon32LogonInteractive = 2;
    private const uint Logon32ProviderDefault = 0;
    private const int CredTrustedProtection = 2;

    private const uint ErrorSuccess = 0;
    private const uint ErrorInvalidData = 13;
    private const uint ErrorInvalidPassword = 86;
    private const uint ErrorMrMidNotFound = 317;
    private const uint ErrorInvalidAccountName = 1315;
    private const uint ErrorCancelled = 1223;
    private const uint ErrorNoSuchUser = 1317;
    private const uint ErrorLogonFailure = 1326;
    private const uint ErrorAccountRestriction = 1327;
    private const uint ErrorInvalidLogonHours = 1328;
    private const uint ErrorInvalidWorkstation = 1329;
    private const uint ErrorPasswordExpired = 1330;
    private const uint ErrorAccountDisabled = 1331;
    private const uint ErrorPasswordMustChange = 1907;
    private const uint ErrorAccountLockedOut = 1909;

    private const int StatusSuccess = 0;
    private const int StatusInvalidParameter = unchecked((int)0xC000000D);
    private const int StatusPrivilegeNotHeld = unchecked((int)0xC0000061);
    private const int StatusInvalidAccountName = unchecked((int)0xC0000062);
    private const int StatusNoSuchUser = unchecked((int)0xC0000064);
    private const int StatusWrongPassword = unchecked((int)0xC000006A);
    private const int StatusLogonFailure = unchecked((int)0xC000006D);
    private const int StatusAccountRestriction = unchecked((int)0xC000006E);
    private const int StatusInvalidLogonHours = unchecked((int)0xC000006F);
    private const int StatusInvalidWorkstation = unchecked((int)0xC0000070);
    private const int StatusPasswordExpired = unchecked((int)0xC0000071);
    private const int StatusAccountDisabled = unchecked((int)0xC0000072);
    private const int StatusBadValidationClass = unchecked((int)0xC00000A7);
    private const int StatusNotSupported = unchecked((int)0xC00000BB);
    private const int StatusNoSuchPackage = unchecked((int)0xC00000FE);
    private const int StatusLogonTypeNotGranted = unchecked((int)0xC000015B);
    private const int StatusPasswordMustChange = unchecked((int)0xC0000224);
    private const int StatusAccountLockedOut = unchecked((int)0xC0000234);
    private const int StatusPkinitFailure = unchecked((int)0xC0000320);
    private const int StatusSmartcardWrongPin = unchecked((int)0xC0000380);
    private const int StatusSmartcardCardBlocked = unchecked((int)0xC0000381);
    private const int StatusSmartcardNoCard = unchecked((int)0xC0000383);

    private readonly record struct ValidationResult(ValidationStatus Status, uint Win32Error = 0);

    private enum ValidationStatus
    {
        Verified,
        Retry,
        Unavailable,
    }

    internal static bool IsRemoteSession() => GetSystemMetrics(SmRemoteSession) != 0;

    internal static ValueTask<UserPresenceAvailability> GetAvailabilityAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(CheckAvailability());
    }

    internal static unsafe UserPresenceAvailability CheckAvailability()
    {
        if (!Environment.UserInteractive)
        {
            return new UserPresenceAvailability(false, "This Windows session is not interactive.");
        }

        try
        {
            if (!TryReadCurrentUserSid(out _))
            {
                return new UserPresenceAvailability(false, "Windows could not read the current user identity.");
            }

            nint lsaHandle = 0;
            var status = LsaConnectUntrusted(&lsaHandle);
            if (status != StatusSuccess)
            {
                return new UserPresenceAvailability(false, $"Could not connect to the Windows Local Security Authority (0x{status:X8}).");
            }

            _ = LsaDeregisterLogonProcess(lsaHandle);
            return new UserPresenceAvailability(true, null);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return new UserPresenceAvailability(false, "Windows credential services could not be loaded.");
        }
    }

    internal static async ValueTask<UserPresenceResult> VerifyWindowAsync(nint handle, string message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        if (handle == 0 || !Environment.UserInteractive) return UserPresenceResult.Unavailable;
        try
        {
            return await Task.Run(() => PromptAndValidate(handle, message, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return UserPresenceResult.Unavailable;
        }
    }

    internal static string SanitizePromptMessage(string message)
    {
        // Do not let a path or a secret name inject another line or reverse the apparent text.
        var cleaned = new StringBuilder(Math.Min(message.Length, MaxMessageLength));
        foreach (var c in message.AsSpan().Trim())
        {
            if (c is '\0' or '\u061c' or '\u200e' or '\u200f' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069') continue;
            if (cleaned.Length == MaxMessageLength)
            {
                cleaned.Length -= char.IsLowSurrogate(cleaned[^1]) ? 2 : 1;
                if (cleaned.Length > 0 && char.IsHighSurrogate(cleaned[^1])) cleaned.Length--;
                cleaned.Append('…');
                break;
            }
            if (char.IsControl(c) || c is '\u2028' or '\u2029')
            {
                if (cleaned.Length > 0 && cleaned[^1] != ' ') cleaned.Append(' ');
            }
            else cleaned.Append(c);
        }

        return cleaned.Length == 0 ? "Verify your Windows account to continue." : cleaned.ToString();
    }

    private static unsafe UserPresenceResult PromptAndValidate(nint handle, string message, CancellationToken cancellationToken)
    {
        if (!TryReadCurrentUserSid(out var currentSid)) return UserPresenceResult.Unavailable;
        var sanitizedMessage = SanitizePromptMessage(message);
        const string caption = "CodeAlta";
        uint authError = 0;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            uint authPackage = 0;
            void* outAuthBuffer = null;
            uint outAuthBufferSize = 0;
            uint promptResult;

            try
            {
                // CredUI owns its modal dialog. Never search the desktop for a password window.
                if (GetWindowThreadProcessId(handle, out var process) == 0 || process != Environment.ProcessId)
                    return UserPresenceResult.Unavailable;
                fixed (char* messagePtr = sanitizedMessage)
                fixed (char* captionPtr = caption)
                {
                    var info = new CredUiInfoW
                    {
                        Size = (uint)sizeof(CredUiInfoW),
                        ParentWindow = handle,
                        MessageText = messagePtr,
                        CaptionText = captionPtr,
                    };
                    var flags = CredUiWinEnumerateCurrentUser;
                    if (!Environment.Is64BitProcess && Environment.Is64BitOperatingSystem) flags |= CredUiWinPack32Wow;
                    promptResult = CredUIPromptForWindowsCredentialsW(
                        &info, authError, &authPackage, null, 0, &outAuthBuffer, &outAuthBufferSize, null, flags);
                }

                // There is no cancellation handle for the native dialog. Discard its answer after cancellation.
                cancellationToken.ThrowIfCancellationRequested();
                if (promptResult == ErrorCancelled) return UserPresenceResult.Canceled;
                if (promptResult != ErrorSuccess) return UserPresenceResult.Unavailable;
                if (outAuthBuffer is null || outAuthBufferSize < sizeof(uint) || outAuthBufferSize > int.MaxValue)
                {
                    authError = ErrorLogonFailure;
                    continue;
                }

                var validation = ValidateAuthBuffer(authPackage, outAuthBuffer, outAuthBufferSize, currentSid);
                cancellationToken.ThrowIfCancellationRequested();
                if (validation.Status == ValidationStatus.Verified) return UserPresenceResult.Verified;
                if (validation.Status == ValidationStatus.Unavailable) return UserPresenceResult.Unavailable;
                authError = validation.Win32Error != 0 ? validation.Win32Error : ErrorLogonFailure;
            }
            finally
            {
                ZeroAndFreeCoTaskMem(outAuthBuffer, outAuthBufferSize);
            }
        }

        return UserPresenceResult.Canceled;
    }

    private static unsafe ValidationResult ValidateAuthBuffer(uint authPackage, void* authBuffer, uint authBufferSize, byte[] currentSid)
    {
        var lsaResult = TryValidateWithLsa(authPackage, authBuffer, authBufferSize, currentSid, out var tryUnpackedFallback);
        // Kerberos and MSV1_0 password submissions start with InteractiveLogon (2) or WorkstationUnlock (7).
        // Even a successful local logon with a blank password is not proof of presence. Leave opaque
        // provider credentials (e.g. smart cards) to LSA; never treat a denied logon as a format error.
        var packed = new ReadOnlySpan<byte>(authBuffer, (int)authBufferSize);
        if (!tryUnpackedFallback)
        {
            if (lsaResult.Status != ValidationStatus.Verified || MemoryMarshal.Read<uint>(packed) is not (2 or 7)) return lsaResult;
        }
        // On a format error, let CredUnPack recognize other supported encodings too, including
        // SEC_WINNT_AUTH_IDENTITY_EX2 from an identity provider.

        // A pinned allocation cannot leave copies behind when the GC compacts the heap.
        var fields = GC.AllocateArray<char>(3 * MaxCredentialFieldChars, pinned: true);
        try
        {
            var user = fields.AsSpan(0, MaxCredentialFieldChars);
            var domain = fields.AsSpan(MaxCredentialFieldChars, MaxCredentialFieldChars);
            var password = fields.AsSpan(2 * MaxCredentialFieldChars);
            var unpacked = UnpackPassword(packed, user, domain, password);
            if (unpacked == ErrorAccountRestriction) return new(ValidationStatus.Retry, unpacked);
            if (unpacked != ErrorSuccess)
            {
                // Under the policy "Require trusted path for credential entry", the password is typed on the secure desktop and
                // protected for LSA alone: this process cannot read it, but LSA verified it and no program of this session typed it.
                return !tryUnpackedFallback && IsTrustedProtectedPassword(packed, user, domain, password) ? lsaResult : new(ValidationStatus.Unavailable);
            }
            return tryUnpackedFallback ? ValidatePassword(user, domain, password, currentSid) : lsaResult;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(fields.AsSpan()));
        }
    }

    private static unsafe ValidationResult TryValidateWithLsa(uint authPackage, void* authBuffer, uint authBufferSize, byte[] currentSid, out bool tryUnpackedFallback)
    {
        tryUnpackedFallback = false;
        nint lsaHandle = 0;
        var connectStatus = LsaConnectUntrusted(&lsaHandle);
        if (connectStatus != StatusSuccess) return new(ValidationStatus.Unavailable);

        try
        {
            var source = default(TokenSource);
            "CodeAlta"u8.CopyTo(new Span<byte>(source.SourceName, 8));
            var originName = new LsaString { Length = 8, MaximumLength = 8, Buffer = source.SourceName };
            if (AllocateLocallyUniqueId(&source.SourceIdentifier) == 0) return new(ValidationStatus.Unavailable);

            void* profileBuffer = null;
            uint profileBufferLength = 0;
            Luid logonId = default;
            nint token = 0;
            QuotaLimits quotas = default;
            var subStatus = 0;
            try
            {
                var status = LsaLogonUser(
                    lsaHandle, &originName, SecurityLogonTypeInteractive, authPackage, authBuffer, authBufferSize,
                    null, &source, &profileBuffer, &profileBufferLength, &logonId, &token, &quotas, &subStatus);
                if (RetriesAsRemoteInteractive(status, IsRemoteSession()))
                {
                    // A server can deny local logons to a user it lets in through Remote Desktop: the logon type of that session
                    // checks the password as strictly as an interactive one.
                    FreeLogon(ref profileBuffer, ref profileBufferLength, ref token);
                    subStatus = 0;
                    status = LsaLogonUser(
                        lsaHandle, &originName, SecurityLogonTypeRemoteInteractive, authPackage, authBuffer, authBufferSize,
                        null, &source, &profileBuffer, &profileBufferLength, &logonId, &token, &quotas, &subStatus);
                }
                if (status == StatusSuccess) return ValidateToken(token, currentSid);

                // Do not retry an interactive logon denied by policy as Unlock or Network.
                tryUnpackedFallback = CanTryPassword(status);
                return IsRetryableNtStatus(status)
                    ? new(ValidationStatus.Retry, MapNtStatusToWin32Error(status, subStatus))
                    : new(ValidationStatus.Unavailable);
            }
            finally
            {
                FreeLogon(ref profileBuffer, ref profileBufferLength, ref token);
            }
        }
        finally
        {
            _ = LsaDeregisterLogonProcess(lsaHandle);
        }
    }

    internal static bool CanTryPassword(int status)
        => status is StatusInvalidParameter or StatusNotSupported or StatusNoSuchPackage or StatusBadValidationClass or StatusPrivilegeNotHeld;

    /// <summary>Says whether a logon denied only by its type is tried again as the logon type of a Remote Desktop session.</summary>
    internal static bool RetriesAsRemoteInteractive(int status, bool remoteSession) => status == StatusLogonTypeNotGranted && remoteSession;

    private static unsafe void FreeLogon(ref void* profileBuffer, ref uint profileBufferLength, ref nint token)
    {
        if (profileBuffer is not null)
        {
            ZeroMemory(profileBuffer, profileBufferLength);
            _ = LsaFreeReturnBuffer(profileBuffer);
            profileBuffer = null;
            profileBufferLength = 0;
        }

        if (token != 0)
        {
            _ = CloseHandle(token);
            token = 0;
        }
    }

    private static unsafe ValidationResult ValidatePassword(Span<char> user, Span<char> domain, Span<char> password, byte[] currentSid)
    {
        if (!NormalizeAccount(user, domain)) return new(ValidationStatus.Retry, ErrorInvalidAccountName);
        fixed (char* userPtr = user)
        fixed (char* domainPtr = domain)
        fixed (char* passwordPtr = password)
        {
            nint token = 0;
            if (LogonUserW(userPtr, domain[0] == '\0' ? null : domainPtr, passwordPtr, Logon32LogonInteractive, Logon32ProviderDefault, &token) == 0)
            {
                var error = (uint)Marshal.GetLastWin32Error();
                return IsRetryableWin32Error(error) ? new(ValidationStatus.Retry, error) : new(ValidationStatus.Unavailable);
            }

            try { return ValidateToken(token, currentSid); }
            finally { if (token != 0) _ = CloseHandle(token); }
        }
    }

    internal static bool NormalizeAccount(Span<char> user, Span<char> domain)
    {
        var length = user.IndexOf('\0');
        if (length <= 0 || domain.Length < 2 || !domain.Contains('\0')) return false;
        var name = user[..length];
        var separator = name.IndexOf('\\');
        if (separator >= 0)
        {
            if (separator == 0 || separator >= domain.Length || separator == length - 1 || domain[0] != '\0'
                || name[(separator + 1)..].Contains('\\')) return false;
            name[..separator].CopyTo(domain);
            domain[separator] = '\0';
            user[(separator + 1)..(length + 1)].CopyTo(user);
        }
        else if (domain[0] == '\0' && !name.Contains('@'))
        {
            // Bare local names use "."; a bare UPN needs NULL. Keep explicit MicrosoftAccount and AzureAD authorities.
            domain[0] = '.';
            domain[1] = '\0';
        }
        return true;
    }

    /// <summary>
    /// Reads the account and the password of an authentication buffer, decrypted. Gives <c>ERROR_SUCCESS</c>, <c>ERROR_ACCOUNT_RESTRICTION</c>
    /// for a blank password, or the error of Windows: <c>ERROR_NOT_CAPABLE</c> when the password is protected for LSA alone.
    /// </summary>
    internal static uint UnpackPassword(ReadOnlySpan<byte> packed, Span<char> user, Span<char> domain, Span<char> password)
    {
        // Flags zero succeeds with a password still encrypted, blank or not. Request decryption for both protected and plain input.
        var unpacked = Unpack(CredPackProtectedCredentials, packed, user, domain, password);
        return unpacked == ErrorSuccess && password[0] == '\0' ? ErrorAccountRestriction : unpacked;
    }

    /// <summary>Says whether the password of the buffer was typed on the secure desktop: protected for LSA alone, and not blank.</summary>
    internal static unsafe bool IsTrustedProtectedPassword(ReadOnlySpan<byte> packed, Span<char> user, Span<char> domain, Span<char> password)
    {
        if (Unpack(0, packed, user, domain, password) != ErrorSuccess || password[0] == '\0') return false;
        fixed (char* passwordPtr = password)
        {
            return CredIsProtectedW(passwordPtr, out var protection) != 0 && protection == CredTrustedProtection;
        }
    }

    private static unsafe uint Unpack(uint flags, ReadOnlySpan<byte> packed, Span<char> user, Span<char> domain, Span<char> password)
    {
        if (packed.IsEmpty || user.IsEmpty || domain.IsEmpty || password.IsEmpty) return ErrorInvalidData;
        var userLen = (uint)user.Length;
        var domainLen = (uint)domain.Length;
        var passwordLen = (uint)password.Length;
        fixed (byte* buffer = packed)
        fixed (char* userPtr = user)
        fixed (char* domainPtr = domain)
        fixed (char* passwordPtr = password)
        {
            if (CredUnPackAuthenticationBufferW(flags, buffer, (uint)packed.Length, userPtr, &userLen, domainPtr, &domainLen, passwordPtr, &passwordLen) == 0)
            {
                var error = (uint)Marshal.GetLastWin32Error();
                return error == ErrorSuccess ? ErrorInvalidData : error;
            }

            return userLen > user.Length || domainLen > domain.Length || passwordLen > password.Length
                || !user.Contains('\0') || !domain.Contains('\0') || !password.Contains('\0') ? ErrorInvalidData : ErrorSuccess;
        }
    }

    internal static unsafe bool TryReadCurrentUserSid(out byte[] sidBytes)
    {
        sidBytes = [];
        nint processToken = 0;
        if (OpenProcessToken(GetCurrentProcess(), TokenQuery, &processToken) == 0 || processToken == 0) return false;
        try
        {
            return TryReadTokenUserSid(processToken, out sidBytes);
        }
        finally
        {
            _ = CloseHandle(processToken);
        }
    }

    internal static unsafe bool SidsEqual(byte[] left, byte[] right)
    {
        // IsValidSid and EqualSid receive no size. Check the header and subauthority count before either call.
        if (left.Length is < 8 or > (int)SecurityMaxSidSize || left.Length != right.Length
            || left.Length != 8 + sizeof(uint) * left[1] || left[1] != right[1]) return false;
        fixed (byte* leftPtr = left)
        fixed (byte* rightPtr = right)
        {
            return IsValidSid((nint)leftPtr) != 0 && IsValidSid((nint)rightPtr) != 0 && EqualSid((nint)leftPtr, (nint)rightPtr) != 0;
        }
    }

    private static ValidationResult ValidateToken(nint token, byte[] expectedSid)
    {
        if (token == 0 || !TryReadTokenUserSid(token, out var actualSid)) return new(ValidationStatus.Unavailable);
        return SidsEqual(actualSid, expectedSid) ? new(ValidationStatus.Verified) : new(ValidationStatus.Retry, ErrorLogonFailure);
    }

    private static unsafe bool TryReadTokenUserSid(nint token, out byte[] sidBytes)
    {
        sidBytes = [];
        uint required = 0;
        _ = GetTokenInformation(token, TokenInformationClassUser, null, 0, &required);
        if (required < sizeof(TokenUser) + 8 || required > 65536) return false;

        var buffer = new byte[required];
        fixed (byte* ptr = buffer)
        {
            if (GetTokenInformation(token, TokenInformationClassUser, ptr, required, &required) == 0) return false;
            var tokenUser = (TokenUser*)ptr;
            var sidPtr = tokenUser->User.Sid;
            var offset = (byte*)sidPtr - ptr;
            if (offset < sizeof(TokenUser) || offset > buffer.Length - 8 || IsValidSid(sidPtr) == 0) return false;
            var sidLength = GetLengthSid(sidPtr);
            if (sidLength < 8 || sidLength > SecurityMaxSidSize || offset + sidLength > buffer.Length) return false;
            sidBytes = new byte[sidLength];
            new ReadOnlySpan<byte>((void*)sidPtr, (int)sidLength).CopyTo(sidBytes);
            return true;
        }
    }

    private static unsafe void ZeroAndFreeCoTaskMem(void* buffer, uint size)
    {
        if (buffer is null) return;
        ZeroMemory(buffer, size);
        CoTaskMemFree(buffer);
    }

    private static unsafe void ZeroMemory(void* buffer, uint size)
    {
        var remaining = (nuint)size;
        var current = (byte*)buffer;
        while (remaining > 0)
        {
            var chunk = remaining > (nuint)int.MaxValue ? int.MaxValue : (int)remaining;
            CryptographicOperations.ZeroMemory(new Span<byte>(current, chunk));
            current += chunk;
            remaining -= (nuint)chunk;
        }
    }

    private static bool IsRetryableNtStatus(int status) => status is
        StatusLogonFailure or StatusWrongPassword or StatusNoSuchUser or StatusInvalidAccountName
        or StatusAccountRestriction or StatusInvalidLogonHours or StatusInvalidWorkstation
        or StatusPasswordExpired or StatusAccountDisabled or StatusPasswordMustChange
        or StatusAccountLockedOut or StatusSmartcardWrongPin or StatusSmartcardCardBlocked
        or StatusSmartcardNoCard or StatusPkinitFailure;

    private static bool IsRetryableWin32Error(uint error) => error is
        ErrorLogonFailure or ErrorInvalidPassword or ErrorNoSuchUser or ErrorInvalidAccountName
        or ErrorAccountRestriction or ErrorInvalidLogonHours or ErrorInvalidWorkstation
        or ErrorPasswordExpired or ErrorAccountDisabled or ErrorPasswordMustChange
        or ErrorAccountLockedOut;

    internal static uint MapNtStatusToWin32Error(int status, int subStatus)
    {
        var effective = status == StatusAccountRestriction && subStatus != 0 ? subStatus : status;
        var winError = LsaNtStatusToWinError(effective);
        return winError is 0 or ErrorMrMidNotFound ? ErrorLogonFailure : winError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct CredUiInfoW
    {
        public uint Size;
        public nint ParentWindow;
        public char* MessageText;
        public char* CaptionText;
        public nint Banner;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct LsaString
    {
        public ushort Length;
        public ushort MaximumLength;
        public byte* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct TokenSource
    {
        public fixed byte SourceName[8];
        public Luid SourceIdentifier;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QuotaLimits
    {
        public nuint PagedPoolLimit;
        public nuint NonPagedPoolLimit;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public nuint PagefileLimit;
        public long TimeLimit;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public nint Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenUser
    {
        public SidAndAttributes User;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("credui.dll", ExactSpelling = true)]
    private static unsafe extern uint CredUIPromptForWindowsCredentialsW(
        CredUiInfoW* uiInfo,
        uint authError,
        uint* authPackage,
        void* inAuthBuffer,
        uint inAuthBufferSize,
        void** outAuthBuffer,
        uint* outAuthBufferSize,
        int* save,
        uint flags);

    [DllImport("credui.dll", ExactSpelling = true, SetLastError = true)]
    private static unsafe extern int CredUnPackAuthenticationBufferW(
        uint flags,
        void* authBuffer,
        uint authBufferSize,
        char* userName,
        uint* maxUserName,
        char* domainName,
        uint* maxDomainName,
        char* password,
        uint* maxPassword);

    [DllImport("secur32.dll", ExactSpelling = true)]
    private static unsafe extern int LsaConnectUntrusted(nint* lsaHandle);

    [DllImport("secur32.dll", ExactSpelling = true)]
    private static extern int LsaDeregisterLogonProcess(nint lsaHandle);

    [DllImport("secur32.dll", ExactSpelling = true)]
    private static unsafe extern int LsaFreeReturnBuffer(void* buffer);

    [DllImport("secur32.dll", ExactSpelling = true)]
    private static unsafe extern int LsaLogonUser(
        nint lsaHandle,
        LsaString* originName,
        int logonType,
        uint authenticationPackage,
        void* authenticationInformation,
        uint authenticationInformationLength,
        void* localGroups,
        TokenSource* sourceContext,
        void** profileBuffer,
        uint* profileBufferLength,
        Luid* logonId,
        nint* token,
        QuotaLimits* quotas,
        int* subStatus);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static unsafe extern int CredIsProtectedW(char* protectedCredentials, out int protectionType);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint LsaNtStatusToWinError(int status);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static unsafe extern int LogonUserW(
        char* userName,
        char* domain,
        char* password,
        uint logonType,
        uint logonProvider,
        nint* token);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static unsafe extern int AllocateLocallyUniqueId(Luid* luid);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static unsafe extern int OpenProcessToken(nint processHandle, uint desiredAccess, nint* tokenHandle);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static unsafe extern int GetTokenInformation(nint tokenHandle, int tokenInformationClass, void* tokenInformation, uint tokenInformationLength, uint* returnLength);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int IsValidSid(nint sid);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetLengthSid(nint sid);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int EqualSid(nint sid1, nint sid2);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int CloseHandle(nint handle);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static unsafe extern void CoTaskMemFree(void* ptr);
}

/// <summary>
/// macOS: <c>LAContext.evaluatePolicy</c> with <c>LAPolicyDeviceOwnerAuthentication</c>, which asks Touch ID, the Apple Watch
/// or the password of the account. It is a prompt, not a key.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacLocalAuthenticationVerifier : IUserPresenceVerifier
{
    private const string ObjectiveC = "/usr/lib/libobjc.A.dylib";
    private const long DeviceOwnerAuthentication = 2;

    public ValueTask<UserPresenceAvailability> GetAvailabilityAsync(CancellationToken cancellationToken) => ValueTask.FromResult(CheckAvailability());

    private static unsafe UserPresenceAvailability CheckAvailability()
    {
        try
        {
            var context = NewContext();
            try
            {
                nint error = 0;
                var can = ((delegate* unmanaged<nint, nint, long, nint*, byte>)MessageSend)(context, Selector("canEvaluatePolicy:error:"), DeviceOwnerAuthentication, &error) != 0;
                return can ? new UserPresenceAvailability(true, null) : new UserPresenceAvailability(false, "This Mac cannot verify you: set a password or Touch ID.");
            }
            finally
            {
                ((delegate* unmanaged<nint, nint, void>)MessageSend)(context, Selector("release"));
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            return new UserPresenceAvailability(false, "Touch ID cannot be asked.");
        }
    }

    public async ValueTask<UserPresenceResult> VerifyAsync(string message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = GCHandle.Alloc(completion);
        Pending? pending = null;
        try
        {
            pending = Start(message, GCHandle.ToIntPtr(handle));
            var context = pending.Context;
            using var registration = cancellationToken.Register(() => Invalidate(context));
            return await completion.Task.ConfigureAwait(false) ? UserPresenceResult.Verified : UserPresenceResult.Canceled;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            return UserPresenceResult.Unavailable;
        }
        finally
        {
            if (pending is not null) Finish(pending);
            handle.Free();
        }
    }

    // What a verification holds while it waits: the context and the block given to it, freed once it answered.
    private sealed record Pending(nint Context, nint Block, nint Descriptor);

    private static unsafe Pending Start(string message, nint completion)
    {
        var block = (Block*)NativeMemory.AllocZeroed((nuint)sizeof(Block));
        var descriptor = (BlockDescriptor*)NativeMemory.AllocZeroed((nuint)sizeof(BlockDescriptor));
        nint context;
        try
        {
            context = NewContext();
        }
        catch
        {
            NativeMemory.Free(block);
            NativeMemory.Free(descriptor);
            throw;
        }

        descriptor->Size = (nuint)sizeof(Block);
        block->Isa = GlobalBlockClass();
        block->Flags = 1 << 28; // BLOCK_IS_GLOBAL: a copy of it is itself, and it is freed here once it answered.
        block->Invoke = (nint)(delegate* unmanaged<Block*, byte, nint, void>)&Reply;
        block->Descriptor = descriptor;
        block->Completion = completion;
        var reason = NewString(message);
        ((delegate* unmanaged<nint, nint, long, nint, Block*, void>)MessageSend)(context, Selector("evaluatePolicy:localizedReason:reply:"), DeviceOwnerAuthentication, reason, block);
        return new Pending(context, (nint)block, (nint)descriptor);
    }

    private static unsafe void Invalidate(nint context) => ((delegate* unmanaged<nint, nint, void>)MessageSend)(context, Selector("invalidate"));

    private static unsafe void Finish(Pending pending)
    {
        ((delegate* unmanaged<nint, nint, void>)MessageSend)(pending.Context, Selector("release"));
        NativeMemory.Free((void*)pending.Block);
        NativeMemory.Free((void*)pending.Descriptor);
    }

    [UnmanagedCallersOnly]
    private static unsafe void Reply(Block* block, byte success, nint error)
    {
        if (GCHandle.FromIntPtr(block->Completion).Target is TaskCompletionSource<bool> completion) completion.TrySetResult(success != 0);
    }

    private static unsafe nint NewContext()
    {
        _ = Dlopen("/System/Library/Frameworks/LocalAuthentication.framework/LocalAuthentication", 1);
        var type = objc_getClass("LAContext");
        if (type == 0) throw new InvalidOperationException("LocalAuthentication is not available.");
        var allocated = ((delegate* unmanaged<nint, nint, nint>)MessageSend)(type, Selector("alloc"));
        return ((delegate* unmanaged<nint, nint, nint>)MessageSend)(allocated, Selector("init"));
    }

    private static unsafe nint NewString(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* pointer = bytes)
        {
            return ((delegate* unmanaged<nint, nint, byte*, nint>)MessageSend)(objc_getClass("NSString"), Selector("stringWithUTF8String:"), pointer);
        }
    }

    private static nint GlobalBlockClass()
    {
        var library = Dlopen("/usr/lib/libSystem.B.dylib", 1);
        var symbol = Dlsym(library, "_NSConcreteGlobalBlock");
        return symbol != 0 ? symbol : throw new InvalidOperationException("The blocks of Objective-C are not available.");
    }

    private static nint MessageSend => NativeLibrary.GetExport(NativeLibrary.Load(ObjectiveC), "objc_msgSend");

    private static nint Selector(string name) => sel_registerName(name);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct Block
    {
        public nint Isa;
        public int Flags;
        public int Reserved;
        public nint Invoke;
        public BlockDescriptor* Descriptor;
        public nint Completion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlockDescriptor
    {
        public nuint Reserved;
        public nuint Size;
    }

    [DllImport(ObjectiveC)]
    private static extern nint objc_getClass(string name);

    [DllImport(ObjectiveC)]
    private static extern nint sel_registerName(string name);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dlopen")]
    private static extern nint Dlopen(string path, int mode);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dlsym")]
    private static extern nint Dlsym(nint handle, string name);
}