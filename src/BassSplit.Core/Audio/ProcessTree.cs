using System.Runtime.InteropServices;

namespace BassSplit.Audio;

/// <summary>Finds the root process of an app that runs as several processes (Discord, browsers).</summary>
public static class ProcessTree
{
    /// <summary>
    /// PID of the oldest process named <paramref name="exeName"/> (e.g. "Discord.exe") whose parent is not
    /// also named that, i.e. the root of its tree; 0 if not running. Allocation-light (one snapshot).
    /// </summary>
    public static int FindRoot(string exeName)
    {
        IntPtr snap = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return 0;
        try
        {
            var all = new List<(int Pid, int Parent, string Name)>();
            var e = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                all.Add(((int)e.ProcessId, (int)e.ParentProcessId, e.ExeFile));
            var named = all.Where(p => string.Equals(p.Name, exeName, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var p in named)
                if (!named.Any(q => q.Pid == p.Parent)) return p.Pid;
            return named.Count > 0 ? named[0].Pid : 0;
        }
        finally { CloseHandle(snap); }
    }

    /// <summary>PIDs of <paramref name="rootPid"/> and all its descendants.</summary>
    public static HashSet<int> TreeOf(int rootPid)
    {
        var set = new HashSet<int> { rootPid };
        IntPtr snap = CreateToolhelp32Snapshot(0x2, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return set;
        try
        {
            var all = new List<(int Pid, int Parent)>();
            var e = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e)) all.Add(((int)e.ProcessId, (int)e.ParentProcessId));
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (var (pid, parent) in all)
                    if (pid != parent && set.Contains(parent) && set.Add(pid)) grew = true;
            }
        }
        finally { CloseHandle(snap); }
        return set;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int PriClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref ProcessEntry e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref ProcessEntry e);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}

/// <summary>
/// Reusable process snapshot for the engine's once-a-second relay checks: finds the app's root process and
/// its descendants without allocating (the engine process must not create garbage while audio runs; the
/// <see cref="ProcessTree"/> helpers above allocate ~20 KB per call). One thread only.
/// </summary>
public sealed unsafe class ProcessSnapshot
{
    private int[] _pid = new int[1024], _parent = new int[1024];
    private bool[] _named = new bool[1024];
    private int _n;
    private int[] _tree = new int[64];
    private int _treeN;

    /// <summary>Takes a new snapshot and marks the processes named <paramref name="exeName"/>. Clears the tree.</summary>
    public bool Take(string exeName)
    {
        _n = 0;
        _treeN = 0;
        IntPtr snap = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return false;
        try
        {
            Entry e = default;
            e.Size = (uint)sizeof(Entry);
            for (int ok = Process32FirstW(snap, &e); ok != 0; ok = Process32NextW(snap, &e))
            {
                if (_n == _pid.Length)
                {
                    Array.Resize(ref _pid, _n * 2);
                    Array.Resize(ref _parent, _n * 2);
                    Array.Resize(ref _named, _n * 2);
                }
                _pid[_n] = (int)e.ProcessId;
                _parent[_n] = (int)e.ParentProcessId;
                _named[_n] = System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpanFromNullTerminated(e.ExeFile)
                    .Equals(exeName, StringComparison.OrdinalIgnoreCase);
                _n++;
            }
        }
        finally { CloseHandle(snap); }
        return true;
    }

    /// <summary>PID of the first named process whose parent is not also named (the root of its tree); 0 if none.</summary>
    public int FindRoot()
    {
        int first = 0;
        for (int i = 0; i < _n; i++)
        {
            if (!_named[i]) continue;
            if (first == 0) first = _pid[i];
            bool parentNamed = false;
            for (int j = 0; j < _n && !parentNamed; j++) parentNamed = _named[j] && _pid[j] == _parent[i];
            if (!parentNamed) return _pid[i];
        }
        return first;
    }

    /// <summary>Collects <paramref name="rootPid"/> and all its descendants for <see cref="InTree"/>.</summary>
    public void BuildTree(int rootPid)
    {
        _treeN = 0;
        Add(rootPid);
        for (bool grew = true; grew;)
        {
            grew = false;
            for (int i = 0; i < _n; i++)
                if (_pid[i] != _parent[i] && InTree(_parent[i]) && !InTree(_pid[i])) { Add(_pid[i]); grew = true; }
        }
    }

    public bool InTree(int pid)
    {
        for (int i = 0; i < _treeN; i++) if (_tree[i] == pid) return true;
        return false;
    }

    private void Add(int pid)
    {
        if (_treeN == _tree.Length) Array.Resize(ref _tree, _treeN * 2);
        _tree[_treeN++] = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Entry // PROCESSENTRY32W
    {
        public uint Size, Usage, ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int PriClassBase;
        public uint Flags;
        public fixed char ExeFile[260];
    }

    [DllImport("kernel32.dll")] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll")] private static extern int Process32FirstW(IntPtr snap, Entry* e);
    [DllImport("kernel32.dll")] private static extern int Process32NextW(IntPtr snap, Entry* e);
    [DllImport("kernel32.dll")] private static extern int CloseHandle(IntPtr h);
}
