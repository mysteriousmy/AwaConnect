using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace AwaConnect.Server;

// The service account must own its
// private directory and its contents. Do not "repair" permissions on
// someone else's files, even when the operator runs a command as root.
internal static partial class PrivateFiles
{
    internal const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode DirectoryMode = Owner | UnixFileMode.UserExecute;

    internal static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            acl.SetOwner(identity.User!);
            acl.AddAccessRule(new(identity.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            // A new directory is private from creation. Existing ACLs are never modified.
            new DirectoryInfo(path).Create(acl);
        }
        else Directory.CreateDirectory(path, DirectoryMode);
        CheckDirectory(path);
    }

    internal static void CheckDirectory(string path) =>
        Check(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), directory: true, writable: true, optional: false);

    internal static void CheckFile(string path, bool writable = false, bool optional = false) =>
        Check(path, directory: false, writable, optional);

    private static void Check(string path, bool directory, bool writable, bool optional)
    {
        if (OperatingSystem.IsWindows())
        {
            CheckWindows(path, directory, writable, optional);
            return;
        }
        if (OperatingSystem.IsLinux())
        {
            const int AtFdcwd = -100, NoFollow = 0x100;
            const uint Required = 0xf; // STATX_TYPE | STATX_MODE | STATX_NLINK | STATX_UID
            if (Statx(AtFdcwd, path, NoFollow, Required, out var stat) != 0)
            {
                if (optional && Marshal.GetLastPInvokeError() == 2) return; // ENOENT
                throw new InvalidOperationException("无法检查实例文件或目录，请检查数据完整性及读取权限");
            }
            var kind = stat.Mode & 0xf000;
            var mode = (UnixFileMode)(stat.Mode & 0xfff);
            if ((stat.Mask & Required) != Required || stat.Uid != EffectiveUserId() ||
                (directory ? kind != 0x4000 || mode != DirectoryMode :
                    kind != 0x8000 || stat.Links != 1 || !PrivateMode(mode, writable)))
                throw new InvalidOperationException("请使用数据所有者运行，目录须为 0700，普通文件须为 0600，禁止链接");
            return;
        }

        FileSystemInfo info = directory ? new DirectoryInfo(path) : new FileInfo(path);
        if (info.LinkTarget != null || !info.Exists && !optional)
            throw new InvalidOperationException("实例文件或目录缺失或为链接");
        if (info.Exists)
        {
            var mode = File.GetUnixFileMode(path);
            if (directory ? mode != DirectoryMode : !PrivateMode(mode, writable))
                throw new InvalidOperationException("实例目录须为 0700，普通文件须为 0600");
        }
    }

    private static bool PrivateMode(UnixFileMode mode, bool writable) =>
        mode == Owner || !writable && mode == UnixFileMode.UserRead;

    // BY_HANDLE_FILE_INFORMATION contains 13 DWORDs on both Windows architectures.
    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsFile
    {
        [FieldOffset(0)] public uint Attributes;
        [FieldOffset(40)] public uint Links;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle OpenMetadata(string path, uint access, FileShare share,
        nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    private static partial int FileInformation(SafeFileHandle file, out WindowsFile status);

    [SupportedOSPlatform("windows")]
    private static void CheckWindows(string path, bool directory, bool writable, bool optional)
    {
        const uint OpenExisting = 3, OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
        // Query only metadata, including while serve holds an exclusive lock.
        using var file = OpenMetadata(path, 0, FileShare.ReadWrite | FileShare.Delete, 0,
            OpenExisting, OpenReparsePoint | BackupSemantics, 0);
        if (file.IsInvalid)
        {
            if (optional && Marshal.GetLastPInvokeError() == 2) return;
            throw new CommandError("无法读取实例文件或目录，请检查路径和访问权限");
        }
        if (FileInformation(file, out var status) == 0 ||
            (status.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
            ((status.Attributes & (uint)FileAttributes.Directory) != 0) != directory ||
            !directory && (status.Links != 1 || writable && (status.Attributes & (uint)FileAttributes.ReadOnly) != 0))
            throw new CommandError("请使用本地私有数据目录，禁止链接、联接点和只读数据库");

        using var identity = WindowsIdentity.GetCurrent();
        bool Trusted(IdentityReference? principal) => principal is SecurityIdentifier sid &&
            (sid == identity.User || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
             sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
        const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
        FileSystemSecurity acl = directory
            ? new DirectoryInfo(path).GetAccessControl(sections)
            : new FileInfo(path).GetAccessControl(sections);
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (rules.Count == 0 || !Trusted(acl.GetOwner(typeof(SecurityIdentifier))) ||
            rules.Cast<FileSystemAccessRule>().Any(rule =>
                rule.AccessControlType == AccessControlType.Allow && !Trusted(rule.IdentityReference)))
            throw new CommandError("数据权限过宽。请使用当前账号新建的私有目录，首次启动由中心自动创建 --data 指定的目录");
    }

    // Linux statx is a fixed-size UAPI struct, independent of libc's layout
    // for struct stat. Only fields requested above are consumed.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStatus
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Statx(int directory, string name, int flags, uint mask, out FileStatus status);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    internal static partial uint EffectiveUserId();

    // A root operator can inspect just the public listener description of a
    // service running under a different UID. Never open its credentials or DB.
    internal static void CheckListenerFile(string home, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            CheckDirectory(home);
            CheckFile(path);
            return;
        }
        const int AtFdcwd = -100, NoFollow = 0x100;
        const uint Required = 0xf;
        if (Statx(AtFdcwd, home, NoFollow, Required, out var dir) != 0 ||
            Statx(AtFdcwd, path, NoFollow, Required, out var entry) != 0 ||
            (dir.Mask & entry.Mask & Required) != Required || dir.Uid != entry.Uid ||
            entry.Links != 1 || dir.Mode != 0x41c0 || entry.Mode != 0x8180 ||
            EffectiveUserId() != 0 && dir.Uid != EffectiveUserId())
            throw new CommandError("请使用实例所有者或系统管理员检查正在运行的中心。");
    }

    public static void WriteNew(string path, ReadOnlySpan<byte> value)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = Owner;
        using var stream = new FileStream(path, options);
        stream.Write(value);
        stream.Flush(flushToDisk: true);
    }

    public static void WriteJson<T>(string path, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, type);
        try { WriteNew(path, bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
