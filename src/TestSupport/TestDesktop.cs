// Copyright (c) Alexandre Mutel. All rights reserved.
// This file is licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace CodeAlta.Testing;

/// <summary>
/// The desktop the tests run on. Where app packages may not create windows on it, as on one a script creates to hide the
/// windows of a run, Windows ends a program of an AppContainer that loads user32 (PowerShell, git) as it starts
/// (0xC0000142).
/// </summary>
internal static class TestDesktop
{
    /// <summary>Marks the test inconclusive when programs such as PowerShell or git cannot start in an AppContainer here.</summary>
    public static void RequireContainerAccess()
    {
        if (OperatingSystem.IsWindows() && !AppPackagesMayCreateWindows())
        {
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.Inconclusive("App packages may not create windows on the desktop of this process, so programs such as PowerShell or git cannot start in an AppContainer on it.");
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool AppPackagesMayCreateWindows()
    {
        const int DaclInformation = 4;
        const int CreateWindowRight = 2; // DESKTOP_CREATEWINDOW
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var information = DaclInformation;
        GetUserObjectSecurity(desktop, ref information, null, 0, out var length);
        var descriptor = new byte[length];
        if (!GetUserObjectSecurity(desktop, ref information, descriptor, length, out _)) throw new Win32Exception();

        // No list of access at all lets everything in.
        var access = new RawSecurityDescriptor(descriptor, 0).DiscretionaryAcl;
        return access is null || access.Cast<GenericAce>().Any(entry =>
            entry is CommonAce { AceQualifier: AceQualifier.AccessAllowed } allowed
                && (allowed.AccessMask & CreateWindowRight) != 0 && IsAppPackage(allowed.SecurityIdentifier));
    }

    // S-1-15-2-1 is all app packages, S-1-15-2-2 the restricted ones, and the longer ones name one package.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsAppPackage(SecurityIdentifier identifier) => identifier.Value.StartsWith("S-1-15-2-", StringComparison.Ordinal);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint thread);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectSecurity(IntPtr handle, ref int information, byte[]? descriptor, int length, out int needed);
}
