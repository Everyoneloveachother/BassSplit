using System.Runtime.InteropServices;

namespace BassSplit.Audio;

/// <summary>
/// Audio-session queries for the Discord relay on raw COM pointers (function-pointer calls), so that the
/// supervisor's once-a-second checks allocate nothing. NAudio's wrappers allocated ~45 KB/s here; the engine
/// process then collected every ~19 min and each collection dropped a speaker buffer (see CLAUDE.md,
/// "Two processes"). Supervisor thread (MTA) only.
/// </summary>
internal sealed unsafe class SessionScanner : IDisposable
{
    public const int StateInactive = 0, StateActive = 1, StateExpired = 2;
    private const uint CLSCTX_ALL = 23;

    private static readonly Guid ClsidEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid IID_IAudioSessionControl2 = new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
    private static readonly Guid IID_IAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");

    [DllImport("ole32.dll")] private static extern int CoCreateInstance(Guid* clsid, IntPtr outer, uint ctx, Guid* iid, IntPtr* obj);

    private IntPtr _enum; // IMMDeviceEnumerator

    public SessionScanner()
    {
        Guid clsid = ClsidEnumerator, iid = IID_IMMDeviceEnumerator;
        IntPtr p;
        int hr = CoCreateInstance(&clsid, IntPtr.Zero, CLSCTX_ALL, &iid, &p);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        _enum = p;
    }

    public void Dispose()
    {
        Release(_enum);
        _enum = IntPtr.Zero;
    }

    // ---------- raw calls (vtable slot numbers from mmdeviceapi.h / audiopolicy.h / endpointvolume.h) ----------

    private static void** Vt(IntPtr p) => *(void***)p;

    public static void Release(IntPtr p)
    {
        if (p != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Vt(p)[2])(p);
    }

    private static IntPtr Query(IntPtr p, Guid iid)
    {
        IntPtr o;
        return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Vt(p)[0])(p, &iid, &o) >= 0 ? o : IntPtr.Zero;
    }

    /// <summary>IAudioSessionManager2 of a device (IMMDevice::Activate), or zero.</summary>
    private static IntPtr SessionManager(IntPtr device)
    {
        Guid iid = IID_IAudioSessionManager2;
        IntPtr o;
        return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, IntPtr, IntPtr*, int>)Vt(device)[3])(device, &iid, CLSCTX_ALL, IntPtr.Zero, &o) >= 0 ? o : IntPtr.Zero;
    }

    /// <summary>A snapshot of the manager's sessions (IAudioSessionManager2::GetSessionEnumerator), or zero.</summary>
    public static IntPtr Sessions(IntPtr manager)
    {
        IntPtr o;
        return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vt(manager)[5])(manager, &o) >= 0 ? o : IntPtr.Zero;
    }

    public static int Count(IntPtr sessions)
    {
        int n;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Vt(sessions)[3])(sessions, &n) >= 0 ? n : 0;
    }

    /// <summary>Session <paramref name="i"/> as IAudioSessionControl2 (caller releases), or zero.</summary>
    public static IntPtr Control2(IntPtr sessions, int i)
    {
        IntPtr c;
        if (((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)Vt(sessions)[4])(sessions, i, &c) < 0 || c == IntPtr.Zero) return IntPtr.Zero;
        IntPtr c2 = Query(c, IID_IAudioSessionControl2);
        Release(c);
        return c2;
    }

    /// <summary>IAudioSessionControl::GetState; expired on failure.</summary>
    public static int State(IntPtr control)
    {
        int s;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Vt(control)[3])(control, &s) >= 0 ? s : StateExpired;
    }

    /// <summary>IAudioSessionControl2::GetProcessId; 0 on failure.</summary>
    public static int ProcessId(IntPtr control2)
    {
        uint pid;
        return ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Vt(control2)[14])(control2, &pid) >= 0 ? (int)pid : 0;
    }

    /// <summary>IAudioSessionControl2::GetSessionInstanceIdentifier; free with <see cref="Free"/>. Null on failure.</summary>
    public static char* InstanceId(IntPtr control2)
    {
        char* id;
        return ((delegate* unmanaged[Stdcall]<IntPtr, char**, int>)Vt(control2)[13])(control2, &id) >= 0 ? id : null;
    }

    /// <summary>The session's IAudioMeterInformation (caller releases), or zero.</summary>
    public static IntPtr Meter(IntPtr control2) => Query(control2, IID_IAudioMeterInformation);

    public static float Peak(IntPtr meter)
    {
        float v;
        return ((delegate* unmanaged[Stdcall]<IntPtr, float*, int>)Vt(meter)[3])(meter, &v) >= 0 ? v : 0;
    }

    public static void Free(char* p) { if (p != null) Marshal.FreeCoTaskMem((IntPtr)p); }

    public static bool Same(char* p, string? s) =>
        p != null && s != null && MemoryMarshal.CreateReadOnlySpanFromNullTerminated(p).SequenceEqual(s);

    // ---------- queries ----------

    /// <summary>Session manager of the device with this ID (caller releases). Throws if the device is gone.</summary>
    public IntPtr OpenSessionManager(string deviceId)
    {
        IntPtr dev;
        int hr;
        fixed (char* id = deviceId)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr*, int>)Vt(_enum)[5])(_enum, id, &dev);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        IntPtr mgr = SessionManager(dev);
        Release(dev);
        if (mgr == IntPtr.Zero) throw new InvalidOperationException("No audio session manager on the device.");
        return mgr;
    }

    /// <summary>
    /// ID of the device the app plays to: an active render endpoint (not the source or the speakers) holding an
    /// audio session of the app's process tree (<paramref name="procs"/>.InTree). Prefers a device with an
    /// active session; else keeps <paramref name="current"/> if the app still has a session there; else the
    /// single device with one. Null if unknown. Returns the <paramref name="current"/> instance itself when the
    /// answer is unchanged, so the steady state allocates nothing. Throws if the enumerator is dead.
    /// </summary>
    public string? FindAppDevice(ProcessSnapshot procs, string? sourceId, string? outputId, string? current)
    {
        IntPtr coll;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, uint, IntPtr*, int>)Vt(_enum)[3])(_enum, 0 /* eRender */, 1 /* DEVICE_STATE_ACTIVE */, &coll);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        char* activeId = null, inactiveId = null;
        bool currentHas = false;
        int inactiveCount = 0;
        try
        {
            uint n;
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Vt(coll)[3])(coll, &n) < 0) n = 0;
            for (uint i = 0; i < n; i++)
            {
                IntPtr dev;
                if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Vt(coll)[4])(coll, i, &dev) < 0 || dev == IntPtr.Zero) continue;
                char* id = null;
                bool keepId = false;
                try
                {
                    if (((delegate* unmanaged[Stdcall]<IntPtr, char**, int>)Vt(dev)[5])(dev, &id) < 0 || id == null) continue;
                    if (Same(id, sourceId) || Same(id, outputId)) continue;
                    AppSessions(dev, procs, out bool has, out bool active);
                    if (active && activeId == null) { activeId = id; keepId = true; }
                    else if (has)
                    {
                        inactiveCount++;
                        if (Same(id, current)) currentHas = true;
                        else if (inactiveId == null) { inactiveId = id; keepId = true; }
                    }
                }
                finally
                {
                    if (!keepId) Free(id);
                    Release(dev);
                }
            }
            if (activeId != null) return Same(activeId, current) ? current : new string(activeId);
            if (currentHas) return current;
            return inactiveCount == 1 && inactiveId != null ? new string(inactiveId) : null;
        }
        finally
        {
            Free(activeId);
            Free(inactiveId);
            Release(coll);
        }
    }

    /// <summary>Does the app's process tree hold a (non-expired / active) session on this device?</summary>
    private static void AppSessions(IntPtr device, ProcessSnapshot procs, out bool has, out bool active)
    {
        has = active = false;
        IntPtr mgr = SessionManager(device);
        if (mgr == IntPtr.Zero) return;
        IntPtr sessions = Sessions(mgr);
        if (sessions != IntPtr.Zero)
        {
            int n = Count(sessions);
            for (int i = 0; i < n; i++)
            {
                IntPtr c = Control2(sessions, i);
                if (c == IntPtr.Zero) continue;
                if (procs.InTree(ProcessId(c)))
                {
                    int st = State(c);
                    if (st != StateExpired) has = true;
                    if (st == StateActive) active = true;
                }
                Release(c);
            }
            Release(sessions);
        }
        Release(mgr);
    }
}
