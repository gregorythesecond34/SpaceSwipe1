using System.Text.Json;
using static SpaceSwipe.Native;

namespace SpaceSwipe;

/// <summary>
/// Hides full-screen apps for the Desktop space by moving them just below the screen instead of minimizing.
/// Minimized windows are shrunk by Windows and need ~0.3–0.4 s to redraw when restored; parked windows keep
/// their size and content, so they come back instantly and look exactly right.
/// </summary>
internal sealed class Parking : IDisposable
{
    sealed record Spot(int Left, int Top, string Monitor);

    readonly Dictionary<IntPtr, Spot> parked = new();
    readonly WinEventProc hookProc; // keep the delegate alive
    readonly IntPtr fgHook, minHook;

    // What was in front before the current foreground event. This is how a deliberate switch (Alt+Tab, taskbar,
    // Task View) is told apart from Windows simply picking the next window in z-order after the one in front
    // was closed or minimized.
    IntPtr lastFg;
    bool lastFgIsShellUi;
    IntPtr lastMinimized;
    long lastMinimizedAt;

    /// <summary>
    /// Where focus should go when Windows activates a parked window on its own (set by <see cref="WindowTracker"/>).
    /// Returns zero when no ordinary window is on screen, in which case focus goes to the desktop.
    /// </summary>
    public Func<IntPtr>? ChooseForeground { get; set; }

    static string StatePath => Path.Combine(Log.Dir, "parked.json");

    public Parking()
    {
        RecoverFromCrash();
        lastFg = GetForegroundWindow();
        lastFgIsShellUi = lastFg != IntPtr.Zero && WindowTracker.IsShellWindow(lastFg);
        hookProc = OnWinEvent;
        fgHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, hookProc, 0, 0, WINEVENT_OUTOFCONTEXT);
        minHook = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZESTART, IntPtr.Zero, hookProc, 0, 0, WINEVENT_OUTOFCONTEXT);
    }

    public bool IsParked(IntPtr h) => parked.ContainsKey(h);

    public string? MonitorOf(IntPtr h) => parked.TryGetValue(h, out var s) ? s.Monitor : null;

    /// <summary>Where a parked window will be once it is put back (top-left of its window rectangle), or null.</summary>
    public (int Left, int Top)? HomeOf(IntPtr h) => parked.TryGetValue(h, out var s) ? (s.Left, s.Top) : null;

    static int ParkY => GetSystemMetrics(SM_YVIRTUALSCREEN) + GetSystemMetrics(SM_CYVIRTUALSCREEN) + 200;

    /// <summary>Move a window just below all monitors, keeping its size, z-order and maximized state.</summary>
    public void Park(IntPtr h, string monitor)
    {
        if (parked.ContainsKey(h) || !GetWindowRect(h, out var r)) return;
        parked[h] = new Spot(r.Left, r.Top, monitor);
        SetWindowPos(h, IntPtr.Zero, r.Left, ParkY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        Save();
    }

    /// <summary>Put a parked window back where it was. Returns false if it wasn't parked.</summary>
    public bool Unpark(IntPtr h)
    {
        if (!parked.Remove(h, out var s)) return false;
        if (IsWindow(h)) SetWindowPos(h, IntPtr.Zero, s.Left, s.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        Save();
        return true;
    }

    public void UnparkAll()
    {
        foreach (var h in parked.Keys.ToList()) Unpark(h);
    }

    /// <summary>Forget windows that no longer exist.</summary>
    public void Prune()
    {
        bool changed = false;
        foreach (var h in parked.Keys.Where(h => !IsWindow(h)).ToList()) { parked.Remove(h); changed = true; }
        if (changed) Save();
    }

    void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0 || hwnd == IntPtr.Zero) return;
        var root = GetAncestor(hwnd, GA_ROOT);
        if (root == IntPtr.Zero) root = hwnd;
        var h = parked.ContainsKey(hwnd) ? hwnd : parked.ContainsKey(root) ? root : IntPtr.Zero;

        if (evt == EVENT_SYSTEM_MINIMIZESTART)
        {
            lastMinimized = root;
            lastMinimizedAt = Environment.TickCount64;
            if (h == IntPtr.Zero) return;
            Log.Write("parked window minimized: unparking");
            Unpark(h);
            return;
        }

        // The foreground changed.
        var previous = lastFg;
        bool previousWasShellUi = lastFgIsShellUi;
        lastFg = root;
        lastFgIsShellUi = WindowTracker.IsShellWindow(root);
        if (h == IntPtr.Zero) return;

        if (PreviousWentAway(previous, previousWasShellUi))
        {
            // Windows only moved focus here because the window that was in front got closed or minimized, and this
            // is simply the next one in z-order. That is not a request to switch space: leave it parked and give
            // focus to a window that is actually on screen.
            Log.Write("parked window picked by Windows after the previous window closed or minimized: leaving it parked");
            HandFocusToVisibleWindow();
            return;
        }

        // Activated deliberately (Alt+Tab / taskbar / Task View): bring it back on screen.
        Log.Write("parked window activated: unparking");
        Unpark(h);
    }

    /// <summary>True when the window that was in front before is gone, hidden or minimized (not just replaced).</summary>
    bool PreviousWentAway(IntPtr previous, bool wasShellUi)
    {
        // Taskbar, Alt+Tab and Task View windows are in front while the user is choosing a window: not "gone".
        if (previous == IntPtr.Zero || wasShellUi) return false;
        if (!IsWindow(previous) || !IsWindowVisible(previous) || IsIconic(previous)) return true;
        return previous == lastMinimized && Environment.TickCount64 - lastMinimizedAt < 1500;
    }

    void HandFocusToVisibleWindow()
    {
        IntPtr next = IntPtr.Zero;
        try { next = ChooseForeground?.Invoke() ?? IntPtr.Zero; }
        catch (Exception ex) { Log.Write("choosing a window to focus failed: " + ex.Message); }
        SpaceSwitcher.Focus(next != IntPtr.Zero ? next : GetShellWindow());
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(Log.Dir);
            var list = parked.Select(kv => new long[] { kv.Key.ToInt64(), kv.Value.Left, kv.Value.Top }).ToList();
            File.WriteAllText(StatePath, JsonSerializer.Serialize(list));
        }
        catch (Exception ex) { Log.Write("parking state save failed: " + ex.Message); }
    }

    /// <summary>If SpaceSwipe was killed while windows were parked, put them back.</summary>
    static void RecoverFromCrash()
    {
        try
        {
            if (!File.Exists(StatePath)) return;
            var list = JsonSerializer.Deserialize<List<long[]>>(File.ReadAllText(StatePath)) ?? new();
            int y = ParkY - 100;
            foreach (var e in list)
            {
                var h = new IntPtr(e[0]);
                if (IsWindow(h) && GetWindowRect(h, out var r) && r.Top >= y)
                {
                    SetWindowPos(h, IntPtr.Zero, (int)e[1], (int)e[2], 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                    Log.Write($"recovered parked window {h}");
                }
            }
            File.Delete(StatePath);
        }
        catch (Exception ex) { Log.Write("parking recovery failed: " + ex.Message); }
    }

    public void Dispose()
    {
        if (fgHook != IntPtr.Zero) UnhookWinEvent(fgHook);
        if (minHook != IntPtr.Zero) UnhookWinEvent(minHook);
        UnparkAll();
        try { File.Delete(StatePath); } catch { }
    }
}
