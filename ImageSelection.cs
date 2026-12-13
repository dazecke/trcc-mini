using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

internal static class ImageSelection
{
    internal static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TRCC-Mini");
    private static readonly string ImagePath = Path.Combine(Folder, "display.jpg");
    private static readonly string MediaPath = Path.Combine(Folder, "media.bin");
    private static readonly string FpsPath = Path.Combine(Folder, "fps.txt");
    private static readonly string OverlayPath = Path.Combine(Folder, "overlay.dat");
    private static readonly string BrightnessPath = Path.Combine(Folder, "image-brightness.bin");
    internal static string PersonalMediaPath { get { return MediaPath; } }
    internal const int MinBrightness = 35, MaxBrightness = 180;
    private const int Format = 0x314D5254; // TRM1
    private const int DescribedFormat = 0x324D5254; // TRM2
    private const int MaxNameBytes = 1024;
    // Keep small imports in RAM only when the import slots and the native sample
    // window still leave space in the existing pipeline budget.
    internal const int RetainedImportBytes=16*1024*1024;

    internal static PreparedMedia Import(string path, CancellationToken stop, bool cropGif, string destination = null,
        bool deferAnimation = false, int videoFps = 15, int brightness = 100, OverlayControl.Settings overlay = null,
        Action<int> progress=null)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Network)
            throw new InvalidDataException("Bitte eine Datei auf einem lokalen Laufwerk auswählen.");
        PreparedMedia media;
        int last=-1;
        long nextProgress=0;
        Action<int> report=progress==null?null:(Action<int>)(value=>
        {
            if(value==last)return;
            long now=Stopwatch.GetTimestamp();
            if(now<nextProgress)return;
            nextProgress=now+(Stopwatch.Frequency+4)/5;
            last=value;
            progress(value);
        });
        using (var input = new BinaryReader(File.OpenRead(path)))
        using (var converter = CanonicalJpeg.Open())
        {
            if(VideoImport.IsMp4(path))
            {
                var plan=new OverlayMemoryPlan(overlay);
                int quality=0;
                for(int attempt=0;attempt<2;attempt++)
                {
                    try
                    {
                        if(report!=null)report(0);
                        media=WriteAnimation(path,stop,cropGif,destination,"MP4",brightness==100,write=>
                            VideoImport.Read(path,input.BaseStream.Length,videoFps,cropGif,brightness,quality,converter,plan,stop,write,report));
                        if(report!=null)report(100);
                        return media;
                    }
                    catch(VideoBudgetException error)
                    {
                        stop.ThrowIfCancellationRequested();
                        if(attempt!=0 || error.RetryQuality==0)throw;
                        quality=error.RetryQuality;
                    }
                }
                throw new VideoBudgetException();
            }
            byte[] magic = input.ReadBytes(3);
            if(magic.Length!=3)throw new InvalidDataException("Die Bilddatei ist unvollständig.");
            input.BaseStream.Position = 0;
            bool gif = magic.Length == 3 && magic[0] == 'G' && magic[1] == 'I' && magic[2] == 'F';
            if (gif && deferAnimation)
            {
                media=WriteAnimation(path,stop,cropGif,destination,"GIF",brightness==100,
                    write=>GifImport.Read(input,stop,cropGif,converter,write,report));
                if(report!=null)report(100);
                return media;
            }
            media = gif ? GifImport.Read(input,stop,cropGif,converter,progress:report) : Still(Display.PrepareImage(path, cropGif), converter);
            string type = gif ? "GIF" : magic[0] == 0x89 ? "PNG" : "JPEG";
            media = new PreparedMedia(media.Animated, media.Frames, media.Ends, media.Count, media.Bytes,
                media.SourceFrames, Path.GetFileName(path), type, cropGif);
        }
        stop.ThrowIfCancellationRequested();
        SaveMedia(media, destination, stop);
        if(media.Animated && report!=null)report(100);
        return media;
    }

    private static PreparedMedia WriteAnimation(string path,CancellationToken stop,bool crop,string destination,
        string type,bool retain,Func<Action<PreparedFrame,int>,PreparedMedia> read)
    {
        PreparedMedia media = null;
        string name = Path.GetFileName(path);
        WriteAtomically(destination ?? MediaPath, writer =>
        {
            WriteHeader(writer, true, 0, 0, 0, 0, name, type, crop);
            var frames=retain?new List<PreparedFrame>():null;
            var ends=retain?new List<int>():null;
            var history=retain && type=="GIF"?new SegmentedJpeg.RestartHistory():null;
            int resident=0;
            var imported=read((frame,end)=>
            {
                WriteFrame(writer,frame,end);
                if(frames==null)return;
                if(history!=null)history.Add(frame);
                resident+=frame.ResidentBytes+16;
                if(resident>RetainedImportBytes) { frames=null;ends=null;return; }
                frames.Add(frame);
                ends.Add(end);
            });
            writer.BaseStream.Position = 0;
            WriteHeader(writer, true, imported.Count, imported.Bytes, imported.SourceFrames, imported.Duration, name, type, crop);
            media = new PreparedMedia(true,frames==null?null:frames.ToArray(),ends==null?null:ends.ToArray(),imported.Count,imported.Bytes,imported.SourceFrames,
                name, type, crop, imported.Duration);
        }, stop);
        return media;
    }

    internal static PreparedMedia LoadMedia(bool loadAnimation, string path = null, int brightness = 100,
        CancellationToken stop = default(CancellationToken))
    {
        FileStream file;
        try { file = new FileStream(path ?? MediaPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException)
        {
            if (path != null) throw;
            return Still(LoadLegacy(),brightness);
        }
        using (var input = new BinaryReader(file))
        {
            int version = input.ReadInt32();
            if ((version != Format && version != DescribedFormat) ||
                file.Length > PreparedMedia.MaxPreparedBytes + 32L + MaxNameBytes + 8L * PreparedMedia.MaxFrames)
                throw new InvalidDataException("Ungültiger Bildspeicher.");
            int kind = input.ReadInt32(), count = input.ReadInt32(), bytes = input.ReadInt32();
            if (kind < 0 || kind > 1 || count < 1 || count > PreparedMedia.MaxFrames ||
                bytes < 66 || bytes > PreparedMedia.MaxPreparedBytes || (kind == 0 && count != 1))
                throw new InvalidDataException("Ungültige Bildspeicher-Grenzwerte.");
            int sourceFrames = 0, duration = 0;
            string sourceName = null, sourceType = null;
            bool? cropped = null;
            if (version == DescribedFormat)
            {
                int type = input.ReadByte(), crop = input.ReadByte();
                sourceFrames = input.ReadUInt16();
                duration = input.ReadInt32();
                int nameBytes = input.ReadUInt16();
                if (type > 3 || crop > 1 || (type >= 2) != (kind == 1) ||
                    (kind == 1 ? sourceFrames < count || duration <= 0 ||
                        (type == 3 ? duration > VideoImport.MaxMilliseconds : sourceFrames > PreparedMedia.MaxFrames) :
                        sourceFrames != 0 || duration != 0) || nameBytes == 0 || nameBytes > MaxNameBytes)
                    throw new InvalidDataException("Ungültige Medieninformationen.");
                byte[] name = input.ReadBytes(nameBytes);
                if (name.Length != nameBytes) throw new InvalidDataException("Unvollständige Medieninformationen.");
                sourceName = Encoding.UTF8.GetString(name);
                sourceType = type == 3 ? "MP4" : type == 2 ? "GIF" : type == 1 ? "PNG" : "JPEG";
                cropped = crop == 1;
            }
            if (kind == 1 && !loadAnimation)
                return new PreparedMedia(true, null, null, count, bytes, sourceFrames, sourceName, sourceType, cropped, duration);
            var frames = new PreparedFrame[count];
            var ends = new int[count];
            var history = new SegmentedJpeg.RestartHistory();
            int currentBytes = 0, preparedBytes = 0, previousEnd = 0;
            byte[] levels=CanonicalJpeg.BrightnessTable(brightness);
            using (var converter = CanonicalJpeg.Open())
            for (int index = 0; index < count; index++)
            {
                stop.ThrowIfCancellationRequested();
                ends[index] = input.ReadInt32();
                int length = input.ReadInt32();
                if ((kind == 1 && ends[index] <= previousEnd) || (kind == 0 && ends[index] != 0) ||
                    length < 66 || length > 2 * 1024 * 1024 || length > bytes - currentBytes)
                    throw new InvalidDataException("Ungültiges Einzelbild im Bildspeicher.");
                previousEnd = ends[index];
                currentBytes += length;
                byte[] jpeg = input.ReadBytes(length - 64);
                if (jpeg.Length != length - 64 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
                    throw new InvalidDataException("Einzelbild im Bildspeicher ist unvollständig.");
                int remaining = levels==null ? bytes-currentBytes-length : 0;
                int available = Math.Min(2 * 1024 * 1024, PreparedMedia.MaxPreparedBytes - preparedBytes - remaining);
                frames[index] = CanonicalJpeg.Prepare(converter, jpeg, available, levels);
                history.Add(frames[index]);
                preparedBytes += frames[index].Bytes;
            }
            if (currentBytes != bytes || file.Position != file.Length || (version == DescribedFormat && previousEnd != duration))
                throw new InvalidDataException("Unvollständiger Bildspeicher.");
            return new PreparedMedia(kind == 1, frames, ends, count, preparedBytes,
                sourceFrames, sourceName, sourceType, cropped);
        }
    }

    internal static void SaveMedia(PreparedMedia media, string path = null, CancellationToken stop = default(CancellationToken))
    {
        WriteAtomically(path ?? MediaPath, writer =>
        {
            WriteHeader(writer, media.Animated, media.Count, media.Bytes, media.SourceFrames, media.Duration,
                media.SourceName, media.SourceType, media.Cropped == true);
            for (int i = 0; i < media.Count; i++)
            {
                stop.ThrowIfCancellationRequested();
                WriteFrame(writer, media.Frames[i], media.Ends[i]);
            }
        }, stop);
    }

    private static void WriteHeader(BinaryWriter writer, bool animated, int count, int bytes, int sourceFrames,
        int duration, string sourceName, string sourceType, bool cropped)
    {
        bool described = !String.IsNullOrEmpty(sourceName);
        writer.Write(described ? DescribedFormat : Format);
        writer.Write(animated ? 1 : 0);
        writer.Write(count);
        writer.Write(bytes);
        if (!described) return;
        byte[] name = Encoding.UTF8.GetBytes(sourceName);
        if (name.Length > MaxNameBytes) throw new InvalidDataException("Der Dateiname ist zu lang.");
        writer.Write((byte)(animated ? sourceType == "MP4" ? 3 : 2 : sourceType == "PNG" ? 1 : 0));
        writer.Write((byte)(cropped ? 1 : 0));
        writer.Write((ushort)sourceFrames);
        writer.Write(duration);
        writer.Write((ushort)name.Length);
        writer.Write(name);
    }

    private static void WriteFrame(BinaryWriter writer, PreparedFrame frame, int end)
    {
        writer.Write(end);
        writer.Write(frame.Bytes);
        if (frame.BaseQuality != 0)
        {
            frame.Virtual.WriteTo(writer.BaseStream);
            return;
        }
        writer.Write(frame.Chunks[0], 64, frame.BlockLength(0) - 64);
        for (int chunk = 1; chunk < frame.DataBlocks; chunk++)
            writer.Write(frame.Chunks[chunk], 0, frame.BlockLength(chunk));
    }

    internal static PreparedMedia Still(byte[] jpeg,int brightness=100)
    {
        using (var converter = CanonicalJpeg.Open()) return Still(jpeg, converter,CanonicalJpeg.BrightnessTable(brightness));
    }

    private static PreparedMedia Still(byte[] jpeg, CanonicalJpeg converter,byte[] brightness=null)
    {
        PreparedFrame frame = CanonicalJpeg.Prepare(converter, jpeg, 2 * 1024 * 1024,brightness);
        return new PreparedMedia(false, new[] { frame }, new[] { 0 }, 1, frame.Bytes);
    }

    internal static int LoadBrightness(string path=null)
    {
        try
        {
            using(var stream=File.OpenRead(path??BrightnessPath))
            {
                int value=stream.ReadByte();
                if(stream.Length==1 && value>=MinBrightness && value<=MaxBrightness) return value;
            }
        }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
        return 100;
    }

    internal static void SaveBrightness(int value,string path=null,CancellationToken stop=default(CancellationToken))
    {
        if(value<MinBrightness || value>MaxBrightness) throw new ArgumentOutOfRangeException("value");
        WriteAtomically(path??BrightnessPath,writer=>writer.Write((byte)value),stop);
    }

    internal static int LoadFps(string path = null)
    {
        try
        {
            using (var file = File.OpenRead(path ?? FpsPath))
            {
                int fps = file.ReadByte();
                if (file.Length == 1 && (fps == 0 || fps == 5 || fps == 10 || fps == 15 || fps == 20 || fps == 24 || fps == 30))
                    return fps;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return PreparedMedia.DefaultFps;
    }

    internal static void SaveFps(int fps, string path = null)
    {
        WriteAtomically(path ?? FpsPath, writer => writer.Write((byte)fps));
    }

    internal static int LoadOverlay()
    {
        try
        {
            using (var file = File.OpenRead(OverlayPath))
            {
                int value = file.ReadByte();
                if (file.Length == 1 && value < 0x80 && OverlayControl.ValidOptions(value))
                    return OverlayControl.FromLegacy(value);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return OverlayControl.DefaultOptions;
    }

    internal static byte[] LoadLegacy()
    {
        using (var file = File.OpenRead(ImagePath))
        {
            if (file.Length == 0 || file.Length > 2 * 1024 * 1024)
                throw new InvalidDataException("Unerwartete Größe der gespeicherten Bilddatei.");
            byte[] jpeg;
            using (var reader = new BinaryReader(file))
                jpeg = reader.ReadBytes((int)file.Length);
            using (var stream = new MemoryStream(jpeg))
            using (var image = Image.FromStream(stream, false, true))
            {
                if (!image.RawFormat.Equals(ImageFormat.Jpeg) || image.Width != 854 || image.Height != 480)
                    throw new InvalidDataException("Unerwartetes Format der gespeicherten Bilddatei.");
            }
            return jpeg;
        }
    }

    internal static byte[] DefaultImage()
    {
        using (var resource = typeof(ImageSelection).Assembly.GetManifestResourceStream("TRCCMini.Default.jpg"))
        using (var buffer = new MemoryStream())
        {
            resource.CopyTo(buffer);
            return buffer.ToArray();
        }
    }

    internal static void WriteAtomically(string destination, Action<BinaryWriter> write,
        CancellationToken stop = default(CancellationToken))
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(destination));
        Directory.CreateDirectory(folder);
        string temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(file))
            {
                write(writer);
                writer.Flush();
                file.Flush(true);
            }
            stop.ThrowIfCancellationRequested();
            if (File.Exists(destination))
                File.Replace(temporary, destination, null);
            else
                File.Move(temporary, destination);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
