using System.Diagnostics;
using System.Runtime.InteropServices;
using static SpaceSwipe.Native;

namespace SpaceSwipe;

/// <summary>An off-screen GDI bitmap.</summary>
internal sealed class Shot : IDisposable
{
    public IntPtr Dc { get; }
    readonly IntPtr bmp, old;
    public int W { get; }
    public int H { get; }

    Shot(int w, int h)
    {
        W = w; H = h;
        var screen = GetDC(IntPtr.Zero);
        Dc = CreateCompatibleDC(screen);
        bmp = CreateCompatibleBitmap(screen, w, h);
        ReleaseDC(IntPtr.Zero, screen);
        old = SelectObject(Dc, bmp);
    }

    public static Shot Blank(int w, int h) => new(w, h);

    /// <summary>Copy a managed bitmap into a GDI bitmap (for fast blits).</summary>
    public static Shot FromBitmap(Bitmap b)
    {
        var s = new Shot(b.Width, b.Height);
        using var g = Graphics.FromHdc(s.Dc);
        g.DrawImageUnscaled(b, 0, 0);
        return s;
    }

    /// <summary>
    /// Copies a region of the composited desktop, exactly as it looks on screen (HDR tone mapping included).
    /// Windows marked exclude-from-capture (our overlay) are not included.
    /// </summary>
    public static Shot Capture(RECT r)
    {
        var s = new Shot(r.Width, r.Height);
        var screen = GetDC(IntPtr.Zero);
        BitBlt(s.Dc, 0, 0, r.Width, r.Height, screen, r.Left, r.Top, SRCCOPY);
        ReleaseDC(IntPtr.Zero, screen);
        return s;
    }

    /// <summary>Copy into a managed bitmap (diagnostics).</summary>
    public Bitmap ToBitmap()
    {
        SelectObject(Dc, old);               // a bitmap can't be selected into a DC while it is copied
        try { return Image.FromHbitmap(bmp); }
        finally { SelectObject(Dc, bmp); }
    }

    public void Dispose()
    {
        SelectObject(Dc, old);
        DeleteObject(bmp);
        DeleteDC(Dc);
    }
}

/// <summary>
/// A click-through topmost window that covers one monitor during a switch. It shows a snapshot
/// of the old space, the real switch happens underneath it, then the old and new snapshots slide.
/// It is excluded from screen capture, so it can snapshot what is really underneath it.
/// </summary>
internal sealed class SlideOverlay : NativeWindow, IDisposable
{
    Shot? before, after, back;
    RECT stage;

    // Live previews are moved by DWM itself, so the overlay needs no full-screen bitmap at all while swiping between
    // apps: the black background is painted once, straight onto the window. The bitmap (about 20 MB at 2880x1800)
    // is only created when snapshot pictures are involved (keyboard shortcuts, swiping to or from the Desktop) and
    // is freed as soon as the overlay hides.
    bool active;                        // between Begin/BeginLive and Hide
    bool dirty;                         // the back buffer has changed and not yet been copied to the window
    bool pictureShown;                  // the window currently shows snapshot pictures (clear them when they stop)
    int lastCx = int.MinValue, lastNx;  // where the live previews were last placed (skip identical updates)
    int lastSide;
    readonly List<(int L, int R)> spans = new(2);

    void EnsureBack() => back ??= Shot.Blank(stage.Width, stage.Height);

    static int previewLogBudget = 6;
    static void PreviewLog(string message)
    {
        if (previewLogBudget <= 0) return;
        previewLogBudget--;
        Log.Write(message);
    }

    /// <summary>
    /// Live window previews (DWM thumbnails) for the current and neighbouring space. They go through the same colour
    /// pipeline as the real window (HDR included), cost nothing to show, and need no switching or screenshots.
    /// </summary>
    sealed class Live
    {
        public IntPtr Thumb;
        public Rectangle Crop;   // legacy: centred crop of the source window (empty = whole window)

        // Exact placement, worked out from where the window really sits on the screen.
        public bool Exact;
        public Rectangle Src;    // part of the thumbnail to show, in thumbnail pixels
        public Point Dst;        // where the top-left of Src lands inside the stage
        public SIZE Limit;       // the source size DWM reports for the thumbnail
        public bool Logged;
    }

    /// <summary>
    /// Where a parked window will be once it is put back (the top-left of its window rectangle), or null if it
    /// isn't parked. A parked window sits below the screen, so its real position has to come from here.
    /// </summary>
    public Func<IntPtr, (int Left, int Top)?>? HomeOf { get; set; }

    Live? curLive, nextLive;

    /// <summary>The snapshot currently shown as the old space (for diagnostics).</summary>
    public Shot? Before => before;

    public SlideOverlay(bool excludeFromCapture = true)
    {
        CreateHandle(new CreateParams
        {
            Caption = "SpaceSwipe Overlay",
            Style = unchecked((int)WS_POPUP),
            ExStyle = (int)(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOPMOST),
            X = 0, Y = 0, Width = 1, Height = 1,
        });
        if (excludeFromCapture && !SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE))
            Log.Write($"WARN SetWindowDisplayAffinity failed: {Marshal.GetLastWin32Error()}");
        int on = 1;
        DwmSetWindowAttribute(Handle, DWMWA_TRANSITIONS_FORCEDISABLED, ref on, 4);
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_ERASEBKGND: m.Result = 1; return;
            case WM_NCHITTEST: m.Result = HTTRANSPARENT; return;
            case WM_DPICHANGED: m.Result = IntPtr.Zero; return; // keep our physical-pixel size
            case WM_PAINT: Present(); ValidateRect(Handle, IntPtr.Zero); m.Result = IntPtr.Zero; return;
        }
        base.WndProc(ref m);
    }

    public RECT StageRect => stage;

    /// <summary>Distance the content moves for one full space change (stage width plus a small gap).</summary>
    public double Travel => stage.Width + Math.Max(16, stage.Width / 80);

    // ---------------- live (finger-tracked swipes) ----------------

    /// <summary>
    /// Cover the stage with a live preview of the current app (or a snapshot of the desktop, which has no window).
    /// Nothing underneath changes, so there's no need to wait before showing it.
    /// </summary>
    public void BeginLive(RECT r, IntPtr currentApp)
    {
        Cleanup();
        stage = r;
        active = true;
        if (currentApp != IntPtr.Zero) curLive = Register(currentApp);
        if (curLive == null) before = Shot.Capture(r);
        if (before != null) { Compose(0, before, 0, null); pictureShown = true; }
        PlaceLive(curLive, 0, true);
        SetWindowPos(Handle, HWND_TOPMOST, r.Left, r.Top, r.Width, r.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        Present(); // after the window is shown (painting a hidden window does nothing): black fill, or the snapshot
    }

    /// <summary>Show a neighbouring app as a live preview. Returns false if Windows wouldn't provide one.</summary>
    public bool SetAfterLive(IntPtr app)
    {
        ClearAfter();
        nextLive = Register(app);
        return nextLive != null;
    }

    /// <summary>Show a neighbouring space from a picture (the desktop). Takes ownership of the shot.</summary>
    public void SetAfterImage(Shot shot)
    {
        ClearAfter();
        after = shot;
    }

    Live? Register(IntPtr hwnd)
    {
        if (DwmRegisterThumbnail(Handle, hwnd, out var t) != 0 || t == IntPtr.Zero) return null;
        DwmQueryThumbnailSourceSize(t, out var size);
        var live = new Live { Thumb = t, Limit = size };
        if (!TryPlaceExactly(hwnd, size, live))
        {
            // Fallback: assume the invisible border is the same on every side and crop it off the middle.
            int w = stage.Width, h = stage.Height;
            live.Crop = size.cx >= w && size.cy >= h ? new Rectangle((size.cx - w) / 2, (size.cy - h) / 2, w, h) : Rectangle.Empty;
        }
        HideLive(live);
        return live;
    }

    static bool Near(int a, int b) => Math.Abs(a - b) <= 2;

    /// <summary>
    /// Work out which part of the thumbnail belongs on the stage, and where, from the window's real rectangle.
    /// A maximized window hangs invisible border pixels off the screen edges. DWM reports the thumbnail's size as
    /// the VISIBLE part of the window, but the thumbnail's pixel coordinates start at the window's own top-left
    /// corner, invisible border included (seen in the log: window [-12,-12 2904x1824], visible [0,0 2880x1800],
    /// thumbnail 2880x1800). Reading the picture from (0,0) therefore shifts everything by the border width and
    /// shows empty border strips, which is the diagonal offset and the black bars. So: the picture's origin is the
    /// window's top-left, and the part to show is the visible frame within it.
    /// </summary>
    bool TryPlaceExactly(IntPtr hwnd, SIZE size, Live live)
    {
        int w = stage.Width, h = stage.Height;
        if (!GetWindowRect(hwnd, out var wr)) return false;
        var vf = VisibleFrame(hwnd);

        bool sizeIsVisible = Near(size.cx, vf.Width) && Near(size.cy, vf.Height);
        bool sizeIsWindow = Near(size.cx, wr.Width) && Near(size.cy, wr.Height);
        if (!sizeIsVisible && !sizeIsWindow)
        {
            Log.Write($"live preview {hwnd}: thumbnail {size.cx}x{size.cy} matches neither window {wr} nor visible frame {vf}; using the old crop");
            return false;
        }

        int ox = wr.Left, oy = wr.Top;      // screen position of the thumbnail's pixel (0,0)
        RECT vis = vf;                      // the part of the window that is actually seen

        // A parked window is below the screen right now; move everything to where it will be when it comes back.
        string home = "";
        if (HomeOf?.Invoke(hwnd) is { } at)
        {
            int dx = at.Left - wr.Left, dy = at.Top - wr.Top;
            ox += dx; oy += dy;
            vis = new RECT { Left = vis.Left + dx, Top = vis.Top + dy, Right = vis.Right + dx, Bottom = vis.Bottom + dy };
            home = $" parked, home at {at.Left},{at.Top}";
        }

        int l = Math.Max(vis.Left, stage.Left), tp = Math.Max(vis.Top, stage.Top);
        int r = Math.Min(vis.Right, stage.Right), b = Math.Min(vis.Bottom, stage.Bottom);
        // Only when the window covers the whole stage (within a few pixels). A maximized window on a stage that
        // also covers the taskbar doesn't, and the old stretch-to-fit looks better there than a black strip.
        if (r - l < w - 4 || b - tp < h - 4)
        {
            Log.Write($"live preview {hwnd}: visible {vis} does not cover stage {stage}{home}; using the old crop");
            return false;
        }

        live.Exact = true;
        live.Src = new Rectangle(l - ox, tp - oy, r - l, b - tp);
        live.Dst = new Point(l - stage.Left, tp - stage.Top);
        PreviewLog($"live preview {hwnd}: stage {stage} window {wr} visible {vf} thumbnail {size.cx}x{size.cy}{home} " +
                  $"-> source {live.Src} at {live.Dst.X},{live.Dst.Y}");
        return true;
    }

    void PlaceLive(Live? l, int x, bool show)
    {
        if (l == null) return;
        int w = stage.Width, h = stage.Height;
        if (l.Exact)
        {
            // Show the part of the picture that lands inside the stage; vertical position never changes.
            int dl = x + l.Dst.X, dr = dl + l.Src.Width;
            int cl = Math.Max(dl, 0), cr = Math.Min(dr, w);
            if (!show || cr <= cl) { HideLive(l); return; }
            var e = new DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = DWM_TNP_VISIBLE | DWM_TNP_RECTDESTINATION | DWM_TNP_RECTSOURCE | DWM_TNP_OPACITY,
                fVisible = 1,
                opacity = 255,
                rcDestination = new RECT { Left = cl, Top = l.Dst.Y, Right = cr, Bottom = l.Dst.Y + l.Src.Height },
                rcSource = new RECT { Left = l.Src.Left + (cl - dl), Top = l.Src.Top, Right = l.Src.Left + (cr - dl), Bottom = l.Src.Bottom },
            };
            int hr = DwmUpdateThumbnailProperties(l.Thumb, ref e);
            if (hr != 0)
            {
                // DWM refused (the source rectangle reaches past the size it reports): use what it will accept.
                e.rcSource.Right = Math.Min(e.rcSource.Right, l.Limit.cx);
                e.rcSource.Bottom = Math.Min(e.rcSource.Bottom, l.Limit.cy);
                int hr2 = DwmUpdateThumbnailProperties(l.Thumb, ref e);
                if (!l.Logged) Log.Write($"live preview: DWM refused source {l.Src} (0x{hr:X8}); clamped to {l.Limit.cx}x{l.Limit.cy}: 0x{hr2:X8}");
            }
            else if (!l.Logged) PreviewLog($"live preview: DWM accepted source {l.Src}");
            l.Logged = true;
            return;
        }
        int left = Math.Max(0, x), right = Math.Min(w, x + w);
        if (!show || right <= left) { HideLive(l); return; }
        var p = new DWM_THUMBNAIL_PROPERTIES { fVisible = 1, opacity = 255 };
        if (l.Crop.IsEmpty)
        {
            p.dwFlags = DWM_TNP_VISIBLE | DWM_TNP_RECTDESTINATION | DWM_TNP_OPACITY;
            p.rcDestination = new RECT { Left = x, Top = 0, Right = x + w, Bottom = h };
        }
        else
        {
            p.dwFlags = DWM_TNP_VISIBLE | DWM_TNP_RECTDESTINATION | DWM_TNP_RECTSOURCE | DWM_TNP_OPACITY;
            p.rcDestination = new RECT { Left = left, Top = 0, Right = right, Bottom = h };
            p.rcSource = new RECT { Left = l.Crop.Left + (left - x), Top = l.Crop.Top, Right = l.Crop.Left + (right - x), Bottom = l.Crop.Top + h };
        }
        DwmUpdateThumbnailProperties(l.Thumb, ref p);
    }

    static void HideLive(Live l)
    {
        var p = new DWM_THUMBNAIL_PROPERTIES { dwFlags = DWM_TNP_VISIBLE, fVisible = 0 };
        DwmUpdateThumbnailProperties(l.Thumb, ref p);
    }

    static void Unregister(ref Live? l)
    {
        if (l != null) DwmUnregisterThumbnail(l.Thumb);
        l = null;
    }

    // ---------------- snapshot (keyboard shortcuts) ----------------

    /// <summary>Freeze the stage: snapshot it and put the snapshot on top.</summary>
    public void Begin(RECT r)
    {
        Cleanup();
        stage = r;
        active = true;
        before = Shot.Capture(r);
        Compose(0, before, 0, null);
        pictureShown = true;
        SetWindowPos(Handle, HWND_TOPMOST, r.Left, r.Top, r.Width, r.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        Present();
        DwmFlush();
        DwmFlush(); // make sure the frozen frame is on screen before anything changes underneath
    }

    /// <summary>Snapshot the new state underneath and slide. dir &gt; 0 = new space comes in from the right.</summary>
    public void Finish(int dir, int durationMs)
    {
        if (before == null || back == null) { Hide(); return; }
        SetAfter();
        AnimateOffset(0, -dir * Travel, durationMs, dir);
        Hide();
    }

    /// <summary>Snapshot what is underneath the overlay now, as the neighbouring space.</summary>
    public void SetAfter()
    {
        after?.Dispose();
        after = Shot.Capture(stage);
        lastCx = int.MinValue;
    }

    public void ClearAfter()
    {
        after?.Dispose();
        after = null;
        lastCx = int.MinValue;
        Unregister(ref nextLive);
    }

    /// <summary>
    /// Draw one frame. offset = how far the old space has moved (negative = left).
    /// side = where the neighbour sits: +1 to the right, -1 to the left, 0 none.
    /// </summary>
    public void Render(double offset, int side)
    {
        Frame(offset, side);
        PresentIfDirty();
    }

    /// <summary>Position everything for one frame (pictures into the back buffer, live previews via DWM).</summary>
    void Frame(double offset, int side)
    {
        // Round once and keep the two spaces a fixed whole-pixel distance apart, so they move as one rigid pair
        // (rounding each position separately lets the gap between them flicker by a pixel). Y is always 0.
        int cx = (int)Math.Round(offset);
        int gap = (int)Math.Round(Travel);
        int nx = side > 0 ? cx + gap : cx - gap;
        if (cx == lastCx && nx == lastNx && side == lastSide) return; // nothing moved by a whole pixel
        lastCx = cx; lastNx = nx; lastSide = side;
        bool pictures = before != null || (side != 0 && after != null);
        if (pictures || pictureShown)
        {
            // (when pictures stop, one more pass clears them to black)
            Compose(cx, before, nx, side != 0 ? after : null);
            pictureShown = pictures;
        }
        PlaceLive(curLive, cx, true);
        PlaceLive(nextLive, nx, side != 0);
    }

    /// <summary>Ease the offset from one value to another, e.g. finishing or cancelling a drag.</summary>
    public void AnimateOffset(double from, double to, int durationMs, int side)
    {
        if (!active) return;
        Animate(durationMs, t => Frame(from + (to - from) * EaseOut(t), side));
    }

    /// <summary>Rubber-band nudge when there is no space in that direction.</summary>
    public void Bounce(RECT r, int dir)
    {
        Begin(r);
        double amp = Math.Min(110, r.Width / 24.0);
        Animate(260, t =>
        {
            double off = amp * Math.Sin(Math.PI * t) * (1 - 0.3 * t);
            Compose((int)Math.Round(-dir * off), before, 0, null);
        });
        Hide();
    }

    public void Hide()
    {
        ShowWindow(Handle, SW_HIDE);
        Cleanup();
    }

    void Animate(int durationMs, Action<double> frame)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            double t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / Math.Max(1, durationMs));
            frame(t);
            PresentIfDirty();
            if (DwmFlush() != 0) Thread.Sleep(6); // DwmFlush paces us to the compositor
            if (t >= 1.0) break;
        }
    }

    static double EaseOut(double t) => 1 - Math.Pow(1 - t, 3);

    void Compose(int bx, Shot? b, int ax, Shot? a)
    {
        if (!active) return;
        EnsureBack();
        if (back == null) return;
        // Paint black only where no full-height picture is about to cover it, instead of the whole bitmap first.
        spans.Clear();
        if (b != null && b.H >= back.H) spans.Add((Math.Max(0, bx), Math.Min(back.W, bx + b.W)));
        if (a != null && a.H >= back.H) spans.Add((Math.Max(0, ax), Math.Min(back.W, ax + a.W)));
        spans.RemoveAll(sp => sp.R <= sp.L);
        spans.Sort((p, q) => p.L.CompareTo(q.L));
        int x = 0;
        foreach (var span in spans)
        {
            if (span.L > x) PatBlt(back.Dc, x, 0, span.L - x, back.H, BLACKNESS);
            x = Math.Max(x, span.R);
        }
        if (x < back.W) PatBlt(back.Dc, x, 0, back.W - x, back.H, BLACKNESS);
        if (b != null) BitBlt(back.Dc, bx, 0, b.W, b.H, b.Dc, 0, 0, SRCCOPY);
        if (a != null) BitBlt(back.Dc, ax, 0, a.W, a.H, a.Dc, 0, 0, SRCCOPY);
        dirty = true;
    }

    void Present()
    {
        if (!active || Handle == IntPtr.Zero) return;
        var dc = GetDC(Handle);
        if (back != null) BitBlt(dc, 0, 0, back.W, back.H, back.Dc, 0, 0, SRCCOPY);
        else PatBlt(dc, 0, 0, stage.Width, stage.Height, BLACKNESS);
        ReleaseDC(Handle, dc);
        dirty = false;
    }

    void PresentIfDirty()
    {
        if (dirty) Present();
    }

    void Cleanup()
    {
        before?.Dispose(); before = null;
        after?.Dispose(); after = null;
        back?.Dispose(); back = null;
        active = false;
        dirty = false;
        pictureShown = false;
        lastCx = int.MinValue;
        Unregister(ref curLive);
        Unregister(ref nextLive);
    }

    public void Dispose()
    {
        Cleanup();
        DestroyHandle();
    }
}
