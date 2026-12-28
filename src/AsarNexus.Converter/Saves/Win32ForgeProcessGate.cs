using System.ComponentModel;
using System.Runtime.InteropServices;
using AsarNexus.Converter.Storage;

namespace AsarNexus.Converter.Saves;

public sealed partial class Win32ForgeProcessGate : IGameProcessGate
{
    public const string DefaultProcessName = "Halo5Forge.exe";

    private const uint Th32csSnapProcess = 0x00000002;
    private const int ErrorNoMoreFiles = 18;
    private const int MaxPath = 260;
    private static readonly nint InvalidHandleValue = (nint)(-1);

    public Win32ForgeProcessGate()
        : this(DefaultProcessName)
    {
    }

    public Win32ForgeProcessGate(string processName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processName);
        ProcessName = processName;
    }

    public string ProcessName { get; }

    public unsafe bool IsForgeRunning()
    {
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == InvalidHandleValue || snapshot == nint.Zero)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateToolhelp32Snapshot failed.");
        }

        try
        {
            ProcessEntry32W entry = default;
            entry.dwSize = (uint)sizeof(ProcessEntry32W);
            if (!Process32FirstW(snapshot, &entry))
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == ErrorNoMoreFiles)
                {
                    return false;
                }

                throw new Win32Exception(error, "Process32FirstW failed.");
            }

            do
            {
                var exeSpan = new ReadOnlySpan<char>(entry.szExeFile, MaxPath);
                var nul = exeSpan.IndexOf('\0');
                if (nul >= 0)
                {
                    exeSpan = exeSpan[..nul];
                }

                if (exeSpan.Equals(ProcessName.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            while (Process32NextW(snapshot, &entry));

            var nextError = Marshal.GetLastPInvokeError();
            if (nextError != ErrorNoMoreFiles)
            {
                throw new CoreFailure(
                    "SAVE_PROCESS_CHECK_FAILED",
                    $"Process32NextW failed with Win32 error {nextError}.",
                    new Win32Exception(nextError, "Process32NextW failed."));
            }

            return false;
        }
        finally
        {
            _ = CloseHandle(snapshot);
        }
    }

    public void EnsureForgeClosed()
    {
        if (IsForgeRunning())
        {
            throw new GameProcessRunningException(
                ProcessName,
                "Halo 5: Forge is running; save backup and restore require it to be closed.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ProcessEntry32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        public fixed char szExeFile[MaxPath];
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool Process32FirstW(nint hSnapshot, ProcessEntry32W* lppe);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool Process32NextW(nint hSnapshot, ProcessEntry32W* lppe);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
