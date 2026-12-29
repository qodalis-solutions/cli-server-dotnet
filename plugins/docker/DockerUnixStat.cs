using System.Runtime.InteropServices;

namespace Qodalis.Server.Plugin.Docker;

/// <summary>What the compose checks need from <c>stat(2)</c> and .NET does not expose: the device and inode (is the file I opened the file I checked?), the type and the owner.</summary>
/// <remarks>
/// .NET has no API for these, so on Unix this calls libc's <c>stat</c>/<c>fstat</c> into a 256-byte buffer and reads the fields at the
/// offsets of the platform (macOS, Linux x86-64 and arm64). It is best effort: on another platform or architecture, with a libc that
/// has no <c>stat</c> symbol (glibc before 2.33) or when the decoded file type does not match what <c>FileInfo</c> says, every
/// method returns null and the callers fall back (length and modification time of the open handle, no ownership check).
/// </remarks>
internal static class DockerUnixStat
{
    internal readonly record struct Info(ulong Device, ulong Inode, uint Mode, uint Uid)
    {
        public bool IsRegular => (Mode & 0xF000) == 0x8000;
        public bool IsDirectory => (Mode & 0xF000) == 0x4000;
    }

    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    private static extern int NativeStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int NativeFstat(int fd, byte[] buffer);

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint NativeGetUid();

    private static bool Supported =>
        OperatingSystem.IsMacOS() || (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64);

    /// <summary>The user id of this process, or null where it cannot be known.</summary>
    public static uint? CurrentUid()
    {
        if (!Supported) return null;
        try { return NativeGetUid(); }
        catch (Exception) { return null; }
    }

    public static Info? Stat(string path)
    {
        if (!Supported) return null;
        try
        {
            var buffer = new byte[256];
            return NativeStat(path, buffer) == 0 ? Decode(buffer) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static Info? Fstat(int fd)
    {
        if (!Supported) return null;
        try
        {
            var buffer = new byte[256];
            return NativeFstat(fd, buffer) == 0 ? Decode(buffer) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static Info Decode(byte[] b)
    {
        if (OperatingSystem.IsMacOS())
        {
            // struct stat (64-bit inodes): dev i32 @0, mode u16 @4, nlink u16 @6, ino u64 @8, uid u32 @16
            return new Info(BitConverter.ToUInt32(b, 0), BitConverter.ToUInt64(b, 8), BitConverter.ToUInt16(b, 4), BitConverter.ToUInt32(b, 16));
        }
        // Linux: dev u64 @0, ino u64 @8; x86-64: mode u32 @24, uid u32 @28; arm64 (generic): mode u32 @16, uid u32 @24
        return RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? new Info(BitConverter.ToUInt64(b, 0), BitConverter.ToUInt64(b, 8), BitConverter.ToUInt32(b, 24), BitConverter.ToUInt32(b, 28))
            : new Info(BitConverter.ToUInt64(b, 0), BitConverter.ToUInt64(b, 8), BitConverter.ToUInt32(b, 16), BitConverter.ToUInt32(b, 24));
    }
}
