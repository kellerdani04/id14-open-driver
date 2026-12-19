using System.Runtime.InteropServices;

namespace ID14.Core;

/// <summary>
/// Real-time scheduling for the threads that carry audio, through Windows' multimedia class scheduler
/// (MMCSS, "Pro Audio"), so other programs keeping the processor busy cannot hold them up.
/// </summary>
public static class AudioThread
{
    [ThreadStatic] static bool _tried;

    /// <summary>Registers the calling thread; undo with <see cref="Leave"/>. Zero when Windows refused.</summary>
    public static IntPtr Enter(Action<string>? log = null, string what = "audio")
    {
        uint task = 0;
        IntPtr h = Native.AvSetMmThreadCharacteristicsW("Pro Audio", ref task);
        if (h == IntPtr.Zero) log?.Invoke($"{what}: real-time scheduling unavailable (error {Marshal.GetLastWin32Error()})");
        else Native.AvSetMmThreadPriority(h, 2 /*AVRT_PRIORITY_CRITICAL*/);
        return h;
    }

    public static void Leave(IntPtr h) { if (h != IntPtr.Zero) Native.AvRevertMmThreadCharacteristics(h); }

    /// <summary>
    /// For callbacks on a thread somebody else created (WASAPI): registers it on the first call.
    /// Windows drops the registration when the thread ends.
    /// </summary>
    public static void EnsureCurrent(Action<string>? log = null, string what = "audio")
    {
        if (_tried) return;
        _tried = true;
        Enter(log, what);
    }
}
