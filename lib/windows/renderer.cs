using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;

// Small per-pixel-alpha desktop greeting rendered from a preprocessed RGBA atlas.
public sealed class DshProgressForm : Form {
    [StructLayout(LayoutKind.Sequential)] private struct BlendFunction {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }
    [StructLayout(LayoutKind.Sequential)] private struct PointNative { public int X, Y; public PointNative(int x, int y) { X=x; Y=y; } }
    [StructLayout(LayoutKind.Sequential)] private struct SizeNative { public int Width, Height; public SizeNative(int w, int h) { Width=w; Height=h; } }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfoHeader {
        public uint Size; public int Width, Height; public ushort Planes, BitCount; public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter; public uint ClrUsed, ClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo { public BitmapInfoHeader Header; public uint Colors; }

    [DllImport("user32.dll", SetLastError=true)] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr screenDc, ref PointNative dst, ref SizeNative size, IntPtr sourceDc, ref PointNative src, int colorKey, ref BlendFunction blend, int flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll", SetLastError=true)] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll", SetLastError=true)] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    private const int CanvasWidth = 380, CanvasHeight = 330;
    private const int MascotX = 86, MascotY = 48, MascotWidth = 272, MascotHeight = 306;
    private readonly float _scale;
    private readonly bool _dark;
    private readonly Bitmap _animationAtlas, _frame;
    private readonly int _frameWidth, _frameHeight, _frameColumns, _frameCount;
    private readonly double _framesPerSecond;
    private readonly Stopwatch _animationClock = new Stopwatch();
    private readonly Graphics _frameGraphics;
    private readonly Bitmap _bubbleArt, _portrait, _silhouette;
    private int _portraitIndex = -1;
    private readonly GraphicsPath _portraitClip = new GraphicsPath();
    private int _lastFrame = -1;
    private readonly System.Windows.Forms.Timer _animation;
    private readonly IntPtr _memoryDc, _dib, _dibBits, _previousObject;
    private bool _nativeReady;
    private bool _resourcesReleased;
    private bool _closing;
    private long _closingStartedMs = -1;
    private Point _anchorLocation;
    private bool _anchorLocationReady;
    private string _title, _stage;
    private int _shown;

    public string Title { get { return _title; } }
    public string Stage { get { return _stage; } }
    public float DpiScale { get { return _scale; } }

    public DshProgressForm(string title, string stage, string logoPath, string mascotPath) {
        _title = title ?? ""; _stage = stage ?? "";
        object theme = null;
        try { theme = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1); } catch { }
        _dark = theme is int && (int)theme == 0;
        using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero)) { _scale = screen.DpiX / 96f; }

        AnimationAsset asset = LoadAnimationAsset(mascotPath);
        _animationAtlas = asset.Atlas;
        _frameWidth = asset.FrameWidth; _frameHeight = asset.FrameHeight;
        _frameColumns = asset.Columns; _frameCount = asset.FrameCount; _framesPerSecond = asset.FramesPerSecond;
        _portrait = new Bitmap(_frameWidth, _frameHeight, PixelFormat.Format32bppPArgb);
        _silhouette = new Bitmap(_frameWidth, _frameHeight, PixelFormat.Format32bppPArgb);
        ClientSize = new Size(S(CanvasWidth), S(CanvasHeight));
        Text = _title;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = false;
        BackColor = Color.Magenta;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        _frame = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppPArgb);
        _frameGraphics = Graphics.FromImage(_frame);
        _frameGraphics.SmoothingMode = SmoothingMode.AntiAlias;
        _frameGraphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        _frameGraphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        _frameGraphics.CompositingQuality = CompositingQuality.HighSpeed;
        _bubbleArt = BuildBubbleArtwork();
        // Keep the ends of the cropped hair inside the moving wave.
        _portraitClip.AddLine(72, 40, 360, 40);
        _portraitClip.AddBezier(360, 40, 360, 198, 360, 219, 338, 251);
        _portraitClip.AddBezier(338, 251, 245, 292, 197, 278, 113, 264);
        _portraitClip.AddLine(113, 264, 72, 220);
        _portraitClip.CloseFigure();
        using (Matrix dpi = new Matrix()) {
            dpi.Scale(_scale, _scale);
            _portraitClip.Transform(dpi);
        }

        _memoryDc = CreateCompatibleDC(IntPtr.Zero);
        if (_memoryDc == IntPtr.Zero) throw new InvalidOperationException("Could not create layered-window memory DC.");
        BitmapInfo info = new BitmapInfo();
        info.Header.Size = (uint)Marshal.SizeOf(typeof(BitmapInfoHeader));
        info.Header.Width = ClientSize.Width; info.Header.Height = -ClientSize.Height;
        info.Header.Planes = 1; info.Header.BitCount = 32; info.Header.Compression = 0;
        _dib = CreateDIBSection(IntPtr.Zero, ref info, 0, out _dibBits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero || _dibBits == IntPtr.Zero) throw new InvalidOperationException("Could not create layered-window bitmap.");
        _previousObject = SelectObject(_memoryDc, _dib);

        _animation = new System.Windows.Forms.Timer();
        // Sample the clock more often than the 24 fps footage. A 50ms timer
        // skips hand positions, especially at the turn of the wave.
        _animation.Interval = 15;
        _animation.Tick += delegate {
            double time = _animationClock.Elapsed.TotalMilliseconds;
            if (FrameAt(time) != _lastFrame || time < 360 ||
                (_closing && time - _closingStartedMs >= 680))
                UpdateLayeredFrame(time);
            if (_closing && time - _closingStartedMs >= 960)
                _animation.Stop();
        };
        Shown += delegate { _animationClock.Start(); UpdateLayeredFrame(0); _animation.Start(); };
    }

    private int S(float value) { return (int)Math.Round(value * _scale); }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams {
        get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000; return cp; }
    }

    private static Bitmap LoadImage(string path) {
        if (String.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        using (MemoryStream ms = new MemoryStream(File.ReadAllBytes(path)))
        using (Image source = Image.FromStream(ms)) {
            Bitmap copy = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(copy)) {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(source, new Rectangle(0, 0, copy.Width, copy.Height));
            }
            return copy;
        }
    }

    private sealed class AnimationAsset {
        public Bitmap Atlas; public int FrameWidth, FrameHeight, Columns, FrameCount; public double FramesPerSecond;
    }
    private static int ManifestInt(Dictionary<string, object> data, string key) {
        object value;
        if (!data.TryGetValue(key, out value)) throw new InvalidDataException("Animation manifest is missing " + key + ".");
        return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }
    private static double ManifestDouble(Dictionary<string, object> data, string key) {
        object value;
        if (!data.TryGetValue(key, out value)) throw new InvalidDataException("Animation manifest is missing " + key + ".");
        return Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
    }
    private static AnimationAsset LoadAnimationAsset(string manifestPath) {
        if (String.IsNullOrEmpty(manifestPath) || !File.Exists(manifestPath))
            throw new FileNotFoundException("The goodbye animation manifest could not be found.", manifestPath);
        JavaScriptSerializer serializer = new JavaScriptSerializer();
        Dictionary<string, object> data = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(manifestPath));
        if (data == null) throw new InvalidDataException("The goodbye animation manifest is empty.");
        int version = ManifestInt(data, "version");
        int frameWidth = ManifestInt(data, "frameWidth"), frameHeight = ManifestInt(data, "frameHeight");
        int columns = ManifestInt(data, "columns"), frameCount = ManifestInt(data, "frameCount");
        double fps = ManifestDouble(data, "framesPerSecond");
        object atlasValue;
        if (!data.TryGetValue("atlas", out atlasValue) || !(atlasValue is string)) throw new InvalidDataException("Animation manifest has no atlas filename.");
        string atlasName = (string)atlasValue;
        if (version != 1 || frameWidth < 1 || frameWidth > 2048 || frameHeight < 1 || frameHeight > 2048 ||
            columns < 1 || columns > 64 || frameCount < 1 || frameCount > 240 ||
            Double.IsNaN(fps) || Double.IsInfinity(fps) || fps <= 0 || fps > 60)
            throw new InvalidDataException("Animation manifest values are outside supported bounds.");
        if (Path.IsPathRooted(atlasName) || !String.Equals(Path.GetFileName(atlasName), atlasName, StringComparison.Ordinal) ||
            String.IsNullOrWhiteSpace(atlasName) || !String.Equals(Path.GetExtension(atlasName), ".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Animation atlas must be a PNG filename in the manifest directory.");
        string atlasPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(manifestPath)) ?? "", atlasName);
        Bitmap atlas = LoadImage(atlasPath);
        if (atlas == null) throw new FileNotFoundException("The goodbye animation atlas could not be loaded.", atlasPath);
        int rows = (frameCount + columns - 1) / columns;
        if (atlas.Width != frameWidth * columns || atlas.Height != frameHeight * rows) {
            atlas.Dispose();
            throw new InvalidDataException("Animation atlas dimensions do not match manifest frame geometry.");
        }
        return new AnimationAsset { Atlas=atlas, FrameWidth=frameWidth, FrameHeight=frameHeight, Columns=columns, FrameCount=frameCount, FramesPerSecond=fps };
    }
    private int FrameAt(double elapsedMs) {
        long frame = (long)Math.Floor(elapsedMs * _framesPerSecond / 1000.0);
        // Begin just before the eyes open. The hand rises as the bubble appears.
        return (int)((frame + _frameCount - Math.Min(4, _frameCount)) % _frameCount);
    }

    private Bitmap Portrait(int index) {
        if (index == _portraitIndex) return _portrait;
        // Compose the rim at source resolution. Only one video frame is
        // processed per change, regardless of display DPI or fade refreshes.
        Rectangle cell = new Rectangle((index % _frameColumns) * _frameWidth,
            (index / _frameColumns) * _frameHeight, _frameWidth, _frameHeight);
        Rectangle local = new Rectangle(0, 0, _frameWidth, _frameHeight);
        // GDI+ applies ImageAttributes to the full source before cropping.
        // Isolate one cell first so it never tints the entire 2560px atlas.
        using (Graphics raw = Graphics.FromImage(_portrait)) {
            raw.CompositingMode = CompositingMode.SourceCopy;
            raw.DrawImage(_animationAtlas, local, cell, GraphicsUnit.Pixel);
        }
        using (Graphics g = Graphics.FromImage(_silhouette))
        using (ImageAttributes tint = new ImageAttributes()) {
            ColorMatrix white = new ColorMatrix();
            white.Matrix00 = white.Matrix11 = white.Matrix22 = 0;
            white.Matrix40 = .94f; white.Matrix41 = .99f; white.Matrix42 = 1;
            white.Matrix33 = .78f;
            tint.SetColorMatrix(white);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(_portrait, local, 0, 0, local.Width, local.Height, GraphicsUnit.Pixel, tint);
        }
        using (Graphics g = Graphics.FromImage(_portrait)) {
            g.Clear(Color.Transparent);
            for (int i = 0; i < 8; i++) {
                double angle = Math.PI * i / 4;
                g.DrawImageUnscaled(_silhouette, (int)Math.Round(3*Math.Cos(angle)), (int)Math.Round(3*Math.Sin(angle)));
            }
            g.DrawImage(_animationAtlas, local, cell, GraphicsUnit.Pixel);
        }
        _portraitIndex = index;
        return _portrait;
    }

    // Draw in logical pixels. Static artwork is cached at the monitor's DPI.
    private static void Spark(Graphics g, float x, float y, float r, Color color) {
        float w = r * .78f, h = r * .23f;
        using (GraphicsPath p = new GraphicsPath())
        using (SolidBrush brush = new SolidBrush(color)) {
            p.AddBezier(x,y-r, x+h,y-h, x+h,y-h, x+w,y);
            p.AddBezier(x+w,y, x+h,y+h, x+h,y+h, x,y+r);
            p.AddBezier(x,y+r, x-h,y+h, x-h,y+h, x-w,y);
            p.AddBezier(x-w,y, x-h,y-h, x-h,y-h, x,y-r);
            g.FillPath(brush, p);
        }
    }

    // Rounded strokes keep 再见 legible even when the host has no CJK fonts.
    private static void GoodbyeLettering(Graphics g, Color ink) {
        using (Pen p = new Pen(ink, 3.25f)) {
            p.StartCap = p.EndCap = LineCap.Round;
            p.LineJoin = LineJoin.Round;
            g.DrawLine(p, 2,2, 26,2);
            g.DrawLine(p, 4,9, 4,27);
            g.DrawLines(p, new PointF[] { new PointF(4,9), new PointF(24,9), new PointF(24,24) });
            g.DrawBezier(p, 24,24, 24,27, 23,27, 20,26.5f);
            g.DrawLine(p, 14,3, 14,20);
            g.DrawLine(p, 5,15, 23,15);
            g.DrawLine(p, 1,21, 27,21);
            g.DrawLines(p, new PointF[] { new PointF(38,17), new PointF(38,3), new PointF(57,3), new PointF(57,17) });
            g.DrawBezier(p, 47.5f,9, 47.5f,19, 45,23, 35,27);
            g.DrawBezier(p, 50,17, 50,25, 49,26, 54,26);
            g.DrawBezier(p, 54,26, 60,26, 60,26, 60,22);
        }
    }

    private Bitmap BuildBubbleArtwork() {
        Bitmap art = new Bitmap(S(160), S(110), PixelFormat.Format32bppPArgb);
        using (Graphics g = Graphics.FromImage(art))
        using (GraphicsPath p = new GraphicsPath()) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(_scale, _scale);
            g.TranslateTransform(80, 49);
            g.RotateTransform(-7);
            g.TranslateTransform(-80, -49);
            p.AddBezier(19,49, 19,25, 42,13, 79,13);
            p.AddBezier(79,13, 118,13, 141,25, 141,49);
            p.AddBezier(141,49, 141,61, 134,70, 122,76);
            p.AddBezier(122,76, 122,82, 126,88, 131,92);
            p.AddBezier(131,92, 132,94, 130,95, 128,95);
            p.AddBezier(128,95, 115,94, 105,88, 100,83);
            p.AddBezier(100,83, 94,84, 86,85, 79,85);
            p.AddBezier(79,85, 42,85, 19,73, 19,49);
            p.CloseFigure();
            GraphicsState state = g.Save();
            g.TranslateTransform(0, 4);
            for (int i=16; i>0; i-=2) {
                using (Pen shadow = new Pen(Color.FromArgb(6, 18, 45, 100), i)) {
                    shadow.LineJoin = LineJoin.Round;
                    g.DrawPath(shadow, p);
                }
            }
            g.Restore(state);
            Color top = _dark ? Color.FromArgb(53,80,132) : Color.FromArgb(255,254,249);
            Color bottom = _dark ? Color.FromArgb(20,39,87) : Color.FromArgb(227,246,255);
            using (LinearGradientBrush fill = new LinearGradientBrush(new Point(80,12), new Point(80,98), top, bottom))
            using (Pen rim = new Pen(_dark ? Color.FromArgb(146,190,249) : Color.White, 2.6f))
            using (Pen edge = new Pen(Color.FromArgb(_dark ? 75 : 90, 61,114,191), 1)) {
                g.FillPath(fill,p);
                g.DrawPath(rim,p);
                g.DrawPath(edge,p);
            }
            g.TranslateTransform(49, 34);
            GoodbyeLettering(g, _dark ? Color.FromArgb(244,252,255) : Color.FromArgb(36,67,129));
        }
        return art;
    }

    private static void DrawSea(Graphics g, double phase) {
        float swell = (float)Math.Sin(phase) * 3;
        float crest = (float)Math.Cos(phase) * 3;
        using (GraphicsPath wave = new GraphicsPath())
        using (GraphicsPath curl = new GraphicsPath()) {
            // Crest, foam and reflection travel with a small phase difference.
            wave.AddBezier(83,244+swell, 108,269, 119,243+swell, 156,252+swell);
            wave.AddBezier(156,252+swell, 202,264+swell, 221,273+crest, 271,257+crest);
            wave.AddBezier(271,257+crest, 307,242+crest, 339,234-swell, 362,244-swell);
            wave.AddBezier(362,244-swell, 339,244-swell, 353,267, 318,276);
            wave.AddBezier(318,276, 341,264, 341,253-crest, 331,259-crest);
            wave.AddBezier(331,259-crest, 284,292-crest, 233,308, 169,282);
            wave.AddBezier(169,282, 128,267, 91,285, 83,244+swell);
            wave.CloseFigure();
            using (LinearGradientBrush blue = new LinearGradientBrush(new Point(209,234), new Point(209,298),
                       Color.FromArgb(179,251,255), Color.FromArgb(29,99,214)))
            using (Pen foam = new Pen(Color.FromArgb(247,254,255), 2.8f)) {
                foam.LineJoin = LineJoin.Round;
                g.FillPath(blue,wave);
                g.DrawPath(foam,wave);
            }
            curl.AddBezier(102,262, 143,246+swell, 169,282, 233,277+crest);
            curl.AddBezier(233,277+crest, 292,273+crest, 309,242-swell, 345,245-swell);
            curl.AddBezier(345,245-swell, 307,248-swell, 291,283, 229,289+crest);
            curl.AddBezier(229,289+crest, 178,294, 139,257+swell, 102,262);
            using (SolidBrush wash = new SolidBrush(Color.FromArgb(173,126,238,253)))
                g.FillPath(wash,curl);
            using (Pen glint = new Pen(Color.FromArgb(242,255,252,237),1.7f)) {
                glint.StartCap = glint.EndCap = LineCap.Round;
                g.DrawBezier(glint,127,260+swell, 155,258+swell, 174,275, 208,279+crest);
                g.DrawBezier(glint,253,271+crest, 280,265+crest, 291,254-swell, 310,252-swell);
            }
        }
        Color foamWhite = Color.FromArgb(247,255,255);
        Spark(g, 288+crest,266-swell, 6+crest, foamWhite);
        Spark(g, 146+swell,265+swell, 4-crest*.6f, foamWhite);
        using (SolidBrush spray = new SolidBrush(Color.FromArgb(80,192,249)))
        using (Pen outline = new Pen(foamWhite, 1.4f)) {
            float lift = (float)Math.Sin(phase*2);
            RectangleF a = new RectangleF(97,233+lift*3,8,9);
            RectangleF b = new RectangleF(349,220-lift*4,6,6);
            g.FillEllipse(spray,a); g.DrawEllipse(outline,a);
            g.FillEllipse(spray,b); g.DrawEllipse(outline,b);
        }
    }

    private void RenderScene(int frameIndex, double elapsedMs, float leave) {
        _frameGraphics.Clear(Color.Transparent);
        int index = Math.Max(0, Math.Min(_frameCount - 1, frameIndex));
        double phase = 2 * Math.PI * index / _frameCount;
        // Slip behind the waterline on departure, without changing proportions.
        Rectangle target = new Rectangle(S(MascotX), S(MascotY+17*leave), S(MascotWidth), S(MascotHeight));
        GraphicsState state = _frameGraphics.Save();
        _frameGraphics.SetClip(_portraitClip);
        _frameGraphics.DrawImage(Portrait(index), target);
        _frameGraphics.ResetClip();
        _frameGraphics.ScaleTransform(_scale, _scale);
        DrawSea(_frameGraphics, phase);
        Color honey = Color.FromArgb(255,189,76);
        float shine = (float)Math.Sin(phase * 2);
        Spark(_frameGraphics, 151,61, 9 + shine*2, honey);
        Spark(_frameGraphics, 318,107, 6 - shine*2, honey);
        using (Pen ray = new Pen(honey, 3.4f)) {
            ray.StartCap = ray.EndCap = LineCap.Round;
            _frameGraphics.DrawLine(ray, 90+shine*2,193, 96,200);
            _frameGraphics.DrawLine(ray, 78+shine*3,210, 91,212);
        }
        _frameGraphics.Restore(state);

        // The speech bubble opens from the tip. Never deform the character.
        float enter = (float)Math.Max(0, Math.Min(1, (elapsedMs-60) / 280));
        float scale = (1 - (1-enter)*(1-enter)*(1-2.4f*enter)) * (1 - .14f*leave);
        if (scale > .01f) {
            if (scale == 1)
                _frameGraphics.DrawImageUnscaled(_bubbleArt, S(-4), S(66));
            else
                _frameGraphics.DrawImage(_bubbleArt, new RectangleF(S(-4)+S(134)*(1-scale), S(66)+S(86)*(1-scale),
                    _bubbleArt.Width*scale, _bubbleArt.Height*scale));
        }
    }

    public void ExportFrameForTesting(string path, int frameIndex) {
        RenderScene(frameIndex, 400, 0);
        _frame.Save(path, ImageFormat.Png);
    }

    public void ExportTimeForTesting(string path, double elapsedMs, double closingStartedMs) {
        float offset;
        float opacity = ComputeTransition(elapsedMs, closingStartedMs, out offset);
        RenderScene(FrameAt(elapsedMs), elapsedMs, Departure(elapsedMs, closingStartedMs));
        using (Bitmap result = new Bitmap(_frame.Width, _frame.Height, PixelFormat.Format32bppPArgb))
        using (Graphics g = Graphics.FromImage(result))
        using (ImageAttributes fade = new ImageAttributes()) {
            ColorMatrix m = new ColorMatrix();
            m.Matrix33 = opacity;
            fade.SetColorMatrix(m);
            Rectangle rect = new Rectangle(0, S(offset), _frame.Width, _frame.Height);
            g.DrawImage(_frame, rect, 0, 0, _frame.Width, _frame.Height, GraphicsUnit.Pixel, fade);
            result.Save(path, ImageFormat.Png);
        }
    }

    private static float Departure(double elapsed, double closingStartedMs) {
        if (closingStartedMs < 0) return 0;
        float t = (float)Math.Max(0, Math.Min(1, (elapsed - closingStartedMs - 680.0) / 230.0));
        return t * t * (3f - 2f * t);
    }

    private static float ComputeTransition(double elapsed, double closingStartedMs, out float verticalOffset) {
        float enter = (float)Math.Max(0.0, Math.Min(1.0, elapsed / 200.0));
        enter = enter * enter * (3f - 2f * enter);
        // Keep the first shown frame faintly visible so READY never precedes
        // an actually visible HWND; the remaining opacity eases in over 200ms.
        float opacity = 0.12f + 0.88f * enter;
        verticalOffset = 6f * (1f - enter);
        float leave = Departure(elapsed, closingStartedMs);
        verticalOffset -= 4f * leave;
        return Math.Min(opacity, 1f - leave);
    }
    public static float GetTransitionForTesting(double elapsedMs, double closingStartedMs, out float verticalOffset) {
        return ComputeTransition(elapsedMs, closingStartedMs, out verticalOffset);
    }
    private void UpdateLayeredFrame(double elapsedMs) {
        if (!IsHandleCreated || IsDisposed) return;
        int frameIndex = FrameAt(elapsedMs);
        float verticalOffset;
        float opacity = ComputeTransition(elapsedMs, _closingStartedMs, out verticalOffset);
        RenderScene(frameIndex, elapsedMs, Departure(elapsedMs, _closingStartedMs));
        _lastFrame = frameIndex;
        BitmapData data = _frame.LockBits(new Rectangle(0, 0, _frame.Width, _frame.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try {
            byte[] row = new byte[_frame.Width * 4];
            for (int y=0;y<_frame.Height;y++) {
                IntPtr source = IntPtr.Add(data.Scan0, y * data.Stride);
                Marshal.Copy(source, row, 0, row.Length);
                Marshal.Copy(row, 0, IntPtr.Add(_dibBits, y * _frame.Width * 4), row.Length);
            }
        } finally { _frame.UnlockBits(data); }
        IntPtr screen = GetDC(IntPtr.Zero);
        try {
            int anchorX = _anchorLocationReady ? _anchorLocation.X : Left;
            int anchorY = _anchorLocationReady ? _anchorLocation.Y : Top;
            PointNative destination = new PointNative(anchorX, anchorY + S(verticalOffset)), source = new PointNative(0, 0);
            SizeNative size = new SizeNative(_frame.Width, _frame.Height);
            BlendFunction blend = new BlendFunction(); blend.BlendOp=0; blend.BlendFlags=0; blend.SourceConstantAlpha=(byte)Math.Max(0, Math.Min(255, (int)Math.Round(opacity*255f))); blend.AlphaFormat=1;
            _nativeReady = UpdateLayeredWindow(Handle, screen, ref destination, ref size, _memoryDc, ref source, 0, ref blend, 2);
            if (!_nativeReady) throw new InvalidOperationException("UpdateLayeredWindow failed: " + Marshal.GetLastWin32Error());
        } finally { ReleaseDC(IntPtr.Zero, screen); }
    }

    protected override void OnLoad(EventArgs e) {
        base.OnLoad(e);
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.X + (area.Width-Width)/2, area.Y + (area.Height-Height)/2);
        _anchorLocation = Location; _anchorLocationReady = true;
        UpdateLayeredFrame(0);
    }
    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    public void SetProgress(int percent, string stage) {
        _shown = Math.Max(0, Math.Min(100, percent));
        _stage = stage ?? "";
        if (_shown >= 100 && !_closing) {
            _closing = true;
            _closingStartedMs = _animationClock.IsRunning ? (long)_animationClock.Elapsed.TotalMilliseconds : 0;
        }
        // Keep lifecycle/test state observable through the HWND title only.
        Text = _stage;
    }

    protected override void Dispose(bool disposing) {
        if (disposing && !_resourcesReleased) {
            _resourcesReleased = true;
            if (_animation != null) { _animation.Stop(); _animation.Dispose(); }
            if (_frameGraphics != null) _frameGraphics.Dispose();
            if (_frame != null) _frame.Dispose();
            if (_animationAtlas != null) _animationAtlas.Dispose();
            if (_portrait != null) _portrait.Dispose();
            if (_silhouette != null) _silhouette.Dispose();
            if (_bubbleArt != null) _bubbleArt.Dispose();
            _portraitClip.Dispose();
            if (_memoryDc != IntPtr.Zero) {
                if (_previousObject != IntPtr.Zero) SelectObject(_memoryDc, _previousObject);
                if (_dib != IntPtr.Zero) DeleteObject(_dib);
                DeleteDC(_memoryDc);
            }
        }
        base.Dispose(disposing);
    }
}

public static class DshProgress {
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    private static DshProgressForm _form;
    private static Thread _thread;
    private static readonly object _lock = new object();
    private static readonly ManualResetEvent _ready = new ManualResetEvent(false);
    private static string _failure = "";
    public static string Failure { get { return _failure; } }
    public static Task<string> ReadCommandAsync() { return Task.Factory.StartNew<string>(() => Console.In.ReadLine()); }

    public static bool Show(string title, string stage, string logoPath) {
        return Show(title, stage, logoPath, Path.Combine(Path.GetDirectoryName(logoPath) ?? "", "video-goodbye", "animation.json"), true);
    }
    public static bool Show(string title, string stage, string logoPath, bool staticMascot) {
        return Show(title, stage, logoPath, Path.Combine(Path.GetDirectoryName(logoPath) ?? "", "video-goodbye", "animation.json"), true);
    }
    public static bool Show(string title, string stage, string logoPath, string mascotPath, bool staticMascot) {
        lock (_lock) {
            if (_thread != null && _thread.IsAlive) return _form != null;
            _thread = null; _form = null; _failure = ""; _ready.Reset();
            _thread = new Thread(delegate() {
                DshProgressForm form = null;
                try {
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
                    try { SetProcessDPIAware(); } catch { }
                    Application.EnableVisualStyles();
                    form = new DshProgressForm(title, stage, logoPath, mascotPath);
                    IntPtr handle = form.Handle;
                    _form = form;
                    form.Shown += delegate(object sender, EventArgs args) {
                        try { form.BeginInvoke((MethodInvoker)delegate() { _ready.Set(); }); }
                        catch (InvalidOperationException) { }
                    };
                    Application.Run(form);
                } catch (Exception ex) {
                    _failure = ex.ToString(); _ready.Set();
                } finally {
                    if (form != null && !form.IsDisposed) form.Dispose();
                }
            });
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.IsBackground = true;
            _thread.Start();
        }
        return _ready.WaitOne(4500) && _form != null && String.IsNullOrEmpty(_failure);
    }
    public static void SetStage(int percent, string stage) {
        DshProgressForm form; lock (_lock) { form = _form; }
        if (form == null || form.IsDisposed) return;
        try { form.BeginInvoke((MethodInvoker)delegate { form.SetProgress(percent, stage); }); } catch (InvalidOperationException) { }
    }
    public static void Close() {
        DshProgressForm form; Thread thread;
        lock (_lock) { form = _form; thread = _thread; _form = null; }
        if (form != null && !form.IsDisposed) {
            try { form.BeginInvoke((MethodInvoker)delegate { form.Close(); }); } catch (InvalidOperationException) { }
        }
        if (thread != null && thread != Thread.CurrentThread && thread.Join(3000))
            lock (_lock) { if (_thread == thread) { _thread = null; _form = null; } }
    }
}
