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
    IntPtr lastForeground, lastMinimized;
    long lastMinimizedAt, suppressUnparkUntil;

    public void SuppressUnpark(int ms = 400) => suppressUnparkUntil = Environment.TickCount64 + ms;

    /// <summary>Returns the topmost ordinary window on the given monitor when a parked window must stay hidden.</summary>
    public Func<string, IntPtr>? FallbackWindow { get; set; }

    /// <summary>Called when a parked window is intentionally activated (e.g. taskbar click); should unpark and switch to it.</summary>
    public Action<IntPtr>? OnIntentionalActivate { get; set; }

    static string StatePath => Path.Combine(Log.Dir, "parked.json");

    public Parking()
    {
        RecoverFromCrash();
        var fg = GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            var root = GetAncestor(fg, GA_ROOT);
            lastForeground = root != IntPtr.Zero ? root : fg;
        }
        hookProc = OnWinEvent;
        fgHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, hookProc, 0, 0, WINEVENT_OUTOFCONTEXT);
        minHook = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZESTART, IntPtr.Zero, hookProc, 0, 0, WINEVENT_OUTOFCONTEXT);
    }

    public bool IsParked(IntPtr h) => parked.ContainsKey(h);

    public string? MonitorOf(IntPtr h) => parked.TryGetValue(h, out var s) ? s.Monitor : null;

    /// <summary>Returns the window's real (unparked) screen rectangle if it is currently parked.</summary>
    public bool TryGetOriginalRect(IntPtr h, out RECT rect)
    {
        rect = default;
        if (!parked.TryGetValue(h, out var s) || !GetWindowRect(h, out var cur)) return false;
        rect = new RECT { Left = s.Left, Top = s.Top, Right = s.Left + cur.Width, Bottom = s.Top + cur.Height };
        return true;
    }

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

        if (evt == EVENT_SYSTEM_FOREGROUND)
        {
            if (h == IntPtr.Zero)
            {
                lastForeground = root;
                return;
            }

            // Closing or minimizing a desktop window makes Windows activate the next window in z-order,
            // which is often a parked app. Leave it parked and focus the next normal window or the desktop.
            bool suppressed = Environment.TickCount64 < suppressUnparkUntil;
            bool recentlyMinimized = lastForeground == lastMinimized && Environment.TickCount64 - lastMinimizedAt < 500;
            if (suppressed || (lastForeground != IntPtr.Zero && lastForeground != h &&
                (recentlyMinimized || !IsWindow(lastForeground) || !IsWindowVisible(lastForeground) || IsIconic(lastForeground))))
            {
                var mon = parked[h].Monitor;
                var next = FallbackWindow?.Invoke(mon) ?? IntPtr.Zero;
                if (next == IntPtr.Zero) next = GetShellWindow();
                Log.Write($"parked window activated after close/minimize: keeping parked, focusing {next}");
                if (next != IntPtr.Zero)
                {
                    lastForeground = next;
                    SpaceSwitcher.Focus(next);
                }
                return;
            }

            // Activated intentionally via Alt+Tab / taskbar / Task View: slide smoothly to it if possible.
            Log.Write("parked window activated: switching");
            lastForeground = h;
            if (OnIntentionalActivate != null && !IsIconic(h))
                OnIntentionalActivate(h);
            else
                Unpark(h);
            return;
        }

        if (h == IntPtr.Zero)
        {
            if (evt == EVENT_SYSTEM_MINIMIZESTART) { lastMinimized = root; lastMinimizedAt = Environment.TickCount64; }
            return;
        }
        Log.Write("parked window minimized: unparking");
        Unpark(h);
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
