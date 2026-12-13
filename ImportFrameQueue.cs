using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;
using System.Threading.Tasks;

internal struct EncodedImportFrame
{
    internal readonly PreparedFrame Frame, Adjusted;
    internal readonly int Start;

    internal EncodedImportFrame(PreparedFrame frame,PreparedFrame adjusted,int start)
    { Frame=frame;Adjusted=adjusted;Start=start; }
}

// The reader/compositor owns the writable raster. A slot is reused only after
// its encode finishes and its result is consumed in presentation order.
internal sealed class ImportFrameQueue : IDisposable
{
    private readonly Slot[] slots;
    private readonly CanonicalJpeg first;
    private readonly byte[] brightness;
    private readonly CancellationToken stop;
    private readonly Action<EncodedImportFrame> consume;
    private readonly Action<IntPtr,ImportRaster> renderBorrowed;
    private readonly bool? gifCrop;
    private readonly bool useWic;
    private int head,count;

    internal ImportFrameQueue(CanonicalJpeg first,byte[] brightness,CancellationToken stop,Action<EncodedImportFrame> consume,
        int limit=4,Action<IntPtr,ImportRaster> renderBorrowed=null,bool? gifCrop=null,bool useWic=false)
    {
        this.first=first;this.brightness=brightness;this.stop=stop;this.consume=consume;this.renderBorrowed=renderBorrowed;
        this.gifCrop=gifCrop;
        this.useWic=useWic;
        slots=new Slot[Math.Min(limit,Math.Min(4,Math.Max(1,Environment.ProcessorCount-1)))];
    }

    internal ImportRaster Acquire()
    {
        stop.ThrowIfCancellationRequested();
        if(count==slots.Length)DrainOne();
        int index=(head+count)%slots.Length;
        if(slots[index]==null)slots[index]=new Slot(index==0?first:null,brightness,stop,renderBorrowed,gifCrop,useWic);
        return slots[index].Raster;
    }

    internal void SubmitGif(Bitmap canvas,int start)
    {
        Acquire();
        slots[(head+count)%slots.Length].CopyCanvas(canvas);
        Submit(start,90);
    }

    internal void Submit(int start,int quality,IntPtr borrowed=default(IntPtr))
    {
        var slot=slots[(head+count)%slots.Length];
        slot.Start=start;slot.Quality=quality;slot.Borrowed=borrowed;
        slot.Pending=Task.Run(slot.Encode);
        count++;
    }

    internal void Flush()
    {
        while(count!=0)DrainOne();
    }

    private void DrainOne()
    {
        stop.ThrowIfCancellationRequested();
        var slot=slots[head];
        var result=slot.Pending.GetAwaiter().GetResult();
        slot.Pending=null;
        head=(head+1)%slots.Length;
        count--;
        consume(result);
    }

    public void Dispose()
    {
        foreach(var slot in slots)
        {
            if(slot==null)continue;
            if(slot.Pending!=null)
                try { slot.Pending.GetAwaiter().GetResult(); }
                catch(Exception) { } // The producer or DrainOne owns the failure.
            slot.Dispose();
        }
    }

    private sealed class Slot : IDisposable
    {
        internal readonly ImportRaster Raster;
        internal readonly Func<EncodedImportFrame> Encode;
        internal int Start,Quality;
        internal IntPtr Borrowed;
        internal Task<EncodedImportFrame> Pending;
        private readonly CanonicalJpeg codec;
        private readonly bool ownsCodec;
        private Bitmap gifCanvas;

        internal Slot(CanonicalJpeg shared,byte[] brightness,CancellationToken stop,Action<IntPtr,ImportRaster> renderBorrowed,bool? gifCrop,bool useWic)
        {
            ownsCodec=shared==null;
            codec=shared??CanonicalJpeg.Open();
            if(codec==null)throw new JpegPipelineException("Der JPEG-Encoder für den Import fehlt.");
            Raster=new ImportRaster(useWic);
            Encode=()=>
            {
                if(Borrowed!=IntPtr.Zero)renderBorrowed(Borrowed,Raster);
                stop.ThrowIfCancellationRequested();
                if(gifCanvas!=null)Raster.Draw(gifCanvas,gifCrop.Value,1);
                var frame=Raster.Encode(codec,Quality);
                return new EncodedImportFrame(frame,brightness==null?null:codec.AdjustKnownFrame(frame,brightness),Start);
            };
        }

        internal unsafe void CopyCanvas(Bitmap canvas)
        {
            if(gifCanvas==null)gifCanvas=new Bitmap(canvas.Width,canvas.Height,PixelFormat.Format32bppPArgb);
            var area=new Rectangle(0,0,canvas.Width,canvas.Height);
            var source=canvas.LockBits(area,ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);
            try
            {
                var target=gifCanvas.LockBits(area,ImageLockMode.WriteOnly,PixelFormat.Format32bppPArgb);
                try
                {
                    int rowBytes=canvas.Width*4;
                    for(int y=0;y<canvas.Height;y++)
                        Buffer.MemoryCopy((byte*)source.Scan0+y*source.Stride,(byte*)target.Scan0+y*target.Stride,rowBytes,rowBytes);
                }
                finally { gifCanvas.UnlockBits(target); }
            }
            finally { canvas.UnlockBits(source); }
        }

        public void Dispose()
        {
            Raster.Dispose();
            if(gifCanvas!=null)gifCanvas.Dispose();
            if(ownsCodec)codec.Dispose();
        }
    }
}
