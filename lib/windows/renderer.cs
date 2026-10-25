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
    private const int MascotX = 100, MascotY = 28, MascotWidth = 266, MascotHeight = 300;
    private readonly float _scale;
    private readonly bool _dark;
    private readonly Bitmap _animationAtlas, _frame;
    private readonly int _frameWidth, _frameHeight, _frameColumns, _frameCount;
    private readonly double _framesPerSecond;
    private readonly Stopwatch _animationClock = new Stopwatch();
    private readonly Graphics _frameGraphics;
    private readonly Bitmap _bubbleArt;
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
    private readonly Color _bubbleFill, _bubbleEdge, _bubbleInk;

    public string Title { get { return _title; } }
    public string Stage { get { return _stage; } }
    public float DpiScale { get { return _scale; } }

    public DshProgressForm(string title, string stage, string logoPath, string mascotPath) {
        _title = title ?? ""; _stage = stage ?? "";
        object theme = null;
        try { theme = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1); } catch { }
        _dark = theme is int && (int)theme == 0;
        _bubbleFill = _dark ? Color.FromArgb(244, 35, 39, 48) : Color.FromArgb(246, 255, 255, 255);
        _bubbleEdge = _dark ? Color.FromArgb(58, 174, 190, 218) : Color.FromArgb(52, 100, 126, 165);
        _bubbleInk = _dark ? Color.FromArgb(235, 225, 231, 241) : Color.FromArgb(230, 63, 77, 96);
        using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero)) { _scale = screen.DpiX / 96f; }

        AnimationAsset asset = LoadAnimationAsset(mascotPath);
        _animationAtlas = asset.Atlas;
        _frameWidth = asset.FrameWidth; _frameHeight = asset.FrameHeight;
        _frameColumns = asset.Columns; _frameCount = asset.FrameCount; _framesPerSecond = asset.FramesPerSecond;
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
        _frameGraphics.CompositingQuality = CompositingQuality.HighQuality;
        _bubbleArt = BuildBubbleArtwork();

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
        _animation.Interval = 50; // 20 fps; all scene elements are cached.
        _animation.Tick += delegate {
            UpdateLayeredFrame(CurrentFrameIndex(), false);
            if (_closing && _closingStartedMs >= 0 && _animationClock.ElapsedMilliseconds - _closingStartedMs >= 960)
                _animation.Stop();
        };
        Shown += delegate { _animationClock.Start(); UpdateLayeredFrame(CurrentFrameIndex(), false); _animation.Start(); };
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
    private int CurrentFrameIndex() {
        if (!_animationClock.IsRunning) return 0;
        long frame = (long)Math.Floor(_animationClock.Elapsed.TotalSeconds * _framesPerSecond);
        return (int)(frame % _frameCount);
    }

    private GraphicsPath CreateBubblePath(float x, float y) {
        float w=S(110), h=S(50), r=S(19);
        GraphicsPath path = new GraphicsPath();
        path.StartFigure();
        path.AddArc(x, y, r*2, r*2, 180, 90);
        path.AddLine(x+r, y, x+w-r, y);
        path.AddArc(x+w-r*2, y, r*2, r*2, 270, 90);
        path.AddLine(x+w, y+r, x+w, y+h-r);
        path.AddArc(x+w-r*2, y+h-r*2, r*2, r*2, 0, 72);
        path.AddBezier(x+w-r*0.3f, y+h-r*0.15f, S(147), S(154), S(157), S(160), S(164), S(163));
        path.AddBezier(S(164), S(163), S(154), S(160), S(144), S(151), x+w-S(22), y+h-S(4));
        path.AddLine(x+w-S(22), y+h-S(4), x+r, y+h);
        path.AddArc(x, y+h-r*2, r*2, r*2, 90, 90);
        path.AddLine(x, y+h-r, x, y+r);
        path.CloseFigure();
        return path;
    }

    private Bitmap BuildBubbleArtwork() {
        Bitmap art = new Bitmap(S(CanvasWidth), S(CanvasHeight), PixelFormat.Format32bppPArgb);
        using (Graphics g = Graphics.FromImage(art)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            float x=S(30), y=S(104);
            using (GraphicsPath path = CreateBubblePath(x, y)) {
                using (GraphicsPath shadow3 = (GraphicsPath)path.Clone())
                using (GraphicsPath shadow2 = (GraphicsPath)path.Clone())
                using (GraphicsPath shadow1 = (GraphicsPath)path.Clone())
                using (SolidBrush shade3 = new SolidBrush(Color.FromArgb(_dark ? 9 : 7, 18, 30, 48)))
                using (SolidBrush shade2 = new SolidBrush(Color.FromArgb(_dark ? 13 : 10, 18, 30, 48)))
                using (SolidBrush shade1 = new SolidBrush(Color.FromArgb(_dark ? 17 : 13, 18, 30, 48))) {
                    using (Matrix m = new Matrix()) { m.Translate(0, S(3)); shadow3.Transform(m); }
                    using (Matrix m = new Matrix()) { m.Translate(0, S(2)); shadow2.Transform(m); }
                    using (Matrix m = new Matrix()) { m.Translate(0, S(1)); shadow1.Transform(m); }
                    g.FillPath(shade3, shadow3); g.FillPath(shade2, shadow2); g.FillPath(shade1, shadow1);
                }
                using (SolidBrush fill = new SolidBrush(_bubbleFill))
                using (Pen edge = new Pen(_bubbleEdge, Math.Max(1f, S(0.85f)))) {
                    edge.LineJoin = LineJoin.Round; edge.StartCap = LineCap.Round; edge.EndCap = LineCap.Round;
                    g.FillPath(fill, path); g.DrawPath(edge, path);
                }
            }
            using (Font font = new Font("Microsoft YaHei UI", S(20.5f), FontStyle.Regular, GraphicsUnit.Pixel))
            using (SolidBrush ink = new SolidBrush(_bubbleInk))
            using (StringFormat format = new StringFormat()) {
                format.Alignment = StringAlignment.Center; format.LineAlignment = StringAlignment.Center;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.DrawString("再见", font, ink, new RectangleF(S(34), S(108), S(102), S(42)), format);
            }
        }
        return art;
    }

    private void RenderScene(int frameIndex) {
        _frameGraphics.Clear(Color.Transparent);
        Rectangle mascotRect = new Rectangle(S(MascotX), S(MascotY), S(MascotWidth), S(MascotHeight));
        int index = Math.Max(0, Math.Min(_frameCount - 1, frameIndex));
        Rectangle source = new Rectangle((index % _frameColumns) * _frameWidth,
            (index / _frameColumns) * _frameHeight, _frameWidth, _frameHeight);
        _frameGraphics.DrawImage(_animationAtlas, mascotRect, source, GraphicsUnit.Pixel);
        _frameGraphics.DrawImageUnscaled(_bubbleArt, 0, 0);
    }

    public void ExportFrameForTesting(string path, int frameIndex, bool fullyVisible) {
        RenderScene(frameIndex);
        if (!fullyVisible) {
            float offset;
            float opacity = CurrentOpacity(out offset);
            BitmapData data = _frame.LockBits(new Rectangle(0,0,_frame.Width,_frame.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
            try {
                byte[] row = new byte[_frame.Width*4];
                for (int y=0;y<_frame.Height;y++) {
                    IntPtr rowPtr = IntPtr.Add(data.Scan0,y*data.Stride); Marshal.Copy(rowPtr,row,0,row.Length);
                    for (int x=0;x<row.Length;x++) row[x]=(byte)Math.Max(0,Math.Min(255,(int)Math.Round(row[x]*opacity)));
                    Marshal.Copy(row,0,rowPtr,row.Length);
                }
            } finally { _frame.UnlockBits(data); }
        }
        _frame.Save(path, ImageFormat.Png);
    }

    public void ExportFrameForTesting(string path, int frameIndex) { ExportFrameForTesting(path, frameIndex, true); }

    private static float ComputeTransition(double elapsed, double closingStartedMs, out float verticalOffset) {
        float enter = (float)Math.Max(0.0, Math.Min(1.0, elapsed / 200.0));
        enter = enter * enter * (3f - 2f * enter);
        // Keep the first shown frame faintly visible so READY never precedes
        // an actually visible HWND; the remaining opacity eases in over 200ms.
        float opacity = 0.12f + 0.88f * enter;
        verticalOffset = 6f * (1f - enter);
        if (closingStartedMs >= 0) {
            double sinceClose = elapsed - closingStartedMs;
            float leave = (float)Math.Max(0.0, Math.Min(1.0, (sinceClose - 680.0) / 230.0));
            leave = leave * leave * (3f - 2f * leave);
            opacity = Math.Min(opacity, 1f - leave);
            verticalOffset -= 4f * leave;
        }
        return opacity;
    }
    public static float GetTransitionForTesting(double elapsedMs, double closingStartedMs, out float verticalOffset) {
        return ComputeTransition(elapsedMs, closingStartedMs, out verticalOffset);
    }
    private float CurrentOpacity(out float verticalOffset) {
        double elapsed = _animationClock.IsRunning ? _animationClock.Elapsed.TotalMilliseconds : 0;
        return ComputeTransition(elapsed, _closing ? _closingStartedMs : -1, out verticalOffset);
    }

    private void UpdateLayeredFrame(int frameIndex, bool fullyVisible) {
        if (!IsHandleCreated || IsDisposed) return;
        float verticalOffset = 0f;
        float opacity = fullyVisible ? 1f : CurrentOpacity(out verticalOffset);
        RenderScene(frameIndex);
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
        UpdateLayeredFrame(CurrentFrameIndex(), false);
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
            if (_bubbleArt != null) _bubbleArt.Dispose();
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
