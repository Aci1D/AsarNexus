using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AsarNexus.Launcher.VirtualLan;

/// <summary>
/// Win32 Job Object configured with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> so that child
/// EasyTier processes are guaranteed to terminate if the Launcher crashes or is forcibly killed.
/// </summary>
internal sealed partial class WindowsChildProcessJob : IDisposable
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    private nint handle;

    private WindowsChildProcessJob(nint handle) => this.handle = handle;

    public static WindowsChildProcessJob? TryCreate()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var job = CreateJobObjectW(nint.Zero, null);
        if (job == nint.Zero)
            return null;

        try
        {
            var info = new JobObjectExtendedLimitInformationNative
            {
                BasicLimitInformation = new JobObjectBasicLimitInformationNative
                {
                    LimitFlags = JobObjectLimitKillOnJobClose,
                },
            };

            unsafe
            {
                if (!SetInformationJobObject(
                        job,
                        JobObjectExtendedLimitInformation,
                        &info,
                        (uint)sizeof(JobObjectExtendedLimitInformationNative)))
                {
                    CloseHandle(job);
                    return null;
                }
            }

            return new WindowsChildProcessJob(job);
        }
        catch
        {
            CloseHandle(job);
            return null;
        }
    }

    public bool TryAssign(Process process)
    {
        var current = handle;
        if (current == nint.Zero || !OperatingSystem.IsWindows())
            return false;

        try
        {
            return AssignProcessToJobObject(current, process.Handle);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        var current = Interlocked.Exchange(ref handle, nint.Zero);
        if (current != nint.Zero)
            _ = CloseHandle(current);
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetInformationJobObject(
        nint hJob,
        int jobObjectInformationClass,
        void* lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformationNative
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCountersNative
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformationNative
    {
        public JobObjectBasicLimitInformationNative BasicLimitInformation;
        public IoCountersNative IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
