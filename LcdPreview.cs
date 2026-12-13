using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class LcdPreview
{
    internal const int Width = 240, Height = 427;
    private const int MaxJpegBytes = 2 * 1024 * 1024;

    private sealed class Source
    {
        internal readonly object Key;
        internal readonly bool Clean;
        internal Source(object key, bool clean) { Key = key; Clean = clean; }
    }

    private readonly PictureBox surface;
    private readonly Control dispatcher;
    private readonly Action retry, inspect, publish;
    private readonly WaitCallback decode;
    private readonly object gate = new object();
    private readonly bool useTurbo;
    private Source source, completedSource, previousSource;
    private OverlayRenderer.FrameLease waiting;
    private HardwareReading waitingReading, completedReading;
    private bool busy, publishing, rendered;
    private int targetWidth = Width, previousLength, previousWidth;
    private byte[] jpeg, previousJpeg;
    private Bitmap spare;
    private TurboJpeg.PreviewDecoder native;
    private bool nativeUnavailable;
    private TaskCompletionSource<bool> drained;
    internal HardwareReading Reading { get; private set; }

    internal LcdPreview(PictureBox surface, Control dispatcher, Action retry, Action inspect = null, bool useTurbo = true)
    {
        this.surface = surface;
        this.dispatcher = dispatcher;
        this.retry = retry;
        this.inspect = inspect;
        this.useTurbo = useTurbo;
        decode = Decode;
        publish = Publish;
    }

    internal void SetViewport(Size viewport)
    {
        if(viewport.Width <= 0 || viewport.Height <= 0) return;
        Volatile.Write(ref targetWidth, Math.Max(1,Math.Min(480,Math.Min(viewport.Width,viewport.Height*480/854))));
    }

    // UI only. Invalidates a decode already in progress and takes ownership of releasing any waiting lease.
    internal bool SetSource(object key, bool clean = false)
    {
        OverlayRenderer.FrameLease abandoned;
        lock(gate)
        {
            if(ReferenceEquals(source == null ? null : source.Key,key) && (source == null || source.Clean == clean)) return false;
            Volatile.Write(ref source,key == null ? null : new Source(key,clean));
            abandoned = waiting;
            waiting = default(OverlayRenderer.FrameLease);
            if(!busy) ReleaseWorkspace();
        }
        abandoned.Release();
        Reading = HardwareReading.Unavailable;
        Image old = surface.Image;
        surface.Image = null;
        if(old != null) old.Dispose();
        return true;
    }

    internal bool Offer(object key, OverlayRenderer.FrameLease candidate)
    {
        Source current = Volatile.Read(ref source);
        if(current == null || !ReferenceEquals(key,current.Key) || !Monitor.TryEnter(gate)) return false;
        OverlayRenderer.FrameLease release = default(OverlayRenderer.FrameLease);
        try
        {
            if(!ReferenceEquals(source,current) || publishing) return false;
            HardwareReading reading = candidate.Reading;
            if(current.Clean) candidate = new OverlayRenderer.FrameLease(candidate.Background);
            int length = candidate.Frame.Bytes - 64;
            if(length <= 0 || length > MaxJpegBytes || !candidate.TryRetain()) return false;
            release = waiting;
            waiting = candidate;
            waitingReading = reading;
            if(busy) return true;
            busy = ThreadPool.UnsafeQueueUserWorkItem(decode,null);
            if(busy) return true;
            release = waiting;
            waiting = default(OverlayRenderer.FrameLease);
            return false;
        }
        finally { Monitor.Exit(gate); release.Release(); }
    }

    private void Decode(object unused)
    {
        rendered = false;
        DecodeWaiting(false);
        DecodeWaiting(true);
        try { dispatcher.BeginInvoke(publish); }
        catch(InvalidOperationException) { CancelWorker(); }
    }

    private void DecodeWaiting(bool publishAfter)
    {
        Source current;
        OverlayRenderer.FrameLease lease;
        lock(gate)
        {
            if(publishAfter) publishing=true;
            if(waiting.Frame==null) return;
            current = source;
            lease = waiting;
            completedReading = waitingReading;
            waiting = default(OverlayRenderer.FrameLease);
        }
        if(!ReferenceEquals(completedSource,current)) rendered=false;
        completedSource = current;
        try
        {
            if(lease.Frame == null || current == null) return;
            int length;
            try
            {
                if(!IsCurrent(current)) return;
                length = lease.Frame.Bytes - 64;
                if(jpeg == null || jpeg.Length < length)
                    jpeg = new byte[((length+16383)/16384)*16384];
                CopyJpeg(lease.Frame,jpeg,length);
            }
            finally { lease.Release(); lease=default(OverlayRenderer.FrameLease); }
            if(!IsCurrent(current)) return;

            int width = Volatile.Read(ref targetWidth);
            if(ReferenceEquals(previousSource,current) && previousWidth == width && previousLength == length &&
                SameJpeg(jpeg,previousJpeg,length)) return;
            DecodeJpeg(jpeg,length,width);
            if(!IsCurrent(current)) return;
            byte[] old = previousJpeg;
            previousJpeg = jpeg;
            jpeg = old;
            previousLength = length;
            previousWidth = width;
            previousSource = current;
            rendered = true;
        }
        catch(ArgumentException) { }
        catch(IOException) { }
        catch(System.Runtime.InteropServices.ExternalException) { }
        catch(OutOfMemoryException) { }
        finally { lease.Release(); }
    }

    private void DecodeJpeg(byte[] input,int length,int width)
    {
        if(useTurbo && !nativeUnavailable)
        {
            try
            {
                if(native == null) native = new TurboJpeg.PreviewDecoder();
                native.Draw(input,length,width,ref spare);
                return;
            }
            catch(JpegPipelineException) { if(native != null) native.Dispose(); native=null; nativeUnavailable=true; }
        }
        DrawGdi(input,length,width,ref spare);
    }

    internal static void DrawGdi(byte[] input,int length,int width,ref Bitmap output)
    {
        int height=(width*854+479)/480;
        using(var stream=new MemoryStream(input,0,length,false))
        using(var image=Image.FromStream(stream,false,false))
        {
            if(image.Width != TurboJpeg.Width || image.Height != TurboJpeg.Height) throw new ArgumentException("Unerwartete LCD-Bildauflösung.");
            EnsureBitmap(ref output,width,height,PixelFormat.Format24bppRgb);
            using(var graphics=Graphics.FromImage(output))
            {
                graphics.InterpolationMode=InterpolationMode.HighQualityBilinear;
                var portrait=new[]{new Point(0,height),Point.Empty,new Point(width,height)};
                graphics.DrawImage(image,portrait,new Rectangle(0,0,image.Width,image.Height),GraphicsUnit.Pixel);
            }
        }
    }

    internal static void EnsureBitmap(ref Bitmap bitmap,int width,int height,PixelFormat format)
    {
        if(bitmap!=null && bitmap.Width==width && bitmap.Height==height && bitmap.PixelFormat==format) return;
        if(bitmap!=null) bitmap.Dispose();
        bitmap=null;
        bitmap=new Bitmap(width,height,format);
    }

    private bool IsCurrent(Source candidate) { return ReferenceEquals(candidate,Volatile.Read(ref source)); }

    private static unsafe bool SameJpeg(byte[] first,byte[] second,int length)
    {
        fixed(byte* a=first,b=second)
        {
            int i=0;
            for(;i<=length-8;i+=8)
                if(*(ulong*)(a+i)!=*(ulong*)(b+i))return false;
            for(;i<length;i++)
                if(a[i]!=b[i])return false;
            return true;
        }
    }

    internal static void CopyJpeg(PreparedFrame frame, byte[] buffer, int length)
    {
        if (frame.Virtual != null)
        {
            var reader = new SegmentedJpeg.Reader(frame.Virtual);
            reader.CopyTo(buffer, 0, length);
            return;
        }
        int copied = 0;
        for (int i = 0; i < frame.DataBlocks; i++)
        {
            int offset = i == 0 ? 64 : 0;
            int count = frame.BlockLength(i) - offset;
            Buffer.BlockCopy(frame.Chunks[i], offset, buffer, copied, count);
            copied += count;
        }
    }

    private void Publish()
    {
        bool stale = !IsCurrent(completedSource);
        if(!stale && (rendered || (previousSource!=null && !Reading.Equals(completedReading))))
        {
            if(rendered)
            {
                Bitmap old = (Bitmap)surface.Image;
                surface.Image = spare;
                spare = old;
            }
            Reading = completedReading;
            if(inspect != null) inspect();
        }
        lock(gate)
        {
            completedSource=null;
            if(source==null || stale) ReleaseWorkspace();
            busy=publishing=false;
        }
        if(drained!=null) drained.TrySetResult(true);
        else if(stale) retry();
    }

    private void CancelWorker()
    {
        OverlayRenderer.FrameLease abandoned;
        lock(gate)
        {
            abandoned=waiting;
            waiting=default(OverlayRenderer.FrameLease);
            ReleaseWorkspace();
            busy=publishing=false;
        }
        abandoned.Release();
        if(drained!=null) drained.TrySetResult(true);
    }

    internal Task Drain()
    {
        SetSource(null);
        lock(gate)
            return !busy ? Task.FromResult(true) : (drained ?? (drained=new TaskCompletionSource<bool>())).Task;
    }

    private void ReleaseWorkspace()
    {
        if(spare!=null) spare.Dispose();
        if(native!=null) native.Dispose();
        spare=null;
        native=null;
        jpeg=previousJpeg=null;
        previousSource=null;
        previousLength=0;
    }
}
