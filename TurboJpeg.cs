using System;
using System.IO;
using System.Runtime.InteropServices;

internal sealed class JpegPipelineException : Exception
{
    internal JpegPipelineException(string message) : base(message) { }
}

// TurboJPEG 3.2 ABI. Only this worker owns the contexts and the two work buffers.
internal sealed unsafe class TurboJpeg : IDisposable
{
    internal const int Width = 854, Height = 480, TileWidth = 96, TileHeight = 16;
    private const int ApiVersion = 3002000, Bgr = 1, Bgrx = 3, Yuv420 = 2;
    private const int StopOnWarning = 0, NoRealloc = 2, Quality = 3, Subsampling = 4,
        JpegWidth = 5, JpegHeight = 6, Precision = 7, Optimize = 11, Progressive = 12,
        ScanLimit = 13, Arithmetic = 14, RestartBlocks = 18, MaxPixels = 24;
    internal const string Library = "TRCC-Mini.TurboJPEG.dll";
    private IntPtr module, full, tile, decoder, transformer;
    private int tileQuality = 90;
    private int fullQuality = 90;
    private Transform transform;
    private readonly Init initialize;
    private readonly Destroy destroy;
    private readonly Parameter set;
    private readonly GetParameter get;
    private readonly ErrorString errorString;
    private readonly ReadHeader readHeader;
    private readonly Decompress decompress;
    private readonly Compress compress;
    internal readonly byte[] Jpeg;
    internal readonly byte[] Pixels;

    internal TurboJpeg()
    {
        string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TRCC-Mini.Native", Library);
        // Use the absolute path for the codec, and only System32 for its imports.
        module = LoadLibraryEx(path, IntPtr.Zero, 0x800);
        if (module == IntPtr.Zero)
            throw new JpegPipelineException("TurboJPEG nicht verfügbar (Windows-Fehler " + Marshal.GetLastWin32Error() + ").");
        try
        {
            initialize = (Init)Bind("tj3InitVersion", typeof(Init));
            destroy = (Destroy)Bind("tj3Destroy", typeof(Destroy));
            set = (Parameter)Bind("tj3Set", typeof(Parameter));
            get = (GetParameter)Bind("tj3Get", typeof(GetParameter));
            errorString = (ErrorString)Bind("tj3GetErrorStr", typeof(ErrorString));
            readHeader = (ReadHeader)Bind("tj3DecompressHeader", typeof(ReadHeader));
            decompress = (Decompress)Bind("tj3Decompress8", typeof(Decompress));
            compress = (Compress)Bind("tj3Compress8", typeof(Compress));
            var capacity = (BufferSize)Bind("tj3JPEGBufSize", typeof(BufferSize));
            ulong bytes = capacity(Width, Height, Yuv420).ToUInt64();
            if (bytes < 2 || bytes > 4 * 1024 * 1024) throw new JpegPipelineException("Ungültige JPEG-Puffergröße.");
            Jpeg = new byte[(int)bytes];
            Pixels = new byte[Width * Height * 3];
            full = NewContext(0);
            ConfigureEncoder(full, 6);
            tile = NewContext(0);
            ConfigureEncoder(tile, 0);
            decoder = NewContext(1);
            Set(decoder, StopOnWarning, 1);
            Set(decoder, ScanLimit, 32);
            Set(decoder, MaxPixels, Width * Height);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private Delegate Bind(string name, Type signature)
    {
        IntPtr address = GetProcAddress(module, name);
        if (address == IntPtr.Zero) throw new JpegPipelineException("TurboJPEG-Export fehlt: " + name);
        return Marshal.GetDelegateForFunctionPointer(address, signature);
    }

    private IntPtr NewContext(int type)
    {
        IntPtr context = initialize(type, ApiVersion);
        if (context == IntPtr.Zero) throw Error(context);
        return context;
    }

    private void ConfigureEncoder(IntPtr handle, int restart)
    {
        Set(handle, NoRealloc, 1);
        Set(handle, Quality, 90);
        Set(handle, Subsampling, Yuv420);
        Set(handle, Optimize, 0);
        Set(handle, Progressive, 0);
        Set(handle, Arithmetic, 0);
        Set(handle, RestartBlocks, restart);
    }

    private void Set(IntPtr handle, int parameter, int value)
    {
        if (set(handle, parameter, value) != 0) throw Error(handle);
    }

    private JpegPipelineException Error(IntPtr handle)
    {
        return new JpegPipelineException("TurboJPEG: " + Marshal.PtrToStringAnsi(errorString(handle)));
    }

    internal void Decode(PreparedFrame frame)
    {
        if (frame.BaseQuality != 0)
        {
            if(frame.Virtual.IsShared)
            {
                int bytes=frame.Virtual.Length;
                if(bytes>Jpeg.Length)throw new JpegPipelineException("JPEG-Eingabepuffer überschritten.");
                var reader=new SegmentedJpeg.Reader(frame.Virtual);
                reader.CopyTo(Jpeg,0,bytes);
                DecodePixels(Jpeg,bytes,Pixels,Width,Height);
            }
            else DecodePixels(frame.Virtual.Base, frame.Virtual.Length, Pixels, Width, Height);
            return;
        }
        int length = frame.Bytes - 64;
        if (length <= 0 || length > Jpeg.Length) throw new JpegPipelineException("JPEG-Eingabepuffer überschritten.");
        int start = 0;
        for (int i = 0; i < frame.DataBlocks; i++)
        {
            byte[] chunk = frame.Chunks[i];
            int offset = i == 0 ? 64 : 0;
            int count = frame.BlockLength(i) - offset;
            Buffer.BlockCopy(chunk, offset, Jpeg, start, count);
            start += count;
        }
        DecodePixels(Jpeg, length, Pixels, Width, Height);
    }

    internal void DecodePixels(byte[] jpeg, int length, byte[] target, int width, int height)
    {
        fixed (byte* input = jpeg, pixels = target)
        {
            UIntPtr bytes = (UIntPtr)length;
            if (readHeader(decoder, input, bytes) != 0) throw Error(decoder);
            if (get(decoder, JpegWidth) != width || get(decoder, JpegHeight) != height || get(decoder, Precision) != 8)
                throw new JpegPipelineException("Unerwartete JPEG-Bildgröße oder Farbtiefe.");
            if (decompress(decoder, input, bytes, pixels, width * 3, Bgr) != 0) throw Error(decoder);
        }
    }

    internal int EncodeBackground(int quality=90)
    {
        SetBackgroundQuality(quality);
        return Encode(full,Pixels,Width,Height);
    }

    internal int EncodeImport(byte[] pixels,int quality)
    {
        SetBackgroundQuality(quality);
        return Encode(full,pixels,Width,Height,Bgrx,Width*4);
    }
    private void SetBackgroundQuality(int quality)
    {
        if(quality==fullQuality)return;
        Set(full,Quality,quality);
        fullQuality=quality;
    }
    internal int EncodeTile(byte[] pixels, int width, int quality = 90)
    {
        if (quality != tileQuality)
        {
            Set(tile, Quality, quality);
            tileQuality = quality;
        }
        return Encode(tile, pixels, width, TileHeight);
    }

    internal int AddRestartMarkers(byte[] jpeg)
    {
        if (transformer == IntPtr.Zero)
        {
            transform = (Transform)Bind("tj3Transform", typeof(Transform));
            transformer = NewContext(2);
            Set(transformer, StopOnWarning, 1);
            Set(transformer, NoRealloc, 1);
            Set(transformer, RestartBlocks, 6);
            Set(transformer, ScanLimit, 32);
            Set(transformer, MaxPixels, Width * Height);
        }
        fixed (byte* source = jpeg, destination = Jpeg)
        {
            var options = new TransformOptions();
            byte* output = destination;
            UIntPtr length = (UIntPtr)Jpeg.Length;
            if (transform(transformer, source, (UIntPtr)jpeg.Length, 1, ref output, ref length, ref options) != 0)
                throw Error(transformer);
            if (output != destination || length.ToUInt64() > (ulong)Jpeg.Length) throw Error(transformer);
            return (int)length.ToUInt64();
        }
    }

    private int Encode(IntPtr handle, byte[] pixels, int width, int height)
    {
        return Encode(handle,pixels,width,height,Bgr,width*3);
    }

    private int Encode(IntPtr handle,byte[] pixels,int width,int height,int format,int pitch)
    {
        fixed (byte* source=pixels,destination=Jpeg)
        {
            byte* output = destination;
            UIntPtr length = (UIntPtr)Jpeg.Length;
            if (compress(handle, source, width, pitch, height, format, ref output, ref length) != 0)
                throw Error(handle);
            if (output != destination || length.ToUInt64() > (ulong)Jpeg.Length)
                throw new JpegPipelineException("JPEG-Ausgabepuffer überschritten.");
            return (int)length.ToUInt64();
        }
    }

    public void Dispose()
    {
        if (module == IntPtr.Zero) return;
        if (decoder != IntPtr.Zero) destroy(decoder);
        if (transformer != IntPtr.Zero) destroy(transformer);
        if (tile != IntPtr.Zero) destroy(tile);
        if (full != IntPtr.Zero) destroy(full);
        FreeLibrary(module);
        module = IntPtr.Zero;
    }

    internal sealed class PreviewDecoder : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Scale { internal int Numerator, Denominator; }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr Scales(out int count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SetScale(IntPtr handle, Scale scale);

        private IntPtr module, context;
        private Destroy dispose;
        private ReadHeader header;
        private GetParameter parameter;
        private Decompress read;
        private SetScale select;
        private Scale[] factors;
        private byte[] landscape;

        internal PreviewDecoder()
        {
            string path=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"TRCC-Mini.Native",Library);
            module=LoadLibraryEx(path,IntPtr.Zero,0x800);
            if(module==IntPtr.Zero) throw new JpegPipelineException("TurboJPEG-Vorschau ist nicht verfügbar.");
            try
            {
                dispose=Bind<Destroy>("tj3Destroy");
                context=Bind<Init>("tj3InitVersion")(1,ApiVersion);
                if(context==IntPtr.Zero) throw new JpegPipelineException("TurboJPEG-Vorschau konnte nicht geöffnet werden.");
                header=Bind<ReadHeader>("tj3DecompressHeader");
                parameter=Bind<GetParameter>("tj3Get");
                read=Bind<Decompress>("tj3Decompress8");
                select=Bind<SetScale>("tj3SetScalingFactor");
                var setOption=Bind<Parameter>("tj3Set");
                if(setOption(context,StopOnWarning,1)!=0 || setOption(context,ScanLimit,32)!=0 ||
                    setOption(context,MaxPixels,Width*Height)!=0)
                    throw new JpegPipelineException("TurboJPEG-Vorschauoptionen werden nicht unterstützt.");
                int count;
                var available=Bind<Scales>("tj3GetScalingFactors")(out count);
                if(available==IntPtr.Zero || count<=0 || count>64) throw new JpegPipelineException("TurboJPEG-Skalierung fehlt.");
                factors=new Scale[count];
                for(int i=0;i<count;i++) factors[i]=((Scale*)available)[i];
            }
            catch { Dispose(); throw; }
        }

        private T Bind<T>(string name) where T : class
        {
            IntPtr address=GetProcAddress(module,name);
            if(address==IntPtr.Zero) throw new JpegPipelineException("TurboJPEG-Export fehlt: "+name);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(address,typeof(T));
        }

        internal void Draw(byte[] jpeg,int length,int requestedWidth,ref System.Drawing.Bitmap target)
        {
            Scale factor=new Scale {Numerator=1,Denominator=1};
            foreach(Scale test in factors)
            {
                if(test.Denominator<=0 || test.Numerator<=0 ||
                    test.Numerator*factor.Denominator>=factor.Numerator*test.Denominator ||
                    Scaled(Height,test)<requestedWidth) continue;
                factor=test;
            }
            int width=Scaled(Width,factor), height=Scaled(Height,factor), stride=width*4;
            if(landscape==null || landscape.Length<stride*height) landscape=new byte[stride*height];
            fixed(byte* input=jpeg,pixels=landscape)
            {
                var size=(UIntPtr)length;
                if(header(context,input,size)!=0 || parameter(context,JpegWidth)!=Width ||
                    parameter(context,JpegHeight)!=Height || parameter(context,Precision)!=8 ||
                    select(context,factor)!=0 || read(context,input,size,pixels,stride,3)!=0)
                    throw new JpegPipelineException("TurboJPEG konnte das Vorschau-JPEG nicht dekodieren.");
                const System.Drawing.Imaging.PixelFormat format=System.Drawing.Imaging.PixelFormat.Format32bppRgb;
                LcdPreview.EnsureBitmap(ref target,height,width,format);
                var bits=target.LockBits(new System.Drawing.Rectangle(0,0,height,width),System.Drawing.Imaging.ImageLockMode.WriteOnly,format);
                try
                {
                    byte* destination=(byte*)bits.Scan0;
                    for(int y=0;y<height;y+=16)
                    {
                        int end=Math.Min(height,y+16);
                        for(int x=0;x<width;x++)
                        {
                            uint* row=(uint*)(destination+(width-1-x)*bits.Stride)+y;
                            for(int iy=y;iy<end;iy++) *row++=*(uint*)(pixels+iy*stride+x*4);
                        }
                    }
                }
                finally { target.UnlockBits(bits); }
            }
        }

        private static int Scaled(int side,Scale factor)
        { return (side*factor.Numerator+factor.Denominator-1)/factor.Denominator; }

        public void Dispose()
        {
            if(context!=IntPtr.Zero) { dispose(context); context=IntPtr.Zero; }
            if(module!=IntPtr.Zero) { FreeLibrary(module); module=IntPtr.Zero; }
            landscape=null;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Init(int type, int version);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Destroy(IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Parameter(IntPtr handle, int parameter, int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetParameter(IntPtr handle, int parameter);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ErrorString(IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate UIntPtr BufferSize(int width, int height, int subsampling);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadHeader(IntPtr handle, byte* source, UIntPtr length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Decompress(IntPtr handle, byte* source, UIntPtr length, byte* pixels, int pitch, int format);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Compress(IntPtr handle, byte* source, int width, int pitch, int height, int format, ref byte* output, ref UIntPtr length);
    [StructLayout(LayoutKind.Sequential)]
    private struct TransformOptions
    {
        internal int X, Y, Width, Height, Operation, Options;
        internal IntPtr Data, Filter;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Transform(IntPtr handle, byte* source,
        UIntPtr length, int count, ref byte* output, ref UIntPtr size, ref TransformOptions options);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr module);
}
