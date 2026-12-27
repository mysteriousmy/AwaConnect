using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AwaConnect.Build;

// Linux build / release host only. Check the descriptor we actually read.
// No following final symlinks, blocking on a pipe, or trusting linked secrets.
internal static partial class LocalFiles
{
    private const int NoFollow = 0x20000, CloseExec = 0x80000, NonBlock = 0x800, DirectoryFlag = 0x10000;
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Stat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(40)] public ulong Size;
    }
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial SafeFileHandle open(string path, int flags);
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int statx(int fd, string name, int flags, uint mask, out Stat result);
    [LibraryImport("libc", SetLastError = true)] private static partial int flock(SafeFileHandle fd, int op);
    [LibraryImport("libc", SetLastError = true)] private static partial int fsync(SafeFileHandle fd);
    [LibraryImport("libc")] internal static partial uint geteuid();
    [LibraryImport("libc")] internal static partial uint umask(uint mode);

    private static Stat Info(int fd, string path, int flags)
    {
        const uint mask = 0x20f; // TYPE, MODE, NLINK, UID, SIZE
        Require(statx(fd, path, flags, mask, out var status) == 0 && (status.Mask & mask) == mask, "Cannot stat " + path);
        return status;
    }
    public static void RegularFile(string path, bool single = false)
    {
        var s = Info(-100, path, 0x100); // AT_FDCWD, AT_SYMLINK_NOFOLLOW
        Require((s.Mode & 0xf000) == 0x8000 && (!single || s.Links == 1), "Expected regular file " + path);
    }

    private static SafeFileHandle Open(string path, bool directory, bool owner, long limit)
    {
        Require(OperatingSystem.IsLinux() && !path.Contains('\0'), "Expected a Linux path");
        var handle = open(path, NoFollow | CloseExec | NonBlock | (directory ? DirectoryFlag : 0));
        try
        {
            Require(!handle.IsInvalid, "Cannot open a regular local " + (directory ? "directory" : "file") + " without links");
            var info = Info(handle.DangerousGetHandle().ToInt32(), "", 0x1000); // AT_EMPTY_PATH
            GC.KeepAlive(handle);
            if (!directory) Require((info.Mode & 0xf000) == 0x8000 && info.Links == 1 && info.Size > 0 && info.Size <= (ulong)limit,
                "Expected a bounded regular file without links");
            if (owner) Require(info.Uid == geteuid() && (info.Mode & 0x3f) == 0, "Use an owner-only private path");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }
    public static FileStream Read(string path, long limit, bool owner = false) =>
        new(Open(path, false, owner, limit), FileAccess.Read);
    public static SafeFileHandle Lock(string dir)
    {
        var handle = Open(dir, true, true, 0);
        if (flock(handle, 2) == 0) return handle;
        handle.Dispose();
        throw new IOException("Cannot lock the private trust directory");
    }
    public static void Sync(string dir)
    {
        using var handle = Open(dir, true, false, 0);
        Require(fsync(handle) == 0, "Cannot sync directory");
    }
    public static string Real(string path, bool mustExist = true) =>
        Run("realpath", [mustExist ? "-e" : "-m", "--", path]).TrimEnd('\n');
    public static bool Inside(string path, string parent) => path == parent ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + "/", StringComparison.Ordinal);
}
