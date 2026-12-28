using System.Buffers.Binary;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AsarNexus.Probe.Core.Platform;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.Probe.Core.Host;

internal sealed partial class DsProcessHost
{
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessTerminate = 0x0001;
    private const uint Synchronize = 0x00100000;

    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;
    private const uint AboveNormalPriorityClass = 0x00008000;
    private const int JobObjectExtendedLimitInfoClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int ProcessPowerThrottlingInfoClass = 4;
    private const uint ProcessPowerThrottlingVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;
    private const uint WaitObject0 = 0x00000000;
    private const uint WmClose = 0x0010;
    private const uint ListModulesAll = 0x03;

    /// <summary>
    /// Read-only external memory inspection of LocalDS <c>moduleBase + 0x6A84A20</c> (20,308 bytes):
    /// verifies process <c>(Pid, CreationFileTime)</c>, in-memory 4096B PE header
    /// (<c>0x5A965B9D / 0x7DB4000</c>), and double-read consistency across up to 3 attempts.
    /// </summary>
    internal static unsafe string? TryQueryProcessImagePath(int pid, ulong expectedCreationFileTime)
    {
        if (pid <= 0 || expectedCreationFileTime == 0)
        {
            return null;
        }

        using var handle = OpenProcess(ProcessQueryLimitedInformation, inherit: false, pid);
        if (handle.IsInvalid)
        {
            return null;
        }

        if (!GetProcessTimes(handle, out var actualCreation, out _, out _, out _) ||
            unchecked((ulong)actualCreation) != expectedCreationFileTime)
        {
            return null;
        }

        Span<char> buffer = stackalloc char[1024];
        fixed (char* ptr = buffer)
        {
            var size = (uint)buffer.Length;
            if (QueryFullProcessImageNameW(handle, 0, ptr, ref size) && size > 0 && size <= buffer.Length)
            {
                return new string(buffer[..(int)size]);
            }
        }

        return null;
    }

    internal static unsafe DsNativeMembershipSnapshot ReadNativeMembership(int pid, ulong expectedCreationFileTime)
    {
        using var handle = OpenProcess(ProcessQueryInformation | ProcessVmRead, inherit: false, pid);
        if (handle.IsInvalid)
        {
            throw new ForgeOperationException(
                "DS_MEMBERSHIP_OPEN_FAILED",
                $"OpenProcess({pid}) failed for membership read (win32={Marshal.GetLastPInvokeError()}).");
        }

        if (!GetProcessTimes(handle, out var actualCreation, out _, out _, out _) ||
            unchecked((ulong)actualCreation) != expectedCreationFileTime)
        {
            throw new ForgeOperationException("DS_MEMBERSHIP_IDENTITY_CHANGED", "Target LocalDS process identity changed.");
        }

        var moduleBase = FindMainModuleBase(handle);
        var peHeader = new byte[4096];
        ReadMemoryExact(handle, moduleBase, peHeader);
        if (!MatchesExpectedLocalDsPeHeader(peHeader))
        {
            throw new ForgeOperationException(
                "DS_MEMBERSHIP_PE_MISMATCH",
                $"In-memory PE header at 0x{moduleBase:x} does not match pinned halo5server.exe (0x5A965B9D / 0x7DB4000).");
        }

        var membershipAddress = moduleBase + NativeMembershipRva;
        var first = new byte[NativeMembershipBytes];
        var second = new byte[NativeMembershipBytes];
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            ReadMemoryExact(handle, membershipAddress, first);
            ReadMemoryExact(handle, membershipAddress, second);
            if (first.AsSpan().SequenceEqual(second))
            {
                return DecodeNativeMembership(pid, expectedCreationFileTime, moduleBase, second);
            }

            if (attempt < 3)
            {
                Thread.Sleep(50);
            }
        }

        throw new ForgeOperationException(
            "DS_MEMBERSHIP_UNSTABLE",
            "3 double-read attempts on 0x6A84A20 produced differing snapshots.");
    }

    internal static bool MatchesExpectedLocalDsPeHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4096 || BinaryPrimitives.ReadUInt16LittleEndian(header[..2]) != 0x5A4Du)
        {
            return false;
        }

        var lfanew = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(0x3C, 4));
        if (lfanew < 0x40 || lfanew > header.Length - 264)
        {
            return false;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(lfanew, 4)) != 0x00004550u ||
            BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(lfanew + 4, 2)) != 0x8664u)
        {
            return false;
        }

        var timeDateStamp = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(lfanew + 8, 4));
        var optMagic = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(lfanew + 24, 2));
        var sizeOfImage = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(lfanew + 24 + 56, 4));
        return timeDateStamp == ExpectedLocalDsTimeDateStamp &&
               optMagic == 0x020Bu &&
               sizeOfImage == ExpectedLocalDsSizeOfImage;
    }

    internal static DsNativeMembershipSnapshot DecodeNativeMembership(
        int pid,
        ulong creationFileTime,
        ulong moduleBase,
        ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length != NativeMembershipBytes)
        {
            throw new ForgeOperationException("DS_MEMBERSHIP_SIZE_INVALID", $"Expected {NativeMembershipBytes} bytes, got {buffer.Length}.");
        }

        const int revisionOffset = 8;
        const int peerMaskOffset = 68;
        const int peerStateOffset = 80;
        const int peerStride = 224;
        const int playerCountOffset = 7240;
        const int playerMaskOffset = 7244;
        const int playersOffset = 7248;
        const int playerStride = 408;
        const int nextSequenceOffset = 20304;
        const int slots = 32;
        const uint maxSequence = 0x100000u;

        var playerCount = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(playerCountOffset, 4));
        var playerMask = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(playerMaskOffset, 4));
        var peerMask = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(peerMaskOffset, 4));
        if (playerCount > slots || BitOperations.PopCount(playerMask) != playerCount)
        {
            throw new ForgeOperationException(
                "DS_MEMBERSHIP_MASK_MISMATCH",
                $"playerCount={playerCount} playerMask=0x{playerMask:x8}");
        }

        var peers = new List<DsNativeMembershipPeer>();
        for (var i = 0; i < slots; i++)
        {
            if (((peerMask >> i) & 1u) != 0)
            {
                peers.Add(new DsNativeMembershipPeer(
                    i,
                    BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(peerStateOffset + i * peerStride, 4))));
            }
        }

        var players = new List<DsNativeMembershipPlayer>();
        var seenIdentifiers = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < slots; i++)
        {
            if (((playerMask >> i) & 1u) == 0)
            {
                continue;
            }

            var record = playersOffset + i * playerStride;
            var peerIndex = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(record + 12, 4));
            var inputIndex = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(record + 16, 4));
            if (peerIndex is < -1 or >= slots || inputIndex < -1 || (peerIndex == -1) != (inputIndex == -1))
            {
                throw new ForgeOperationException("DS_MEMBERSHIP_PLAYER_INDEX_INVALID", $"player {i} peer={peerIndex} input={inputIndex}");
            }

            if (peerIndex != -1 && ((peerMask >> peerIndex) & 1u) == 0)
            {
                throw new ForgeOperationException("DS_MEMBERSHIP_ABSENT_PEER", $"player {i} references absent peer {peerIndex}");
            }

            var idHex = Convert.ToHexStringLower(buffer.Slice(record + 4, 8));
            if (!seenIdentifiers.Add(idHex))
            {
                throw new ForgeOperationException("DS_MEMBERSHIP_DUPLICATE_ID", $"duplicate player identifier {idHex}");
            }

            var sequence = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(record + 20, 4));
            if (sequence >= maxSequence)
            {
                throw new ForgeOperationException("DS_MEMBERSHIP_SEQUENCE_INVALID", $"player {i} sequence={sequence}");
            }

            var xuid = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(record + 56, 8));
            players.Add(new DsNativeMembershipPlayer(i, idHex, peerIndex, inputIndex, sequence, xuid));
        }

        var nextSequence = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(nextSequenceOffset, 4));
        if (nextSequence >= maxSequence)
        {
            throw new ForgeOperationException("DS_MEMBERSHIP_NEXT_SEQ_INVALID", $"nextSequence={nextSequence}");
        }

        return new DsNativeMembershipSnapshot(
            pid,
            creationFileTime,
            moduleBase,
            BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(revisionOffset, 4)),
            peers,
            players,
            nextSequence);
    }

    private static unsafe bool VerifyProcessPackageFullName(SafeProcessHandle handle, string expectedPackageFullName)
    {
        if (handle.IsInvalid || handle.IsClosed || string.IsNullOrWhiteSpace(expectedPackageFullName))
        {
            return false;
        }

        uint chars = 256;
        char* buffer = stackalloc char[(int)chars];
        var status = GetPackageFullName(handle, ref chars, buffer);
        return status == 0 &&
               chars is > 1 and <= 256 &&
               new ReadOnlySpan<char>(buffer, (int)chars - 1).Equals(expectedPackageFullName, StringComparison.OrdinalIgnoreCase);
    }

    private static unsafe SafeJobHandle AttachKillOnCloseJob(SafeProcessHandle process)
    {
        var raw = CreateJobObjectW(0, null);
        if (raw == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateJobObjectW failed.");
        }

        var job = new SafeJobHandle(raw);
        try
        {
            var info = new JobObjectExtendedLimitInformation
            {
                Basic = new JobObjectBasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose },
            };
            if (!SetInformationJobObject(job.DangerousGetHandle(), JobObjectExtendedLimitInfoClass, &info, (uint)sizeof(JobObjectExtendedLimitInformation)) ||
                !AssignProcessToJobObject(job.DangerousGetHandle(), process))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Failed to bind LocalDS process to kill-on-close JobObject.");
            }

            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    private static unsafe void DisableEcoQos(SafeProcessHandle process)
    {
        _ = SetPriorityClass(process, AboveNormalPriorityClass);
        var throttling = new ProcessPowerThrottlingState
        {
            Version = ProcessPowerThrottlingVersion,
            ControlMask = ProcessPowerThrottlingExecutionSpeed,
            StateMask = 0,
        };
        _ = SetProcessInformation(process, ProcessPowerThrottlingInfoClass, &throttling, sizeof(ProcessPowerThrottlingState));
    }

    private static unsafe ulong FindMainModuleBase(SafeProcessHandle handle)
    {
        nint* modules = stackalloc nint[256];
        if (!K32EnumProcessModulesEx(handle, modules, (uint)(256 * sizeof(nint)), out var needed, ListModulesAll) ||
            needed < (uint)sizeof(nint))
        {
            throw new ForgeOperationException(
                "DS_MEMBERSHIP_MODULE_FAILED",
                $"K32EnumProcessModulesEx failed (win32={Marshal.GetLastPInvokeError()}).");
        }

        var count = (int)Math.Min(needed / (uint)sizeof(nint), 256u);
        char* nameBuf = stackalloc char[260];
        for (var i = 0; i < count; i++)
        {
            var len = K32GetModuleBaseNameW(handle, modules[i], nameBuf, 260);
            if (len > 0 && new ReadOnlySpan<char>(nameBuf, (int)len).Equals("halo5server.exe", StringComparison.OrdinalIgnoreCase))
            {
                return unchecked((ulong)modules[i]);
            }
        }

        throw new ForgeOperationException("DS_MEMBERSHIP_MODULE_MISSING", "halo5server.exe main module not found.");
    }

    private static unsafe void ReadMemoryExact(SafeProcessHandle handle, ulong address, byte[] destination)
    {
        fixed (byte* ptr = destination)
        {
            if (!ReadProcessMemory(handle, unchecked((nint)address), ptr, (nuint)destination.Length, out var read) ||
                read != (nuint)destination.Length)
            {
                throw new ForgeOperationException(
                    "DS_MEMBERSHIP_READ_FAILED",
                    $"ReadProcessMemory(0x{address:x}, {destination.Length}B) failed (read={read}, win32={Marshal.GetLastPInvokeError()}).");
            }
        }
    }

    private struct EnumCloseContext
    {
        public int TargetPid;
        public int PostedCount;
    }

    private static unsafe int PostCloseToOwnedWindow(int pid)
    {
        var ctx = new EnumCloseContext { TargetPid = pid, PostedCount = 0 };
        _ = EnumWindows(&EnumWindowsCloseCallback, (nint)(&ctx));
        return ctx.PostedCount;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int EnumWindowsCloseCallback(nint hwnd, nint lParam)
    {
        var ctx = (EnumCloseContext*)lParam;
        _ = GetWindowThreadProcessId(hwnd, out var windowPid);
        if (windowPid != ctx->TargetPid)
        {
            return 1;
        }

        char* title = stackalloc char[128];
        var len = GetWindowTextW(hwnd, title, 128);
        if (len > 0 && new ReadOnlySpan<char>(title, len).SequenceEqual("Halo 5: Guardians Local Server"))
        {
            if (PostMessageW(hwnd, WmClose, 0, 0))
            {
                ctx->PostedCount++;
            }
        }

        return 1;
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        internal ProcessWaitHandle(nint handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: false);
    }

    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal SafeJobHandle(nint rawHandle) : base(ownsHandle: true) => SetHandle(rawHandle);
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoW
    {
        public int cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessW(
        string? lpApplicationName, char* lpCommandLine, nint lpProcessAttributes, nint lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles, uint dwCreationFlags, nint lpEnvironment,
        string? lpCurrentDirectory, ref StartupInfoW lpStartupInfo, out ProcessInformation lpProcessInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [LibraryImport("kernel32.dll")]
    private static unsafe partial int GetPackageFullName(SafeProcessHandle process, ref uint chars, char* buffer);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, char* exeName, ref uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint ResumeThread(nint hThread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObjectW(nint attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetInformationJobObject(nint job, int infoClass, void* info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, SafeProcessHandle process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetPriorityClass(SafeProcessHandle process, uint priorityClass);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetProcessInformation(SafeProcessHandle process, int infoClass, void* info, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool K32EnumProcessModulesEx(SafeProcessHandle process, nint* modules, uint cb, out uint needed, uint filterFlag);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint K32GetModuleBaseNameW(SafeProcessHandle process, nint module, char* baseName, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool ReadProcessMemory(SafeProcessHandle process, nint address, byte* buffer, nuint size, out nuint read);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumWindows(delegate* unmanaged[Stdcall]<nint, nint, int> callback, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out int pid);

    [LibraryImport("user32.dll")]
    private static unsafe partial int GetWindowTextW(nint hwnd, char* text, int maxCount);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hwnd, uint msg, nint wParam, nint lParam);
}
