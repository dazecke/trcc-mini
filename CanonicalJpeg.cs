using System;
using System.Drawing;
using System.Drawing.Imaging;

// A session-local converter. The stored JPEG format remains readable by older builds.
internal sealed class CanonicalJpeg : IDisposable
{
    private readonly TurboJpeg codec;
    internal static readonly int[] VideoQualities={90,85,80,75,70};
    private static readonly int[] ProfileQualities={90,89,85,80,75,70};
    private readonly JpegHeader[] profiles=new JpegHeader[ProfileQualities.Length];
    private readonly byte[] referenceTile=new byte[TurboJpeg.TileWidth*TurboJpeg.TileHeight*3];
    private byte[] importPixels;

    private CanonicalJpeg(TurboJpeg codec)
    {
        this.codec = codec;
    }

    private JpegHeader Profile(int index)
    {
        if(profiles[index]!=null)return profiles[index];
        int length = codec.EncodeTile(referenceTile, TurboJpeg.TileWidth, ProfileQualities[index]);
        var jpeg = new byte[length];
        Buffer.BlockCopy(codec.Jpeg, 0, jpeg, 0, length);
        return profiles[index]=new JpegHeader(jpeg,length);
    }

    private int FindProfile(JpegHeader header)
    {
        for(int i=0;i<profiles.Length;i++)if(header.Matches(Profile(i),false))return i;
        return -1;
    }

    internal static CanonicalJpeg Open()
    {
        TurboJpeg codec = null;
        try
        {
            codec = new TurboJpeg();
            return new CanonicalJpeg(codec);
        }
        catch (JpegPipelineException)
        {
            if (codec != null) codec.Dispose();
            return null;
        }
    }

    internal PreparedFrame Prepare(byte[] jpeg, int available)
    {
        var header = new JpegHeader(jpeg, jpeg.Length);
        if (header.Width != TurboJpeg.Width || header.Height != TurboJpeg.Height) return null;
        int index=FindProfile(header);
        if(index<0)return null;
        int quality=ProfileQualities[index];
        var profile=profiles[index];
        try
        {
            int length = jpeg.Length;
            byte[] encoded = jpeg;
            if (header.Restart != 6 || !header.Matches(profile, true))
            {
                length = codec.AddRestartMarkers(jpeg);
                encoded = codec.Jpeg;
                header = new JpegHeader(encoded, length);
            }
            if (length + 64 > available || header.Width != TurboJpeg.Width || header.Height != TurboJpeg.Height ||
                header.Restart != 6 || !header.Matches(profile, true)) return null;
            int[] starts = new int[DirtyJpeg.Tiles + 1];
            DirtyJpeg.Split(encoded, length, starts);
            if (encoded != jpeg)
            {
                jpeg = new byte[length];
                Buffer.BlockCopy(encoded, 0, jpeg, 0, length);
            }
            return PreparedFrame.Canonical(jpeg, starts, quality);
        }
        catch (JpegPipelineException) { return null; }
    }

    internal static PreparedFrame Prepare(CanonicalJpeg converter, byte[] jpeg, int available)
    {
        return (converter == null ? null : converter.Prepare(jpeg, available)) ??
            new PreparedFrame(Display.BuildFrame(jpeg));
    }

    internal unsafe PreparedFrame EncodeImportFrame(Bitmap raster,int quality)
    {
        if(raster.Width!=TurboJpeg.Height || raster.Height!=TurboJpeg.Width)
            throw new ArgumentException("Falsche Größe für das Importbild.","raster");
        var bounds=new Rectangle(0,0,raster.Width,raster.Height);
        var bits=raster.LockBits(bounds,ImageLockMode.ReadOnly,PixelFormat.Format32bppRgb);
        try
        {
            if(importPixels==null)importPixels=new byte[TurboJpeg.Width*TurboJpeg.Height*4];
            // Rotate small blocks to keep both source and destination rows in cache.
            const int tile=16,width=TurboJpeg.Height,height=TurboJpeg.Width;
            fixed(byte* destination=importPixels)
            {
                byte* scan=(byte*)bits.Scan0;
                for(int y=0;y<height;y+=tile)
                for(int x=0;x<width;x+=tile)
                for(int row=y;row<Math.Min(y+tile,height);row++)
                    {
                    uint* source=(uint*)(scan+row*bits.Stride)+x;
                    uint* target=(uint*)destination+x*height+(height-1-row);
                    for(int column=0;column<tile;column++)
                    {
                        *target=*source++;
                        target+=height;
                    }
                }
            }
        }
        finally { raster.UnlockBits(bits); }
        int length=codec.EncodeImport(importPixels,quality);
        return EncodedFrame(length,quality);
    }

    private PreparedFrame EncodedFrame(int length,int quality)
    {
        var jpeg=new byte[length];
        Buffer.BlockCopy(codec.Jpeg,0,jpeg,0,length);
        var starts=new int[DirtyJpeg.Tiles+1];
        DirtyJpeg.Split(jpeg,length,starts);
        return PreparedFrame.Canonical(jpeg,starts,quality);
    }

    internal PreparedFrame EncodeImportPixels(byte[] pixels,int quality)
    {
        return EncodedFrame(codec.EncodeImport(pixels,quality),quality);
    }

    internal PreparedFrame AdjustKnownFrame(PreparedFrame frame,byte[] brightness)
    {
        codec.Decode(frame);
        for(int i=0;i<codec.Pixels.Length;i++)codec.Pixels[i]=brightness[codec.Pixels[i]];
        int length=codec.EncodeBackground(frame.BaseQuality);
        return EncodedFrame(length,frame.BaseQuality);
    }

    internal static byte[] BrightnessTable(int percent)
    {
        if(percent==100) return null;
        var values=new byte[256];
        for(int i=0;i<values.Length;i++)
        {
            double adjusted=percent<100 ? i*percent/100.0 : 255*Math.Pow(i/255.0,100.0/percent);
            values[i]=(byte)Math.Round(adjusted);
        }
        return values;
    }

    internal static PreparedFrame Prepare(CanonicalJpeg converter,byte[] jpeg,int available,byte[] brightness)
    {
        if(brightness==null) return Prepare(converter,jpeg,available);
        if(converter==null) throw new InvalidOperationException("TurboJPEG fehlt für die Bildhelligkeitskorrektur.");
        var codec=converter.codec;
        codec.DecodePixels(jpeg,jpeg.Length,codec.Pixels,TurboJpeg.Width,TurboJpeg.Height);
        for(int i=0;i<codec.Pixels.Length;i++) codec.Pixels[i]=brightness[codec.Pixels[i]];
        int index=converter.FindProfile(new JpegHeader(jpeg,jpeg.Length));
        int size=codec.EncodeBackground(index<0?90:ProfileQualities[index]);
        if(size+64>available) throw new InvalidOperationException("Das helligkeitskorrigierte Medium überschreitet das Bildspeicherbudget.");
        var adjusted=new byte[size];
        Buffer.BlockCopy(codec.Jpeg,0,adjusted,0,size);
        return Prepare(converter,adjusted,available);
    }

    public void Dispose() { codec.Dispose(); }

    // The templates come from the actual patch encoder. Compare sampling, component
    // order, quantization, and both Huffman codebooks before admitting a stream.
    private sealed class JpegHeader
    {
        private readonly byte[] jpeg;
        private readonly JpegSlice[] tables = new JpegSlice[6];
        private readonly int sof, scan;
        internal readonly int Width, Height, Restart;

        internal JpegHeader(byte[] jpeg, int length)
        {
            this.jpeg = jpeg;
            if (length < 4 || jpeg[0] != 255 || jpeg[1] != 216) return;
            for (int i = 2; i + 4 <= length && jpeg[i] == 255;)
            {
                int marker = jpeg[i + 1], size = jpeg[i + 2] * 256 + jpeg[i + 3];
                int start = i + 4, end = i + 2 + size;
                if (size < 2 || end > length) return;
                if (marker == 0xdb || marker == 0xc4)
                {
                    while (start < end)
                    {
                        int code = jpeg[start];
                        int id = marker == 0xdb ? code : 2 + (code >> 4) * 2 + (code & 15);
                        int count = 65;
                        if (marker == 0xdb)
                        {
                            if (code > 1) return;
                        }
                        else
                        {
                            if ((code & 0xee) != 0 || start + 17 > end) return;
                            count = 17;
                            for (int k = 1; k <= 16; k++) count += jpeg[start + k];
                        }
                        if (start + count > end || tables[id].Length != 0) return;
                        tables[id] = new JpegSlice(jpeg, start, count);
                        start += count;
                    }
                }
                else if (marker == 0xc0 && size == 17 && jpeg[start] == 8)
                {
                    sof = start + 5;
                    Width = jpeg[start + 3] * 256 + jpeg[start + 4];
                    Height = jpeg[start + 1] * 256 + jpeg[start + 2];
                }
                else if (marker == 0xdd && size == 4)
                    Restart = jpeg[start] * 256 + jpeg[start + 1];
                else if (marker == 0xee && size >= 14 &&
                    jpeg[start] == 'A' && jpeg[start + 1] == 'd' && jpeg[start + 2] == 'o' &&
                    jpeg[start + 3] == 'b' && jpeg[start + 4] == 'e' && jpeg[start + 11] != 1)
                    return;
                else if (marker == 0xda)
                {
                    if (size == 12) scan = start;
                    return;
                }
                i = end;
            }
        }

        internal bool Matches(JpegHeader profile, bool huffman)
        {
            if (sof == 0 || profile.sof == 0 || scan == 0 || profile.scan == 0 ||
                !SegmentedJpeg.Equal(jpeg, sof, profile.jpeg, profile.sof, 10) ||
                !SegmentedJpeg.Equal(jpeg, scan, profile.jpeg, profile.scan, 10)) return false;
            for (int i = 0; i < (huffman ? 6 : 2); i++)
                if (tables[i].Length == 0 || !tables[i].SameAs(profile.tables[i])) return false;
            return true;
        }
    }
}
