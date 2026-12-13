using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// Import-only raster. The native path writes the LCD orientation directly
// into the compressor's input. GDI+ remains available for unsupported inputs.
internal sealed class ImportRaster : IDisposable
{
    private readonly bool useWic;
    private Bitmap portrait;
    private byte[] landscape;
    private bool rotated,nativeFailed;

    internal ImportRaster(bool useWic) { this.useWic=useWic; }

    internal void Draw(Bitmap source,bool crop,double aspect)
    {
        rotated=false;
        if(useWic && !nativeFailed &&
            (source.PixelFormat==PixelFormat.Format32bppPArgb || source.PixelFormat==PixelFormat.Format32bppRgb) &&
            (source.Width!=TurboJpeg.Height || source.Height!=TurboJpeg.Width))
        {
            var area=new Rectangle(0,0,source.Width,source.Height);
            var bits=source.LockBits(area,ImageLockMode.ReadOnly,source.PixelFormat);
            try
            {
                rotated=DrawNative(bits.Scan0,bits.Stride,source.Width,source.Height,crop,aspect,
                    source.PixelFormat==PixelFormat.Format32bppPArgb);
            }
            finally { source.UnlockBits(bits); }
        }
        if(!rotated)DrawPortrait(source,crop,aspect);
    }

    internal void Draw(IntPtr data,int pitch,int width,int height,bool crop,double aspect)
    {
        rotated=useWic && !nativeFailed && DrawNative(data,pitch,width,height,crop,aspect,false);
        if(!rotated)
            using(var bitmap=new Bitmap(width,height,pitch,PixelFormat.Format32bppRgb,data))
                DrawPortrait(bitmap,crop,aspect);
    }

    private bool DrawNative(IntPtr data,int pitch,int width,int height,bool crop,double aspect,bool premultiplied)
    {
        if(pitch<width*4)return false;
        if(landscape==null)landscape=new byte[TurboJpeg.Width*TurboJpeg.Height*4];
        if(WicImportScale.TryDraw(data,pitch,width,height,crop,aspect,premultiplied,landscape))return true;
        nativeFailed=true;
        landscape=null;
        return false;
    }

    private void DrawPortrait(Bitmap source,bool crop,double aspect)
    {
        if(portrait==null)portrait=new Bitmap(TurboJpeg.Height,TurboJpeg.Width,PixelFormat.Format32bppRgb);
        Display.DrawImportPortrait(portrait,source,crop,aspect);
    }

    internal PreparedFrame Encode(CanonicalJpeg codec,int quality)
    {
        return rotated?codec.EncodeImportPixels(landscape,quality):codec.EncodeImportFrame(portrait,quality);
    }

    public void Dispose() { if(portrait!=null)portrait.Dispose(); }
}

internal static class WicImportScale
{
    private static readonly Guid FactoryClass=new Guid("cacaf262-9370-4615-a13b-9f5539da4c0a"),
        FactoryInterface=new Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"),
        Bgr=new Guid("6fddc324-4e03-4bfe-b185-3d77768dc90e"),
        PremultipliedBgra=new Guid("6fddc324-4e03-4bfe-b185-3d77768dc910");

    internal static unsafe bool TryDraw(IntPtr data,int pitch,int width,int height,bool crop,double aspect,
        bool premultiplied,byte[] target)
    {
        int com=CoInitializeEx(IntPtr.Zero,0);
        if(com<0)return false;
        IntPtr factory=IntPtr.Zero,bitmap=IntPtr.Zero,clip=IntPtr.Zero,scaler=IntPtr.Zero,rotator=IntPtr.Zero;
        try
        {
            var cls=FactoryClass;
            var iid=FactoryInterface;
            if(CoCreateInstance(ref cls,IntPtr.Zero,1,ref iid,out factory)<0)return false;
            var format=premultiplied?PremultipliedBgra:Bgr;
            if(Slot<CreateMemory>(factory,20)(factory,width,height,ref format,pitch,pitch*(height-1)+width*4,data,out bitmap)<0)
                return false;
            const int portraitWidth=TurboJpeg.Height,portraitHeight=TurboJpeg.Width;
            double horizontal=portraitWidth/(width*aspect),vertical=(double)portraitHeight/height;
            double scale=crop?Math.Max(horizontal,vertical):Math.Min(horizontal,vertical);
            int w=crop?portraitWidth:Math.Max(1,(int)Math.Round(width*aspect*scale));
            int h=crop?portraitHeight:Math.Max(1,(int)Math.Round(height*scale));
            IntPtr input=bitmap;
            if(crop)
            {
                int sourceWidth=Math.Max(1,Math.Min(width,(int)Math.Round(portraitWidth/(scale*aspect))));
                int sourceHeight=Math.Max(1,Math.Min(height,(int)Math.Round(portraitHeight/scale)));
                if(sourceWidth!=width || sourceHeight!=height)
                {
                    var area=new Rectangle((width-sourceWidth)/2,(height-sourceHeight)/2,sourceWidth,sourceHeight);
                    if(Slot<Create>(factory,12)(factory,out clip)<0 || Slot<InitClip>(clip,8)(clip,bitmap,ref area)<0)
                        return false;
                    input=clip;
                }
            }
            // WIC high-quality cubic retains a scale-dependent sampling kernel.
            if(Slot<Create>(factory,11)(factory,out scaler)<0 || Slot<InitScale>(scaler,8)(scaler,input,w,h,4)<0 ||
                Slot<Create>(factory,13)(factory,out rotator)<0 || Slot<InitRotate>(rotator,8)(rotator,scaler,1)<0)
                return false;
            int x=portraitHeight-(portraitHeight-h)/2-h,y=(portraitWidth-w)/2;
            const int stride=portraitHeight*4;
            int offset=y*stride+x*4;
            if(w!=portraitWidth || h!=portraitHeight)Array.Clear(target,0,target.Length);
            fixed(byte* output=target)
                return Slot<CopyPixels>(rotator,7)(rotator,IntPtr.Zero,stride,
                    stride*(w-1)+h*4,(IntPtr)(output+offset))>=0;
        }
        finally
        {
            Release(rotator);Release(scaler);Release(clip);Release(bitmap);Release(factory);
            CoUninitialize();
        }
    }

    // IWICImagingFactory and IWICBitmapSource vtable slots from wincodec.h.
    private static T Slot<T>(IntPtr obj,int slot) where T:class
    {
        return (T)(object)Marshal.GetDelegateForFunctionPointer(
            Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj),slot*IntPtr.Size),typeof(T));
    }
    private static void Release(IntPtr handle) { if(handle!=IntPtr.Zero)Marshal.Release(handle); }

    private delegate int Create(IntPtr factory,out IntPtr target);
    private delegate int CreateMemory(IntPtr factory,int width,int height,ref Guid pixelFormat,int stride,int length,IntPtr pixels,out IntPtr bitmap);
    private delegate int InitClip(IntPtr clip,IntPtr source,ref Rectangle area);
    private delegate int InitScale(IntPtr scaler,IntPtr source,int width,int height,int mode);
    private delegate int InitRotate(IntPtr rotator,IntPtr source,int rotation);
    private delegate int CopyPixels(IntPtr source,IntPtr rect,int stride,int length,IntPtr target);
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid cls,IntPtr outer,int flags,ref Guid iid,out IntPtr result);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved,int flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
}
