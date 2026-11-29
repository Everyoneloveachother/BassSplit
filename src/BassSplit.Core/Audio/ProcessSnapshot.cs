using System.Runtime.InteropServices;

namespace BassSplit.Audio;

/// <summary>
/// Reusable process snapshot for the engine's once-a-second relay checks: finds the app's root process and
/// its descendants without allocating (the engine process must not create garbage while audio runs). One thread only.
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
