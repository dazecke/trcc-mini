using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;

internal sealed class OverlayLayers : IDisposable
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");
    private readonly Font clock = ClockPainter.ChooseFont(94), date = ClockPainter.ChooseFont(30),
        hardware = ClockPainter.ChooseFont(24), label = ClockPainter.ChooseFont(18);
    private readonly Brush shadow = new SolidBrush(Color.FromArgb(120, 0, 0, 0));
    private readonly StringFormat[] formats = {
        Format(StringAlignment.Near), Format(StringAlignment.Center), Format(StringAlignment.Far)
    };
    private readonly Layer[] layers = {
        new Layer(25, 24, 110, 24), new Layer(345, 24, 110, 24),
        new Layer(25, 46, 72, 40), new Layer(113, 46, 83, 40),
        new Layer(284, 46, 77, 40), new Layer(378, 46, 77, 40),
        new Layer(97, 46, 16, 40), new Layer(361, 46, 17, 40),
        new Layer(0, 52, 480, 124), new Layer(0, 176, 480, 46),
        new Layer(25, 46, 83, 40)
    };
    private readonly CustomLayer[] custom = new CustomLayer[OverlayLayout.Count];
    private static readonly Rectangle WireScreen = new Rectangle(0, 0, 854, 480);
    private int minute = -1;
    private DateTime day;
    private string timeText, dateText;
    private int previousCpu = int.MinValue, previousGpu = int.MinValue, previousTemperature = int.MinValue;
    private int previousCpuTemperature = int.MinValue;
    private string cpuText, cpuTemperatureText, gpuText, temperatureText;

    private static StringFormat Format(StringAlignment alignment)
    {
        return new StringFormat { Alignment = alignment, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
    }

    private static string Number(int reading, string unit) { return reading < 0 ? "—" : reading.ToString(German) + unit; }

    internal int Update(DateTime now, int options, HardwareReading reading, Action<Rectangle> invalidate,
        OverlayLayout layout = null)
    {
        layout = layout ?? OverlayLayout.Default;
        bool anyHardware = (options & OverlayControl.Hardware) != 0;
        int defaults = DefaultFlags(options, layout);
        bool cpu = (defaults & OverlayControl.Cpu) != 0, gpu = (defaults & OverlayControl.Gpu) != 0;
        bool cpuLoad = (options & OverlayControl.CpuLoad) != 0, gpuLoad = (options & OverlayControl.GpuLoad) != 0;
        bool cpuTemp = (options & OverlayControl.CpuTemperature) != 0, gpuTemp = (options & OverlayControl.GpuTemperature) != 0;
        bool showTime = (options & OverlayControl.Time) != 0, showDate = showTime && (options & OverlayControl.Date) != 0;
        int shift = anyHardware ? 47 : 0;
        if (showTime && minute != now.Hour * 60 + now.Minute)
        {
            minute = now.Hour * 60 + now.Minute;
            timeText = now.ToString("HH:mm", German);
        }
        if (showDate && (dateText == null || now.Date != day))
        {
            day = now.Date;
            dateText = now.ToString("dddd, d. MMMM", German);
        }
        if (cpuLoad && previousCpu != reading.CpuLoad)
        {
            previousCpu = reading.CpuLoad;
            cpuText = Number(previousCpu, "%");
        }
        if (cpuTemp && previousCpuTemperature != reading.CpuTemperature)
        {
            previousCpuTemperature = reading.CpuTemperature;
            cpuTemperatureText = Number(previousCpuTemperature, "°C");
        }
        if (gpuLoad && previousGpu != reading.GpuLoad)
        {
            previousGpu = reading.GpuLoad;
            gpuText = Number(previousGpu, "%");
        }
        if (gpuTemp && previousTemperature != reading.GpuTemperature)
        {
            previousTemperature = reading.GpuTemperature;
            temperatureText = Number(previousTemperature, "°C");
        }
        int customDraws = 0;
        if (layout != OverlayLayout.Default || HasCustomInk())
        {
            customDraws += SetCustom(0, showTime ? timeText : null, layout[0], invalidate);
            customDraws += SetCustom(1, showDate ? dateText : null, layout[1], invalidate);
            customDraws += SetCustom(2, cpuLoad ? cpuText : null, layout[2], invalidate);
            customDraws += SetCustom(3, cpuTemp ? cpuTemperatureText : null, layout[3], invalidate);
            customDraws += SetCustom(4, gpuLoad ? gpuText : null, layout[4], invalidate);
            customDraws += SetCustom(5, gpuTemp ? temperatureText : null, layout[5], invalidate);
        }
        cpuLoad &= layout[2] == null; cpuTemp &= layout[3] == null;
        gpuLoad &= layout[4] == null; gpuTemp &= layout[5] == null;
        return customDraws + Set(0, cpu ? "CPU" : null, label, 0, 0, invalidate) +
            Set(1, gpu ? "GPU" : null, label, 2, 0, invalidate) +
            Set(2, cpuLoad ? cpuText : null, hardware, 0, 0, invalidate) +
            Set(3, cpuLoad && cpuTemp ? cpuTemperatureText : null, hardware, 0, 0, invalidate) +
            Set(4, gpuLoad && gpuTemp ? gpuText : null, hardware, 2, 0, invalidate) +
            Set(5, gpuTemp ? temperatureText : gpuLoad ? gpuText : null, hardware, 2, 0, invalidate) +
            Set(6, cpuLoad && cpuTemp ? "·" : null, hardware, 1, 0, invalidate) +
            Set(7, gpuLoad && gpuTemp ? "·" : null, hardware, 1, 0, invalidate) +
            Set(8, showTime && layout[0] == null ? timeText : null, clock, 1, shift, invalidate) +
            Set(9, showDate && layout[1] == null ? dateText : null, date, 1, shift, invalidate) +
            Set(10, cpuTemp && !cpuLoad ? cpuTemperatureText : null, hardware, 0, 0, invalidate);
    }

    private bool HasCustomInk()
    {
        foreach (CustomLayer value in custom) if (value != null) return true;
        return false;
    }

    private static int DefaultFlags(int options, OverlayLayout layout)
    {
        if (layout != OverlayLayout.Default)
            for (int i = 0; i < OverlayLayout.Count; i++)
                if (layout[i] != null) options &= ~OverlayLayout.Flags[i];
        return options;
    }

    private int SetCustom(int index, string text, OverlayStyle style, Action<Rectangle> invalidate)
    {
        CustomLayer row = custom[index];
        Rectangle before = row == null ? Rectangle.Empty : row.Layer.Bounds;
        if (text == null || style == null)
        {
            if (row != null)
            {
                Mark(invalidate, before);
                row.Dispose();
                custom[index] = null;
            }
            return 0;
        }
        if (row != null && row.Style.Equals(style) && row.Layer.Text == text) return 0;
        Rectangle cell = style.Cell(index);
        bool redraw = row == null || !style.SameInk(row.Style) || row.Layer.Text != text;
        if (row == null || !style.SameInk(row.Style))
        {
            if (row != null) row.Dispose();
            custom[index] = row = new CustomLayer(style, cell);
        }
        row.Style = style;
        row.Layer.Move(cell);
        if (redraw) row.Layer.Draw(text, row.Font, row.Format, row.Shadow, row.Fill, style.Offset);
        row.Layer.Text = text;
        row.Layer.KeepInkVisible();
        Mark(invalidate, before);
        Mark(invalidate, row.Layer.Bounds);
        return redraw ? 1 : 0;
    }

    private static void Mark(Action<Rectangle> invalidate, Rectangle area)
    {
        if (invalidate != null && !area.IsEmpty) invalidate(area);
    }

    private int Set(int index, string text, Font font, int alignment, int shift, Action<Rectangle> invalidate)
    {
        var layer = layers[index];
        bool redraw = layer.Text != text && text != null;
        if (layer.Text == text && (text == null || layer.Shift == shift)) return 0;
        Mark(invalidate, layer.Bounds);
        if (redraw) layer.Draw(text, font, formats[alignment], shadow);
        layer.Text = text;
        layer.Shift = shift;
        Mark(invalidate, layer.Bounds);
        return redraw ? 1 : 0;
    }

    internal bool CoversTile(Rectangle tile, bool possible)
    {
        for (int i = 0; i < layers.Length; i++)
        {
            Rectangle bounds = possible ? layers[i].Possible(i == 8 || i == 9 ? 47 : 0) : layers[i].Bounds;
            if (!bounds.IsEmpty && bounds.IntersectsWith(tile)) return true;
        }
        foreach (CustomLayer row in custom)
            if (row != null && row.Layer.Bounds.IntersectsWith(tile)) return true;
        return false;
    }

    internal bool CoversPossibleTile(Rectangle tile, int options, OverlayLayout layout = null)
    {
        layout = layout ?? OverlayLayout.Default;
        bool timed = (options & OverlayControl.Time) != 0;
        bool hardware = (options & OverlayControl.Hardware) != 0;
        if (layout != OverlayLayout.Default)
        {
            for (int i = 0; i < OverlayLayout.Count; i++)
            {
                OverlayStyle style = layout[i];
                if (style == null || (options & OverlayLayout.Flags[i]) == 0 || (i == 1 && !timed)) continue;
                Rectangle area = style.Cell(i);
                area.Inflate(style.Size / 3, style.Size / 3);
                if (WireRect(area).IntersectsWith(tile)) return true;
            }
            options = DefaultFlags(options, layout);
        }
        bool cpu = (options & OverlayControl.Cpu) != 0;
        bool gpu = (options & OverlayControl.Gpu) != 0;
        bool cpuLoad = (options & OverlayControl.CpuLoad) != 0, gpuLoad = (options & OverlayControl.GpuLoad) != 0;
        bool cpuTemp = (options & OverlayControl.CpuTemperature) != 0, gpuTemp = (options & OverlayControl.GpuTemperature) != 0;
        bool time = (options & OverlayControl.Time) != 0;
        int shift = hardware ? 47 : 0;
        for (int i = 0; i < layers.Length; i++)
        {
            bool visible;
            switch (i)
            {
                case 0: visible = cpu; break;
                case 1: case 5: visible = gpu; break;
                case 2: visible = cpuLoad; break;
                case 3: case 6: visible = cpuLoad && cpuTemp; break;
                case 4: case 7: visible = gpuLoad && gpuTemp; break;
                case 8: visible = time; break;
                case 9: visible = timed && (options & OverlayControl.Date) != 0; break;
                default: visible = cpuTemp && !cpuLoad; break;
            }
            if (visible && layers[i].CellAtShift(i == 8 || i == 9 ? shift : 0).IntersectsWith(tile)) return true;
        }
        return false;
    }

    internal void Composite(byte[] target, Rectangle tile)
    {
        foreach (Layer layer in layers)
            if (!layer.Bounds.IsEmpty && layer.Bounds.IntersectsWith(tile)) layer.Blend(target, tile);
        foreach (CustomLayer row in custom)
            if (row != null && row.Layer.Bounds.IntersectsWith(tile)) row.Layer.Blend(target, tile);
    }

    internal void PaintPortrait(Graphics graphics)
    {
        foreach (Layer layer in layers) layer.Paint(graphics);
        foreach (CustomLayer row in custom) if (row != null) row.Layer.Paint(graphics);
    }

    internal Rectangle ElementBounds(int index, int options)
    {
        CustomLayer row = custom[index];
        Layer layer = row != null ? row.Layer : layers[index == 0 ? 8 : index == 1 ? 9 : index == 2 ? 2 :
            index == 3 ? (options & OverlayControl.CpuLoad) != 0 && !layers[3].Bounds.IsEmpty ? 3 : 10 :
            index == 4 ? !layers[4].Bounds.IsEmpty ? 4 : 5 : 5];
        // Single-value GPU rows share the right-aligned cell.
        if (row == null && (options & OverlayLayout.Flags[index]) == 0) return Rectangle.Empty;
        Rectangle area = layer.Bounds;
        return area.IsEmpty ? Rectangle.Empty : new Rectangle(area.Y, 854 - area.Right, area.Height, area.Width);
    }

    private static Rectangle WireRect(Rectangle area)
    { return new Rectangle(854 - area.Bottom, area.X, area.Height, area.Width); }

    public void Dispose()
    {
        foreach (Layer layer in layers) layer.Dispose();
        foreach (CustomLayer row in custom) if (row != null) row.Dispose();
        foreach (StringFormat format in formats) format.Dispose();
        shadow.Dispose();
        clock.Dispose();
        date.Dispose();
        hardware.Dispose();
        label.Dispose();
    }

    private sealed class CustomLayer : IDisposable
    {
        internal OverlayStyle Style;
        internal readonly Layer Layer;
        internal readonly Font Font;
        internal readonly Brush Fill, Shadow;
        internal readonly StringFormat Format;

        internal CustomLayer(OverlayStyle style, Rectangle cell)
        {
            Style = style;
            Layer = new Layer(cell.X, cell.Y, cell.Width, cell.Height);
            var weight = style.Bold ? FontStyle.Bold : FontStyle.Regular;
            try
            {
                var font = new Font(style.FontName, style.Size, weight, GraphicsUnit.Pixel);
                if (String.Equals(font.Name, style.FontName, StringComparison.OrdinalIgnoreCase)) Font = font;
                else font.Dispose();
            }
            catch (ArgumentException) { }
            if (Font == null) Font = new Font("Segoe UI", style.Size, weight, GraphicsUnit.Pixel);
            Fill = new SolidBrush(style.Fill);
            if (style.ShadowEnabled) Shadow = new SolidBrush(style.Shadow);
            Format = OverlayLayers.Format(style.Align);
        }

        public void Dispose()
        {
            Layer.Dispose();
            Font.Dispose();
            Fill.Dispose();
            if (Shadow != null) Shadow.Dispose();
            Format.Dispose();
        }
    }

    private sealed class Layer : IDisposable
    {
        private Rectangle cell;
        private Bitmap portrait;
        private Graphics graphics;
        private BitmapData bitmapData;
        private byte[] wire;
        private Rectangle ink;
        internal string Text;
        internal int Shift;

        internal Layer(int x, int y, int width, int height) { cell = new Rectangle(x, y, width, height); }
        internal void Move(Rectangle value) { cell = value; }
        internal Rectangle Possible(int maximumShift) { return WireCell(maximumShift, maximumShift); }
        internal Rectangle CellAtShift(int shift) { return WireCell(shift, 0); }

        private Rectangle WireCell(int shift, int extraWidth)
        {
            return new Rectangle(TurboJpeg.Width - cell.Bottom - shift, cell.X, cell.Height + extraWidth, cell.Width);
        }

        internal Rectangle Bounds
        {
            get
            {
                if (Text == null || ink.IsEmpty) return Rectangle.Empty;
                var origin = WireCell(Shift, 0);
                Rectangle area = Rectangle.Intersect(WireScreen,
                    new Rectangle(origin.X + ink.X, origin.Y + ink.Y, ink.Width, ink.Height));
                return area.Width <= 0 || area.Height <= 0 ? Rectangle.Empty : area;
            }
        }

        internal unsafe void Draw(string text, Font font, StringFormat format, Brush shadow, Brush fill = null, Point? offset = null)
        {
            if (portrait == null)
            {
                portrait = new Bitmap(cell.Width, cell.Height, PixelFormat.Format32bppPArgb);
                graphics = Graphics.FromImage(portrait);
                graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                bitmapData = new BitmapData();
                wire = new byte[cell.Width * cell.Height * 4];
            }
            var size = new Rectangle(0, 0, cell.Width, cell.Height);
            graphics.Clear(Color.Transparent);
            Point delta = offset ?? new Point(0, 2);
            var textArea = new RectangleF(0, 0, size.Width, size.Height);
            if (offset.HasValue && shadow != null)
            {
                textArea.X = Math.Max(0, -delta.X);
                textArea.Y = Math.Max(0, -delta.Y);
                textArea.Width -= Math.Abs(delta.X);
                textArea.Height -= Math.Abs(delta.Y);
            }
            if (shadow != null)
            {
                RectangleF shade = textArea;
                shade.Offset(delta);
                graphics.DrawString(text, font, shadow, shade, format);
            }
            graphics.DrawString(text, font, fill ?? Brushes.White, textArea, format);
            BitmapData data = portrait.LockBits(size, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb, bitmapData);
            int left = cell.Height, top = cell.Width, right = 0, bottom = 0;
            try
            {
                fixed (byte* rotated = wire)
                {
                    for (int y = 0; y < cell.Height; y++)
                    {
                        uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                        int wireX = cell.Height - y - 1;
                        for (int x = 0; x < cell.Width; x++)
                        {
                            uint pixel = row[x];
                            ((uint*)rotated)[x * cell.Height + wireX] = pixel;
                            if ((pixel >> 24) == 0) continue;
                            left = Math.Min(left, wireX);
                            right = Math.Max(right, wireX + 1);
                            top = Math.Min(top, x);
                            bottom = Math.Max(bottom, x + 1);
                        }
                    }
                }
            }
            finally { portrait.UnlockBits(data); }
            ink = right > left && bottom > top ? Rectangle.FromLTRB(left, top, right, bottom) : Rectangle.Empty;
        }

        internal void KeepInkVisible()
        {
            if (ink.IsEmpty || !Bounds.IsEmpty) return;
            Rectangle origin = WireCell(0, 0);
            int x = origin.Y + ink.Y, y = 854 - origin.X - ink.Right;
            int fitX = Math.Max(1 - ink.Height, Math.Min(479, x));
            int fitY = Math.Max(1 - ink.Width, Math.Min(853, y));
            cell.Offset(fitX - x, fitY - y);
        }

        internal void Paint(Graphics graphics)
        {
            if (Text != null && portrait != null) graphics.DrawImageUnscaled(portrait, cell.X, cell.Y + Shift);
        }

        internal void Blend(byte[] target, Rectangle tile)
        {
            Rectangle area = Rectangle.Intersect(Bounds, tile);
            Rectangle origin = WireCell(Shift, 0);
            for (int y = area.Top; y < area.Bottom; y++)
            {
                int src = ((y - origin.Y) * origin.Width + area.Left - origin.X) * 4;
                int dst = ((y - tile.Y) * tile.Width + area.Left - tile.X) * 3;
                for (int x = area.Left; x < area.Right; x++, src += 4, dst += 3)
                {
                    int alpha = wire[src + 3];
                    if (alpha == 0) continue;
                    int rest = 255 - alpha;
                    target[dst] = (byte)(wire[src] + (target[dst] * rest + 127) / 255);
                    target[dst + 1] = (byte)(wire[src + 1] + (target[dst + 1] * rest + 127) / 255);
                    target[dst + 2] = (byte)(wire[src + 2] + (target[dst + 2] * rest + 127) / 255);
                }
            }
        }

        public void Dispose()
        {
            if (graphics != null) graphics.Dispose();
            if (portrait != null) portrait.Dispose();
        }
    }
}
