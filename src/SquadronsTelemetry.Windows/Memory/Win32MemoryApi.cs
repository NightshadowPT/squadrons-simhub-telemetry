using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SquadronsTelemetry.Windows.Memory;

internal static class Win32MemoryApi
{
    public const uint PROCESS_VM_READ = 0x0010;
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint MEM_COMMIT = 0x1000;
    public const uint MEM_PRIVATE = 0x20000;
    public const uint MEM_MAPPED = 0x40000;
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

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint dwFlags,
        [Out] char[] lpExeName,
        ref uint lpdwSize);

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

    [DllImport("kernel32.dll")]
    public static extern bool Beep(uint dwFreq, uint dwDuration);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int GetWindowTextW(IntPtr hWnd, [Out] char[] lpString, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    public static bool IsWritableDynamicRegion(in MEMORY_BASIC_INFORMATION mbi)
    {
        if (mbi.State != MEM_COMMIT)
            return false;
        if ((mbi.Protect & PAGE_GUARD) != 0 || (mbi.Protect & PAGE_NOACCESS) != 0)
            return false;

        uint baseProt = mbi.Protect & 0xFF;
        if (baseProt != PAGE_READWRITE && baseProt != PAGE_EXECUTE_READWRITE)
            return false;

        // Live entity/ship transforms live in private heap (or mapped heap), never static read-only image sections
        return mbi.Type == MEM_PRIVATE || mbi.Type == MEM_MAPPED;
    }

    public static bool IsProcessInForeground(int processId)
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero)
                return false;
            _ = GetWindowThreadProcessId(fg, out uint fgPid);
            return fgPid == (uint)processId;
        }
        catch
        {
            return false;
        }
    }

    public static Process? FindMatchingProcess(string? primaryName, IEnumerable<string>? fallbackNames = null)
    {
        var targets = new List<string>();
        if (!string.IsNullOrWhiteSpace(primaryName))
            targets.Add(NormalizeProcName(primaryName));

        if (fallbackNames != null)
        {
            foreach (string name in fallbackNames)
            {
                string norm = NormalizeProcName(name);
                if (!string.IsNullOrEmpty(norm) && !targets.Contains(norm, StringComparer.OrdinalIgnoreCase))
                    targets.Add(norm);
            }
        }

        if (targets.Count == 0)
            return null;

        Process[] all = Process.GetProcesses();
        Process? matched = null;
        foreach (var p in all)
        {
            try
            {
                if (matched == null)
                {
                    string pName = p.ProcessName;
                    if (!pName.Contains("launcher", StringComparison.OrdinalIgnoreCase))
                    {
                        string pNorm = NormalizeProcName(pName);
                        if (targets.Any(t => pNorm.Equals(t, StringComparison.OrdinalIgnoreCase)))
                        {
                            matched = p;
                            continue;
                        }
                    }
                }
            }
            catch
            {
                // Ignore inaccessible processes
            }

            p.Dispose();
        }

        return matched;
    }

    private static string NormalizeProcName(string name) =>
        name.Replace(".exe", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" ", "", StringComparison.Ordinal)
            .Trim();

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
