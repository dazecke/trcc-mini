using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Threading;

internal sealed class OverlayControl : IDisposable
{
    internal const int Time = 1;
    internal const int Date = 2;
    internal const int CpuLoad = 4;
    internal const int GpuLoad = 8;
    internal const int CpuTemperature = 0x80;
    internal const int GpuTemperature = 0x100;
    internal const int Cpu = CpuLoad | CpuTemperature;
    internal const int Gpu = GpuLoad | GpuTemperature;
    internal const int Hardware = Cpu | Gpu;
    internal const int SampledHardware = CpuLoad | Gpu | GigabyteSensors.ServiceFlags | NvidiaReading.Flags |
        WindowsReading.Flag | GpuPerformanceReading.SchedulerFlag;
    internal const int Scene = 0x200;
    internal const int Visible = Time | Hardware | Scene;
    internal const int IntervalMask = 0x70;
    internal const int DefaultOptions = 0x10;
    // The first four codes are already stored in existing profiles.
    private static readonly int[] Intervals = { 30, 10, 15, 60, 1, 5 };
    internal static bool ValidOptions(int value)
    {
        return (value & ~(Time | Hardware | Date | IntervalMask)) == 0 && (value & IntervalMask) >> 4 < Intervals.Length;
    }
    internal static int FromLegacy(int value)
    {
        return value | ((value & CpuLoad) != 0 ? CpuTemperature : 0) |
            ((value & GpuLoad) != 0 ? GpuTemperature : 0);
    }
    internal static int IntervalSeconds(int options) { return Intervals[(options & IntervalMask) >> 4]; }
    internal static int IntervalOption(int seconds) { return Array.IndexOf(Intervals, seconds) << 4; }
    internal readonly AutoResetEvent Changed = new AutoResetEvent(false);
    internal sealed class Settings
    {
        internal readonly int Options;
        internal readonly int RawOptions;
        internal readonly object Appearance;
        internal readonly OverlayLayout Layout;
        internal readonly ThemeDesign Design;
        internal Settings(int options, OverlayLayout layout, object appearance = null, ThemeDesign design = null)
        {
            Design = design == null || design.Legacy ? null : design;
            RawOptions = options;
            Options = Design == null ? options : (options & IntervalMask) | design.AvailableFlags;
            Appearance = appearance ?? new object();
            Layout = layout;
        }
    }
    private Settings settings;

    internal OverlayControl(int options, OverlayLayout layout = null, ThemeDesign design = null)
    { settings = new Settings(options, layout ?? OverlayLayout.Default, design: design); }
    internal Settings Current { get { return Volatile.Read(ref settings); } }

    internal void SetOptions(int value)
    {
        Settings old = Current;
        if (old.RawOptions == value) return;
        Volatile.Write(ref settings, new Settings(value, old.Layout,
            VisualOptions(old.RawOptions) == VisualOptions(value) ? old.Appearance : null,old.Design));
        Changed.Set();
    }

    internal void SetLayout(OverlayLayout value)
    {
        Settings old = Current;
        if (ReferenceEquals(old.Layout, value)) return;
        Volatile.Write(ref settings, new Settings(old.RawOptions, value,design:old.Design));
        Changed.Set();
    }

    internal void SetDesign(ThemeDesign design, OverlayLayout layout, int? rawOptions=null)
    {
        Settings old=Current;
        Volatile.Write(ref settings,new Settings(rawOptions??old.RawOptions,layout,design:design));
        Changed.Set();
    }

    internal void RefreshSensors()
    {
        Settings old=Current;
        if(old.Design==null || (old.Design.Flags&GigabyteSensors.ServiceFlags)==0)return;
        var refreshed=new Settings(old.RawOptions,old.Layout,design:old.Design);
        if(old.Options==refreshed.Options)return;
        Volatile.Write(ref settings,refreshed);
        Changed.Set();
    }

    private static int VisualOptions(int options)
    {
        return options & (Visible | ((options & Time) != 0 ? Date : 0));
    }

    internal void TimeChanged()
    {
        Settings old = Current;
        if ((old.Options & Visible) == 0) return;
        Volatile.Write(ref settings, new Settings(old.RawOptions, old.Layout, design:old.Design));
        Changed.Set();
    }

    public void Dispose() { Changed.Dispose(); }
}

internal sealed class ClockPainter : IDisposable
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");
    private OverlayLayers custom;
    private ThemeScene scene;
    private bool customInvalidated;
    private readonly Bitmap timeLayer = new Bitmap(480, 124, PixelFormat.Format32bppPArgb);
    private readonly Bitmap dateLayer = new Bitmap(480, 46, PixelFormat.Format32bppPArgb);
    private readonly Bitmap picture = new Bitmap(854, 480, PixelFormat.Format24bppRgb);
    private readonly MemoryStream input = new MemoryStream(), output = new MemoryStream();
    private readonly ImageCodecInfo codec = Array.Find(ImageCodecInfo.GetImageEncoders(), encoder => encoder.FormatID == ImageFormat.Jpeg.Guid);
    private readonly EncoderParameters quality = new EncoderParameters(1);
    private readonly Font clockFont = ChooseFont(94);
    private readonly Font dateFont = ChooseFont(30);
    private Bitmap hardwareLayer;
    private Bitmap wireOverlay;
    private int wireOverlayLeft;
    private Font hardwareFont, hardwareLabelFont;
    private int hardwareFlags;
    private HardwareReading hardwareReading = HardwareReading.Unavailable;
    private string timeText;
    private DateTime renderedDay = DateTime.MinValue;
    private bool showDate, showTime;

    internal ClockPainter()
    {
        quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);
    }

    internal bool Update(DateTime now, bool date)
    {
        return Update(now, OverlayControl.Time | (date ? OverlayControl.Date : 0), HardwareReading.Unavailable);
    }

    internal bool Update(DateTime now, int options, HardwareReading reading, OverlayLayout layout = null, ThemeDesign design = null)
    {
        if(design!=null)
        {
            if(scene==null)scene=new ThemeScene(true);
            customInvalidated=false;
            scene.Update(design,now,reading,InvalidateCustom,ThemeScene.ResourceLimit);
            return customInvalidated;
        }
        bool sceneRemoved=scene!=null;
        if(sceneRemoved){scene.Dispose();scene=null;}
        if (layout != null && layout != OverlayLayout.Default)
        {
            bool first = custom == null;
            if (first) custom = new OverlayLayers();
            customInvalidated = false;
            custom.Update(now, options, reading, InvalidateCustom, layout);
            return first || customInvalidated;
        }
        bool reset = custom != null;
        if (reset)
        {
            custom.Dispose();
            custom = null;
        }
        bool clock = (options & OverlayControl.Time) != 0;
        bool date = clock && (options & OverlayControl.Date) != 0;
        string time = clock ? now.ToString("HH:mm", German) : null;
        bool dateChanged = date && renderedDay != now.Date;
        int hardware = options & OverlayControl.Hardware;
        bool hardwareChanged = hardware != hardwareFlags || (hardware != 0 && !hardwareReading.Equals(reading));
        bool changed = time != timeText || dateChanged || showDate != date || hardwareChanged;
        if (clock && time != timeText)
        {
            DrawText(timeLayer, time, clockFont);
        }
        timeText = time;
        if (dateChanged)
        {
            DrawText(dateLayer, now.ToString("dddd, d. MMMM", German), dateFont);
            renderedDay = now.Date;
        }
        if (hardwareChanged && hardware != 0)
            DrawHardware(hardware, reading);
        hardwareFlags = hardware;
        hardwareReading = reading;
        showTime = clock;
        showDate = date;
        if (changed)
            UpdateWireOverlay();
        return changed || reset || sceneRemoved;
    }

    private void InvalidateCustom(Rectangle unused) { customInvalidated = true; }

    private void UpdateWireOverlay()
    {
        if (!showTime && hardwareFlags == 0)
        {
            if (wireOverlay != null) wireOverlay.Dispose();
            wireOverlay = null;
            return;
        }
        int offset = hardwareFlags == 0 ? 0 : 47;
        int top = hardwareFlags == 0 ? 52 : 24;
        int bottom = showDate ? 176 + offset + dateLayer.Height :
            showTime ? 52 + offset + timeLayer.Height : 24 + hardwareLayer.Height;
        int width = bottom - top;
        wireOverlayLeft = picture.Width - bottom;
        if (wireOverlay == null || wireOverlay.Width != width)
        {
            if (wireOverlay != null) wireOverlay.Dispose();
            wireOverlay = new Bitmap(width, 480, PixelFormat.Format32bppPArgb);
        }
        using (var graphics = Graphics.FromImage(wireOverlay))
        {
            graphics.Clear(Color.Transparent);
            graphics.TranslateTransform(width, 0);
            graphics.RotateTransform(90);
            if (hardwareFlags != 0) graphics.DrawImageUnscaled(hardwareLayer, 0, 24 - top);
            if (showTime) graphics.DrawImageUnscaled(timeLayer, 0, 52 + offset - top);
            if (showDate) graphics.DrawImageUnscaled(dateLayer, 0, 176 + offset - top);
        }
    }

    private void DrawHardware(int hardware, HardwareReading reading)
    {
        if (hardwareLayer == null)
        {
            hardwareLayer = new Bitmap(480, 65, PixelFormat.Format32bppPArgb);
            hardwareFont = ChooseFont(24);
            hardwareLabelFont = ChooseFont(18);
        }
        using (var graphics = Graphics.FromImage(hardwareLayer))
        using (var format = new StringFormat { FormatFlags = StringFormatFlags.NoWrap })
        using (var shadow = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
        {
            graphics.Clear(Color.Transparent);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            if ((hardware & OverlayControl.Cpu) != 0)
                DrawColumn(graphics, format, shadow, "CPU", reading.CpuLoad, reading.CpuTemperature,
                    (hardware & OverlayControl.CpuLoad) != 0, (hardware & OverlayControl.CpuTemperature) != 0, StringAlignment.Near);
            if ((hardware & OverlayControl.Gpu) != 0)
                DrawColumn(graphics, format, shadow, "GPU", reading.GpuLoad, reading.GpuTemperature,
                    (hardware & OverlayControl.GpuLoad) != 0, (hardware & OverlayControl.GpuTemperature) != 0, StringAlignment.Far);
        }
    }

    private void DrawColumn(Graphics graphics, StringFormat format, Brush shadow, string name, int load,
        int temperature, bool showLoad, bool showTemperature, StringAlignment alignment)
    {
        format.Alignment = alignment;
        var label = new RectangleF(25, 0, 430, 25);
        var value = new RectangleF(25, 22, 430, 38);
        DrawShadowed(graphics, name, hardwareLabelFont, shadow, label, format);
        string loadText = load < 0 ? "—" : load.ToString(German) + "%";
        string temperatureText = temperature < 0 ? "—" : temperature.ToString(German) + "°C";
        if (showLoad && showTemperature)
        {
            bool left = alignment == StringAlignment.Near;
            DrawShadowed(graphics, loadText, hardwareFont, shadow, new RectangleF(left ? 25 : 284, 22, 76, 38), format);
            format.Alignment = StringAlignment.Center;
            DrawShadowed(graphics, "·", hardwareFont, shadow, new RectangleF(left ? 97 : 361, 22, 16, 38), format);
            format.Alignment = alignment;
            DrawShadowed(graphics, temperatureText, hardwareFont, shadow, new RectangleF(left ? 113 : 378, 22, 77, 38), format);
        }
        else
            DrawShadowed(graphics, showLoad ? loadText : temperatureText, hardwareFont, shadow, value, format);
    }

    internal static Font ChooseFont(float size)
    {
        var font = new Font("Segoe UI Variable", size, FontStyle.Bold, GraphicsUnit.Pixel);
        if (font.Name.StartsWith("Segoe UI Variable", StringComparison.OrdinalIgnoreCase))
            return font;
        font.Dispose();
        return new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel);
    }

    private static void DrawText(Bitmap layer, string text, Font font)
    {
        using (var graphics = Graphics.FromImage(layer))
        using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
        using (var shadow = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
        {
            graphics.Clear(Color.Transparent);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var bounds = new RectangleF(0, 0, layer.Width, layer.Height);
            DrawShadowed(graphics, text, font, shadow, bounds, format);
        }
    }

    private static void DrawShadowed(Graphics graphics, string text, Font font, Brush shadow, RectangleF bounds, StringFormat format)
    {
        var offset = bounds;
        offset.Offset(0, 2);
        graphics.DrawString(text, font, shadow, offset, format);
        graphics.DrawString(text, font, Brushes.White, bounds, format);
    }

    internal PreparedFrame Combine(PreparedFrame background)
    {
        bool measure = TransferMetrics.Log.IsEnabled();
        long composeStart = measure ? Stopwatch.GetTimestamp() : 0;
        input.SetLength(0);
        if (background.BaseQuality != 0)
            background.Virtual.WriteTo(input);
        else
        {
            input.Write(background.Chunks[0], 64, background.BlockLength(0) - 64);
            for (int i = 1; i < background.DataBlocks; i++)
                input.Write(background.Chunks[i], 0, background.BlockLength(i));
        }
        input.Position = 0;
        using (var image = Image.FromStream(input))
        using (var graphics = Graphics.FromImage(picture))
        {
            graphics.DrawImageUnscaled(image, 0, 0);
            if (custom == null && scene==null)
            {
                if (wireOverlay != null) graphics.DrawImageUnscaled(wireOverlay, wireOverlayLeft, 0);
            }
            else
            {
                graphics.TranslateTransform(854, 0);
                graphics.RotateTransform(90);
                if(scene==null)custom.PaintPortrait(graphics);else scene.Paint(graphics);
            }
        }
        long encodeStart = measure ? Stopwatch.GetTimestamp() : 0;
        output.SetLength(0);
        picture.Save(output, codec, quality);
        if (measure) TransferMetrics.Log.OverlayCosts(TransferMetrics.Micros(encodeStart - composeStart),
            TransferMetrics.Micros(Stopwatch.GetTimestamp() - encodeStart));
        return new PreparedFrame(Display.BuildFrame(output.GetBuffer(), (int)output.Length));
    }

    public void Dispose()
    {
        if (custom != null) custom.Dispose();
        if(scene!=null)scene.Dispose();
        quality.Dispose();
        clockFont.Dispose();
        dateFont.Dispose();
        if (hardwareFont != null) hardwareFont.Dispose();
        if (hardwareLabelFont != null) hardwareLabelFont.Dispose();
        if (hardwareLayer != null) hardwareLayer.Dispose();
        if (wireOverlay != null) wireOverlay.Dispose();
        input.Dispose();
        output.Dispose();
        timeLayer.Dispose();
        dateLayer.Dispose();
        picture.Dispose();
    }
}
