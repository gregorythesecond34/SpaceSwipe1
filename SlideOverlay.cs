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
    Shot? before, after;
    bool ownsAfter = true;
    bool surfaceHasPicture;
    RECT stage;
    int lastCx = int.MinValue, lastNx = int.MinValue, lastSide = int.MinValue;

    /// <summary>
    /// Live window previews (DWM thumbnails) for the current and neighbouring space. They go through the same colour
    /// pipeline as the real window (HDR included), cost nothing to show, and need no switching or screenshots.
    /// </summary>
    sealed class Live
    {
        public IntPtr Thumb;
        public SIZE SourceSize;
        public Rectangle Crop;   // visible part of the source window (empty = whole window)
        public int DestTop;      // top offset inside stage (0 for full-stage windows)
        public int DestHeight;   // height inside stage
        public int LastX = int.MinValue;
        public bool LastVisible;
    }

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
            case WM_PAINT:
                if (stage.Width > 0 && stage.Height > 0)
                    PresentState();
                ValidateRect(Handle, IntPtr.Zero);
                m.Result = IntPtr.Zero;
                return;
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
    public void BeginLive(RECT r, IntPtr currentApp, RECT? currentRect = null)
    {
        Cleanup();
        stage = r;
        lastCx = lastNx = lastSide = int.MinValue;
        if (currentApp != IntPtr.Zero) curLive = Register(currentApp, currentRect);
        if (curLive == null) before = Shot.Capture(r);
        PlaceLive(curLive, 0, true);
        SetWindowPos(Handle, HWND_TOPMOST, r.Left, r.Top, r.Width, r.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        PresentDirect(0, before, 0, null);
    }

    /// <summary>Show a neighbouring app as a live preview. Returns false if Windows wouldn't provide one.</summary>
    public bool SetAfterLive(IntPtr app, RECT? appRect = null)
    {
        ClearAfter();
        nextLive = Register(app, appRect);
        return nextLive != null;
    }

    /// <summary>Show a neighbouring space from a picture (the desktop).</summary>
    public void SetAfterImage(Shot shot, bool takeOwnership = true)
    {
        ClearAfter();
        after = shot;
        ownsAfter = takeOwnership;
    }

    Live? Register(IntPtr hwnd, RECT? realWinRect)
    {
        if (DwmRegisterThumbnail(Handle, hwnd, out var t) != 0 || t == IntPtr.Zero) return null;
        DwmQueryThumbnailSourceSize(t, out var size);

        RECT wr;
        if (realWinRect is { } known) wr = known;
        else if (!GetWindowRect(hwnd, out wr)) wr = stage;

        int w = stage.Width, h = stage.Height;
        Rectangle crop = Rectangle.Empty;
        int destTop = 0, destH = h;

        if (wr.Width > 0 && wr.Height > 0 &&
            (wr.Left != stage.Left || wr.Top != stage.Top || wr.Width != w || wr.Height != h))
        {
            // Maximized windows include invisible resize borders around the screen (e.g. -12,-12).
            // DWM thumbnail source coordinates start at the window's real top-left corner, so crop to the visible stage.
            int cl = Math.Max(0, stage.Left - wr.Left);
            int ct = Math.Max(0, stage.Top - wr.Top);
            int cr = Math.Min(wr.Width - cl, stage.Right - wr.Left);
            int cb = Math.Min(wr.Height - ct, stage.Bottom - wr.Top);
            if (cr > cl && cb > ct)
            {
                crop = Rectangle.FromLTRB(cl, ct, cr, cb);
                destTop = Math.Max(0, wr.Top + ct - stage.Top);
                destH = crop.Height;
            }
        }
        else if (size.cx > w || size.cy > h)
        {
            crop = new Rectangle((size.cx - w) / 2, (size.cy - h) / 2, w, h);
        }

        var live = new Live { Thumb = t, SourceSize = size, Crop = crop, DestTop = destTop, DestHeight = destH };
        HideLive(live);
        return live;
    }

    void PlaceLive(Live? l, int x, bool show)
    {
        if (l == null) return;
        int w = stage.Width;
        int left = Math.Max(0, x), right = Math.Min(w, x + w);
        bool visible = show && right > left;
        if (!visible)
        {
            if (l.LastVisible) HideLive(l);
            return;
        }
        if (l.LastVisible && l.LastX == x) return;
        l.LastVisible = true;
        l.LastX = x;

        int top = l.DestTop, bottom = top + l.DestHeight;
        var p = new DWM_THUMBNAIL_PROPERTIES { fVisible = 1, opacity = 255 };
        if (l.Crop.IsEmpty)
        {
            p.dwFlags = DWM_TNP_VISIBLE | DWM_TNP_RECTDESTINATION | DWM_TNP_OPACITY;
            p.rcDestination = new RECT { Left = x, Top = top, Right = x + w, Bottom = bottom };
            DwmUpdateThumbnailProperties(l.Thumb, ref p);
        }
        else
        {
            int srcRight = Math.Min(l.Crop.Right, l.Crop.Left + (right - x));
            int destRight = left + (srcRight - (l.Crop.Left + (left - x)));
            if (destRight <= left) { HideLive(l); return; }
            p.dwFlags = DWM_TNP_VISIBLE | DWM_TNP_RECTDESTINATION | DWM_TNP_RECTSOURCE | DWM_TNP_OPACITY;
            p.rcDestination = new RECT { Left = left, Top = top, Right = destRight, Bottom = bottom };
            p.rcSource = new RECT
            {
                Left = l.Crop.Left + (left - x),
                Top = l.Crop.Top,
                Right = srcRight,
                Bottom = l.Crop.Bottom,
            };
            if (DwmUpdateThumbnailProperties(l.Thumb, ref p) != 0 && l.SourceSize.cx > 0 && l.SourceSize.cy > 0)
            {
                p.rcSource.Right = Math.Min(p.rcSource.Right, l.SourceSize.cx);
                p.rcSource.Bottom = Math.Min(p.rcSource.Bottom, l.SourceSize.cy);
                if (p.rcSource.Right > p.rcSource.Left && p.rcSource.Bottom > p.rcSource.Top)
                    DwmUpdateThumbnailProperties(l.Thumb, ref p);
                else
                    HideLive(l);
            }
        }
    }

    static void HideLive(Live l)
    {
        l.LastVisible = false;
        l.LastX = int.MinValue;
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
        lastCx = lastNx = lastSide = int.MinValue;
        before = Shot.Capture(r);
        SetWindowPos(Handle, HWND_TOPMOST, r.Left, r.Top, r.Width, r.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        PresentDirect(0, before, 0, null);
        DwmFlush();
        DwmFlush(); // make sure the frozen frame is on screen before anything changes underneath
    }

    /// <summary>Snapshot the new state underneath and slide. dir &gt; 0 = new space comes in from the right.</summary>
    public void Finish(int dir, int durationMs)
    {
        if (before == null) { Hide(); return; }
        SetAfter();
        AnimateOffset(0, -dir * Travel, durationMs, dir);
        Hide();
    }

    /// <summary>Snapshot what is underneath the overlay now, as the neighbouring space.</summary>
    public void SetAfter()
    {
        if (ownsAfter) after?.Dispose();
        after = Shot.Capture(stage);
        ownsAfter = true;
    }

    public void ClearAfter()
    {
        if (ownsAfter) after?.Dispose();
        after = null;
        ownsAfter = true;
        if (before == null && surfaceHasPicture)
            PresentDirect(0, null, 0, null);
        Unregister(ref nextLive);
        lastNx = lastSide = int.MinValue;
    }

    /// <summary>
    /// Draw one frame. offset = how far the old space has moved (negative = left).
    /// side = where the neighbour sits: +1 to the right, -1 to the left, 0 none.
    /// </summary>
    public void Render(double offset, int side) => Frame(offset, side);

    /// <summary>Position everything for one frame (pictures straight to the DWM-composited window, live previews via DWM).</summary>
    void Frame(double offset, int side)
    {
        double travel = Travel;
        int cx = (int)Math.Round(offset);
        int nx = (int)Math.Round(side > 0 ? offset + travel : offset - travel);
        if (cx == lastCx && nx == lastNx && side == lastSide) return;
        lastCx = cx; lastNx = nx; lastSide = side;

        if (before != null || (side != 0 && after != null))
            PresentDirect(cx, before, nx, side != 0 ? after : null);
        PlaceLive(curLive, cx, true);
        PlaceLive(nextLive, nx, side != 0);
    }

    /// <summary>Ease the offset from one value to another, e.g. finishing or cancelling a drag.</summary>
    public void AnimateOffset(double from, double to, int durationMs, int side)
    {
        if (stage.Width <= 0 || (curLive == null && before == null)) return;
        Animate(durationMs, t => Frame(from + (to - from) * EaseOut(t), side));
    }

    /// <summary>Critically-damped spring from current offset and finger velocity to target (zero snap, zero overshoot).</summary>
    public void AnimateSpring(double from, double to, double velocityPxPerSec, int side, double omega = 13.5)
    {
        if (stage.Width <= 0 || (curLive == null && before == null)) return;
        double dx = from - to;
        if (Math.Abs(dx) < 0.5) { Frame(to, side); return; }

        double maxV = stage.Width * 2.5;
        double v0 = Math.Clamp(velocityPxPerSec, -maxV, maxV);

        timeBeginPeriod(1);
        try
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                double beforeFlush = sw.Elapsed.TotalMilliseconds;
                if (DwmFlush() != 0) Thread.Sleep(8);
                else
                {
                    double flushMs = sw.Elapsed.TotalMilliseconds - beforeFlush;
                    if (flushMs < 0.4) Thread.Sleep(8);
                }
                double t = sw.Elapsed.TotalSeconds;
                double exp = Math.Exp(-omega * t);
                double c = v0 + omega * dx;
                double pos = to + (dx + c * t) * exp;
                double vel = (v0 - omega * c * t) * exp;

                bool done = t >= 0.65 || (t >= 0.06 && Math.Abs(pos - to) < 0.75 && Math.Abs(vel) < 10.0);
                Frame(done ? to : pos, side);
                if (done) break;
            }
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    /// <summary>Rubber-band nudge when there is no space in that direction.</summary>
    public void Bounce(RECT r, int dir)
    {
        Begin(r);
        double amp = Math.Min(110, r.Width / 24.0);
        Animate(260, t =>
        {
            double off = amp * Math.Sin(Math.PI * t) * (1 - 0.3 * t);
            PresentDirect((int)Math.Round(-dir * off), before, 0, null);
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
        timeBeginPeriod(1);
        try
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                double beforeFlush = sw.Elapsed.TotalMilliseconds;
                if (DwmFlush() != 0) Thread.Sleep(8);
                else
                {
                    double flushMs = sw.Elapsed.TotalMilliseconds - beforeFlush;
                    if (flushMs < 0.4) Thread.Sleep(8);
                }
                double t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / Math.Max(1, durationMs));
                frame(t);
                if (t >= 1.0) break;
            }
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    static double EaseOut(double t) => 1 - Math.Pow(1 - t, 4);

    void PresentState()
    {
        int cx = lastCx == int.MinValue ? 0 : lastCx;
        int nx = lastNx == int.MinValue ? 0 : lastNx;
        PresentDirect(cx, before, nx, lastSide != 0 ? after : null);
    }

    void PresentDirect(int bx, Shot? b, int ax, Shot? a)
    {
        if (Handle == IntPtr.Zero || stage.Width <= 0 || stage.Height <= 0) return;
        int w = stage.Width, h = stage.Height;
        int b0 = b != null ? Math.Clamp(bx, 0, w) : w, b1 = b != null ? Math.Clamp(bx + b.W, 0, w) : w;
        int a0 = a != null ? Math.Clamp(ax, 0, w) : w, a1 = a != null ? Math.Clamp(ax + a.W, 0, w) : w;

        var dc = GetDC(Handle);
        if (b == null && a == null)
        {
            PatBlt(dc, 0, 0, w, h, BLACKNESS);
        }
        else if (b != null && a == null)
        {
            if (b0 > 0) PatBlt(dc, 0, 0, b0, h, BLACKNESS);
            if (b1 < w) PatBlt(dc, b1, 0, w - b1, h, BLACKNESS);
        }
        else if (a != null && b == null)
        {
            if (a0 > 0) PatBlt(dc, 0, 0, a0, h, BLACKNESS);
            if (a1 < w) PatBlt(dc, a1, 0, w - a1, h, BLACKNESS);
        }
        else
        {
            int l0 = Math.Min(b0, a0), l1 = l0 == b0 ? b1 : a1;
            int r0 = Math.Max(b0, a0), r1 = r0 == b0 ? b1 : a1;
            if (l0 > 0) PatBlt(dc, 0, 0, l0, h, BLACKNESS);
            if (r0 > l1) PatBlt(dc, l1, 0, r0 - l1, h, BLACKNESS);
            if (r1 < w) PatBlt(dc, r1, 0, w - r1, h, BLACKNESS);
        }

        surfaceHasPicture = b != null || a != null;
        if (b != null && b1 > b0)
        {
            int bh = Math.Min(h, b.H);
            BitBlt(dc, b0, 0, b1 - b0, bh, b.Dc, b0 - bx, 0, SRCCOPY);
            if (bh < h) PatBlt(dc, b0, bh, b1 - b0, h - bh, BLACKNESS);
        }
        if (a != null && a1 > a0)
        {
            int ah = Math.Min(h, a.H);
            BitBlt(dc, a0, 0, a1 - a0, ah, a.Dc, a0 - ax, 0, SRCCOPY);
            if (ah < h) PatBlt(dc, a0, ah, a1 - a0, h - ah, BLACKNESS);
        }
        ReleaseDC(Handle, dc);
    }

    void Cleanup()
    {
        before?.Dispose(); before = null;
        if (ownsAfter) after?.Dispose();
        after = null;
        ownsAfter = true;
        Unregister(ref curLive);
        Unregister(ref nextLive);
        lastCx = lastNx = lastSide = int.MinValue;
    }

    public void Dispose()
    {
        Cleanup();
        DestroyHandle();
    }
}
