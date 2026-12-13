using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

internal struct HardwareReading : IEquatable<HardwareReading>
{
    internal readonly int CpuLoad, CpuTemperature, GpuLoad, GpuTemperature, PackagePower;
    private readonly ulong boardTemperatures;
    internal readonly NvidiaReading Nvidia;
    internal readonly WindowsReading Windows;
    internal readonly GpuPerformanceReading GpuPerformance;
    internal static readonly HardwareReading Unavailable = new HardwareReading(-1, -1, -1);

    internal HardwareReading(int cpu, int gpu, int temperature, int cpuTemperature = -1,ulong boardTemperatures=0,
        NvidiaReading nvidia=default(NvidiaReading), WindowsReading windows=null,int packagePower=-1,
        GpuPerformanceReading gpuPerformance=default(GpuPerformanceReading))
    {
        CpuLoad = cpu;
        CpuTemperature = cpuTemperature;
        GpuLoad = gpu;
        GpuTemperature = temperature;
        this.boardTemperatures=boardTemperatures;
        Nvidia=nvidia;
        Windows=windows;
        PackagePower=packagePower;
        GpuPerformance=gpuPerformance;
    }

    internal int BoardTemperature(int index)
    { return ((boardTemperatures>>(48+index))&1)!=0?(int)((boardTemperatures>>(index*8))&255):-1; }

    public bool Equals(HardwareReading other)
    {
        return CpuLoad == other.CpuLoad && CpuTemperature == other.CpuTemperature &&
            GpuLoad == other.GpuLoad && GpuTemperature == other.GpuTemperature && boardTemperatures==other.boardTemperatures &&
            Nvidia.Equals(other.Nvidia) && ReferenceEquals(Windows,other.Windows) && PackagePower==other.PackagePower &&
            GpuPerformance.Equals(other.GpuPerformance);
    }
}

internal sealed partial class HardwareSampler : IDisposable
{
    private CpuUsage cpu;
    private GpuUsage gpu;
    private WindowsSampler windows;
    private ThemeDesign windowsDesign;
    internal bool UnsupportedGpuTemperature { get; private set; }

    internal void Configure(int options)
    {
        if ((options & OverlayControl.CpuLoad) == 0 && cpu != null)
        {
            cpu.Dispose();
            cpu = null;
        }
        if ((options & (OverlayControl.Gpu | NvidiaReading.Flags | GpuPerformanceReading.SchedulerFlag)) == 0 && gpu != null)
        {
            gpu.Dispose();
            gpu = null;
        }
        if ((options & OverlayControl.GpuTemperature) == 0)
            UnsupportedGpuTemperature = false;
        if((options&WindowsReading.Flag)==0 && windows!=null)
        {
            windows.Dispose();
            windows=null;
            windowsDesign=null;
        }
    }

    internal HardwareReading Sample(int options,ThemeDesign design=null)
    {
        int cpuLoad = -1, gpuLoad = -1, gpuTemperature = -1;
        NvidiaReading nvidia=default(NvidiaReading);
        GpuPerformanceReading gpuPerformance=default(GpuPerformanceReading);
        Configure(options);
        if ((options & OverlayControl.CpuLoad) != 0)
        {
            if (cpu == null) cpu = new CpuUsage();
            cpuLoad = cpu.Read();
        }
        if ((options & (OverlayControl.Gpu | NvidiaReading.Flags | GpuPerformanceReading.SchedulerFlag)) != 0)
        {
            if (gpu == null) gpu = new GpuUsage();
            gpu.Read(options,design==null?0:design.GpuPerformanceOptions,out gpuLoad,out gpuTemperature,out nvidia,out gpuPerformance);
            UnsupportedGpuTemperature = (options & OverlayControl.GpuTemperature) != 0 && gpu.UnsupportedTemperature;
        }
        WindowsReading windowsReading=null;
        if((options&WindowsReading.Flag)!=0 && design!=null)
        {
            if(!ReferenceEquals(windowsDesign,design))
            {
                if(windows!=null)windows.Dispose();
                windows=new WindowsSampler(design);
                windowsDesign=design;
            }
            windowsReading=windows.Sample();
        }
        int packagePower;
        ulong boardTemperatures=GigabyteSensors.Sample(options,out packagePower);
        return new HardwareReading(cpuLoad,gpuLoad,gpuTemperature,boardTemperatures:boardTemperatures,nvidia:nvidia,
            windows:windowsReading,packagePower:packagePower,gpuPerformance:gpuPerformance);
    }

    public void Dispose()
    {
        if (cpu != null) cpu.Dispose();
        if (gpu != null) gpu.Dispose();
        if (windows != null) windows.Dispose();
    }

    private sealed class CpuUsage : IDisposable
    {
        private readonly PdhQuery allGroups;
        private bool primed;
        private ulong idle, kernel, user;
        internal CpuUsage()
        {
            // GetSystemTimes only covers the calling thread's primary group on
            // systems with more than one processor group.
            if (GetActiveProcessorGroupCount() > 1)
                allGroups = new PdhQuery(@"\Processor Information(_Total)\% Processor Time");
        }
        internal int Read()
        {
            if (allGroups != null) return allGroups.ReadSingle();
            ulong nextIdle, nextKernel, nextUser;
            if (!GetSystemTimes(out nextIdle, out nextKernel, out nextUser))
            {
                primed = false;
                return -1;
            }
            int value = -1;
            if (primed && nextIdle >= idle && nextKernel >= kernel && nextUser >= user)
            {
                ulong total = (nextKernel - kernel) + (nextUser - user);
                ulong inactive = nextIdle - idle;
                if (total > 0 && inactive <= total)
                    value = Percent((total - inactive) * 100.0 / total);
            }
            idle = nextIdle;
            kernel = nextKernel;
            user = nextUser;
            primed = true;
            return value;
        }
        public void Dispose() { if (allGroups != null) allGroups.Dispose(); }
    }

    private sealed class GpuUsage : IDisposable
    {
        private readonly bool selected;
        private readonly NvidiaSensors nvidia;
        private readonly string enginePrefix;
        private Dictionary<string, double> engines;
        private PdhQuery counters;
        private RecentReading lastLoad, lastTemperature;
        internal bool UnsupportedTemperature { get; private set; }

        internal GpuUsage()
        {
            AdapterDescription adapter;
            bool displayAttached;
            selected = FindGpu(out adapter, out displayAttached);
            if (!selected) return;
            ulong luid = (ulong)adapter.Luid;
            enginePrefix = String.Format(CultureInfo.InvariantCulture, "luid_0x{0:x8}_0x{1:x8}_phys_0_eng_",
                (uint)(luid >> 32), (uint)luid);
            // On a hybrid system a render-only GPU may be in D3cold.
            // Do not use a driver-side handle lookup to probe its power state.
            if (displayAttached && adapter.VendorId == 0x10DE)
                nvidia = SharedNvidia(adapter.Luid);
        }

        internal void Read(int options,int performanceOptions,out int load,out int temperature,
            out NvidiaReading telemetry,out GpuPerformanceReading performance)
        {
            telemetry=default(NvidiaReading);
            performance=default(GpuPerformanceReading);
            load = temperature = -1;
            UnsupportedTemperature = nvidia == null;
            if (!selected) return;
            bool needLoad = (options & OverlayControl.GpuLoad) != 0;
            bool needTemperature = (options & OverlayControl.GpuTemperature) != 0;
            int loadResult = Unsupported, temperatureResult = Unsupported;
            if (nvidia != null)
                lock(NvidiaGate)
                    if(nvidia==sharedNvidia)nvidia.Read(needLoad,needTemperature,options,performanceOptions,
                        out loadResult,out temperatureResult,out telemetry,out performance);
            if (needLoad && loadResult == Unsupported)
            {
                if (counters == null)
                {
                    counters = new PdhQuery(@"\GPU Engine(*)\Utilization Percentage");
                    engines = new Dictionary<string, double>(StringComparer.Ordinal);
                }
                loadResult = counters.ReadAdapter(engines, enginePrefix);
            }
            else if (!needLoad && counters != null)
            {
                counters.Dispose();
                counters = null;
                engines = null;
            }
            long now = Stopwatch.GetTimestamp();
            int interval = OverlayControl.IntervalSeconds(options);
            if (needLoad) load = lastLoad.Update(loadResult, now, interval);
            else lastLoad = default(RecentReading);
            if (needTemperature) temperature = lastTemperature.Update(temperatureResult, now, interval);
            else lastTemperature = default(RecentReading);
            UnsupportedTemperature = needTemperature && temperatureResult == Unsupported;
        }

        public void Dispose()
        {
            if (counters != null) counters.Dispose();
        }
    }

    private const int NoSample = -1, Unsupported = -2;

    private struct RecentReading
    {
        private int value, misses;
        private long validAt;
        private bool hasValue;

        internal int Update(int sample, long now, int intervalSeconds)
        {
            if (sample >= 0)
            {
                value = sample;
                validAt = now;
                misses = 0;
                hasValue = true;
                return sample;
            }
            if (sample == Unsupported || !hasValue || ++misses > 2 ||
                now - validAt > 2 * intervalSeconds * Stopwatch.Frequency)
            {
                hasValue = false;
                return NoSample;
            }
            return value;
        }
    }

    private static int Percent(double value)
    {
        if (Double.IsNaN(value) || Double.IsInfinity(value)) return -1;
        return (int)Math.Round(Math.Max(0, Math.Min(100, value)), MidpointRounding.AwayFromZero);
    }

    private sealed class PdhQuery : IDisposable
    {
        private const uint DoubleFormat = 0x200;
        private const uint MoreData = 0x800007D2;
        private readonly IntPtr query, counter;
        private IntPtr buffer;
        private uint size;
        private bool primed;

        internal PdhQuery(string path)
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out query) != 0) return;
            if (PdhAddEnglishCounter(query, path, IntPtr.Zero, out counter) != 0)
                counter = IntPtr.Zero;
        }

        private bool Collect()
        {
            if (counter == IntPtr.Zero || PdhCollectQueryData(query) != 0)
            {
                primed = false;
                return false;
            }
            bool ready = primed;
            primed = true;
            return ready;
        }

        internal int ReadSingle()
        {
            Value result;
            return Collect() && PdhGetFormattedCounterValue(counter, DoubleFormat, IntPtr.Zero, out result) == 0 &&
                result.Status <= 1 ? Percent(result.Number) : -1;
        }

        internal int ReadAdapter(Dictionary<string, double> engines, string prefix)
        {
            if (counter == IntPtr.Zero) return Unsupported;
            if (!Collect()) return NoSample;
            uint needed = size, count;
            uint status = PdhGetFormattedCounterArray(counter, DoubleFormat, ref needed, out count, buffer);
            if (status == MoreData && needed > size && needed <= 2 * 1024 * 1024)
            {
                IntPtr grown = Marshal.AllocHGlobal((int)needed);
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                buffer = grown;
                size = needed;
                status = PdhGetFormattedCounterArray(counter, DoubleFormat, ref needed, out count, buffer);
            }
            int stride = Marshal.SizeOf(typeof(Item));
            if (status != 0 || count > size / (uint)stride) return -1;
            engines.Clear();
            for (int i = 0; i < count; i++)
            {
                var item = (Item)Marshal.PtrToStructure(IntPtr.Add(buffer, i * stride), typeof(Item));
                if (item.Value.Status > 1 || Double.IsNaN(item.Value.Number) || Double.IsInfinity(item.Value.Number)) continue;
                string name = Marshal.PtrToStringUni(item.Name);
                if (name == null) continue;
                int from = name.IndexOf("luid_", StringComparison.Ordinal);
                int to = name.IndexOf("_engtype_", StringComparison.Ordinal);
                if (from < 0 || to <= from + prefix.Length ||
                    String.Compare(name, from, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) != 0)
                    continue;
                string key = name.Substring(from + prefix.Length, to - from - prefix.Length);
                double total;
                engines.TryGetValue(key, out total);
                engines[key] = total + Math.Max(0, item.Value.Number);
            }
            double best = -1;
            foreach (double value in engines.Values) best = Math.Max(best, value);
            return best < 0 ? -1 : Percent(best);
        }

        public void Dispose()
        {
            if (query != IntPtr.Zero) PdhCloseQuery(query);
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    private sealed partial class NvidiaSensors : IDisposable
    {
        private const int NvmlNotSupported = 3, NvmlNoPermission = 4, NvmlNotFound = 6,
            NvmlFunctionNotFound = 13, NvmlGpuLost = 15;
        private readonly string address;
        private readonly uint devNode;
        private IntPtr device;
        private bool initialized, unavailable, lost, loadUnsupported, temperatureUnsupported;

        internal NvidiaSensors(long luid)
        {
            this.luid=luid;
            address = PciAddress(luid,out devNode);
            unavailable = address == null || devNode == 0;
        }

        internal void Read(bool needLoad,bool needTemperature,int options,int performanceOptions,
            out int load,out int temperature,out NvidiaReading telemetry,out GpuPerformanceReading performance)
        {
            telemetry=default(NvidiaReading);
            performance=default(GpuPerformanceReading);
            load = loadUnsupported || unavailable ? Unsupported : NoSample;
            temperature = temperatureUnsupported || unavailable ? Unsupported : NoSample;
            int wanted=options&NvidiaReading.Flags&~unsupported;
            int extra=performanceOptions&~performanceUnsupported;
            int targets=extra&GpuPerformanceReading.NvmlOptions;
            bool useNvml=!unavailable && (wanted!=0 || targets!=0 || needLoad && !loadUnsupported || needTemperature && !temperatureUnsupported);
            if(lost || devNode==0 || (!useNvml && (extra&GpuPerformanceReading.WindowsOptions)==0) || !DeviceAwake(devNode))return;
            if((extra&GpuPerformanceReading.WindowsOptions)!=0)ReadWindowsGpu(extra,ref performance);
            if(useNvml)ReadNvml(needLoad,needTemperature,wanted,targets,ref load,ref temperature,ref telemetry,ref performance);
            if(telemetry.Valid!=0)System.Threading.Volatile.Write(ref nvidiaAvailable,NvidiaAvailable|telemetry.Valid);
            if(performance.Valid!=0)System.Threading.Volatile.Write(ref performanceAvailable,PerformanceAvailable|performance.Valid);
        }

        private void ReadNvml(bool needLoad,bool needTemperature,int wanted,int targets,ref int load,ref int temperature,
            ref NvidiaReading telemetry,ref GpuPerformanceReading performance)
        {
            try
            {
                if (!initialized)
                {
                    int status = NvmlInit();
                    if (status != 0) { ConnectionFailure(status, out load, out temperature); return; }
                    initialized = true;
                }
                if (device == IntPtr.Zero)
                {
                    IntPtr found;
                    int status = NvmlHandle(address, out found);
                    if (status != 0) { ConnectionFailure(status, out load, out temperature); return; }
                    device = found;
                }
            }
            catch (Exception error)
            {
                if (!MissingNativeCode(error)) throw;
                unavailable = true;
                load = temperature = Unsupported;
                return;
            }
            if ((needLoad && !loadUnsupported) || (wanted&NvidiaReading.MemoryBusy)!=0)
                load = ReadLoad(wanted,ref telemetry);
            if (needTemperature && !lost && !temperatureUnsupported) temperature = ReadTemperature();
            if(wanted!=0 && !lost)ReadExtra(wanted,ref telemetry);
            if(targets!=0 && !lost)ReadNvmlFans(targets,ref performance);
        }

        private void ConnectionFailure(int status, out int load, out int temperature)
        {
            unavailable = IsUnavailable(status);
            lost = status == NvmlGpuLost || status == NvmlNotFound;
            load = unavailable || loadUnsupported ? Unsupported : NoSample;
            temperature = unavailable || temperatureUnsupported ? Unsupported : NoSample;
        }

        private int ReadLoad(int wanted,ref NvidiaReading telemetry)
        {
            try
            {
                Utilization value;
                int status = NvmlUtilization(device, out value);
                Save(wanted & NvidiaReading.MemoryBusy,status,value.Memory,100,ref telemetry);
                return ReadResult(status, value.Gpu, 100, ref loadUnsupported);
            }
            catch (Exception error)
            {
                if (!MissingNativeCode(error)) throw;
                loadUnsupported = true;
                unsupported |= NvidiaReading.MemoryBusy;
                return Unsupported;
            }
        }

        private int ReadTemperature()
        {
            try
            {
                uint value;
                int status = NvmlTemperature(device, 0, out value);
                return ReadResult(status, value, 150, ref temperatureUnsupported);
            }
            catch (Exception error)
            {
                if (!MissingNativeCode(error)) throw;
                temperatureUnsupported = true;
                return Unsupported;
            }
        }

        private int ReadResult(int status, uint value, uint maximum, ref bool unsupported)
        {
            if (status == 0 && value <= maximum) return (int)value;
            if (IsUnavailable(status)) { unsupported = true; return Unsupported; }
            // Do not repeatedly reinitialize a device reported lost or inaccessible.
            if (status == NvmlGpuLost) lost = true;
            return NoSample;
        }

        private static bool IsUnavailable(int status)
        { return status == NvmlNotSupported || status == NvmlNoPermission || status == NvmlFunctionNotFound; }

        public void Dispose()
        {
            if(kmtAdapter!=0)D3DKMTCloseAdapter(ref kmtAdapter);
            if(initialized)NvmlShutdown();
        }
    }

    private static bool MissingNativeCode(Exception error)
    {
        return error is DllNotFoundException || error is EntryPointNotFoundException || error is BadImageFormatException;
    }

    private static string PciAddress(long luid,out uint devNode)
    {
        devNode=0;
        var adapter = new OpenAdapter { Luid = luid };
        if (D3DKMTOpenAdapterFromLuid(ref adapter) != 0) return null;
        try
        {
            var address = new AdapterAddress { Bus = UInt32.MaxValue };
            if(!D3DKMTQueryAdapterInfo(new AdapterQuery
            {
                Handle = adapter.Handle, Kind = 6, Size = (uint)Marshal.SizeOf(typeof(AdapterAddress))
            }, ref address) || address.Bus>255 || address.Device>=32 || address.Function>=8)return null;
            devNode=FindPciNode(address);
            return String.Format(CultureInfo.InvariantCulture, "00000000:{0:X2}:{1:X2}.{2}", address.Bus, address.Device, address.Function);
        }
        finally { D3DKMTCloseAdapter(ref adapter.Handle); }
    }

    private static bool FindGpu(out AdapterDescription selected, out bool displayAttached)
    {
        selected = default(AdapterDescription);
        displayAttached = false;
        bool found = false;
        Guid factoryId = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        IntPtr factory;
        if (CreateDXGIFactory1(ref factoryId, out factory) < 0) return false;
        try
        {
            var enumerate = (DxgiEnumerate)DxgiMethod(factory, 12, typeof(DxgiEnumerate)); // EnumAdapters1
            IntPtr adapter;
            for (uint index = 0; enumerate(factory, index, out adapter) == 0; index++)
            {
                try
                {
                    var describe = (DxgiDescribeAdapter)DxgiMethod(adapter, 10, typeof(DxgiDescribeAdapter)); // GetDesc1
                    AdapterDescription current;
                    if (describe(adapter, out current) < 0 || (current.Flags & 3) != 0) continue;
                    if (HasDesktopOutput(adapter))
                    {
                        selected = current;
                        displayAttached = true;
                        return true;
                    }
                    if (!found) { selected = current; found = true; }
                }
                finally { Marshal.Release(adapter); }
            }
            return found;
        }
        finally { Marshal.Release(factory); }
    }

    private static bool HasDesktopOutput(IntPtr adapter)
    {
        var enumerate = (DxgiEnumerate)DxgiMethod(adapter, 7, typeof(DxgiEnumerate)); // EnumOutputs
        IntPtr output;
        for (uint index = 0; enumerate(adapter, index, out output) == 0; index++)
        {
            try
            {
                var describe = (DxgiDescribeOutput)DxgiMethod(output, 7, typeof(DxgiDescribeOutput)); // GetDesc
                OutputDescription description;
                if (describe(output, out description) == 0 && description.AttachedToDesktop != 0) return true;
            }
            finally { Marshal.Release(output); }
        }
        return false;
    }

    private static Delegate DxgiMethod(IntPtr instance, int slot, Type signature)
    {
        return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size),
            signature);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiEnumerate(IntPtr instance, uint index, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiDescribeAdapter(IntPtr instance, out AdapterDescription result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiDescribeOutput(IntPtr instance, out OutputDescription result);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Description;
        internal uint VendorId, DeviceId, SubsystemId, Revision;
        internal UIntPtr VideoMemory, SystemMemory, SharedMemory;
        internal long Luid;
        internal uint Flags;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OutputDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
        internal int Left, Top, Right, Bottom, AttachedToDesktop;
        internal uint Rotation;
        internal IntPtr Monitor;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization { internal uint Gpu, Memory; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Value { internal uint Status; internal double Number; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Item { internal IntPtr Name; internal Value Value; }
    [StructLayout(LayoutKind.Sequential)]
    private struct OpenAdapter { internal long Luid; internal uint Handle; }
    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterAddress { internal uint Bus, Device, Function; }
    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterQuery { internal uint Handle, Kind; internal IntPtr Data; internal uint Size; }

    private static unsafe bool D3DKMTQueryAdapterInfo(AdapterQuery query, ref AdapterAddress address)
    {
        fixed (AdapterAddress* data = &address)
        {
            query.Data = (IntPtr)data;
            return QueryAdapter(ref query) == 0;
        }
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll")] private static extern ushort GetActiveProcessorGroupCount();
    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string source, IntPtr data, out IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr data, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out Value value);
    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bytes, out uint count, IntPtr buffer);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid factoryId, out IntPtr factory);
    [DllImport("gdi32.dll")] private static extern int D3DKMTOpenAdapterFromLuid(ref OpenAdapter adapter);
    [DllImport("gdi32.dll", EntryPoint = "D3DKMTQueryAdapterInfo")] private static extern int QueryAdapter(ref AdapterQuery query);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref uint adapter);
    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int NvmlInit();
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByPciBusId_v2", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int NvmlHandle(string address, out IntPtr device);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int NvmlTemperature(IntPtr device, uint sensor, out uint temperature);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetUtilizationRates", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int NvmlUtilization(IntPtr device, out Utilization utilization);
    [DllImport("nvml.dll", EntryPoint = "nvmlShutdown", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int NvmlShutdown();
}
