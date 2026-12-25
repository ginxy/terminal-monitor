using System.Runtime.InteropServices;

namespace PTerm.Shared;

public sealed class ProcessTreeInspector
{
    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private static readonly HashSet<string> InfraHelpers = new(StringComparer.OrdinalIgnoreCase)
    {
        "conhost.exe",
        "openconsole.exe"
    };

    private readonly Dictionary<int, (ulong CpuTicks, long TimestampTicks)> _cpuHistory = new();

    private readonly record struct ProcNode(int Pid, int ParentPid, string ExeName);

    public Dictionary<int, ProcessTreeMetrics> InspectTrees(IEnumerable<int> rootPids)
    {
        var roots = rootPids.Where(p => p > 0).Distinct().ToList();
        var results = new Dictionary<int, ProcessTreeMetrics>();
        if (roots.Count == 0) return results;

        var allNodes = SnapshotAllProcesses();
        var byPid = new Dictionary<int, ProcNode>(allNodes.Count);
        var children = new Dictionary<int, List<ProcNode>>();
        foreach (var node in allNodes)
        {
            byPid[node.Pid] = node;
            if (!children.TryGetValue(node.ParentPid, out var list))
            {
                list = new List<ProcNode>(2);
                children[node.ParentPid] = list;
            }
            list.Add(node);
        }

        long nowTicks = DateTime.UtcNow.Ticks;
        int cpuCount = Math.Max(1, Environment.ProcessorCount);
        var seenPids = new HashSet<int>();

        foreach (int rootPid in roots)
        {
            if (!byPid.TryGetValue(rootPid, out var rootNode))
            {
                results[rootPid] = new ProcessTreeMetrics
                {
                    TotalProcessCount = 0,
                    HasActiveWorkload = false,
                    ActiveWorkloadSummary = "Exited"
                };
                continue;
            }

            var metrics = new ProcessTreeMetrics();
            var workloadNames = new List<string>();
            var queue = new Queue<(ProcNode Node, int Depth)>();
            var visited = new HashSet<int> { rootNode.Pid };
            queue.Enqueue((rootNode, 0));

            while (queue.Count > 0)
            {
                var (curr, depth) = queue.Dequeue();
                seenPids.Add(curr.Pid);
                metrics.TotalProcessCount++;

                var (memBytes, cpuPct) = ReadProcessUsage(curr.Pid, nowTicks, cpuCount);
                metrics.TotalWorkingSetBytes += memBytes;
                metrics.CpuPercent += cpuPct;

                if (depth > 0)
                {
                    bool isGitBashWrapper =
                        depth == 1 &&
                        string.Equals(rootNode.ExeName, "bash.exe", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(curr.ExeName, "bash.exe", StringComparison.OrdinalIgnoreCase);

                    bool isIdleWslHost =
                        depth == 1 &&
                        string.Equals(rootNode.ExeName, "wsl.exe", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(curr.ExeName, "wslhost.exe", StringComparison.OrdinalIgnoreCase);

                    if (!isGitBashWrapper && !isIdleWslHost)
                    {
                        workloadNames.Add(curr.ExeName);
                    }
                }

                if (children.TryGetValue(curr.Pid, out var kids))
                {
                    foreach (var kid in kids)
                    {
                        if (InfraHelpers.Contains(kid.ExeName)) continue;
                        if (visited.Add(kid.Pid))
                        {
                            queue.Enqueue((kid, depth + 1));
                        }
                    }
                }
            }

            metrics.CpuPercent = Math.Round(Math.Min(100.0, Math.Max(0.0, metrics.CpuPercent)), 1);
            metrics.DescendantNames = workloadNames;
            if (workloadNames.Count > 0)
            {
                metrics.HasActiveWorkload = true;
                var primary = workloadNames[^1];
                metrics.ActiveWorkloadSummary = workloadNames.Count == 1
                    ? primary
                    : $"{primary} (+{workloadNames.Count - 1})";
            }
            else
            {
                metrics.HasActiveWorkload = false;
                metrics.ActiveWorkloadSummary = $"Idle ({Path.GetFileNameWithoutExtension(rootNode.ExeName)})";
            }

            results[rootPid] = metrics;
        }

        // Prune dead PIDs from CPU history
        foreach (var stalePid in _cpuHistory.Keys.Where(p => !seenPids.Contains(p)).ToList())
        {
            _cpuHistory.Remove(stalePid);
        }

        return results;
    }

    private (long WorkingSetBytes, double CpuPercent) ReadProcessUsage(int pid, long nowTicks, int cpuCount)
    {
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return (0, 0.0);

        try
        {
            long workingSet = 0;
            var mem = new PROCESS_MEMORY_COUNTERS { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS>() };
            if (GetProcessMemoryInfo(hProc, out mem, mem.cb))
            {
                workingSet = (long)mem.WorkingSetSize;
            }

            double cpuPct = 0.0;
            if (GetProcessTimes(hProc, out _, out _, out var kernelTime, out var userTime))
            {
                ulong totalCpu = ToUInt64(kernelTime) + ToUInt64(userTime);
                if (_cpuHistory.TryGetValue(pid, out var prev))
                {
                    long elapsedWall = nowTicks - prev.TimestampTicks;
                    if (elapsedWall > 0 && totalCpu >= prev.CpuTicks)
                    {
                        double deltaCpu = totalCpu - prev.CpuTicks;
                        cpuPct = (deltaCpu / (elapsedWall * (double)cpuCount)) * 100.0;
                    }
                }
                _cpuHistory[pid] = (totalCpu, nowTicks);
            }

            return (workingSet, cpuPct);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static List<ProcNode> SnapshotAllProcesses()
    {
        var list = new List<ProcNode>(256);
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
            return list;

        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref entry))
            {
                do
                {
                    list.Add(new ProcNode((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile ?? string.Empty));
                }
                while (Process32NextW(snap, ref entry));
            }
        }
        finally
        {
            CloseHandle(snap);
        }
        return list;
    }

    private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS
    {
        public uint cb;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(
        IntPtr hProcess,
        out FILETIME lpCreationTime,
        out FILETIME lpExitTime,
        out FILETIME lpKernelTime,
        out FILETIME lpUserTime);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(
        IntPtr hProcess,
        out PROCESS_MEMORY_COUNTERS ppsmemCounters,
        uint cb);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
