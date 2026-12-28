using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.Probe.Core.Transport;

[SupportedOSPlatform("windows")]
internal static partial class DsExternalWin32Integrity
{
    private const uint LabelSecurityInformation = 0x10;

    internal static unsafe bool IsLow(SafeProcessHandle process)
    {
        const uint tokenQuery = 0x0008;
        const int tokenIntegrityLevel = 25;
        if (!OpenProcessToken(process, tokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        using (token)
        {
            // TOKEN_MANDATORY_LABEL followed by a SID of at most SECURITY_MAX_SID_SIZE bytes.
            var label = stackalloc byte[16 + 68];
            if (!GetTokenInformation(token, tokenIntegrityLevel, label, 16 + 68, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return new SecurityIdentifier(*(nint*)label).Value == "S-1-16-4096";
        }
    }

    internal static void PrepareWritablePaths(string runDirectory, string[] directories, string logPath)
    {
        foreach (var directory in directories)
        {
            var path = Path.Combine(runDirectory, directory);
            SetLowLabel("S:(ML;OICI;NW;;;LW)", acl =>
                SetNamedSecurityInfoW(path, 1, LabelSecurityInformation, 0, 0, 0, acl));
        }

        // Leave the launch configuration, probe DLL, and parent directory at their original integrity.
        using (new FileStream(logPath, FileMode.CreateNew, FileAccess.Write)) { }
        SetLowLabel("S:(ML;;NW;;;LW)", acl =>
            SetNamedSecurityInfoW(logPath, 1, LabelSecurityInformation, 0, 0, 0, acl));
    }

    internal static NamedPipeServerStream CreatePipe(string name, int maxInstances, PipeDirection direction)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("The current Windows user has no SID.");
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        var pipe = NamedPipeServerStreamAcl.Create(name, direction, maxInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security, HandleInheritability.None, PipeAccessRights.TakeOwnership);
        try
        {
            SetLowLabel("S:(ML;;NW;;;LW)", acl =>
                SetSecurityInfo(pipe.SafePipeHandle, 6, LabelSecurityInformation, 0, 0, 0, acl));
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private static void SetLowLabel(string sddl, Func<nint, uint> setLabel)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var descriptor, 0))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            if (!GetSecurityDescriptorSacl(descriptor, out _, out var acl, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            var error = setLabel(acl);
            if (error != 0)
                throw new Win32Exception((int)error, "Could not set the Low integrity label on the LocalDS run resource.");
        }
        finally
        {
            _ = LocalFree(descriptor);
        }
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        byte* buffer, uint size, out uint requiredSize);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision,
        out nint descriptor, nint size);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSecurityDescriptorSacl(nint descriptor, out int present, out nint acl, out int defaulted);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint SetNamedSecurityInfoW(string path, uint type, uint information,
        nint owner, nint group, nint dacl, nint sacl);

    [LibraryImport("advapi32.dll")]
    private static partial uint SetSecurityInfo(SafePipeHandle pipe, uint type, uint information,
        nint owner, nint group, nint dacl, nint sacl);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}
