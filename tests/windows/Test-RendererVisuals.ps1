[CmdletBinding()]
param([switch]$KeepFrames)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Web.Extensions
$webExtensionsPath = ([AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -eq 'System.Web.Extensions' } | Select-Object -First 1).Location
if (-not $webExtensionsPath) { throw 'Could not resolve the loaded System.Web.Extensions assembly path.' }

$rendererPath = Join-Path $PSScriptRoot '..\..\lib\windows\renderer.cs'
$assetRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..\lib\windows')).Path
$artifactDir = Join-Path $PSScriptRoot 'artifacts'
New-Item -ItemType Directory -Path $artifactDir -Force | Out-Null
$source = [IO.File]::ReadAllText((Resolve-Path $rendererPath).Path, [Text.Encoding]::UTF8)
$themePattern = '(?s)object theme = null;\s*try \{ theme = Microsoft\.Win32\.Registry\.GetValue\(.*?\); \} catch \{ \}'
$source = [regex]::Replace($source, $themePattern, 'object theme = DshRendererVisualQaConfig.Dark ? (object)0 : (object)1;', 1)
$source = $source.Replace('using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero)) { _scale = screen.DpiX / 96f; }', 'using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero)) { _scale = DshRendererVisualQaConfig.Scale; }')
if ($source -match 'Registry\.GetValue|Graphics.FromHwnd\(IntPtr.Zero\).*DpiX') { throw 'The visual QA renderer did not replace live theme/DPI reads.' }
$source = $source.Replace('DshProgressForm', 'DshRendererVisualQaForm_Eval')
$source = $source.Replace('DshProgress', 'DshRendererVisualQaProgress_Eval')
$qaPrefix = @'
public static class DshRendererVisualQaConfig { public static bool Dark; public static float Scale; }
'@
$qaDriver = @'
public static class DshRendererVisualQaDriver {
    public static void ValidateTransitions() {
        float offset;
        float start=DshRendererVisualQaForm_Eval.GetTransitionForTesting(0,-1,out offset);
        if (Math.Abs(start-0.12f)>0.01f || Math.Abs(offset-6f)>0.1f) throw new InvalidOperationException("Entrance must start faint and six logical pixels low.");
        float middle=DshRendererVisualQaForm_Eval.GetTransitionForTesting(100,-1,out offset);
        if (Math.Abs(middle-0.56f)>0.02f || Math.Abs(offset-3f)>0.1f) throw new InvalidOperationException("Entrance midpoint easing is incorrect.");
        float shown=DshRendererVisualQaForm_Eval.GetTransitionForTesting(200,-1,out offset);
        if (Math.Abs(shown-1f)>0.001f || Math.Abs(offset)>0.1f) throw new InvalidOperationException("Entrance should settle at 200ms.");
        float held=DshRendererVisualQaForm_Eval.GetTransitionForTesting(1080,400,out offset);
        if (Math.Abs(held-1f)>0.001f) throw new InvalidOperationException("Exit should hold for 680ms.");
        float fading=DshRendererVisualQaForm_Eval.GetTransitionForTesting(1195,400,out offset);
        if (Math.Abs(fading-0.5f)>0.03f || Math.Abs(offset+2f)>0.2f) throw new InvalidOperationException("Exit should smoothly fade and lift over 230ms.");
        float gone=DshRendererVisualQaForm_Eval.GetTransitionForTesting(1310,400,out offset);
        if (Math.Abs(gone)>0.001f || Math.Abs(offset+4f)>0.1f) throw new InvalidOperationException("Exit fade should finish at 910ms.");
    }
    public static void Render(bool dark, float scale, string manifest, string output, int frameIndex) {
        DshRendererVisualQaConfig.Dark = dark;
        DshRendererVisualQaConfig.Scale = scale;
        Exception failure = null;
        Thread thread = new Thread(delegate() {
            DshRendererVisualQaForm_Eval form = null;
            try {
                form = new DshRendererVisualQaForm_Eval("DeepSeek Harness", "再见", "", manifest);
                if (form.ClientSize.Width != (int)Math.Round(380f * scale) ||
                    form.ClientSize.Height != (int)Math.Round(330f * scale))
                    throw new InvalidOperationException("Unexpected scaled form dimensions: " + form.ClientSize);
                if (frameIndex == 0) {
                    form.ExportTimeForTesting(output, 0, -1);
                    using (Bitmap intro = new Bitmap(output)) {
                        if (intro.GetPixel((int)(65*scale), (int)(115*scale)).A != 0 ||
                            intro.GetPixel((int)(220*scale), (int)(157*scale)).A < 10)
                            throw new InvalidOperationException("The mascot must appear before the bubble.");
                    }
                    form.ExportTimeForTesting(output, 1250, 300);
                    using (Bitmap end = new Bitmap(output)) {
                        if (end.GetPixel((int)(220*scale), (int)(157*scale)).A != 0 ||
                            end.GetPixel((int)(65*scale), (int)(115*scale)).A != 0 ||
                            end.GetPixel((int)(220*scale), (int)(278*scale)).A != 0)
                            throw new InvalidOperationException("The mascot, water and bubble must fade together.");
                    }
                }
                form.ExportFrameForTesting(output, frameIndex);
                using (Bitmap bitmap = new Bitmap(output)) {
                    if (bitmap.GetPixel(0, 0).A != 0 || bitmap.GetPixel(bitmap.Width-1, bitmap.Height-1).A != 0)
                        throw new InvalidOperationException("Window corners must remain fully transparent.");
                    int opaqueMascot = 0, bubbleInk = 0;
                    Rectangle mascotBounds = new Rectangle((int)(165*scale), (int)(125*scale), (int)(100*scale), (int)(110*scale));
                    Rectangle bubble = new Rectangle((int)(39*scale), (int)(94*scale), (int)(75*scale), (int)(42*scale));
                    for (int y=mascotBounds.Top; y<Math.Min(bitmap.Height,mascotBounds.Bottom); y+=2)
                        for (int x=mascotBounds.Left; x<Math.Min(bitmap.Width,mascotBounds.Right); x+=2)
                            if (bitmap.GetPixel(x,y).A > 220) opaqueMascot++;
                    for (int y=bubble.Top; y<Math.Min(bitmap.Height,bubble.Bottom); y+=1)
                        for (int x=bubble.Left; x<Math.Min(bitmap.Width,bubble.Right); x+=1) {
                            Color c = bitmap.GetPixel(x,y);
                            if (c.A > 220 && (dark ? c.R > 205 : c.R < 95)) bubbleInk++;
                        }
                    if (opaqueMascot < 2000*scale*scale) throw new InvalidOperationException("Mascot is missing or cropped.");
                    if (bubbleInk < 260*scale*scale) throw new InvalidOperationException("Goodbye lettering has insufficient contrast.");
                    Color water = bitmap.GetPixel((int)(220*scale), (int)(278*scale));
                    if (water.A < 245 || water.B < 175 || water.R > 190)
                        throw new InvalidOperationException("Missing foreground wave.");
                    for (int y=(int)(264*scale); y<(int)(283*scale); y++)
                        for (int x=(int)(325*scale); x<(int)(355*scale); x++) {
                            Color c = bitmap.GetPixel(x,y);
                            if (c.A > 100 && c.B < 160)
                                throw new InvalidOperationException("Cropped hair visible through the crest.");
                        }
                }
            } catch (Exception ex) { failure = ex; }
            finally { if (form != null) form.Dispose(); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failure != null) throw new InvalidOperationException("Visual QA failed.", failure);
    }
    public static void CompareAnimationFrames(string first, string second, float scale) {
        using (Bitmap a = new Bitmap(first)) using (Bitmap b = new Bitmap(second)) {
            int changed = 0;
            Rectangle figure = new Rectangle((int)(110*scale), (int)(204*scale), (int)(56*scale), (int)(41*scale));
            for (int y=figure.Top; y<Math.Min(a.Height,figure.Bottom); y++) for (int x=figure.Left; x<Math.Min(a.Width,figure.Right); x++) {
                Color p=a.GetPixel(x,y), q=b.GetPixel(x,y);
                if (Math.Abs(p.A-q.A)+Math.Abs(p.R-q.R)+Math.Abs(p.G-q.G)+Math.Abs(p.B-q.B) > 70) changed++;
            }
            if (changed < 200) throw new InvalidOperationException("Selected source frames do not show a visible animation change (changed pixels=" + changed + ").");
        }
    }
}
'@
$source = $source.Replace('public sealed class DshRendererVisualQaForm_Eval', $qaPrefix + 'public sealed class DshRendererVisualQaForm_Eval')
$source = $source + [Environment]::NewLine + $qaDriver
Add-Type -TypeDefinition $source -ReferencedAssemblies @('System.Windows.Forms.dll', 'System.Drawing.dll', $webExtensionsPath)
[DshRendererVisualQaDriver]::ValidateTransitions()
Write-Output 'PASS 200ms entrance and 680ms hold/230ms exit easing.'
$animationRoot = Join-Path $assetRoot 'video-goodbye'
$manifest = Join-Path $animationRoot 'animation.json'
if (-not (Test-Path -LiteralPath $manifest)) { throw "Animation manifest not found: $manifest" }
$manifestData = Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
$frameCount = [int]$manifestData.frameCount
if ($frameCount -lt 1) { throw 'Animation manifest frameCount must be positive.' }
foreach ($case in @(
    @{ Name = 'light-100'; Dark = $false; Scale = 1.0 },
    @{ Name = 'dark-100'; Dark = $true; Scale = 1.0 },
    @{ Name = 'light-125'; Dark = $false; Scale = 1.25 },
    @{ Name = 'dark-125'; Dark = $true; Scale = 1.25 },
    @{ Name = 'light-150'; Dark = $false; Scale = 1.5 },
    @{ Name = 'dark-150'; Dark = $true; Scale = 1.5 },
    @{ Name = 'light-200'; Dark = $false; Scale = 2.0 },
    @{ Name = 'dark-200'; Dark = $true; Scale = 2.0 }
)) {
    $indexes = @(0, [int][Math]::Floor(($frameCount - 1) / 2), ($frameCount - 1))
    $paths = @()
    for ($i=0; $i -lt $indexes.Count; $i++) {
        $output = Join-Path $artifactDir ('video-goodbye-' + $case.Name + '-frame-' + $indexes[$i] + '.png')
        [DshRendererVisualQaDriver]::Render($case.Dark, [single]$case.Scale, $manifest, $output, [int]$indexes[$i])
        $paths += $output
    }
    [DshRendererVisualQaDriver]::CompareAnimationFrames($paths[0], $paths[1], [single]$case.Scale)
    Write-Output ("PASS {0}: frames 0/{1}/{2}, alpha canvas, goodbye bubble and visible source motion" -f $case.Name, $indexes[1], $indexes[2])
}
$previewSource = Join-Path $artifactDir 'video-goodbye-light-100-frame-0.png'
$previewComposite = Join-Path $artifactDir 'video-goodbye-preview-light.png'
$previewDarkSource = Join-Path $artifactDir 'video-goodbye-dark-100-frame-0.png'
$previewDarkComposite = Join-Path $artifactDir 'video-goodbye-preview-dark.png'
Add-Type -AssemblyName System.Drawing
foreach ($compositeCase in @(
    @{ Source = $previewSource; Output = $previewComposite; Backdrop = [System.Drawing.Color]::FromArgb(255, 246, 249, 253) },
    @{ Source = $previewDarkSource; Output = $previewDarkComposite; Backdrop = [System.Drawing.Color]::FromArgb(255, 31, 34, 42) }
)) {
    $sourceBitmap = New-Object System.Drawing.Bitmap($compositeCase.Source)
    $compositeBitmap = New-Object System.Drawing.Bitmap($sourceBitmap.Width, $sourceBitmap.Height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $compositeGraphics = [System.Drawing.Graphics]::FromImage($compositeBitmap)
    try {
        $compositeGraphics.Clear($compositeCase.Backdrop)
        $compositeGraphics.DrawImageUnscaled($sourceBitmap, 0, 0)
        $compositeBitmap.Save($compositeCase.Output, [System.Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $compositeGraphics.Dispose(); $compositeBitmap.Dispose(); $sourceBitmap.Dispose()
    }
    Write-Output ("PASS background composite preview: {0}" -f $compositeCase.Output)
}

Add-Type -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
public static class DshGoodbyeGifExporter {
    private sealed class BitWriter {
        private readonly List<byte> bytes = new List<byte>(); private int pending, bitCount;
        public void Write(int code, int width) {
            pending |= code << bitCount; bitCount += width;
            while (bitCount >= 8) { bytes.Add((byte)(pending & 255)); pending >>= 8; bitCount -= 8; }
        }
        public byte[] Finish() { if (bitCount > 0) bytes.Add((byte)(pending & 255)); return bytes.ToArray(); }
    }
    private static byte[] Compress(byte[] pixels) {
        // Literal-only LZW with a conservative clear cadence. The decoder's
        // dictionary never reaches 512 entries, so every code remains 9 bits.
        const int clear = 256, end = 257, codeWidth = 9, literalsPerDictionary = 200;
        BitWriter writer = new BitWriter(); writer.Write(clear, codeWidth);
        int sinceClear = 0;
        for (int i=0;i<pixels.Length;i++) {
            if (sinceClear == literalsPerDictionary) { writer.Write(clear, codeWidth); sinceClear = 0; }
            writer.Write(pixels[i], codeWidth); sinceClear++;
        }
        writer.Write(end, codeWidth); return writer.Finish();
    }
    private static void WriteBlocks(BinaryWriter writer, byte[] bytes) {
        int offset=0; while (offset<bytes.Length) { int count=Math.Min(255,bytes.Length-offset); writer.Write((byte)count); writer.Write(bytes,offset,count); offset+=count; } writer.Write((byte)0);
    }
    private static byte[] ReadIndices(string path, int expectedWidth, int expectedHeight) {
        using (Bitmap bitmap = new Bitmap(path)) {
            if (bitmap.Width != expectedWidth || bitmap.Height != expectedHeight) throw new InvalidOperationException("GIF frame dimensions differ.");
            BitmapData data = bitmap.LockBits(new Rectangle(0,0,bitmap.Width,bitmap.Height),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
            try {
                byte[] pixels = new byte[bitmap.Width*bitmap.Height]; byte[] row = new byte[bitmap.Width*4];
                for (int y=0;y<bitmap.Height;y++) {
                    Marshal.Copy(IntPtr.Add(data.Scan0,y*data.Stride),row,0,row.Length);
                    for (int x=0;x<bitmap.Width;x++) {
                        int p=x*4, b=row[p], g=row[p+1], r=row[p+2], a=row[p+3];
                        if (a < 100) pixels[y*bitmap.Width+x]=0;
                        else { int index=((r>>5)<<5) | ((g>>5)<<2) | (b>>6); pixels[y*bitmap.Width+x]=(byte)Math.Max(1,index); }
                    }
                }
                return pixels;
            } finally { bitmap.UnlockBits(data); }
        }
    }
    public static void Compose(string[] framePaths, string output, double fps) {
        if (framePaths == null || framePaths.Length < 2) throw new ArgumentException("At least two frames are required.");
        using (Bitmap dimensions = new Bitmap(framePaths[0])) using (BinaryWriter writer = new BinaryWriter(File.Create(output))) {
            int width=dimensions.Width,height=dimensions.Height;
            writer.Write(new byte[] { (byte)'G',(byte)'I',(byte)'F',(byte)'8',(byte)'9',(byte)'a' });
            writer.Write((ushort)width); writer.Write((ushort)height); writer.Write((byte)0xF7); writer.Write((byte)0); writer.Write((byte)0);
            for (int i=0;i<256;i++) {
                if (i==0) { writer.Write((byte)0); writer.Write((byte)0); writer.Write((byte)0); }
                else { writer.Write((byte)(((i>>5)&7)*255/7)); writer.Write((byte)(((i>>2)&7)*255/7)); writer.Write((byte)((i&3)*255/3)); }
            }
            writer.Write(new byte[] { 0x21,0xFF,0x0B }); writer.Write(System.Text.Encoding.ASCII.GetBytes("NETSCAPE2.0")); writer.Write(new byte[] { 3,1,0,0,0 });
            int ticks = 0, frameNumber = 0;
            foreach (string path in framePaths) {
                byte[] pixels=ReadIndices(path,width,height), compressed=Compress(pixels);
                int next = (int)Math.Round(++frameNumber * 100.0 / fps);
                writer.Write(new byte[] { 0x21,0xF9,4,9 });
                writer.Write((ushort)(next - ticks));
                writer.Write((ushort)0);
                ticks = next;
                writer.Write((byte)0x2C); writer.Write((ushort)0); writer.Write((ushort)0); writer.Write((ushort)width); writer.Write((ushort)height); writer.Write((byte)0);
                writer.Write((byte)8); WriteBlocks(writer,compressed);
            }
            writer.Write((byte)0x3B);
        }
        using (Image check = Image.FromFile(output)) {
            if (check.GetFrameCount(FrameDimension.Time) != framePaths.Length) throw new InvalidOperationException("Animated preview frame count is incorrect.");
            for (int frame=0;frame<framePaths.Length;frame++) {
                check.SelectActiveFrame(FrameDimension.Time, frame);
                using (Bitmap decoded = new Bitmap(check)) {
                    long checksum=0;
                    for (int y=0;y<decoded.Height;y++) for (int x=0;x<decoded.Width;x++) {
                        Color pixel=decoded.GetPixel(x,y); checksum += pixel.A + pixel.R + pixel.G + pixel.B;
                    }
                    if (checksum == 0) throw new InvalidOperationException("Decoded GIF frame is empty: " + frame);
                }
            }
        }
    }
}
'@ -ReferencedAssemblies @('System.Drawing.dll')

$animationDir = Join-Path $artifactDir 'gif-frames'
New-Item -ItemType Directory -Path $animationDir -Force | Out-Null
try {
    $frames = @()
    for ($i = 0; $i -lt $frameCount; $i++) {
        $framePath = Join-Path $animationDir ('frame-{0:D2}.png' -f $i)
        [DshRendererVisualQaDriver]::Render($false, [single]1.0, $manifest, $framePath, $i)
        $frames += $framePath
    }
    $gifPath = Join-Path $artifactDir 'video-goodbye-animation.gif'
    [DshGoodbyeGifExporter]::Compose($frames, $gifPath, [double]$manifestData.framesPerSecond)
    Write-Output ("PASS animated preview: {0}" -f $gifPath)
} finally {
    if (-not $KeepFrames) {
        $resolvedFrames = (Resolve-Path -LiteralPath $animationDir).Path
        $resolvedArtifacts = (Resolve-Path -LiteralPath $artifactDir).Path.TrimEnd('\')
        if ($resolvedFrames.StartsWith($resolvedArtifacts + '\', [StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item -LiteralPath $resolvedFrames -Recurse -Force
        } else { throw "Refusing to remove animation frames outside artifacts: $resolvedFrames" }
    } else {
        Write-Output ("Kept lossless render frames: {0}" -f $animationDir)
    }
}
