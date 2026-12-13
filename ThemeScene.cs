using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

internal sealed class ThemeScene : IDisposable
{
    internal const int ResourceLimit = 9 * 1024 * 1024;
    private static readonly Rectangle Screen = new Rectangle(0,0,480,854);
    private const int Columns=(TurboJpeg.Width+TurboJpeg.TileWidth-1)/TurboJpeg.TileWidth;
    private readonly bool keepPortrait;
    private readonly Dictionary<Guid,Sprite> slots=new Dictionary<Guid,Sprite>();
    private readonly Dictionary<ThemeAsset,Bitmap> images=new Dictionary<ThemeAsset,Bitmap>();
    private readonly List<Sprite> order=new List<Sprite>();
    private ThemeDesign previous;
    private int previousBoardAvailability;
    private HardwareReading previousReading;
    private int bytes;
    private byte[] mask, spread, blur;
    internal int Bytes { get { return bytes + (mask==null?0:mask.Length*3); } }
    internal ThemeScene(bool keepPortrait) { this.keepPortrait=keepPortrait; }

    internal static Rectangle Wire(Rectangle rect) { return new Rectangle(854-rect.Bottom,rect.X,rect.Height,rect.Width); }

    internal static bool Hot(Rectangle tile, ThemeDesign design)
    {
        if(design==null) return false;
        int available=GigabyteSensors.AvailableFlags;
        for(int i=0;i<design.Elements.Length;i++)
        {
            var e=design.Elements[i];
            if(!design.OnScreen[i] || e.Kind!=ElementKind.Sensor || (ThemeDesign.ServiceSourceFlag(e.Source)&~available)!=0)continue;
            int width=Math.Min(480,e.Size*6+(e.Icon==0?0:e.IconSize+e.IconGap)+38), height=e.Size*2+42;
            var region=new Rectangle(e.X-(e.Align==0?0:e.Align==1?width/2:width)-28,e.Y-28,width+56,height+56);
            if(e.Angle!=0) region.Inflate(height,width);
            if(Wire(region).IntersectsWith(tile)) return true;
        }
        return false;
    }

    internal int Update(ThemeDesign design,DateTime now,HardwareReading reading,Action<Rectangle> damage,int available)
    {
        int limit=Math.Min(ResourceLimit,available);
        int board=GigabyteSensors.AvailableFlags;
        bool configuration=!ReferenceEquals(previous,design) || board!=previousBoardAvailability;
        if(configuration)
        {
            var obsolete=new List<Guid>();
            var needed=new HashSet<Guid>();
            var assets=new HashSet<ThemeAsset>();
            bool anyShadow=false;
            for(int i=0;i<design.Elements.Length;i++)
            {
                if(!design.OnScreen[i])continue;
                var e=design.Elements[i];
                if(e.Kind==ElementKind.Sensor && (ThemeDesign.ServiceSourceFlag(e.Source)&~board)!=0)continue;
                needed.Add(e.Id); if(e.Asset!=null)assets.Add(e.Asset); anyShadow|=e.HasShadow;
            }
            foreach(var pair in slots) if(!needed.Contains(pair.Key)) obsolete.Add(pair.Key);
            foreach(Guid id in obsolete)
            {
                Sprite old=slots[id]; Mark(damage,old); Drop(old); slots.Remove(id);
            }
            var lost=new List<ThemeAsset>();
            foreach(var p in images) if(!assets.Contains(p.Key)) lost.Add(p.Key);
            foreach(var a in lost)
            {
                images[a].Dispose(); images.Remove(a); bytes-=a.Width*a.Height*4;
            }
            if(!anyShadow)mask=spread=blur=null;
        }
        int drawn=0, ordinal=0;
        var originalOrder=configuration?new Dictionary<Guid,int>():null;
        if(configuration)
            foreach(var s in order)originalOrder[s.Element.Id]=s.Order;
        if(configuration) order.Clear();
        for(int i=0;i<design.Elements.Length;i++)
        {
            if(!design.OnScreen[i])continue;
            var e=design.Elements[i];
            if(e.Kind==ElementKind.Sensor && (ThemeDesign.ServiceSourceFlag(e.Source)&~board)!=0)continue;
            Sprite s;
            slots.TryGetValue(e.Id,out s);
            string text=!configuration && s!=null && e.Kind==ElementKind.Sensor &&
                ThemeDesign.SensorValue(e,reading)==ThemeDesign.SensorValue(e,previousReading)
                ?s.Text:ThemeDesign.Content(e,now,reading);
            if(s==null || s.Text!=text || (!ReferenceEquals(s.Element,e) && !s.Element.SameRaster(e)))
            {
                if(s!=null) { Mark(damage,s); Drop(s); slots.Remove(e.Id); }
                s=Render(e,text,limit);
                slots[e.Id]=s;
                Mark(damage,s);
                drawn++;
            }
            s.Order=ordinal;
            s.Element=e;
            if(configuration) order.Add(s); else order[ordinal]=s;
            ordinal++;
        }
        if(configuration && damage!=null)
            for(int first=0;first<order.Count;first++)
            {
                int oldFirst;
                if(!originalOrder.TryGetValue(order[first].Element.Id,out oldFirst))continue;
                for(int second=first+1;second<order.Count;second++)
                {
                    int oldSecond;
                    if(originalOrder.TryGetValue(order[second].Element.Id,out oldSecond) && oldFirst>oldSecond)
                        Mark(damage,order[first],order[second]);
                }
            }
        previous=design;
        previousBoardAvailability=board;
        previousReading=reading;
        if(Bytes>limit) throw new InvalidOperationException("Overlay-Masken überschreiten das Arbeitsbudget.");
        return drawn;
    }

    private static void Mark(Action<Rectangle> target,Sprite sprite,Sprite other=null)
    {
        if(target==null || sprite.Coverage==null || (other!=null && other.Coverage==null))return;
        for(int tile=0;tile<sprite.Coverage.Length;tile++)
        {
            if(!sprite.Coverage[tile] || (other!=null && !other.Coverage[tile]))continue;
            int x=tile%Columns*TurboJpeg.TileWidth;
            target(new Rectangle(x,tile/Columns*TurboJpeg.TileHeight,Math.Min(TurboJpeg.TileWidth,TurboJpeg.Width-x),TurboJpeg.TileHeight));
        }
    }

    internal void Invalidate(Action<Rectangle> target)
    { foreach(var s in order) Mark(target,s); }

    internal Rectangle Bounds(Guid id)
    {
        Sprite result;
        return slots.TryGetValue(id,out result)?result.Area:Rectangle.Empty;
    }
    internal bool Covers(Rectangle tile)
    {
        int index=tile.Y/TurboJpeg.TileHeight*Columns+tile.X/TurboJpeg.TileWidth;
        foreach(var s in order)if(s.Coverage!=null && s.Coverage[index])return true;
        return false;
    }
    internal void Paint(Graphics graphics)
    { foreach(var s in order) if(s.Portrait!=null) graphics.DrawImage(s.Portrait,s.PaintArea); }

    internal void Blend(byte[] target,Rectangle tile)
    {
        foreach(var s in order)
        {
            if(s.Pixels==null || !s.Coverage[tile.Y/TurboJpeg.TileHeight*Columns+tile.X/TurboJpeg.TileWidth])continue;
            Rectangle wire=Wire(s.Area);
            Rectangle area=Rectangle.Intersect(wire,tile);
            if(area.Width==0 || area.Height==0) continue;
            for(int y=area.Top;y<area.Bottom;y++)
            {
                int a=((y-wire.Top)*wire.Width+area.Left-wire.Left)*4;
                int b=((y-tile.Y)*tile.Width+area.Left-tile.X)*3;
                for(int x=area.Left;x<area.Right;x++,a+=4,b+=3)
                {
                    int alpha=s.Pixels[a+3];
                    if(alpha==0)continue;
                    for(int channel=0;channel<3;channel++)
                        target[b+channel]=(byte)(s.Pixels[a+channel]+(target[b+channel]*(255-alpha)+127)/255);
                }
            }
        }
    }

    private Bitmap ImageFor(ThemeAsset asset,int limit)
    {
        Bitmap image;
        if(images.TryGetValue(asset,out image)) return image;
        int cost=asset.Width*asset.Height*4;
        Require(cost,limit);
        using(var stream=new MemoryStream(asset.Data,false))
        using(var input=Image.FromStream(stream,false,true))
        {
            if(input.Width!=asset.Width || input.Height!=asset.Height || !input.RawFormat.Equals(ImageFormat.Png))
                throw new InvalidDataException("Gespeicherte Overlay-Grafik ist beschädigt.");
            image=new Bitmap(input);
        }
        images.Add(asset,image);
        bytes+=cost;
        return image;
    }

    private void Require(int extra,int limit)
    { if(extra>limit-Bytes)throw new InvalidOperationException("Overlay-Grafiken und Masken überschreiten das Arbeitsbudget."); }

    internal Rectangle Geometry(Guid id)
    {
        Sprite result;
        return slots.TryGetValue(id,out result)?result.Geometry:Rectangle.Empty;
    }

    internal static bool MayAppear(ThemeElement e)
    {
        if(e.Kind==ElementKind.Clock || e.Kind==ElementKind.Date || (e.Kind==ElementKind.Sensor && e.Source>=NvidiaReading.FirstSource))
        {
            // Use a conservative envelope for variable date/time text, respecting alignment and rotation.
            int width=e.Size*(e.Kind==ElementKind.Clock?48:e.Kind==ElementKind.Date?240:
                2*(e.Text.Length+e.Prefix.Length+e.Suffix.Length+Math.Max(e.Missing.Length,17)))+
                (e.Kind==ElementKind.Sensor && e.Icon!=0?e.IconSize+e.IconGap:0);
            int x=e.X-(e.Align==2?width:e.Align==1?width/2:0);
            using(var path=new GraphicsPath())
            using(var turn=new Matrix())
            {
                path.AddRectangle(new Rectangle(x-e.Size,e.Y-e.Size,width+2*e.Size,4*e.Size));
                turn.RotateAt(e.Angle,new PointF(e.X,e.Y));
                var extent=path.GetBounds(turn);
                extent.Inflate(48,48);
                return extent.IntersectsWith(Screen);
            }
        }
        using(var path=new GraphicsPath())
        using(var icon=new GraphicsPath())
        using(var turn=new Matrix())
        {
            turn.RotateAt(e.Angle,new PointF(e.X,e.Y));
            if(e.Kind!=ElementKind.Sensor)
            {
                BuildPaths(e,e.Text,path,icon);
                return Screen.IntersectsWith(PaintBounds(e,path,icon,turn));
            }
            // Check the missing state and the bounded range of the sampler when a layout is published.
            int max=e.Source==1?-1:e.Source>=GigabyteSensors.FirstSource?255:e.Source==3?150:100;
            for(int reading=-1;reading<=max;reading++)
            {
                path.Reset();icon.Reset();
                BuildPaths(e,ThemeDesign.SensorText(e,reading),path,icon);
                if(Screen.IntersectsWith(PaintBounds(e,path,icon,turn)))return true;
            }
            return false;
        }
    }

    internal static Rectangle BudgetArea(ThemeElement e)
    {
        string text=e.Text;
        if(e.Kind==ElementKind.Clock || e.Kind==ElementKind.Date)
            text=ThemeDesign.TimeText(e,new DateTime(2026,9,30,23,58,59));
        else if(e.Kind==ElementKind.Sensor)
            text=ThemeDesign.SensorText(e,888);
        using(var path=new GraphicsPath())
        using(var icon=new GraphicsPath())
        using(var turn=new Matrix())
        {
            BuildPaths(e,text,path,icon);
            turn.RotateAt(e.Angle,new PointF(e.X,e.Y));
            var area=PaintBounds(e,path,icon,turn);
            if(!area.IsEmpty && e.Kind<=ElementKind.Sensor)area.Inflate(e.Size/4,e.Size/8);
            return Rectangle.Intersect(area,Screen);
        }
    }

    private static Rectangle PaintBounds(ThemeElement e,GraphicsPath path,GraphicsPath icon,Matrix turn)
    {
        RectangleF bounds=InkBounds(e,path,turn,e.Kind==ElementKind.Image || (e.Kind!=ElementKind.Line && e.Fill.A!=0));
        var symbol=InkBounds(e,icon,turn,e.IconColor.A!=0);
        if(!symbol.IsEmpty)bounds=bounds.IsEmpty?symbol:RectangleF.Union(bounds,symbol);
        return bounds.IsEmpty?Rectangle.Empty:Rectangle.FromLTRB((int)Math.Floor(bounds.Left),(int)Math.Floor(bounds.Top),
            (int)Math.Ceiling(bounds.Right),(int)Math.Ceiling(bounds.Bottom));
    }

    private static RectangleF InkBounds(ThemeElement e,GraphicsPath path,Matrix turn,bool fills)
    {
        if(path.PointCount==0)return RectangleF.Empty;
        var ink=path.GetBounds(turn);
        var bounds=fills || e.HasOutline?ink:RectangleF.Empty;
        if(e.HasOutline)bounds.Inflate(e.Stroke/4f,e.Stroke/4f);
        if(!e.HasShadow)return bounds;
        ink.Offset(e.ShadowX,e.ShadowY);
        int reach=e.Blur+e.Spread;
        ink.Inflate(reach,reach);
        return bounds.IsEmpty?ink:RectangleF.Union(bounds,ink);
    }

    private static void BuildPaths(ThemeElement e,string text,GraphicsPath path,GraphicsPath icon)
    {
        if(e.IsText)
        {
            AddText(path,e,text);
            if(e.Kind==ElementKind.Sensor && e.Icon>0 && (e.IconColor.A!=0 || e.HasOutline || e.HasShadow))
            {
                RectangleF bounds=path.PointCount==0?new RectangleF(e.X,e.Y,e.Size,e.Size):path.GetBounds();
                AddIcon(icon,e.Icon,new RectangleF(e.IconRight?bounds.Right+e.IconGap:bounds.Left-e.IconGap-e.IconSize,
                    bounds.Y+(bounds.Height-e.IconSize)/2,e.IconSize,e.IconSize));
            }
        }
        else
        {
            var r=new Rectangle(e.X,e.Y,e.Width,e.Height);
            switch(e.Kind)
            {
                case ElementKind.Image:
                case ElementKind.Rectangle: path.AddRectangle(r); break;
                case ElementKind.Ellipse: path.AddEllipse(r); break;
                case ElementKind.Line: path.AddLine(r.Left,r.Top,r.Right,r.Bottom); break;
                case ElementKind.Icon: AddIcon(path,Math.Max(1,e.Icon),r); break;
            }
        }
    }

    private Sprite Render(ThemeElement e,string text,int limit)
    {
        var result=new Sprite {Element=e,Text=text,Order=-1};
        using(var path=new GraphicsPath())
        using(var icon=new GraphicsPath())
        using(var turn=new Matrix())
        {
            BuildPaths(e,text,path,icon);
            turn.RotateAt(e.Angle,new PointF(e.X,e.Y));
            var geometry=PaintBounds(e,path,icon,turn);
            result.Geometry=geometry;
            if(!Screen.IntersectsWith(geometry))return result;
            bool shade=e.HasShadow && (path.PointCount!=0 || icon.PointCount!=0);
            int reach=shade?e.Blur+e.Spread:0;
            var area=Rectangle.Intersect(Rectangle.Inflate(Screen,reach,reach),Rectangle.Inflate(geometry,2,2));
            int pixels=area.Width*area.Height;
            Bitmap image=e.Kind==ElementKind.Image?ImageFor(e.Asset,limit):null;
            if(shade && (mask==null || mask.Length<pixels))
            {
                Require(pixels*3,limit);
                mask=new byte[pixels]; spread=new byte[pixels]; blur=new byte[pixels];
            }
            Require(pixels*8,limit);
            Bitmap bmp=new Bitmap(area.Width,area.Height,PixelFormat.Format32bppPArgb);
            try
            {
                if(shade)
                {
                    using(var g=Graphics.FromImage(bmp))
                    using(var shadow= (Matrix)turn.Clone())
                    {
                        shadow.Translate(e.ShadowX-area.X,e.ShadowY-area.Y,MatrixOrder.Append);
                        g.Transform=shadow;
                        g.SmoothingMode=SmoothingMode.AntiAlias;
                        if(path.PointCount!=0)g.FillPath(Brushes.White,path);
                        if(icon.PointCount!=0)g.FillPath(Brushes.White,icon);
                    }
                    TintShadow(bmp,e);
                }
                using(var g=Graphics.FromImage(bmp))
                {
                    turn.Translate(-area.X,-area.Y,MatrixOrder.Append);
                    g.Transform=turn;
                    g.SmoothingMode=SmoothingMode.AntiAlias;
                    if(image!=null)
                    {
                        using(var attrs=new ImageAttributes())
                        {
                            var opacity=new ColorMatrix(); opacity.Matrix33=e.Opacity/255f; attrs.SetColorMatrix(opacity);
                            g.InterpolationMode=InterpolationMode.HighQualityBicubic;
                            g.DrawImage(image,new Rectangle(e.X,e.Y,e.Width,e.Height),0,0,image.Width,image.Height,GraphicsUnit.Pixel,attrs);
                        }
                    }
                    else DrawInk(g,e,path,e.Kind==ElementKind.Line?Color.Transparent:e.Fill);
                    DrawInk(g,e,icon,e.IconColor);
                }
                CopyWire(bmp,area,result);
                if(result.Pixels==null)return result;
                result.Cost=result.Pixels.Length+DirtyJpeg.Tiles+128+(keepPortrait?pixels*4:0);
                result.PaintArea=area;
                if(keepPortrait) { result.Portrait=bmp; bmp=null; }
                bytes+=result.Cost;
                return result;
            }
            finally { if(bmp!=null)bmp.Dispose(); }
        }
    }

    private static void DrawInk(Graphics g,ThemeElement e,GraphicsPath path,Color color)
    {
        if(path.PointCount==0)return;
        if(color.A!=0)
            using(var fill=new SolidBrush(ApplyAlpha(color,e.Opacity)))g.FillPath(fill,path);
        if(e.HasOutline)
            using(var pen=new Pen(ApplyAlpha(e.Outline,e.Opacity),e.Stroke/2f))
            { pen.LineJoin=LineJoin.Round; g.DrawPath(pen,path); }
    }

    private static Color ApplyAlpha(Color c,int opacity) { return Color.FromArgb((c.A*opacity+127)/255,c); }

    private static void AddText(GraphicsPath path,ThemeElement e,string text)
    {
        if(String.IsNullOrEmpty(text))return;
        FontFamily family;
        try { family=new FontFamily(e.FontName); }
        catch(ArgumentException) { family=new FontFamily("Segoe UI"); }
        using(family)
        using(var format=StringFormat.GenericTypographic)
        {
            FontStyle style=(e.Bold?FontStyle.Bold:FontStyle.Regular)|(e.Italic?FontStyle.Italic:FontStyle.Regular);
            format.FormatFlags|=StringFormatFlags.NoWrap;
            format.Alignment=(StringAlignment)e.Align;
            if(family.IsStyleAvailable(style))
                path.AddString(text,family,(int)style,e.Size,new PointF(e.X,e.Y),format);
            else
                using(var fallback=new FontFamily("Segoe UI"))
                    path.AddString(text,fallback,(int)style,e.Size,new PointF(e.X,e.Y),format);
        }
    }

    private static void AddIcon(GraphicsPath path,int id,RectangleF r)
    {
        Func<float,float,PointF> p=(x,y)=>new PointF(r.X+x*r.Width,r.Y+y*r.Height);
        switch(id)
        {
            case 1:
                path.AddRectangle(new RectangleF(p(.24f,.24f),new SizeF(r.Width*.52f,r.Height*.52f)));
                path.AddRectangle(new RectangleF(p(.40f,.40f),new SizeF(r.Width*.20f,r.Height*.20f)));
                for(int i=0;i<3;i++)
                {
                    float v=.34f+i*.16f;
                    path.StartFigure(); path.AddLine(p(v,.10f),p(v,.24f));
                    path.StartFigure(); path.AddLine(p(v,.76f),p(v,.90f));
                    path.StartFigure(); path.AddLine(p(.10f,v),p(.24f,v));
                    path.StartFigure(); path.AddLine(p(.76f,v),p(.90f,v));
                }
                break;
            case 2:
                path.AddRectangle(new RectangleF(p(.18f,.29f),new SizeF(r.Width*.73f,r.Height*.42f)));
                path.AddEllipse(new RectangleF(p(.42f,.36f),new SizeF(r.Width*.28f,r.Height*.28f)));
                path.StartFigure(); path.AddLine(p(.18f,.18f),p(.18f,.81f));
                path.StartFigure(); path.AddLines(new[]{p(.33f,.71f),p(.33f,.81f),p(.60f,.81f),p(.60f,.71f)});
                break;
            case 6:
                path.AddRectangle(new RectangleF(p(.2f,.24f),new SizeF(r.Width*.6f,r.Height*.52f)));
                for(int i=1;i<4;i++)
                {
                    float v=i*.17f+.16f;
                    path.StartFigure(); path.AddLine(p(v,.1f),p(v,.24f));
                    path.StartFigure(); path.AddLine(p(v,.76f),p(v,.9f));
                }
                break;
            case 3:
                path.AddEllipse(new RectangleF(p(.34f,.65f),new SizeF(r.Width*.32f,r.Height*.3f)));
                path.StartFigure(); path.AddLine(p(.5f,.12f),p(.5f,.77f)); break;
            case 4:
                for(int i=0;i<3;i++){path.StartFigure();path.AddLine(p(.2f+i*.3f,.85f),p(.2f+i*.3f,.66f-i*.24f));}
                break;
            case 10:
                path.AddArc(new RectangleF(p(.12f,.20f),new SizeF(r.Width*.76f,r.Height*.64f)),180,180);
                path.StartFigure();path.AddLine(p(.50f,.52f),p(.67f,.34f));
                path.StartFigure();path.AddLine(p(.18f,.70f),p(.82f,.70f));
                break;
            case 5:
                path.AddEllipse(new RectangleF(p(.1f,.1f),new SizeF(r.Width*.8f,r.Height*.8f)));
                path.StartFigure();path.AddLines(new[]{p(.52f,.48f),p(.48f,.17f),p(.7f,.34f),p(.52f,.48f),p(.83f,.6f),p(.59f,.7f),p(.52f,.48f),p(.31f,.72f),p(.25f,.44f),p(.52f,.48f)});break;
            case 7:
                path.AddEllipse(new RectangleF(p(.1f,.1f),new SizeF(r.Width*.8f,r.Height*.8f)));
                path.StartFigure();path.AddLines(new[]{p(.5f,.23f),p(.5f,.5f),p(.73f,.62f)});break;
            case 8:
                path.AddRectangle(new RectangleF(p(.14f,.2f),new SizeF(r.Width*.72f,r.Height*.69f)));
                path.StartFigure();path.AddLine(p(.14f,.39f),p(.86f,.39f));break;
            default:
                path.AddLines(new[]{p(.65f,.08f),p(.29f,.52f),p(.57f,.52f),p(.38f,.9f),p(.8f,.39f),p(.52f,.39f),p(.65f,.08f)});break;
        }
        // Rasterize the icon strokes as a silhouette so the text effects can paint its edges.
        using(var pen=new Pen(Color.White,Math.Max(1,Math.Min(r.Width,r.Height)/11f)))
        {
            pen.StartCap=pen.EndCap=LineCap.Round;
            pen.LineJoin=LineJoin.Round;
            path.Widen(pen);
        }
        path.FillMode=FillMode.Winding;
    }

    private unsafe void TintShadow(Bitmap image,ThemeElement e)
    {
        int w=image.Width,h=image.Height;
        BitmapData data=image.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadWrite,PixelFormat.Format32bppPArgb);
        try
        {
            for(int y=0;y<h;y++)
            {
                byte* row=(byte*)data.Scan0+y*data.Stride;
                for(int x=0;x<w;x++)mask[y*w+x]=row[x*4+3];
            }
            byte[] alpha=mask;
            if(e.Spread!=0){Filter(alpha,spread,w,h,e.Spread,true,true);Filter(spread,blur,w,h,e.Spread,false,true);alpha=blur;}
            if(e.Blur!=0){Filter(alpha,spread,w,h,e.Blur,true,false);Filter(spread,mask,w,h,e.Blur,false,false);alpha=mask;}
            int opacity=ApplyAlpha(e.Shadow,e.Opacity).A;
            for(int y=0;y<h;y++)
            {
                byte* row=(byte*)data.Scan0+y*data.Stride;
                for(int x=0;x<w;x++)
                {
                    int a=alpha[y*w+x]*opacity/255;
                    row[x*4]=(byte)(e.Shadow.B*a/255);row[x*4+1]=(byte)(e.Shadow.G*a/255);
                    row[x*4+2]=(byte)(e.Shadow.R*a/255);row[x*4+3]=(byte)a;
                }
            }
        }
        finally {image.UnlockBits(data);}
    }

    private static void Filter(byte[] src,byte[] dst,int w,int h,int radius,bool horizontal,bool maximum)
    {
        for(int y=0;y<h;y++)for(int x=0;x<w;x++)
        {
            int sum=0,start=Math.Max(0,(horizontal?x:y)-radius),end=Math.Min(horizontal?w-1:h-1,(horizontal?x:y)+radius);
            for(int i=start;i<=end;i++)
            {
                int value=src[horizontal?y*w+i:i*w+x];
                sum=maximum?Math.Max(sum,value):sum+value;
            }
            dst[y*w+x]=(byte)(maximum?sum:sum/(radius*2+1));
        }
    }

    private static unsafe void CopyWire(Bitmap bmp,Rectangle rect,Sprite sprite)
    {
        int w=bmp.Width,h=bmp.Height;
        BitmapData data=bmp.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);
        try
        {
            int left=w,right=-1,top=h,bottom=-1;
            bool[] coverage=new bool[DirtyJpeg.Tiles];
            Rectangle visible=Rectangle.Intersect(Screen,rect);
            visible.Offset(-rect.X,-rect.Y);
            for(int y=visible.Top;y<visible.Bottom;y++)
            {
                uint* line=(uint*)((byte*)data.Scan0+y*data.Stride);
                int wireX=853-rect.Y-y;
                for(int x=visible.Left;x<visible.Right;x++)
                {
                    if((line[x]>>24)==0)continue;
                    left=Math.Min(left,x);right=Math.Max(right,x);
                    top=Math.Min(top,y);bottom=Math.Max(bottom,y);
                    coverage[(rect.X+x)/TurboJpeg.TileHeight*Columns+wireX/TurboJpeg.TileWidth]=true;
                }
            }
            if(right<left || bottom<top)return;
            int width=right-left+1,height=bottom-top+1;
            byte[] wire=new byte[width*height*4];
            fixed(byte* output=wire)
                for(int y=top;y<=bottom;y++)
                {
                    uint* line=(uint*)((byte*)data.Scan0+y*data.Stride);
                    for(int x=left;x<=right;x++) ((uint*)output)[(x-left)*height+bottom-y]=line[x];
                }
            sprite.Area=new Rectangle(rect.X+left,rect.Y+top,width,height);
            sprite.Coverage=coverage;
            sprite.Pixels=wire;
        }
        finally {bmp.UnlockBits(data);}
    }

    private void Drop(Sprite s) { bytes-=s.Cost; if(s.Portrait!=null)s.Portrait.Dispose(); }
    public void Dispose()
    {
        foreach(var s in slots.Values) Drop(s);
        foreach(var i in images.Values)i.Dispose();
        slots.Clear(); images.Clear(); order.Clear(); mask=spread=blur=null; previous=null; bytes=0;
    }
    private sealed class Sprite
    {
        internal ThemeElement Element;
        internal string Text;
        internal Rectangle Area,PaintArea,Geometry;
        internal bool[] Coverage;
        internal byte[] Pixels;
        internal Bitmap Portrait;
        internal int Order,Cost;
    }
}
