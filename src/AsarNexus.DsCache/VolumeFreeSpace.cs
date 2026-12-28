using System.Runtime.InteropServices;

namespace AsarNexus.DsCache;

public static partial class VolumeFreeSpace
{
    public static long QueryAvailableFreeBytes(string? targetRoot) =>
        TryQueryAvailableFreeBytes(targetRoot, out var available) ? available : 0;

    public static bool TryQueryAvailableFreeBytes(string? targetRoot, out long availableBytes)
    {
        availableBytes = 0;
        if (string.IsNullOrWhiteSpace(targetRoot) || PortableManifestPaths.IsNetworkOrUncPrefix(targetRoot))
            return false;

        string? normalized;
        try
        {
            normalized = PortableManifestPaths.NormalizeLocalPath(targetRoot);
        }
        catch (ArgumentException)
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(normalized))
            return false;

        var cursor = normalized;
        while (!string.IsNullOrEmpty(cursor) && !Directory.Exists(cursor))
            cursor = Path.GetDirectoryName(cursor);

        var probe = !string.IsNullOrWhiteSpace(cursor)
            ? cursor
            : Path.GetPathRoot(normalized);

        if (string.IsNullOrWhiteSpace(probe))
            return false;

        if (!probe.EndsWith('\\'))
            probe += '\\';

        if (!GetDiskFreeSpaceExW(StreamingVolumeAndLeaseHelpers.Win32Path(probe), out var freeBytesToCaller, out _, out _))
            return false;

        availableBytes = (long)Math.Min(freeBytesToCaller, (ulong)long.MaxValue);
        return true;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);
}
