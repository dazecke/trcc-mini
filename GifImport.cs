using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Threading;

internal static class GifImport
{
    private static readonly byte[] Header = Encoding.ASCII.GetBytes("GIF89a");

    internal static PreparedMedia Read(BinaryReader input, CancellationToken stop, bool cropToFill, CanonicalJpeg converter = null,
        Action<PreparedFrame, int> writeFrame = null,Action<int> progress=null)
    {
        try { return ReadFrames(input, stop, cropToFill, converter, writeFrame,progress); }
        catch (Exception error)
        {
            if (error is OperationCanceledException || error is InvalidDataException)
                throw;
            throw new InvalidDataException("Das GIF konnte nicht dekodiert werden.", error);
        }
    }

    private static PreparedMedia ReadFrames(BinaryReader input, CancellationToken stop, bool cropToFill, CanonicalJpeg converter,
        Action<PreparedFrame, int> writeFrame,Action<int> progress)
    {
        Stream file = input.BaseStream;
        if (file.Length > PreparedMedia.MaxGifBytes)
            throw new InvalidDataException(String.Format("Das GIF überschreitet {0} MiB.", PreparedMedia.MaxGifBytes / 1048576));
        string version = Encoding.ASCII.GetString(input.ReadBytes(6));
        if (version != "GIF89a" && version != "GIF87a")
            throw new InvalidDataException("Ungültige GIF-Kennung.");
        int width = input.ReadUInt16(), height = input.ReadUInt16();
        if (width == 0 || height == 0 || (long)width * height > PreparedMedia.MaxCanvasPixels)
            throw new InvalidDataException(String.Format("Die GIF-Bildfläche ist ungültig oder überschreitet {0:N0} Pixel.", PreparedMedia.MaxCanvasPixels));
        byte flags = input.ReadByte();
        int backgroundIndex = input.ReadByte();
        input.ReadByte(); // Pixel aspect ratio, usually unspecified.
        byte[] global = ReadPalette(input, flags);
        Color background = Color.Transparent;
        if (global != null && backgroundIndex * 3 + 2 < global.Length)
        {
            int offset = backgroundIndex * 3;
            background = Color.FromArgb(global[offset], global[offset + 1], global[offset + 2]);
        }

        var frames = writeFrame == null ? new List<PreparedFrame>() : null;
        var ends = writeFrame == null ? new List<int>() : null;
        var history = writeFrame == null ? new SegmentedJpeg.RestartHistory() : null;
        int bytes = 0, duration = 0, count = 0, preparedCount = 0;
        PreparedFrame previousFrame = null;
        Action<PreparedFrame, int> finishFrame = writeFrame ?? ((frame, end) =>
        {
            history.Add(frame);
            frames.Add(frame);
            ends.Add(end);
        });
        Action<EncodedImportFrame> collect=encoded=>
        {
            var frame=encoded.Frame;
            if(frame.SameAs(previousFrame))return;
            if(bytes+frame.Bytes>PreparedMedia.MaxPreparedBytes)
                throw new InvalidDataException(String.Format("Die aufbereitete Animation überschreitet {0} MiB.",PreparedMedia.MaxPreparedBytes/1048576));
            if(previousFrame!=null)finishFrame(previousFrame,encoded.Start);
            bytes+=frame.Bytes;
            preparedCount++;
            previousFrame=frame;
        };
        var buffer = new byte[255];
        long inputLength=file.Length;
        bool parallelScale=Environment.ProcessorCount>2 && width*height<=512*1024 &&
            (width!=TurboJpeg.Height || height!=TurboJpeg.Width);
        using(var jobs=converter==null?null:new ImportFrameQueue(converter,null,stop,collect,
            gifCrop:parallelScale?(bool?)cropToFill:null,useWic:width*height<=512*1024))
        using (var canvas = new Bitmap(width, height, PixelFormat.Format32bppPArgb))
        using (var raster = new MemoryStream())
        using (var writer = new BinaryWriter(raster))
        {
            int disposal = 0, delay = 0, transparent = -1;
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                int marker = input.ReadByte();
                if (marker == 0x3B) break;
                if (marker == 0x21)
                {
                    int label = input.ReadByte();
                    if (label == 0xF9)
                    {
                        if (input.ReadByte() != 4) throw new InvalidDataException("Ungültige GIF-Frame-Steuerdaten.");
                        int control = input.ReadByte();
                        disposal = (control >> 2) & 7;
                        delay = input.ReadUInt16() * 10;
                        int index = input.ReadByte();
                        transparent = (control & 1) == 0 ? -1 : index;
                        if (input.ReadByte() != 0) throw new InvalidDataException("Ungültige GIF-Frame-Steuerdaten.");
                    }
                    else
                    {
                        if (label == 0x01) throw new InvalidDataException("GIF-Textblöcke werden nicht unterstützt.");
                        SkipBlocks(input);
                    }
                    continue;
                }
                if (marker != 0x2C) throw new InvalidDataException("Ungültiger GIF-Bildblock.");
                if (++count > PreparedMedia.MaxFrames)
                    throw new InvalidDataException(String.Format("Das GIF enthält mehr als {0:N0} Bilder.", PreparedMedia.MaxFrames));
                int x = input.ReadUInt16(), y = input.ReadUInt16();
                int w = input.ReadUInt16(), h = input.ReadUInt16();
                byte imageFlags = input.ReadByte();
                if (w == 0 || h == 0 || x + w > width || y + h > height)
                    throw new InvalidDataException("Ein GIF-Bild liegt außerhalb der Bildfläche.");
                byte[] local = ReadPalette(input, imageFlags);
                byte[] palette = local ?? global;
                if (palette == null || transparent >= palette.Length / 3)
                    throw new InvalidDataException("Ungültige GIF-Farbtabelle.");

                int codeSize = input.ReadByte();
                if (codeSize < 2 || codeSize > 8)
                    throw new InvalidDataException("Ungültige GIF-Kompression.");
                BuildRaster(writer,buffer,input,codeSize,(ushort)w,(ushort)h,
                    (byte)((local == null ? flags : imageFlags) & 7), (byte)(imageFlags & 0x40), palette, transparent);

                var area = new Rectangle(x, y, w, h);
                Color clear = transparent >= 0 && (local != null || transparent == backgroundIndex)
                    ? Color.Transparent : background;
                if (count == 1)
                    Fill(canvas, new Rectangle(0, 0, width, height), transparent >= 0 ? Color.Transparent : background);
                using (Bitmap previous = disposal == 3 ? canvas.Clone(area, canvas.PixelFormat) : null)
                {
                    raster.Position = 0;
                    using (var image = Image.FromStream(raster, false, true))
                    using (var graphics = Graphics.FromImage(canvas))
                        graphics.DrawImageUnscaled(image, x, y);
                    if(jobs==null)
                        collect(new EncodedImportFrame(new PreparedFrame(Display.BuildFrame(Display.Encode(canvas,cropToFill))),null,duration));
                    else if(parallelScale)jobs.SubmitGif(canvas,duration);
                    else
                    {
                        jobs.Acquire().Draw(canvas,cropToFill,1);
                        jobs.Submit(duration,90);
                    }
                    duration += delay == 0 ? 100 : delay;
                    if (disposal == 2)
                        Fill(canvas, area, clear);
                    else if (previous != null)
                    {
                        using (var graphics = Graphics.FromImage(canvas))
                        {
                            graphics.CompositingMode = CompositingMode.SourceCopy;
                            graphics.DrawImageUnscaled(previous, x, y);
                        }
                    }
                }
                disposal = delay = 0;
                transparent = -1;
                if(progress!=null)progress((int)(file.Position*99/inputLength));
            }
            if(jobs!=null)jobs.Flush();
        }
        if (previousFrame == null) throw new InvalidDataException("Das GIF enthält keine Bilder.");
        finishFrame(previousFrame, duration);
        return new PreparedMedia(true, frames == null ? null : frames.ToArray(), ends == null ? null : ends.ToArray(),
            preparedCount, bytes, count, duration: duration);
    }

    private static byte[] ReadPalette(BinaryReader input, byte flags)
    {
        if ((flags & 0x80) == 0) return null;
        int size = 3 * (2 << (flags & 7));
        byte[] colors = input.ReadBytes(size);
        if (colors.Length != size) throw new EndOfStreamException();
        return colors;
    }

    private static void SkipBlocks(BinaryReader input)
    {
        int size;
        while ((size = input.ReadByte()) != 0)
            input.BaseStream.Seek(size, SeekOrigin.Current);
    }

    private static void BuildRaster(BinaryWriter writer,byte[] buffer,BinaryReader input,int codeSize,
        ushort width, ushort height, byte tableSize, byte interlace, byte[] palette, int transparent)
    {
        // Let GDI+ decompress one independent image. Composition and disposal
        // are handled on the logical screen, independently of GDI+ frame selection.
        writer.BaseStream.SetLength(0);
        writer.Write(Header);
        writer.Write(width);
        writer.Write(height);
        writer.Write((byte)(0x80 | tableSize));
        writer.Write((byte)Math.Max(0, transparent));
        writer.Write((byte)0);
        writer.Write(palette);
        if (transparent >= 0)
        {
            writer.Write((byte)0x21);
            writer.Write((byte)0xF9);
            writer.Write((byte)4);
            writer.Write((byte)1);
            writer.Write((ushort)0);
            writer.Write((byte)transparent);
            writer.Write((byte)0);
        }
        writer.Write((byte)0x2C);
        writer.Write(0);
        writer.Write(width);
        writer.Write(height);
        writer.Write(interlace);
        writer.Write((byte)codeSize);
        while(true)
        {
            int size=input.ReadByte();
            writer.Write((byte)size);
            if(size==0)break;
            int total=0;
            while(total<size)
            {
                int read=input.Read(buffer,total,size-total);
                if(read==0)throw new EndOfStreamException();
                total+=read;
            }
            writer.Write(buffer,0,size);
        }
        writer.Write((byte)0x3B);
        writer.Flush();
    }

    private static void Fill(Bitmap canvas, Rectangle area, Color color)
    {
        using (var graphics = Graphics.FromImage(canvas))
        using (var brush = new SolidBrush(color))
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.FillRectangle(brush, area);
        }
    }
}
