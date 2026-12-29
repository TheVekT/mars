using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Mars.Daemon.Services;

internal static partial class UpdatePeer
{
    internal static bool CanApply(NamedPipeServerStream pipe)
    {
        if (OperatingSystem.IsWindows()) return CanApplyWindows(pipe);
        if (!OperatingSystem.IsLinux()) return false;
        uint length = (uint)Marshal.SizeOf<PeerCredentials>();
        const int solSocket = 1, soPeerCred = 17;
        return GetSocketOption(pipe.SafePipeHandle, solSocket, soPeerCred, out var credentials, ref length) == 0
            && length == Marshal.SizeOf<PeerCredentials>() && credentials.UserId == 0;
    }

    [SupportedOSPlatform("windows")]
    private static bool CanApplyWindows(NamedPipeServerStream pipe)
    {
        try
        {
            bool privileged = false;
            pipe.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent(ifImpersonating: true);
                privileged = identity != null && (identity.IsSystem ||
                    new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator));
            });
            return privileged;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PeerCredentials
    {
        public int ProcessId;
        public uint UserId;
        public uint GroupId;
    }

    [DllImport("libc", EntryPoint = "getsockopt")]
    private static extern int GetSocketOption(SafePipeHandle socket, int level, int option,
        out PeerCredentials credentials, ref uint length);
}
