using System.Runtime.InteropServices;

namespace HubScreen;

/// <summary>Progress on the window's taskbar button (ITaskbarList3).</summary>
public static class TaskbarProgress
{
    public enum State { None = 0, Indeterminate = 1, Normal = 2, Error = 4, Paused = 8 }

    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, State state);
    }

    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090"), ClassInterface(ClassInterfaceType.None)]
    class TaskbarList { }

    static ITaskbarList3? list;
    static bool failed;

    /// <summary>True when the taskbar interface could be created (self-test reports it).</summary>
    public static bool Available => List() != null;

    static ITaskbarList3? List()
    {
        if (list != null || failed) return list;
        try
        {
            list = (ITaskbarList3)new TaskbarList();
            list.HrInit();
        }
        catch { failed = true; list = null; }
        return list;
    }

    public static void Set(IntPtr hwnd, State state, double percent = 0)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var l = List();
            if (l == null) return;
            l.SetProgressState(hwnd, state);
            if (state is State.Normal or State.Error or State.Paused)
                l.SetProgressValue(hwnd, (ulong)Compat.Clamp(percent * 10, 0, 1000), 1000);
        }
        catch { }
    }
}
