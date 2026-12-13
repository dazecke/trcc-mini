using System;
using System.Drawing;
using System.IO;

internal sealed class OverlayStyle : IEquatable<OverlayStyle>
{
    internal readonly Point Anchor;
    internal readonly string FontName;
    internal readonly int Size;
    internal readonly bool Bold, ShadowEnabled;
    internal readonly Color Fill, Shadow;
    internal readonly StringAlignment Align;
    internal readonly Point Offset;

    internal OverlayStyle(Point anchor, string font, int size, bool bold, Color fill, StringAlignment align,
        bool shadowEnabled, Color shadow, Point offset)
    {
        Anchor = new Point(Limit(anchor.X, 0, 479), Limit(anchor.Y, 0, 853));
        FontName = String.IsNullOrWhiteSpace(font) ? "Segoe UI Variable" : font;
        Size = Limit(size, 8, 112);
        Bold = bold;
        Fill = fill;
        Align = align;
        ShadowEnabled = shadowEnabled;
        Shadow = shadow;
        Offset = new Point(Limit(offset.X, -24, 24), Limit(offset.Y, -24, 24));
    }

    internal OverlayStyle Move(Point anchor)
    {
        return new OverlayStyle(anchor, FontName, Size, Bold, Fill, Align, ShadowEnabled, Shadow, Offset);
    }

    internal bool SameInk(OverlayStyle value)
    {
        return value != null && FontName == value.FontName && Size == value.Size && Bold == value.Bold &&
            Fill.ToArgb() == value.Fill.ToArgb() && Align == value.Align && ShadowEnabled == value.ShadowEnabled &&
            Shadow.ToArgb() == value.Shadow.ToArgb() && Offset == value.Offset;
    }

    public bool Equals(OverlayStyle value) { return SameInk(value) && Anchor == value.Anchor; }

    internal Rectangle Cell(int element)
    {
        int width = Math.Min(480, element == 1 ? 480 : Size * (element == 0 ? 6 : 7) + 12 + Math.Abs(Offset.X));
        int height = Math.Min(854, (Size * 3 + 1) / 2 + 8 + Math.Abs(Offset.Y));
        int left = Anchor.X;
        if (Align == StringAlignment.Center) left -= width / 2;
        if (Align == StringAlignment.Far) left -= width;
        int inset = Math.Min(24, Size / 3);
        int anchor = Limit(Anchor.X, inset, 479 - inset);
        return new Rectangle(left + anchor - Anchor.X, Math.Min(Anchor.Y, 854 - inset), width, height);
    }

    private static int Limit(int value, int min, int max) { return Math.Max(min, Math.Min(max, value)); }

    internal void Write(BinaryWriter writer)
    {
        writer.Write((ushort)Anchor.X);
        writer.Write((ushort)Anchor.Y);
        writer.Write(FontName);
        writer.Write((byte)Size);
        writer.Write(Bold);
        writer.Write(Fill.ToArgb());
        writer.Write((byte)Align);
        writer.Write(ShadowEnabled);
        writer.Write(Shadow.ToArgb());
        writer.Write((sbyte)Offset.X);
        writer.Write((sbyte)Offset.Y);
    }

    internal static OverlayStyle Read(BinaryReader reader)
    {
        var at = new Point(reader.ReadUInt16(), reader.ReadUInt16());
        string font = reader.ReadString();
        int size = reader.ReadByte();
        bool bold = reader.ReadBoolean();
        Color fill = Color.FromArgb(reader.ReadInt32());
        int align = reader.ReadByte();
        bool hasShadow = reader.ReadBoolean();
        Color shadow = Color.FromArgb(reader.ReadInt32());
        var offset = new Point(reader.ReadSByte(), reader.ReadSByte());
        if (font.Length > 100 || align > 2 || at.X >= 480 || at.Y >= 854 || size < 8 || size > 112 ||
            Math.Abs(offset.X) > 24 || Math.Abs(offset.Y) > 24)
            throw new InvalidDataException("Ungültiger Overlay-Stil.");
        return new OverlayStyle(at, font, size, bold, fill, (StringAlignment)align, hasShadow, shadow, offset);
    }
}

internal sealed class OverlayLayout
{
    internal const int Count = 6;
    internal static readonly string[] Names = { "Uhrzeit", "Datum", "CPU-Auslastung", "CPU-Temperatur", "GPU-Auslastung", "GPU-Temperatur" };
    internal static readonly int[] Flags = { OverlayControl.Time, OverlayControl.Date, OverlayControl.CpuLoad,
        OverlayControl.CpuTemperature, OverlayControl.GpuLoad, OverlayControl.GpuTemperature };
    internal static readonly OverlayLayout Default = new OverlayLayout(new OverlayStyle[Count]);
    private readonly OverlayStyle[] styles;

    private OverlayLayout(OverlayStyle[] styles) { this.styles = styles; }
    internal OverlayStyle this[int index] { get { return styles[index]; } }

    internal OverlayLayout With(int index, OverlayStyle style)
    {
        if (ReferenceEquals(styles[index], style) || (style != null && style.Equals(styles[index]))) return this;
        var next = (OverlayStyle[])styles.Clone();
        next[index] = style;
        foreach (OverlayStyle value in next) if (value != null) return new OverlayLayout(next);
        return Default;
    }

    internal static OverlayStyle Original(int index, int options)
    {
        int x = 240, y = 46, size = 24;
        var align = StringAlignment.Center;
        if (index < 2)
        {
            y = (index == 0 ? 52 : 176) + ((options & OverlayControl.Hardware) == 0 ? 0 : 47);
            size = index == 0 ? 94 : 30;
        }
        else if (index < 4)
        {
            align = StringAlignment.Near;
            x = index == 3 && (options & OverlayControl.CpuLoad) != 0 ? 113 : 25;
        }
        else
        {
            align = StringAlignment.Far;
            x = index == 4 && (options & OverlayControl.GpuTemperature) != 0 ? 361 : 455;
        }
        return new OverlayStyle(new Point(x, y), "Segoe UI Variable", size, true, Color.White, align,
            true, Color.FromArgb(120, Color.Black), new Point(0, 2));
    }

    internal void Write(BinaryWriter writer)
    {
        foreach (OverlayStyle style in styles)
        {
            writer.Write(style != null);
            if (style != null) style.Write(writer);
        }
    }

    internal static OverlayLayout Read(BinaryReader reader)
    {
        var layout = Default;
        for (int i = 0; i < Count; i++)
            if (reader.ReadBoolean()) layout = layout.With(i, OverlayStyle.Read(reader));
        return layout;
    }
}
