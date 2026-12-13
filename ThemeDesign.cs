using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;

internal enum ElementKind : byte { Clock, Date, Sensor, Text, Icon, Image, Rectangle, Ellipse, Line }

internal sealed class ThemeAsset
{
    internal readonly byte[] Data;
    internal readonly int Width, Height;
    internal ThemeAsset(byte[] data, int width, int height) { Data = data; Width = width; Height = height; }

    internal static ThemeAsset Import(string path)
    {
        using (var file = File.OpenRead(path))
        {
            if (file.Length > 8 * 1024 * 1024) throw new InvalidDataException("Grafikdatei überschreitet 8 MiB.");
            using (var input = Image.FromStream(file, false, true))
            {
                if ((!input.RawFormat.Equals(ImageFormat.Png) && !input.RawFormat.Equals(ImageFormat.Jpeg)) ||
                    (long)input.Width * input.Height > 16000000)
                    throw new InvalidDataException("Eine statische PNG- oder JPEG-Grafik mit höchstens 16 Millionen Pixeln auswählen.");
                double scale = Math.Min(1, Math.Min(480.0 / input.Width, 854.0 / input.Height));
                int width = Math.Max(1, (int)Math.Round(input.Width * scale)), height = Math.Max(1, (int)Math.Round(input.Height * scale));
                using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb))
                using (var encoded = new MemoryStream())
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(input, new Rectangle(0,0,width,height), 0,0,input.Width,input.Height,GraphicsUnit.Pixel);
                    }
                    bmp.Save(encoded,ImageFormat.Png);
                    if (encoded.Length > ThemeDesign.AssetLimit) throw new InvalidDataException("Aufbereitete Grafik überschreitet 2 MiB.");
                    return new ThemeAsset(encoded.ToArray(),width,height);
                }
            }
        }
    }
}

internal sealed class ThemeElement
{
    public override string ToString() { return Name; }
    internal Guid Id = Guid.NewGuid();
    internal ElementKind Kind;
    internal string Name, Text = "", FontName = "Segoe UI", Prefix = "", Suffix = "", Missing = "—", Target = "";
    internal bool Visible = true, Locked, Bold = true, Italic, Unit = true, Aspect = true;
    internal int X = 240, Y = 180, Width = 140, Height = 70, Angle, Size = 32, Source, Format;
    internal byte Opacity = 255, Blur, Spread;
    internal sbyte ShadowX, ShadowY = 2;
    internal Color Fill = Color.White, Outline = Color.Transparent, Shadow = Color.Transparent, IconColor = Color.White;
    internal int Stroke, Align = 1, Icon, IconSize = 24, IconGap = 6;
    internal bool IconRight;
    internal ThemeAsset Asset;

    internal ThemeElement Copy() { return (ThemeElement)MemberwiseClone(); }
    internal bool IsText { get { return Kind <= ElementKind.Text; } }
    internal bool SupportsShadow { get { return IsText || Kind==ElementKind.Icon; } }
    internal bool HasShadow { get { return SupportsShadow && Shadow.A!=0; } }
    internal bool HasOutline { get { return Stroke!=0 && Outline.A!=0; } }
    internal bool Paints
    {
        get
        {
            return Visible && Opacity != 0 && (Kind == ElementKind.Image ? Asset != null :
                (Kind != ElementKind.Line && Fill.A != 0) || (Kind == ElementKind.Line && Stroke > 0 && Outline.A != 0) ||
                HasOutline || HasShadow || (Kind==ElementKind.Sensor && Icon!=0 && IconColor.A!=0));
        }
    }

    internal bool SameRaster(ThemeElement b,bool compareAssetBytes=false)
    {
        return X==b.X && Y==b.Y && Width==b.Width && Height==b.Height && Angle==b.Angle && Size==b.Size &&
            Kind==b.Kind && Bold==b.Bold && Italic==b.Italic && FontName==b.FontName && Opacity==b.Opacity && Align==b.Align &&
            Fill.ToArgb()==b.Fill.ToArgb() && Outline.ToArgb()==b.Outline.ToArgb() && Shadow.ToArgb()==b.Shadow.ToArgb() &&
            ShadowX==b.ShadowX && ShadowY==b.ShadowY && Blur==b.Blur && Spread==b.Spread && Stroke==b.Stroke &&
            (ReferenceEquals(Asset,b.Asset) || (compareAssetBytes && Asset!=null && b.Asset!=null &&
                Asset.Width==b.Asset.Width && Asset.Height==b.Asset.Height && Asset.Data.Length==b.Asset.Data.Length &&
                SegmentedJpeg.Equal(Asset.Data,0,b.Asset.Data,0,Asset.Data.Length))) && Icon==b.Icon && IconColor.ToArgb()==b.IconColor.ToArgb() &&
            IconSize==b.IconSize && IconGap==b.IconGap && IconRight==b.IconRight;
    }
}

internal sealed class ThemeDesign
{
    internal const int MaxElements = 32, AssetLimit = 2 * 1024 * 1024, AssetBudget = 4 * 1024 * 1024;
    internal const int MinCoordinate=short.MinValue, MaxCoordinate=short.MaxValue, MaxExtent=4096;
    internal static readonly string[] Kinds = {"Uhrzeit","Datum","Sensorwert","Text","Symbol","Grafik","Rechteck","Ellipse","Linie"};
    internal const int SourceCount=GpuPerformanceReading.FirstSource+GpuPerformanceReading.Count;
    private static readonly int[] SourceFlags = {OverlayControl.CpuLoad,OverlayControl.CpuTemperature,OverlayControl.GpuLoad,OverlayControl.GpuTemperature};
    internal static readonly string[] Icons = {"Ohne Symbol","CPU (Chip)","GPU (Grafikkarte)","Thermometer",
        "Auslastung (Balken)","Lüfter","Arbeitsspeicher","Uhr","Kalender","Blitz","Leistung (Messgerät)"};
    internal static readonly string[] Times = {"HH:mm","H:mm","HH:mm:ss","H:mm:ss","h:mm tt","hh:mm tt"};
    internal static readonly string[] Dates = {"dd.MM.yyyy","dd.MM.yy","dd.MM.","d. MMMM","d. MMMM yyyy","ddd, dd.MM.",
        "ddd, dd.MM.yyyy","dddd, d. MMMM","dddd, d. MMMM yyyy","dddd","ddd","yyyy-MM-dd"};
    internal readonly ThemeElement[] Elements;
    internal readonly bool[] OnScreen;
    internal readonly bool Legacy, Seconds, HasClock, HasDate;
    private readonly bool hasNonBoardElements;
    internal readonly int Flags, AssetBytes;
    internal readonly int GpuPerformanceOptions;
    internal int AvailableFlags
    {
        get
        {
            int flags=Flags&~(GigabyteSensors.ServiceFlags&~GigabyteSensors.AvailableFlags);
            return !hasNonBoardElements && (flags&GigabyteSensors.ServiceFlags)==0?flags&~OverlayControl.Scene:flags;
        }
    }

    internal ThemeDesign(IEnumerable<ThemeElement> values, bool legacy = false, bool editor = false)
    {
        var list = new List<ThemeElement>();
        var visible = new List<bool>();
        var ids = new HashSet<Guid>();
        var assets = new HashSet<ThemeAsset>();
        Legacy = legacy;
        foreach (ThemeElement e in values)
        {
            Validate(e);
            if (list.Count == MaxElements || !ids.Add(e.Id)) throw new InvalidDataException("Höchstens 32 Elemente mit eindeutigen IDs sind möglich.");
            if (e.Asset != null && assets.Add(e.Asset)) AssetBytes += e.Asset.Data.Length;
            list.Add(e.Copy());
            bool paints=e.Paints && (editor || legacy || ThemeScene.MayAppear(e));
            visible.Add(paints);
            if (!paints) continue;
            Flags |= OverlayControl.Scene;
            if(e.Kind!=ElementKind.Sensor || ServiceSourceFlag(e.Source)==0)hasNonBoardElements=true;
            if(e.Kind==ElementKind.Sensor && (WindowsReading.Family(e.Source)==0 || e.Target.Length!=0))
            {
                Flags|=SensorFlag(e.Source);
                if(e.Source>=GpuPerformanceReading.FirstSource)GpuPerformanceOptions|=1<<(e.Source-GpuPerformanceReading.FirstSource);
            }
            if (e.Kind == ElementKind.Clock) { HasClock = true; Seconds |= e.Format == 2 || e.Format == 3; }
            if (e.Kind == ElementKind.Date) HasDate = true;
        }
        if (AssetBytes > AssetBudget) throw new InvalidDataException("Grafiken überschreiten insgesamt 4 MiB.");
        Elements = list.ToArray();
        OnScreen = visible.ToArray();
    }

    internal static ThemeDesign Migrate(int options, OverlayLayout old)
    {
        var list = new List<ThemeElement>();
        for (int i=0;i<OverlayLayout.Count;i++)
        {
            if ((options & OverlayLayout.Flags[i]) == 0) continue;
            var s = old[i] ?? OverlayLayout.Original(i,options);
            var id = new byte[16]; id[0]=(byte)(i+1);
            list.Add(new ThemeElement { Id=new Guid(id), Kind=i<2?(ElementKind)i:ElementKind.Sensor, Name=OverlayLayout.Names[i],
                Visible=i!=1 || (options & OverlayControl.Time)!=0, Source=Math.Max(0,i-2), Format=i==1?7:0,
                X=s.Anchor.X,Y=s.Anchor.Y,FontName=s.FontName,Size=s.Size,Bold=s.Bold,Fill=s.Fill,
                Align=(int)s.Align,Shadow=s.ShadowEnabled?s.Shadow:Color.Transparent,ShadowX=(sbyte)s.Offset.X,ShadowY=(sbyte)s.Offset.Y });
        }
        return new ThemeDesign(list,true);
    }

    internal static string TimeText(ThemeElement item, DateTime date)
    {
        string format=item.Kind==ElementKind.Clock?Times[item.Format]:Dates[item.Format];
        CultureInfo culture=CultureInfo.CurrentCulture;
        if (item.Kind==ElementKind.Clock && item.Format>=4 && String.IsNullOrEmpty(culture.DateTimeFormat.AMDesignator))
            culture=CultureInfo.GetCultureInfo("en-US");
        return date.ToString(format,culture);
    }

    internal static string Content(ThemeElement e, DateTime now, HardwareReading r)
    {
        if (e.Kind==ElementKind.Clock || e.Kind==ElementKind.Date) return TimeText(e,now);
        if (e.Kind==ElementKind.Text) return e.Text;
        if (e.Kind!=ElementKind.Sensor) return "";
        return SensorText(e,SensorValue(e,r));
    }

    internal static int SensorValue(ThemeElement element,HardwareReading reading)
    {
        int source=element.Source;
        if(source==GigabyteSensors.PackagePowerSource)return reading.PackagePower;
        if(source>=GpuPerformanceReading.FirstSource)return reading.GpuPerformance.Value(source-GpuPerformanceReading.FirstSource);
        if(source>=WindowsReading.FirstSource)return reading.Windows==null?-1:reading.Windows.Value(element);
        switch(source)
        {
            case 0: return reading.CpuLoad;
            case 1: return reading.CpuTemperature;
            case 2: return reading.GpuLoad;
            case 3: return reading.GpuTemperature;
            default: return IsBoardSource(source)?reading.BoardTemperature(source-GigabyteSensors.FirstSource):
                reading.Nvidia.Value(source-NvidiaReading.FirstSource);
        }
    }

    internal static string SensorText(ThemeElement e,int value)
    {
        string content=value<0?e.Missing:e.Source==GigabyteSensors.PackagePowerSource?
            (value/10m).ToString("0.0",CultureInfo.CurrentCulture)+(e.Unit?" W":""):
            e.Source>=GpuPerformanceReading.FirstSource?GpuPerformanceReading.Format(e.Source-GpuPerformanceReading.FirstSource,value,e.Unit):
            e.Source>=WindowsReading.FirstSource?WindowsReading.Format(e.Source,value,e.Unit):
            e.Source>=NvidiaReading.FirstSource?NvidiaReading.Format(e.Source-NvidiaReading.FirstSource,value,e.Unit):
            value.ToString(CultureInfo.CurrentCulture)+(e.Unit?(e.Source==0 || e.Source==2?" %":" °C"):"");
        return (e.Text.Length==0?"":e.Text+" ")+e.Prefix+content+e.Suffix;
    }

    internal static bool IsBoardSource(int source) { return source>=GigabyteSensors.FirstSource && source<NvidiaReading.FirstSource; }

    internal static int ServiceSourceFlag(int source)
    {
        if(source==GigabyteSensors.PackagePowerSource)return GigabyteSensors.PackagePowerFlag;
        return IsBoardSource(source)?1<<(GigabyteSensors.FlagShift+source-GigabyteSensors.FirstSource):0;
    }

    internal static int SensorFlag(int source)
    {
        if(source<GigabyteSensors.FirstSource)return SourceFlags[source];
        int service=ServiceSourceFlag(source);
        if(service!=0)return service;
        if(source>=GpuPerformanceReading.FirstSource)return GpuPerformanceReading.SchedulerFlag;
        if(source>=WindowsReading.FirstSource)return WindowsReading.Flag;
        return 1<<(NvidiaReading.Shift+source-NvidiaReading.FirstSource);
    }

    internal bool VisuallyMatches(IList<ThemeElement> candidate,bool compareAssetBytes=false)
    {
        if(candidate.Count!=Elements.Length)return false;
        for(int i=0;i<Elements.Length;i++)
        {
            var a=Elements[i];var b=candidate[i];
            if(a.Id!=b.Id || a.Visible!=b.Visible || a.Format!=b.Format || a.Text!=b.Text || a.Source!=b.Source ||
                a.Unit!=b.Unit || a.Prefix!=b.Prefix || a.Suffix!=b.Suffix || a.Missing!=b.Missing || a.Target!=b.Target ||
                !a.SameRaster(b,compareAssetBytes))
                return false;
        }
        return true;
    }

    internal static void Validate(ThemeElement e)
    {
        if (e.Kind>ElementKind.Line || e.Id==Guid.Empty || e.Name==null || e.Name.Length>64 || e.Text.Length>160 ||
            e.FontName.Length>100 || e.Prefix.Length>24 || e.Suffix.Length>24 || e.Missing.Length>24 ||
            e.X<MinCoordinate || e.X>MaxCoordinate || e.Y<MinCoordinate || e.Y>MaxCoordinate ||
            e.Width<1 || e.Width>MaxExtent || e.Height<1 || e.Height>MaxExtent ||
            e.Size<8 || e.Size>112 || e.Angle < -180 || e.Angle>180 || e.Align<0 || e.Align>2 || e.Source<0 || e.Source>=SourceCount ||
            !WindowsReading.ValidTarget(e.Source,e.Target) || (e.Kind!=ElementKind.Sensor && e.Target.Length!=0) ||
            e.Format<0 || e.Format >= (e.Kind==ElementKind.Clock?Times.Length:Dates.Length) ||
            e.Stroke<0 || e.Stroke>24 || e.Blur>8 || e.Spread>6 || Math.Abs((int)e.ShadowX)>24 || Math.Abs((int)e.ShadowY)>24 ||
            e.Icon<0 || e.Icon>=Icons.Length || e.IconSize<8 || e.IconSize>112 || e.IconGap<0 || e.IconGap>40)
            throw new InvalidDataException("Ungültige Elementparameter.");
    }

    internal bool NeedsExtendedGeometry
    {
        get
        {
            foreach(var e in Elements)
                if(e.X<0 || e.X>=480 || e.Y<0 || e.Y>=854 || e.Width>480 || e.Height>854) return true;
            return false;
        }
    }

    internal bool HasWindowsSources
    {
        get { return Array.Exists(Elements,e=>e.Kind==ElementKind.Sensor && e.Source>=WindowsReading.FirstSource); }
    }

    internal void Write(BinaryWriter w,bool targets=false)
    {
        w.Write(Legacy);
        var assets=new List<ThemeAsset>();
        foreach(var e in Elements) if(e.Asset!=null && !assets.Contains(e.Asset)) assets.Add(e.Asset);
        w.Write((byte)assets.Count);
        foreach(var a in assets)
        {
            w.Write((ushort)a.Width); w.Write((ushort)a.Height); w.Write(a.Data.Length); w.Write(a.Data);
        }
        w.Write((byte)Elements.Length);
        foreach(var e in Elements)
        {
            w.Write(e.Id.ToByteArray()); w.Write((byte)e.Kind);
            w.Write(e.Name); w.Write(e.Text); w.Write(e.FontName); w.Write(e.Prefix); w.Write(e.Suffix); w.Write(e.Missing);
            w.Write((byte)((e.Visible?1:0)|(e.Locked?2:0)|(e.Bold?4:0)|(e.Italic?8:0)|(e.Unit?16:0)|(e.Aspect?32:0)|(e.IconRight?64:0)));
            w.Write((short)e.X); w.Write((short)e.Y); w.Write((ushort)e.Width); w.Write((ushort)e.Height); w.Write((short)e.Angle);
            foreach(int v in new[]{e.Size,e.Source,e.Format,e.Opacity,e.Blur,e.Spread,e.Stroke,e.Align,e.Icon,e.IconSize,e.IconGap}) w.Write((byte)v);
            w.Write(e.ShadowX); w.Write(e.ShadowY);
            w.Write(e.Fill.ToArgb()); w.Write(e.Outline.ToArgb()); w.Write(e.Shadow.ToArgb()); w.Write(e.IconColor.ToArgb());
            w.Write((sbyte)assets.IndexOf(e.Asset));
            if(targets && e.Kind==ElementKind.Sensor && WindowsReading.Family(e.Source)!=0)w.Write(e.Target);
        }
    }

    internal static ThemeDesign Read(BinaryReader r, bool extended=false,bool targets=false)
    {
        bool legacy=r.ReadBoolean();
        int count=r.ReadByte(), used=0;
        if(count>MaxElements) throw new InvalidDataException("Zu viele Grafiken.");
        var assets=new ThemeAsset[count];
        for(int i=0;i<count;i++)
        {
            int w=r.ReadUInt16(),h=r.ReadUInt16(),length=r.ReadInt32();
            if(w<1||w>480||h<1||h>854||length<1||length>AssetLimit||length>AssetBudget-used) throw new InvalidDataException("Ungültige Grafik.");
            var bytes=r.ReadBytes(length);
            if(bytes.Length!=length) throw new EndOfStreamException();
            assets[i]=new ThemeAsset(bytes,w,h);
            used+=length;
        }
        count=r.ReadByte();
        if(count>MaxElements) throw new InvalidDataException("Zu viele Elemente.");
        var elements=new ThemeElement[count];
        for(int i=0;i<count;i++)
        {
            var e=new ThemeElement {Id=new Guid(r.ReadBytes(16)),Kind=(ElementKind)r.ReadByte(),Name=r.ReadString(),Text=r.ReadString(),
                FontName=r.ReadString(),Prefix=r.ReadString(),Suffix=r.ReadString(),Missing=r.ReadString()};
            int flags=r.ReadByte();
            e.Visible=(flags&1)!=0; e.Locked=(flags&2)!=0; e.Bold=(flags&4)!=0; e.Italic=(flags&8)!=0;
            e.Unit=(flags&16)!=0; e.Aspect=(flags&32)!=0; e.IconRight=(flags&64)!=0;
            e.X=extended?(int)r.ReadInt16():r.ReadUInt16(); e.Y=extended?(int)r.ReadInt16():r.ReadUInt16();
            e.Width=r.ReadUInt16(); e.Height=r.ReadUInt16(); e.Angle=r.ReadInt16();
            if(!extended && (e.X>=480 || e.Y>=854 || e.Width>480 || e.Height>854))
                throw new InvalidDataException("Ungültige Geometrie im älteren Profilformat.");
            e.Size=r.ReadByte(); e.Source=r.ReadByte(); e.Format=r.ReadByte(); e.Opacity=r.ReadByte(); e.Blur=r.ReadByte();
            e.Spread=r.ReadByte(); e.Stroke=r.ReadByte(); e.Align=r.ReadByte(); e.Icon=r.ReadByte(); e.IconSize=r.ReadByte(); e.IconGap=r.ReadByte();
            e.ShadowX=r.ReadSByte(); e.ShadowY=r.ReadSByte();
            e.Fill=Color.FromArgb(r.ReadInt32()); e.Outline=Color.FromArgb(r.ReadInt32());
            e.Shadow=Color.FromArgb(r.ReadInt32()); e.IconColor=Color.FromArgb(r.ReadInt32());
            int index=r.ReadSByte();
            if(index < -1 || index>=assets.Length) throw new InvalidDataException("Ungültige Grafikreferenz.");
            if(index>=0) e.Asset=assets[index];
            if(targets && e.Kind==ElementKind.Sensor && WindowsReading.Family(e.Source)!=0)e.Target=r.ReadString();
            elements[i]=e;
        }
        return new ThemeDesign(elements,legacy);
    }
}
