using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ItTalksTTS.Tts;

/// <summary>
/// Private commit (the Task Manager "Commit size" column) for a process and the
/// interpreters it spawned. The venv python.exe on Windows is a launcher; the
/// leak lives in the child, not the stub the supervisor started.
/// </summary>
internal static class ProcessTreeCommit
{
    private const uint Th32CsSnapProcess = 0x00000002;

    public static long MaxPrivateBytes(int rootPid)
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var (pid, parentPid) in Snapshot())
        {
            if (!children.TryGetValue(parentPid, out var list))
                children[parentPid] = list = new List<int>();
            list.Add(pid);
        }

        long max = 0;
        var stack = new Stack<int>();
        var seen = new HashSet<int>();
        stack.Push(rootPid);
        while (stack.Count > 0)
        {
            var pid = stack.Pop();
            if (!seen.Add(pid))
                continue;
            try
            {
                using var process = Process.GetProcessById(pid);
                var bytes = process.PrivateMemorySize64;
                if (bytes > max)
                    max = bytes;
            }
            catch
            {
                /* process exited between the snapshot and the open */
            }

            if (children.TryGetValue(pid, out var kids))
            {
                foreach (var kid in kids)
                    stack.Push(kid);
            }
        }

        return max;
    }

    private static List<(int Pid, int ParentPid)> Snapshot()
    {
        var list = new List<(int, int)>();
        var snap = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
            return list;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref entry))
                return list;
            do
            {
                list.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID));
            }
            while (Process32NextW(snap, ref entry));
        }
        finally
        {
            CloseHandle(snap);
        }

        return list;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }
}
