using System.Runtime.InteropServices;

namespace SquadronsTelemetry.Windows.Memory;

internal static class Win32MemoryApi
{
    public const uint PROCESS_VM_READ = 0x0010;
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;
    public const uint MEM_COMMIT = 0x1000;
    public const uint PAGE_READONLY = 0x02;
    public const uint PAGE_READWRITE = 0x04;
    public const uint PAGE_EXECUTE_READ = 0x20;
    public const uint PAGE_EXECUTE_READWRITE = 0x40;
    public const uint PAGE_GUARD = 0x100;
    public const uint PAGE_NOACCESS = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadProcessMemory(
        IntPtr hProcess,
        IntPtr lpBaseAddress,
        [Out] byte[] lpBuffer,
        nuint nSize,
        out nuint lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern nuint VirtualQueryEx(
        IntPtr hProcess,
        IntPtr lpAddress,
        out MEMORY_BASIC_INFORMATION lpBuffer,
        nuint dwLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    public static bool IsReadableProtect(uint protect)
    {
        if ((protect & PAGE_GUARD) != 0 || (protect & PAGE_NOACCESS) != 0)
            return false;

        uint baseProt = protect & 0xFF;
        return baseProt == PAGE_READWRITE ||
               baseProt == PAGE_READONLY ||
               baseProt == PAGE_EXECUTE_READ ||
               baseProt == PAGE_EXECUTE_READWRITE;
    }

    public static bool TryReadInt64(IntPtr handle, IntPtr address, out long value)
    {
        value = 0;
        if (handle == IntPtr.Zero || address == IntPtr.Zero)
            return false;

        byte[] buf = new byte[8];
        if (!ReadProcessMemory(handle, address, buf, 8, out nuint read) || read != 8)
            return false;

        value = BitConverter.ToInt64(buf, 0);
        return true;
    }

    public static IntPtr ResolvePointerChain(IntPtr handle, IntPtr baseAddress, long[] offsets)
    {
        if (handle == IntPtr.Zero || baseAddress == IntPtr.Zero)
            return IntPtr.Zero;

        IntPtr current = baseAddress;
        foreach (long offset in offsets)
        {
            if (!TryReadInt64(handle, current, out long ptr) || ptr == 0)
                return IntPtr.Zero;

            current = new IntPtr(ptr + offset);
        }
        return current;
    }
}
