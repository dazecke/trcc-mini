using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal static class Display
{
    private const int PortraitWidth = 480;
    private const int PortraitHeight = 854;
    private static readonly Guid DisplayInterface = new Guid("1d4b2365-4749-48ea-b38a-7c6fdddd7e26");
    private const byte BulkOut = 0x01;
    private const byte BulkIn = 0x81;
    private const int HeaderSize = 64;
    private static readonly byte[] EmptyPacket = new byte[0];
    private const int Magic = 0x78563412;
    internal const int RefreshIntervalMs = 2250;

    internal static byte[] PrepareImage(string path, bool cropToFill = false)
    {
        try
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
                new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Network)
                throw new InvalidDataException("Bitte eine Datei auf einem lokalen Laufwerk auswählen.");

            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var source = Image.FromStream(input, true, true))
            {
                if (!source.RawFormat.Equals(ImageFormat.Jpeg) && !source.RawFormat.Equals(ImageFormat.Png))
                    throw new InvalidDataException("Die Datei muss ein PNG- oder JPEG-Bild sein.");

                ApplyExifOrientation(source);
                return Encode(source, cropToFill);
            }
        }
        catch (Exception error)
        {
            if (!(error is ArgumentException || error is ExternalException || error is OutOfMemoryException ||
                  error is IOException || error is UnauthorizedAccessException))
                throw;
            throw new InvalidDataException("Bild konnte nicht gelesen oder verarbeitet werden. Bitte ein gültiges lokales PNG oder JPEG auswählen.", error);
        }
    }

    internal static byte[] Encode(Image source, bool cropToFill = false)
    {
        using (var frame = new Bitmap(PortraitWidth, PortraitHeight, PixelFormat.Format24bppRgb))
        using (var jpeg = new MemoryStream())
        {
            using (var graphics = Graphics.FromImage(frame))
                DrawFitted(graphics, source, PortraitWidth, PortraitHeight, cropToFill);

            // The controller consumes a landscape raster for this portrait-mounted panel.
            frame.RotateFlip(RotateFlipType.Rotate90FlipNone);
            var codec = Array.Find(ImageCodecInfo.GetImageEncoders(), item => item.FormatID == ImageFormat.Jpeg.Guid);
            using (var parameters = new EncoderParameters(1))
            {
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);
                frame.Save(jpeg, codec, parameters);
            }
            return jpeg.ToArray();
        }
    }

    internal static void DrawImportPortrait(Bitmap target,Bitmap source,bool crop,double pixelAspect)
    {
        using(var graphics=Graphics.FromImage(target))
        {
            if(pixelAspect==1 && source.Width==PortraitWidth && source.Height==PortraitHeight)
            {
                if(Image.IsAlphaPixelFormat(source.PixelFormat))graphics.Clear(Color.Black);
                graphics.DrawImageUnscaled(source,0,0);
            }
            else DrawFitted(graphics,source,PortraitWidth,PortraitHeight,crop,pixelAspect);
        }
    }

    private static void DrawFitted(Graphics graphics, Image source, int width, int height, bool crop, double pixelAspect=1)
    {
        using(var attributes=new ImageAttributes())
        {
            graphics.Clear(Color.Black);
            graphics.InterpolationMode=InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode=PixelOffsetMode.HighQuality;
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            double horizontalScale=width/(source.Width*pixelAspect), verticalScale=(double)height/source.Height;
            if(crop)
            {
                double scale=Math.Max(horizontalScale,verticalScale);
                float w=(float)(width/(scale*pixelAspect)), h=(float)(height/scale);
                graphics.DrawImage(source,new Rectangle(0,0,width,height),(source.Width-w)/2,(source.Height-h)/2,
                    w,h,GraphicsUnit.Pixel,attributes);
            }
            else
            {
                double scale=Math.Min(horizontalScale,verticalScale);
                int w=Math.Max(1,(int)Math.Round(source.Width*pixelAspect*scale));
                int h=Math.Max(1,(int)Math.Round(source.Height*scale));
                var bounds=new Rectangle((width-w)/2,(height-h)/2,w,h);
                graphics.DrawImage(source,bounds,0,0,source.Width,source.Height,GraphicsUnit.Pixel,attributes);
            }
        }
    }

    private static void ApplyExifOrientation(Image source)
    {
        const int orientationId = 0x0112;
        if (Array.IndexOf(source.PropertyIdList, orientationId) < 0)
            return;
        byte[] value = source.GetPropertyItem(orientationId).Value;
        if (value.Length < 2)
            return;
        switch (BitConverter.ToUInt16(value, 0))
        {
            case 2: source.RotateFlip(RotateFlipType.RotateNoneFlipX); break;
            case 3: source.RotateFlip(RotateFlipType.Rotate180FlipNone); break;
            case 4: source.RotateFlip(RotateFlipType.Rotate180FlipX); break;
            case 5: source.RotateFlip(RotateFlipType.Rotate90FlipX); break;
            case 6: source.RotateFlip(RotateFlipType.Rotate90FlipNone); break;
            case 7: source.RotateFlip(RotateFlipType.Rotate270FlipX); break;
            case 8: source.RotateFlip(RotateFlipType.Rotate270FlipNone); break;
        }
    }

    internal static void Refresh(PreparedMedia media, int fps, CancellationToken stop, Action onFirstFrame,
        OverlayControl clock, Action<string> report, Action<OverlayRenderer.FrameLease> preview = null,
        Action<string> connection = null)
    {
        SessionGate.WithUsbLock(stop, () => Transfer(media, fps, stop, onFirstFrame, clock, report, preview, connection),
            connection == null ? (Action)null : () => connection("LCD-Zugriff belegt. Warte auf die Freigabe durch die andere Sitzung …"));
    }

    private static void Transfer(PreparedMedia media, int fps, CancellationToken stop, Action onFirstFrame,
        OverlayControl clock, Action<string> report, Action<OverlayRenderer.FrameLease> preview, Action<string> connection)
    {
        string path = FindDevice();
        SessionGate.RequireConsole(stop);
        using (SafeFileHandle device = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
        {
            if (device.IsInvalid)
            {
                int code = Marshal.GetLastWin32Error();
                if (code == 2 || code == 3 || code == 1167)
                    throw new Win32Exception(code, "Das eingerichtete Vision-MAX-Display wurde nicht gefunden.");
                if (code == 32 || code == 33 || code == 170)
                    throw new Win32Exception(code, "Der LCD-Zugriff ist durch eine andere Anwendung belegt.");
                throw new Win32Exception(code, "Kein Zugriff auf das LCD. Prüfe, ob TRCC beendet ist und Windows den Gerätezugriff erlaubt (Fehler " + code + ").");
            }
            IntPtr usb;
            Check(WinUsb_Initialize(device, out usb), "WinUSB öffnen");
            try
            {
                VerifyEndpoints(usb);
                const uint pipeTransferTimeout = 3;
                uint timeout = 1500;
                Check(WinUsb_SetPipePolicy(usb, BulkIn, pipeTransferTimeout, 4, ref timeout), "USB-Lesezeitlimit setzen");
                Check(WinUsb_SetPipePolicy(usb, BulkOut, pipeTransferTimeout, 4, ref timeout), "USB-Schreibzeitlimit setzen");
                SessionGate.RequireConsole(stop);
                try { Handshake(usb); }
                catch (Win32Exception error)
                {
                    if (error.NativeErrorCode != 121) // ERROR_SEM_TIMEOUT
                        throw;
                    SessionGate.RequireConsole(stop);
                    Check(WinUsb_ResetPipe(usb, BulkIn), "USB-Lesepipe zurücksetzen");
                    Check(WinUsb_ResetPipe(usb, BulkOut), "USB-Schreibpipe zurücksetzen");
                    SessionGate.RequireConsole(stop);
                    Handshake(usb);
                }
                if (connection != null) connection("LCD verbunden. Übertragung wird gestartet …");
                bool measure = TransferMetrics.Log.IsEnabled();
                var assembler = new BlockAssembler();
#if PHASE65_BENCHMARK
                byte[] packet = null;
                uint maximum = 0, policySize = 4;
                if (OverlayBenchmark.UsbRoute != "A")
                {
                    Check(WinUsb_GetPipePolicy(usb, BulkOut, 8, ref policySize, out maximum), "Maximale Transfergröße abfragen");
                    Console.WriteLine("WINUSB max_transfer={0}", maximum);
                }
#endif
                Playback.Run(media, fps, stop, (frame, skipped, changed) =>
                {
                    // Stop between frames. An interrupted multi-chunk frame
                    // can leave the controller waiting for its remaining bytes.
                    SessionGate.RequireConsole(stop);
                    long usbStart = measure ? Stopwatch.GetTimestamp() : 0;
                    long assemblyTicks = 0;
#if PHASE65_BENCHMARK
                    int calls = frame.DataBlocks;
                    if (OverlayBenchmark.UsbRoute != "A")
                    {
                        if (packet == null || packet.Length < frame.Bytes)
                            packet = new byte[(frame.Bytes + PreparedFrame.BlockSize - 1) / PreparedFrame.BlockSize * PreparedFrame.BlockSize];
                        assembler.CopyFrame(frame, packet);
                        assemblyTicks = Stopwatch.GetTimestamp() - usbStart;
                        int blockSize = OverlayBenchmark.UsbRoute == "C" ? checked((int)maximum) : PreparedFrame.BlockSize;
                        if (blockSize == 0 || (OverlayBenchmark.UsbRoute == "C" && frame.Bytes > maximum))
                            throw new InvalidDataException("Bild überschreitet das WinUSB-Limit für einen Einzelaufruf.");
                        calls = WriteContiguous(usb, packet, frame.Bytes, blockSize);
                    }
                    else
                    {
#endif
                        assemblyTicks = WriteBlocks(usb, frame, assembler, measure);
#if PHASE65_BENCHMARK
                    }
#endif
                    if (frame.NeedsDelimiter) Write(usb, EmptyPacket, 0, "Bild übertragen");
#if PHASE65_BENCHMARK
                    OverlayBenchmark.RecordUsb(calls + (frame.NeedsDelimiter ? 1 : 0), Stopwatch.GetTimestamp() - usbStart);
#endif
                    if (measure && frame.Virtual != null)
                        TransferMetrics.Log.SegmentAssembly(TransferMetrics.Micros(assemblyTicks));
                    if (measure) TransferMetrics.Log.UsbCost(TransferMetrics.Micros(Stopwatch.GetTimestamp() - usbStart));
                    TransferMetrics.Log.FrameWritten(frame.Bytes, skipped, changed);
                }, onFirstFrame, clock, report, preview);
            }
            finally
            {
                WinUsb_Free(usb);
            }
        }
    }

    private static string FindDevice()
    {
        Guid interfaceId = DisplayInterface;
        const int present = 0;
        const int bufferSmall = 0x1A;
        const string prefix = @"\\?\USB#VID_87AD&PID_70DB#";
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int size;
            int result = CM_Get_Device_Interface_List_Size(out size, ref interfaceId, null, present);
            if (result != 0)
                break;
            var buffer = new char[size];
            result = CM_Get_Device_Interface_List(ref interfaceId, null, buffer, size, present);
            if (result == bufferSmall)
                continue;
            if (result != 0)
                break;
            string match = null;
            foreach (string candidate in new string(buffer).Split('\0'))
            {
                if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (match != null)
                    throw new IOException("Mehrere passende USB-Displays gefunden. Die Übertragung wurde nicht gestartet.");
                match = candidate;
            }
            if (match == null)
                throw new Win32Exception(1167, "Kein Vision-MAX-Display mit passender WinUSB-Schnittstelle gefunden.");
            return match;
        }
        throw new IOException("Die Windows-Gerätesuche für das LCD ist fehlgeschlagen.");
    }

    private static void VerifyEndpoints(IntPtr usb)
    {
        byte[] descriptor = new byte[18];
        uint length;
        Check(WinUsb_GetDescriptor(usb, 1, 0, 0, descriptor, (uint)descriptor.Length, out length), "USB-Gerätekennung lesen");
        if (length != 18 || BitConverter.ToUInt16(descriptor, 8) != 0x87AD ||
            BitConverter.ToUInt16(descriptor, 10) != 0x70DB || BitConverter.ToUInt16(descriptor, 12) != 0x0407)
            throw new InvalidDataException("USB-Kennung oder Revision stimmt nicht mit dem Zielgerät überein.");

        byte[] settings = new byte[9];
        Check(WinUsb_QueryInterfaceSettings(usb, 0, settings), "USB-Schnittstelle abfragen");
        bool foundIn = false;
        bool foundOut = false;
        for (byte index = 0; index < settings[4]; index++)
        {
            PipeInfo pipe;
            Check(WinUsb_QueryPipe(usb, 0, index, out pipe), "USB-Endpunkt abfragen");
            if (pipe.Type == 2)
            {
                foundIn |= pipe.Id == BulkIn;
                foundOut |= pipe.Id == BulkOut;
            }
        }
        if (settings[5] != 0xFF || !foundIn || !foundOut)
            throw new InvalidDataException("Unerwartete USB-Schnittstelle am Zielgerät.");
    }

    private static void Handshake(IntPtr usb)
    {
        byte[] query = new byte[HeaderSize];
        Put(query, 0, Magic);
        Put(query, 56, 1);
        Write(usb, query, "Display abfragen");
        byte[] reply = new byte[1024];
        uint count;
        Check(WinUsb_ReadPipe(usb, BulkIn, reply, (uint)reply.Length, out count, IntPtr.Zero), "LCD-Antwort lesen");
        if (count < 41 || BitConverter.ToInt32(reply, 0) != Magic ||
            Encoding.ASCII.GetString(reply, 4, 8) != "SSCRM-V1" || reply[24] != 11 || reply[36] != 5)
            throw new InvalidDataException("Unerwartete LCD-Antwort (PM " + reply[24] + ", SUB " + reply[36] + ").");
    }

    internal static byte[][] BuildFrame(byte[] jpeg)
    {
        return BuildFrame(jpeg, jpeg.Length);
    }

    // One buffer belongs to the synchronous USB writer and can be reused as
    // soon as WinUsb_WritePipe returns. The reader only visits compressed data.
    private static long WriteBlocks(IntPtr usb, PreparedFrame frame, BlockAssembler assembler, bool measure)
    {
        long ticks = 0;
        var reader = assembler.Begin(frame);
        int blocks = frame.DataBlocks;
        for (int i = 0; i < blocks; i++)
        {
            long copying = measure && frame.Virtual != null ? Stopwatch.GetTimestamp() : 0;
            byte[] block = assembler.Block(frame, i, ref reader);
            if (copying != 0) ticks += Stopwatch.GetTimestamp() - copying;
            Write(usb, block, frame.BlockLength(i), "Bild übertragen");
        }
        return ticks;
    }

    internal sealed class BlockAssembler
    {
        private byte[] scratch;

        internal SegmentedJpeg.Reader Begin(PreparedFrame frame)
        {
            if (frame.Virtual == null) return default(SegmentedJpeg.Reader);
            if (scratch == null) scratch = new byte[PreparedFrame.BlockSize];
            return new SegmentedJpeg.Reader(frame.Virtual);
        }

        internal byte[] Block(PreparedFrame frame, int index, ref SegmentedJpeg.Reader reader)
        {
            if (frame.Virtual == null) return frame.Chunks[index];
            int offset = index == 0 ? HeaderSize : 0;
            if (offset != 0)
            {
                Array.Clear(scratch, 0, HeaderSize);
                WriteFrameHeader(scratch, frame.Bytes - HeaderSize);
            }
            reader.CopyTo(scratch, offset, frame.BlockLength(index) - offset);
            return scratch;
        }

#if PHASE65_BENCHMARK
        internal void CopyFrame(PreparedFrame frame, byte[] target)
        {
            if (frame.Virtual != null)
            {
                Array.Clear(target, 0, HeaderSize);
                WriteFrameHeader(target, frame.Bytes - HeaderSize);
                var reader = new SegmentedJpeg.Reader(frame.Virtual);
                reader.CopyTo(target, HeaderSize, frame.Bytes - HeaderSize);
                return;
            }
            int position = 0;
            for (int i = 0; i < frame.DataBlocks; i++)
            {
                byte[] block = frame.Chunks[i];
                Buffer.BlockCopy(block, 0, target, position, block.Length);
                position += block.Length;
            }
        }
#endif
    }

#if PHASE65_BENCHMARK
    private static unsafe int WriteContiguous(IntPtr usb, byte[] bytes, int length, int blockSize)
    {
        int calls = 0;
        fixed (byte* pointer = bytes)
            for (int offset = 0; offset < length; offset += blockSize)
            {
                int chunk = Math.Min(blockSize, length - offset);
                uint written;
                Check(WritePointer(usb, BulkOut, (IntPtr)(pointer + offset), (uint)chunk, out written, IntPtr.Zero), "Bild übertragen");
                if (written != chunk) throw new IOException("Unvollständiger USB-Schreibvorgang.");
                calls++;
            }
        return calls;
    }

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_GetPipePolicy(IntPtr usb, byte pipe, uint policy, ref uint size, out uint value);

    [DllImport("winusb.dll", EntryPoint = "WinUsb_WritePipe", SetLastError = true)]
    private static extern bool WritePointer(IntPtr usb, byte pipe, IntPtr buffer, uint size, out uint count, IntPtr overlapped);
#endif

    internal static byte[][] BuildFrame(byte[] jpeg, int length)
    {
        var frame = new FrameWriter(length);
        frame.Append(jpeg, 0, length);
        return frame.Chunks;
    }

    internal struct FrameWriter
    {
        const int chunkSize = PreparedFrame.BlockSize;
        internal readonly byte[][] Chunks;
        private int position;

        internal FrameWriter(int length)
        {
            int frameLength = HeaderSize + length;
            int dataChunks = (frameLength + chunkSize - 1) / chunkSize;
            bool needsDelimiter = frameLength % 512 == 0;
            Chunks = new byte[dataChunks + (needsDelimiter ? 1 : 0)][];
            for (int index = 0; index < dataChunks; index++)
                Chunks[index] = new byte[Math.Min(chunkSize, frameLength - index * chunkSize)];
            if (needsDelimiter) Chunks[dataChunks] = EmptyPacket;
            position = HeaderSize;
            WriteFrameHeader(Chunks[0], length);
        }

        internal FrameWriter(PreparedFrame frame)
        {
            Chunks = frame.Chunks;
            position = HeaderSize;
            WriteFrameHeader(Chunks[0], frame.Bytes - HeaderSize);
        }

        internal void Append(byte[] data, int start, int length)
        {
            while (length > 0)
            {
                byte[] chunk = Chunks[position / chunkSize];
                int offset = position % chunkSize;
                int count = Math.Min(length, chunk.Length - offset);
                Buffer.BlockCopy(data, start, chunk, offset, count);
                position += count;
                start += count;
                length -= count;
            }
        }

        internal void Marker(byte marker)
        {
            Chunks[position / chunkSize][position % chunkSize] = 0xff;
            position++;
            Chunks[position / chunkSize][position % chunkSize] = marker;
            position++;
        }
    }

    private static void WriteFrameHeader(byte[] header, int length)
    {
        Put(header, 0, Magic);
        Put(header, 4, 2);
        Put(header, 8, PortraitHeight);
        Put(header, 12, PortraitWidth);
        Put(header, 56, 2);
        Put(header, 60, length);
    }

    private static void Put(byte[] packet, int offset, int value)
    {
        for (int i = 0; i < 4; i++) packet[offset + i] = (byte)(value >> (i * 8));
    }

    private static void Write(IntPtr usb, byte[] bytes, string action)
    {
        Write(usb, bytes, bytes.Length, action);
    }

    private static void Write(IntPtr usb, byte[] bytes, int length, string action)
    {
        uint written;
        Check(WinUsb_WritePipe(usb, BulkOut, bytes, (uint)length, out written, IntPtr.Zero), action);
        if (written != length)
            throw new IOException(action + " fehlgeschlagen: unvollständiger USB-Transfer.");
    }

    private static void Check(bool success, string action)
    {
        if (success)
            return;
        int code = Marshal.GetLastWin32Error();
        throw new Win32Exception(code, action + " fehlgeschlagen (Windows-Fehler " + code + ").");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PipeInfo
    {
        public int Type;
        public byte Id;
        public ushort PacketSize;
        public byte Interval;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_Interface_List_SizeW")]
    private static extern int CM_Get_Device_Interface_List_Size(out int length, ref Guid category, string instance, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_Interface_ListW")]
    private static extern int CM_Get_Device_Interface_List(ref Guid category, string instance, [Out] char[] buffer, int length, int flags);
    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Initialize(SafeFileHandle device, out IntPtr usb);
    [DllImport("winusb.dll")]
    private static extern bool WinUsb_Free(IntPtr usb);
    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_GetDescriptor(IntPtr usb, byte type, byte index, ushort language, [Out] byte[] buffer, uint size, out uint count);
    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryInterfaceSettings(IntPtr usb, byte alternate, [Out] byte[] settings);
    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryPipe(IntPtr usb, byte alternate, byte index, out PipeInfo pipe);
    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_SetPipePolicy(IntPtr usb, byte pipe, uint policy, uint size, ref uint value);
    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_ResetPipe(IntPtr usb, byte pipe);
    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_WritePipe(IntPtr usb, byte pipe, byte[] buffer, uint size, out uint count, IntPtr overlapped);
    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_ReadPipe(IntPtr usb, byte pipe, [Out] byte[] buffer, uint size, out uint count, IntPtr overlapped);
}
