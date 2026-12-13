using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

internal sealed class VideoBudgetException : IOException
{
    internal readonly int RetryQuality;
    internal VideoBudgetException(int retryQuality=0) : base("Das Video überschreitet das Bildspeicherbudget.")
    { RetryQuality=retryQuality; }
}

internal static class VideoImport
{
    internal const int MaxFileBytes=100000000, MaxMilliseconds=31000;
    private const long TicksPerSecond=10000000;
    private const int Video=-4, AllStreams=-2, MediaSource=-1;
    private const int EndOfStream=2, ReaderError=1, FormatChanged=0x30;
    private static readonly Guid Processing=new Guid("0f81da2c-b537-4672-a8b2-a681b17307a3");
    private static readonly Guid Duration=new Guid("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static readonly Guid MajorType=new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype=new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid FrameSize=new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid FrameRate=new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid Stride=new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid PixelAspect=new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid Buffer2D=new Guid("33ae5ea6-4316-436f-8ddd-d73d22f829ec");
    private static readonly Guid H264=MediaGuid(0x34363248), Hevc=MediaGuid(0x43564548);
    private static readonly Guid VideoType=MediaGuid(0x73646976), Rgb32=MediaGuid(22);

    internal static bool IsMp4(string path) { return String.Equals(Path.GetExtension(path),".mp4",StringComparison.OrdinalIgnoreCase); }

    internal static PreparedMedia Read(string path,long fileLength,int fps,bool crop,int brightness,int quality,
        CanonicalJpeg converter,OverlayMemoryPlan overlay,CancellationToken stop,Action<PreparedFrame,int> write,Action<int> progress)
    {
        if(fps!=5 && fps!=10 && fps!=15 && fps!=20 && fps!=24 && fps!=30)
            throw new ArgumentOutOfRangeException("fps");
        if(fileLength>MaxFileBytes)throw new InvalidDataException("Die MP4-Datei überschreitet 100 MB.");
        if(converter==null)throw new InvalidOperationException("Der JPEG-Encoder für den Videoimport fehlt.");
        stop.ThrowIfCancellationRequested();
        try
        {
            Check(CoInitializeEx(IntPtr.Zero,0));
            try
            {
                Check(MFStartup(0x00020070,1)); // Local file import, no Media Foundation networking.
                try { return ReadFile(path,fps,crop,brightness,quality,converter,overlay,stop,write,progress); }
                finally { MFShutdown(); }
            }
            finally { CoUninitialize(); }
        }
        catch(DllNotFoundException error) { throw new InvalidDataException("Windows Media Foundation ist nicht verfügbar.",error); }
        catch(COMException error)
        {
            throw new InvalidDataException(String.Format("Windows konnte das MP4-Video nicht dekodieren (0x{0:X8}).",error.ErrorCode),error);
        }
    }

    private static PreparedMedia ReadFile(string path,int fps,bool crop,int brightness,int quality,CanonicalJpeg converter,
        OverlayMemoryPlan overlay,CancellationToken stop,Action<PreparedFrame,int> write,Action<int> progress)
    {
        IntPtr attrs=IntPtr.Zero, reader=IntPtr.Zero, native=IntPtr.Zero, type=IntPtr.Zero;
        try
        {
            Check(MFCreateAttributes(out attrs,1));
            SetInt(attrs,Processing,1);
            Check(MFCreateSourceReaderFromURL(path,attrs,out reader));
            Check(Method<SelectStream>(reader,4)(reader,AllStreams,0));
            Check(Method<SelectStream>(reader,4)(reader,Video,1));
            long duration=ReadDuration(reader);
            Check(Method<NativeType>(reader,5)(reader,Video,0,out native));
            var codec=GetGuid(native,Subtype);
            if(codec!=H264 && codec!=Hevc)throw new InvalidDataException("MP4 benötigt eine Videospur mit H.264 oder HEVC.");
            Dimensions(native);
            Check(MFCreateMediaType(out type));
            SetGuid(type,MajorType,VideoType);
            SetGuid(type,Subtype,Rgb32);
            int result=Method<SetType>(reader,7)(reader,Video,IntPtr.Zero,type);
            if(result<0 && codec==Hevc)
                throw new InvalidDataException(String.Format("Windows konnte keinen passenden HEVC-Decoder mit RGB-Ausgabe öffnen (0x{0:X8}).",result));
            Check(result);
            var levels=CanonicalJpeg.BrightnessTable(brightness);
            if(quality==0)quality=ChooseQuality(reader,native,duration,fps,crop,levels,converter,overlay,stop);
            return ReadFrames(reader,duration,fps,crop,levels,quality,converter,overlay,stop,write,progress);
        }
        finally { Release(type); Release(native); Release(reader); Release(attrs); }
    }

    private static int ChooseQuality(IntPtr reader,IntPtr native,long duration,int fps,bool crop,byte[] brightness,
        CanonicalJpeg converter,OverlayMemoryPlan overlay,CancellationToken stop)
    {
        var key=FrameRate;
        long rate;
        double effective=fps;
        if(Method<GetInt64>(native,8)(native,ref key,out rate)>=0 && (uint)rate!=0 && (uint)(rate>>32)!=0)
            effective=Math.Min(fps,(uint)(rate>>32)/(double)(uint)rate);
        int expected=(int)Math.Ceiling(duration*effective/TicksPerSecond);
        if(expected<72)return 90;

        const int windows=3, perWindow=3;
        var sampled=new ImportRaster[windows*perWindow];
        var layout=ReadLayout(reader);
        var seek=Method<Seek>(reader,8);
        var read=Method<ReadSample>(reader,9);
        var timeline=Guid.Empty;
        var position=new PropVariant {Type=20};
        bool moved=false;
        int count=0;
        try
        {
            for(int window=0;window<windows;window++)
            {
                long target=window==0?0:duration*(1+3*window)/9;
                position.Value=target;
                if(seek(reader,ref timeline,ref position)<0)break;
                moved=true;
                int added=0;
                while(added<perWindow)
                {
                    stop.ThrowIfCancellationRequested();
                    IntPtr sample=IntPtr.Zero;
                    try
                    {
                        int stream,flags;
                        long stamp;
                        int result=read(reader,Video,0,out stream,out flags,out stamp,out sample);
                        if(result<0 || (flags&(ReaderError|EndOfStream))!=0)break;
                        if((flags&FormatChanged)!=0 && !layout.Equals(ReadLayout(reader)))break;
                        if(sample==IntPtr.Zero || stamp<target)continue;
                        var raster=new ImportRaster(CanScaleWithWic(layout));
                        sampled[window*perWindow+added++]=raster;
                        DrawSample(sample,layout,raster,crop);
                        count++;
                        target=stamp+(long)(TicksPerSecond/effective)-10000;
                    }
                    finally { Release(sample); }
                }
                // Don't seek through most of an easy clip merely to reconfirm Q90.
                if(window==0 && count==perWindow &&
                    SampleFits(sampled,perWindow,90,2.0*expected/count,brightness,converter,overlay,stop))
                    return 90;
            }
            if(count<3)return 90;
            foreach(int quality in CanonicalJpeg.VideoQualities)
                if(SampleFits(sampled,perWindow,quality,1.02*expected/count,brightness,converter,overlay,stop))
                    return quality;
            return 70;
        }
        finally
        {
            foreach(var raster in sampled)if(raster!=null)raster.Dispose();
            if(moved && !stop.IsCancellationRequested)
            {
                position.Value=0;
                Check(seek(reader,ref timeline,ref position));
            }
        }
    }

    private static bool SampleFits(ImportRaster[] sampled,int perWindow,int quality,double scale,byte[] brightness,
        CanonicalJpeg converter,OverlayMemoryPlan overlay,CancellationToken stop)
    {
        var cost=new FrameBudget(0);
        var adjusted=new FrameBudget(0);
        PreparedFrame previous=null;
        for(int index=0;index<sampled.Length;index++)
        {
            if(index%perWindow==0){previous=null;cost.NewWindow();adjusted.NewWindow();}
            var raster=sampled[index];
            if(raster==null)continue;
            stop.ThrowIfCancellationRequested();
            var frame=raster.Encode(converter,quality);
            if(frame.SameAs(previous))continue;
            cost.Add(frame,overlay);
            previous=frame;
            if(brightness!=null)
            {
                var lit=converter.AdjustKnownFrame(frame,brightness);
                adjusted.Add(lit,overlay);
            }
        }
        int fixedBytes=overlay.SceneBytes+256;
        return cost.Fits(scale,fixedBytes) && adjusted.Fits(scale,fixedBytes);
    }

    private static PreparedMedia ReadFrames(IntPtr reader,long duration,int fps,bool crop,byte[] brightness,int quality,
        CanonicalJpeg converter,OverlayMemoryPlan overlay,CancellationToken stop,Action<PreparedFrame,int> write,Action<int> progress)
    {
        var layout=ReadLayout(reader);
        var read=Method<ReadSample>(reader,9);
        IntPtr pending=IntPtr.Zero;
        long origin=0,start=0,lastDelta=0,grid=0;
        int seen=0,count=0,lastConsumed=0;
        var cost=new FrameBudget(overlay.SceneBytes+256);
        var adjusted=new FrameBudget(overlay.SceneBytes+256);
        PreparedFrame previous=null;
        // Leave room for the incoming and pending native samples as well as queued samples.
        int nativeSampleBytes=((Math.Abs(layout.Pitch)+255)&~255)*layout.Height;
        bool useWic=CanScaleWithWic(layout);
        const int encoderWorkspace=9*1024*1024;
        int free=DirtyJpeg.MaxWorkingBytes-ImageSelection.RetainedImportBytes-2*nativeSampleBytes-2*1024*1024;
        // WIC may copy its source and cache the rotated output. Charge each
        // concurrent copy, in addition to the borrowed Media Foundation samples.
        int scaledSlots=useWic?free/(2*nativeSampleBytes+encoderWorkspace):(48*1024*1024)/nativeSampleBytes-2;
        bool parallelScale=scaledSlots>=2 && Environment.ProcessorCount>2;
        int serialSlots=Math.Max(1,(free-(useWic?nativeSampleBytes:0))/encoderWorkspace);
        Action<IntPtr,ImportRaster> renderBorrowed=(sample,target)=>
        {
            int com=CoInitializeEx(IntPtr.Zero,0);
            try
            {
                Check(com);
                stop.ThrowIfCancellationRequested();
                DrawSample(sample,layout,target,crop);
            }
            finally
            {
                Release(sample);
                if(com>=0)CoUninitialize();
            }
        };
        using(var jobs=new ImportFrameQueue(converter,brightness,stop,encoded=>
        {
            lastConsumed=encoded.Start;
            var frame=encoded.Frame;
            if(frame.SameAs(previous))return;
            cost.Add(frame,overlay);
            if(encoded.Adjusted!=null)
            {
                adjusted.Add(encoded.Adjusted,overlay);
            }
            if(!cost.Fits() || !adjusted.Fits())throw new VideoBudgetException();
            if(previous!=null)write(previous,encoded.Start);
            previous=frame;
            count++;
        },parallelScale?scaledSlots:serialSlots,parallelScale?renderBorrowed:null,useWic:useWic))
        {
            // Each import-grid point uses the newest sample whose presentation timestamp has passed.
            // Keep only the pending sample and write an encoded frame once its end is known.
            Action<long> saveBefore=end=>
            {
                if(grid*TicksPerSecond/fps>=end)return;
                int startMs=(int)((grid*1000+fps/2)/fps);
                grid=(end*fps+TicksPerSecond-1)/TicksPerSecond;
                if(startMs>=(end+5000)/10000)return;
                stop.ThrowIfCancellationRequested();
                var target=jobs.Acquire();
                if(parallelScale)
                {
                    Marshal.AddRef(pending);
                    try { jobs.Submit(startMs,quality,pending); }
                    catch { Release(pending);throw; }
                }
                else
                {
                    DrawSample(pending,layout,target,crop);
                    jobs.Submit(startMs,quality);
                }
            };
            try
            {
                while(true)
                {
                    stop.ThrowIfCancellationRequested();
                    IntPtr sample=IntPtr.Zero;
                    try
                    {
                        int stream,flags;
                        long timestamp;
                        Check(read(reader,Video,0,out stream,out flags,out timestamp,out sample));
                        stop.ThrowIfCancellationRequested();
                        if((flags&ReaderError)!=0)throw new InvalidDataException("Die MP4-Videospur ist beschädigt.");
                        if((flags&FormatChanged)!=0 && !ReadLayout(reader).Equals(layout))
                            throw new InvalidDataException("Wechselnde Videoauflösungen werden beim MP4-Import nicht unterstützt.");
                        if(sample!=IntPtr.Zero)
                        {
                            if(++seen>UInt16.MaxValue)throw new InvalidDataException("Die MP4-Datei enthält zu viele Einzelbilder.");
                            if(pending==IntPtr.Zero)origin=timestamp;
                            long next=checked(timestamp-origin);
                            if(next<start || next>MaxMilliseconds*10000L)
                                throw new InvalidDataException("Die MP4-Zeitmarken sind ungültig oder überschreiten 31 Sekunden.");
                            if(pending!=IntPtr.Zero && next>start)
                            {
                                long boundary=Math.Min(next,duration);
                                // MP4 time scales can round a source frame just past the matching
                                // import-grid point. Preserve that frame at equal playback rates.
                                long nearest=(boundary*fps+TicksPerSecond/2)/TicksPerSecond*TicksPerSecond/fps;
                                if(nearest<boundary && boundary-nearest<=10000)boundary=nearest;
                                saveBefore(boundary);
                                lastDelta=next-start;
                            }
                            if(progress!=null)progress((int)Math.Min(99,next*100/duration));
                            Release(pending);
                            pending=sample;
                            sample=IntPtr.Zero;
                            start=next;
                        }
                        if((flags&EndOfStream)!=0)break;
                    }
                    finally { Release(sample); }
                }
                if(pending==IntPtr.Zero)throw new InvalidDataException("Die MP4-Datei enthält keine lesbaren Videobilder.");
                long sampleDuration;
                if(Method<GetLong>(pending,37)(pending,out sampleDuration)<0 || sampleDuration<=0)sampleDuration=lastDelta;
                long endTime=sampleDuration>0?Math.Min(duration,start+Math.Min(sampleDuration,duration)):duration;
                saveBefore(endTime);
                jobs.Flush();
                int endMs=(int)((endTime+5000)/10000);
                if(previous==null || endMs<=0)throw new InvalidDataException("Die MP4-Videospur hat keine gültige Dauer.");
                write(previous,endMs);
                return new PreparedMedia(true,null,null,count,cost.Bytes,seen,duration:endMs);
            }
            catch(VideoBudgetException)
            {
                int index=Array.IndexOf(CanonicalJpeg.VideoQualities,quality);
                double completed=lastConsumed*10000.0/duration;
                int step=completed>=.88?1:completed>=.75?2:3;
                int retry=index>=CanonicalJpeg.VideoQualities.Length-1?0:
                    CanonicalJpeg.VideoQualities[Math.Min(index+step,CanonicalJpeg.VideoQualities.Length-1)];
                throw new VideoBudgetException(retry);
            }
            finally { Release(pending); }
        }
    }

    private struct FrameBudget
    {
        internal int Bytes;
        private int resident;
        private readonly SegmentedJpeg.RestartHistory history;
        internal FrameBudget(int fixedBytes) { Bytes=0;resident=fixedBytes;history=new SegmentedJpeg.RestartHistory(); }
        internal void NewWindow() { history.Clear(); }
        internal void Add(PreparedFrame frame,OverlayMemoryPlan overlay)
        {
            history.Add(frame);
            Bytes+=frame.Bytes;
            resident+=frame.ResidentBytes+16+overlay.FrameBytes(frame);
        }
        internal bool Fits(double scale=1,int fixedBytes=0)
        {
            return Bytes*scale<=PreparedMedia.MaxPreparedBytes &&
                resident*scale+fixedBytes<=DirtyJpeg.MaxWorkingBytes-DirtyJpeg.ScratchAllowance;
        }
    }

    private static bool CanScaleWithWic(Layout layout)
    {
        return (long)((Math.Abs(layout.Pitch)+255)&~255)*layout.Height<=12*1024*1024 &&
            (layout.Width!=TurboJpeg.Height || layout.Height!=TurboJpeg.Width || layout.Aspect!=1);
    }

    private static void DrawSample(IntPtr sample,Layout layout,ImportRaster raster,bool crop)
    {
        IntPtr buffer=IntPtr.Zero,surface=IntPtr.Zero;
        try
        {
            Check(Method<GetBuffer>(sample,41)(sample,out buffer)); // IMFSample.ConvertToContiguousBuffer
            var id=Buffer2D;
            IntPtr top, storage;
            int pitch,length;
            if(Marshal.QueryInterface(buffer,ref id,out surface)>=0)
            {
                Check(Method<Lock2DSize>(surface,10)(surface,1,out top,out pitch,out storage,out length));
                try { DrawSample(layout,raster,crop,top,pitch,storage,length); }
                finally { Method<Unlock>(surface,4)(surface); }
            }
            else
            {
                int capacity;
                Check(Method<Lock>(buffer,3)(buffer,out storage,out capacity,out length));
                try
                {
                    pitch=layout.Pitch;
                    top=pitch<0?IntPtr.Add(storage,-pitch*(layout.Height-1)):storage;
                    DrawSample(layout,raster,crop,top,pitch,storage,length);
                }
                finally { Method<Unlock>(buffer,4)(buffer); }
            }
        }
        finally { Release(surface); Release(buffer); }
    }

    private static void DrawSample(Layout layout,ImportRaster raster,bool crop,
        IntPtr top,int pitch,IntPtr storage,int length)
    {
        long offset=top.ToInt64()-storage.ToInt64(), last=offset+pitch*(long)(layout.Height-1);
        if(storage==IntPtr.Zero || Math.Abs((long)pitch)<layout.Width*4 || (pitch&3)!=0 ||
            Math.Min(offset,last)<0 || Math.Max(offset,last)>length-layout.Width*4L)
            throw new InvalidDataException("Unvollständiges Videobild.");
        raster.Draw(top,pitch,layout.Width,layout.Height,crop,layout.Aspect);
    }

    private struct Layout : IEquatable<Layout>
    {
        internal int Width,Height,Pitch;
        internal double Aspect;
        public bool Equals(Layout other) { return Width==other.Width && Height==other.Height && Pitch==other.Pitch && Aspect==other.Aspect; }
    }

    private static Layout Dimensions(IntPtr type)
    {
        long size;
        var key=FrameSize;
        Check(Method<GetInt64>(type,8)(type,ref key,out size));
        int width=(int)(size>>32),height=(int)size;
        if(Math.Max(width,height)>4096 || Math.Min(width,height)>2160 || width<=0 || height<=0)
            throw new InvalidDataException("Die MP4-Auflösung überschreitet 4K (4.096 × 2.160 bzw. Hochformat).");
        return new Layout {Width=width,Height=height};
    }

    private static Layout ReadLayout(IntPtr reader)
    {
        IntPtr type=IntPtr.Zero;
        try
        {
            Check(Method<CurrentType>(reader,6)(reader,Video,out type));
            if(GetGuid(type,Subtype)!=Rgb32)throw new InvalidDataException("Windows liefert kein RGB-Videobild.");
            var layout=Dimensions(type);
            layout.Aspect=AspectRatio(type);
            layout.Pitch=GetInt(type,Stride,-layout.Width*4);
            long pitch=Math.Abs((long)layout.Pitch);
            if(pitch<layout.Width*4 || pitch>65536 || (pitch&3)!=0 || pitch*layout.Height>4096L*2160*4)
                throw new InvalidDataException("Ungültige Zeilenbreite des Videobilds.");
            return layout;
        }
        finally { Release(type); }
    }

    private static double AspectRatio(IntPtr type)
    {
        long ratio;
        var key=PixelAspect;
        if(Method<GetInt64>(type,8)(type,ref key,out ratio)<0 || (uint)ratio==0)return 1;
        double aspect=(uint)(ratio>>32)/(double)(uint)ratio;
        return aspect>=.1 && aspect<=10?aspect:1;
    }

    private static long ReadDuration(IntPtr reader)
    {
        PropVariant value=default(PropVariant);
        var key=Duration;
        try
        {
            Check(Method<GetPresentation>(reader,12)(reader,MediaSource,ref key,out value));
            if((value.Type!=20 && value.Type!=21) || value.Value<=0)
                throw new InvalidDataException("Windows meldet keine gültige MP4-Dauer.");
            if(value.Value>MaxMilliseconds*10000L)throw new InvalidDataException("Das MP4-Video ist länger als 31 Sekunden.");
            return value.Value;
        }
        finally { PropVariantClear(ref value); }
    }

    private static Guid MediaGuid(int code) { return new Guid(code,0,0x0010,0x80,0,0,0xaa,0,0x38,0x9b,0x71); }
    private static int GetInt(IntPtr obj,Guid key,int fallback)
    {
        int value;
        return Method<GetInt32>(obj,7)(obj,ref key,out value)>=0?value:fallback;
    }
    private static Guid GetGuid(IntPtr obj,Guid key)
    {
        Guid value;
        Check(Method<GetGuidValue>(obj,10)(obj,ref key,out value));
        return value;
    }
    private static void SetInt(IntPtr obj,Guid key,int value) { Check(Method<SetInt32>(obj,21)(obj,ref key,value)); }
    private static void SetGuid(IntPtr obj,Guid key,Guid value) { Check(Method<SetGuidValue>(obj,24)(obj,ref key,ref value)); }
    private static void Check(int hr) { if(hr<0)throw new COMException("Media Foundation",hr); }
    private static void Release(IntPtr obj) { if(obj!=IntPtr.Zero)Marshal.Release(obj); }

    // ABI slots from mfreadwrite.h and mfobjects.h, including the inherited IUnknown methods.
    private static T Method<T>(IntPtr obj,int slot) where T:class
    {
        return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj),slot*IntPtr.Size),typeof(T));
    }

    [StructLayout(LayoutKind.Explicit,Size=24)]
    private struct PropVariant
    {
        [FieldOffset(0)] internal ushort Type;
        [FieldOffset(8)] internal long Value;
    }

    private delegate int SelectStream(IntPtr obj,int stream,int selected);
    private delegate int NativeType(IntPtr obj,int stream,int index,out IntPtr type);
    private delegate int CurrentType(IntPtr obj,int stream,out IntPtr type);
    private delegate int SetType(IntPtr obj,int stream,IntPtr reserved,IntPtr type);
    private delegate int Seek(IntPtr obj,ref Guid format,ref PropVariant position);
    private delegate int ReadSample(IntPtr obj,int stream,int control,out int index,out int flags,out long timestamp,out IntPtr sample);
    private delegate int GetPresentation(IntPtr obj,int stream,ref Guid key,out PropVariant value);
    private delegate int GetInt32(IntPtr obj,ref Guid key,out int value);
    private delegate int GetInt64(IntPtr obj,ref Guid key,out long value);
    private delegate int GetGuidValue(IntPtr obj,ref Guid key,out Guid value);
    private delegate int SetInt32(IntPtr obj,ref Guid key,int value);
    private delegate int SetGuidValue(IntPtr obj,ref Guid key,ref Guid value);
    private delegate int GetLong(IntPtr obj,out long value);
    private delegate int GetBuffer(IntPtr obj,out IntPtr buffer);
    private delegate int Lock(IntPtr obj,out IntPtr address,out int capacity,out int length);
    private delegate int Lock2DSize(IntPtr obj,int flags,out IntPtr row,out int pitch,out IntPtr storage,out int length);
    private delegate int Unlock(IntPtr obj);

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved,int flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
    [DllImport("mfplat.dll")] private static extern int MFStartup(int version,int flags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out IntPtr attrs,int count);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IntPtr type);
    [DllImport("mfreadwrite.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int MFCreateSourceReaderFromURL(string path,IntPtr attrs,out IntPtr reader);
}
