using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using AsarNexus.Probe.Core.Platform;
using Microsoft.Win32.SafeHandles;

namespace AsarNexus.Probe.Core.Agent;

public sealed partial class ForgeAgentActor
{
    private static async Task RunBorderlessFollowerAsync(WindowsPackages.ForgeProcess forge, ulong shared, CancellationToken ct)
    {
        const ulong fullFlag = 0x50b3c9b;
        const uint screenMagic = 0x444d5341;
        const int borderless = 2;
        const int readyOffset = 24, failedOffset = 28;
        try
        {
            using var memory = forge.OpenMemoryHandle();
            using var process = Process.GetProcessById(forge.Pid);
            var image = (ulong)(process.MainModule?.BaseAddress ?? throw new IOException("Forge main module unavailable."));
            if (forge.HasExited || image == 0 || shared is < 65536 or >= 0x7fffffffffcfUL)
                return;
            WindowPlacement? saved = null;
            var state = new byte[48];
            var flags = new byte[1];
            try
            {
                while (!ct.IsCancellationRequested && !forge.HasExited)
                {
                    Read(memory, shared, state);
                    var mode = BinaryPrimitives.ReadInt32LittleEndian(state.AsSpan(8));
                    var epoch = BinaryPrimitives.ReadInt32LittleEndian(state.AsSpan(12));
                    var ready = BinaryPrimitives.ReadInt32LittleEndian(state.AsSpan(readyOffset));
                    var failed = BinaryPrimitives.ReadInt32LittleEndian(state.AsSpan(failedOffset));
                    if (BinaryPrimitives.ReadUInt32LittleEndian(state) != screenMagic ||
                        BinaryPrimitives.ReadUInt32LittleEndian(state.AsSpan(4)) != 1 || mode is < 0 or > 2 ||
                        BinaryPrimitives.ReadUInt64LittleEndian(state.AsSpan(32)) != image + fullFlag)
                        throw new IOException("Invalid Forge ASMD screen-mode state.");
                    if (mode == borderless && epoch != failed)
                    {
                        Read(memory, image + fullFlag, flags);
                        var (frame, core) = FindForgeWindow(forge.Pid);
                        if (saved is { } previous && (previous.Frame != frame || previous.Core != core))
                        {
                            Restore(forge.Pid, previous);
                            saved = null;
                        }
                        if (frame != 0 && flags[0] == 0 && !IsIconic(frame))
                        {
                            try
                            {
                                var dpi = SetThreadDpiAwarenessContext(-4);
                                try
                                {
                                    saved ??= new(frame, core, GetWindowLongPtrW(frame, -16), Rect(frame));
                                    SetStyle(frame, saved.Value.Style & ~0x00cf0000L);
                                    PositionBorderless(frame, core);
                                }
                                finally { if (dpi != 0) _ = SetThreadDpiAwarenessContext(dpi); }
                            }
                            catch (Win32Exception)
                            {
                                if (saved is { } reset) Restore(forge.Pid, reset);
                                saved = null;
                                AcknowledgeFrame(memory, shared + failedOffset, epoch);
                            }
                        }
                    }
                    else if (mode != borderless)
                    {
                        if (saved is { } ordinary)
                        {
                            Restore(forge.Pid, ordinary);
                            saved = null;
                        }
                        if (ready != epoch) AcknowledgeFrame(memory, shared + readyOffset, epoch);
                    }
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }
            finally { if (saved is { } original) Restore(forge.Pid, original); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or Win32Exception or ForgeOperationException or ArgumentException or InvalidOperationException)
        {
            if (!ct.IsCancellationRequested && !forge.HasExited) Console.Error.WriteLine($"Forge borderless follower: {error.Message}");
        }
    }

    private static (nint Frame, nint Core) FindForgeWindow(int pid)
    {
        nint frame = 0;
        while ((frame = FindWindowExW(0, frame, "ApplicationFrameWindow", null)) != 0)
        {
            var core = FindWindowExW(frame, 0, "Windows.UI.Core.CoreWindow", null);
            if (OwnsWindow(pid, frame, core)) return (frame, core);
        }
        return default;
    }

    private static bool OwnsWindow(int pid, nint frame, nint core) =>
        core != 0 && GetWindowThreadProcessId(core, out var owner) != 0 && owner == pid && GetAncestor(core, 2) == frame;

    private static void PositionBorderless(nint frame, nint core)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(MonitorFromWindow(frame, 2), ref info)) throw new Win32Exception();
        var outer = Rect(frame);
        var inner = Rect(core);
        var left = info.Monitor.Left - (inner.Left - outer.Left);
        var top = info.Monitor.Top - (inner.Top - outer.Top);
        var target = new WindowRect(left, top, left + info.Monitor.Width + outer.Width - inner.Width,
            top + info.Monitor.Height + outer.Height - inner.Height);
        if (target != outer) Move(frame, target);
    }

    private static void Restore(int pid, WindowPlacement original)
    {
        if (!OwnsWindow(pid, original.Frame, original.Core)) return;
        try
        {
            SetStyle(original.Frame, original.Style);
            Move(original.Frame, original.Position);
        }
        catch (Win32Exception) when (!OwnsWindow(pid, original.Frame, original.Core)) { }
    }

    private static void SetStyle(nint window, long style)
    {
        if (GetWindowLongPtrW(window, -16) == style) return;
        if (SetWindowLongPtrW(window, -16, (nint)style) == 0 && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception();
        Move(window, Rect(window));
    }

    private static void Move(nint window, WindowRect rect)
    {
        const uint noZOrderActivateAndFrameChanged = 0x04 | 0x10 | 0x20;
        if (!SetWindowPos(window, 0, rect.Left, rect.Top, rect.Width, rect.Height, noZOrderActivateAndFrameChanged))
            throw new Win32Exception();
    }

    private static WindowRect Rect(nint window) => GetWindowRect(window, out var result) ? result : throw new Win32Exception();

    private static unsafe void Read(SafeProcessHandle process, ulong address, byte[] bytes)
    {
        fixed (byte* buffer = bytes)
            if (!ReadProcessMemory(process, (nint)address, buffer, (nuint)bytes.Length, out var read) || read != (nuint)bytes.Length)
                throw new Win32Exception();
    }

    private static unsafe void AcknowledgeFrame(SafeProcessHandle process, ulong address, int epoch)
    {
        if (!WriteProcessMemory(process, (nint)address, (byte*)&epoch, sizeof(int), out var written) || written != sizeof(int))
            throw new Win32Exception();
    }

    private readonly record struct WindowPlacement(nint Frame, nint Core, long Style, WindowRect Position);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct WindowRect(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        internal int Size;
        internal WindowRect Monitor, Work;
        internal uint Flags;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool ReadProcessMemory(SafeProcessHandle process, nint address, byte* data, nuint count, out nuint read);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool WriteProcessMemory(SafeProcessHandle process, nint address, byte* data, nuint count, out nuint written);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowExW(nint parent, nint after, string? name, string? title);
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out int pid);
    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint window, uint flags);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint window);
    [LibraryImport("user32.dll")]
    private static partial long GetWindowLongPtrW(nint window, int index);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SetWindowLongPtrW(nint window, int index, nint value);
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint window, out WindowRect rect);
    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromWindow(nint window, uint flags);
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint window, ref MonitorInfo info);
    [LibraryImport("user32.dll")]
    private static partial nint SetThreadDpiAwarenessContext(nint context);
}
