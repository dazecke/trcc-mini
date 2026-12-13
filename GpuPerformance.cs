using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

internal unsafe struct GpuPerformanceReading : IEquatable<GpuPerformanceReading>
{
    internal const int FirstSource=WindowsReading.CpuFrequency+1;
    internal const int SchedulerFlag=1<<27, Count=5;
    internal const int Fan=1, Power=2, Frequency=4, TargetRpm=8, TargetPercent=16;
    internal const int WindowsOptions=Fan|Power|Frequency, NvmlOptions=TargetRpm|TargetPercent, Options=WindowsOptions|NvmlOptions;
    private static readonly string[] Units={" RPM"," %"," MHz"," RPM"," %"};
    private fixed int values[Count];
    internal int Valid;

    internal void Set(int index,uint value)
    {
        if(value>Int32.MaxValue)return;
        fixed(int* data=values)data[index]=(int)value;
        Valid|=1<<index;
    }

    internal int Value(int index)
    {
        if((Valid&(1<<index))==0)return -1;
        fixed(int* data=values)return data[index];
    }

    internal static string Format(int index,int value,bool unit)
    {
        string number=index==1?(value/10m).ToString("0.0",CultureInfo.CurrentCulture):value.ToString(CultureInfo.CurrentCulture);
        return unit?number+Units[index]:number;
    }

    public bool Equals(GpuPerformanceReading other)
    {
        if(Valid!=other.Valid)return false;
        if(Valid==0)return true;
        for(int i=0;i<Count;i++)if(Value(i)!=other.Value(i))return false;
        return true;
    }
}

internal sealed partial class HardwareSampler
{
    private static int performanceAvailable;
    internal static int PerformanceAvailable { get { return Volatile.Read(ref performanceAvailable); } }

    private sealed partial class NvidiaSensors
    {
        private readonly long luid;
        private uint kmtAdapter;
        private int performanceUnsupported;
        private bool fanCapsChecked, fanSupported, powerSupported;

        private unsafe void ReadWindowsGpu(int options,ref GpuPerformanceReading reading)
        {
            const int adapterOptions=GpuPerformanceReading.Fan|GpuPerformanceReading.Power;
            if(kmtAdapter==0)
            {
                var adapter=new OpenAdapter {Luid=luid};
                if(D3DKMTOpenAdapterFromLuid(ref adapter)!=0)return;
                uint physicalCount=0;
                if(KmtRead(adapter.Handle,30,&physicalCount,sizeof(uint))!=0 || physicalCount!=1)
                {
                    D3DKMTCloseAdapter(ref adapter.Handle);
                    DisablePerformance(GpuPerformanceReading.WindowsOptions);
                    return;
                }
                kmtAdapter=adapter.Handle;
            }
            if((options&adapterOptions)!=0)
            {
                var data=default(AdapterPerformance);
                int status=KmtRead(kmtAdapter,62,&data,sizeof(AdapterPerformance));
                if(status==0)
                {
                    if((options&GpuPerformanceReading.Fan)!=0)
                    {
                        if(!fanCapsChecked)
                        {
                            var caps=default(AdapterPerformanceCaps);
                            fanCapsChecked=true;
                            fanSupported=KmtRead(kmtAdapter,63,&caps,sizeof(AdapterPerformanceCaps))==0 && caps.MaxFan!=0;
                        }
                        if(data.Fan!=0)fanSupported=true;
                        if(fanSupported)reading.Set(0,data.Fan);
                    }
                    if((options&GpuPerformanceReading.Power)!=0)
                    {
                        if(data.Power!=0)powerSupported=true;
                        if(powerSupported)reading.Set(1,data.Power);
                    }
                }
                else if(KmtUnsupported(status))DisablePerformance(adapterOptions);
            }
            if((options&GpuPerformanceReading.Frequency)!=0)
            {
                // The first Windows engine is the 3D engine on the tested RTX 5070.
                // The source is labelled with the node ordinal, which need not mean 3D on every GPU.
                var data=default(NodePerformance);
                int status=KmtRead(kmtAdapter,61,&data,sizeof(NodePerformance));
                if(status==0 && data.Frequency>=1000000 && data.Frequency/1000000<=Int32.MaxValue)
                    reading.Set(2,(uint)(data.Frequency/1000000));
                else if(KmtUnsupported(status))DisablePerformance(GpuPerformanceReading.Frequency);
            }
        }

        private void ReadNvmlFans(int options,ref GpuPerformanceReading reading)
        {
            if((options&GpuPerformanceReading.TargetRpm)!=0)
            {
                try
                {
                    var fan=new NvmlFanSpeedInfo { Version=0x0100000c };
                    SaveFan(GpuPerformanceReading.TargetRpm,3,NvmlFanSpeedRpm(device,ref fan),fan.Rpm,ref reading);
                }
                catch(Exception error)
                {
                    if(!MissingNativeCode(error))throw;
                    DisablePerformance(GpuPerformanceReading.TargetRpm);
                }
            }
            if(!lost && (options&GpuPerformanceReading.TargetPercent)!=0)
            {
                try
                {
                    uint percent;
                    int status=NvmlFanSpeedPercent(device,0,out percent);
                    SaveFan(GpuPerformanceReading.TargetPercent,4,status,percent,ref reading);
                }
                catch(Exception error)
                {
                    if(!MissingNativeCode(error))throw;
                    DisablePerformance(GpuPerformanceReading.TargetPercent);
                }
            }
        }

        private void SaveFan(int flag,int index,int status,uint value,ref GpuPerformanceReading reading)
        {
            if(status==0)reading.Set(index,value);
            else if(IsUnavailable(status) || status==2 || status==NvmlVersionMismatch)DisablePerformance(flag);
            else if(status==NvmlGpuLost)lost=true;
        }

        private void DisablePerformance(int flags)
        {
            performanceUnsupported|=flags;
            Volatile.Write(ref performanceAvailable,PerformanceAvailable&~flags);
        }
    }

    private static bool KmtUnsupported(int status)
    {
        uint code=unchecked((uint)status);
        return code==0xc00000bb || code==0xc000000d || code==0xc0000002;
    }

    private static unsafe int KmtRead(uint adapter,uint kind,void* data,int size)
    {
        var query=new AdapterQuery { Handle=adapter, Kind=kind, Data=(IntPtr)data, Size=(uint)size };
        return QueryAdapter(ref query);
    }

    // Windows SDK x64 layouts: D3DKMT_ADAPTER_PERFDATA, its caps and D3DKMT_NODE_PERFDATA.
    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterPerformance
    {
        internal uint PhysicalIndex;
        internal ulong MemoryHz,MaxMemoryHz,MaxOverclockHz,MemoryBandwidth,PcieBandwidth;
        internal uint Fan,Power,Temperature;
        internal byte PowerOverride;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterPerformanceCaps
    {
        internal uint PhysicalIndex;
        internal ulong MaxMemoryBandwidth,MaxPcieBandwidth;
        internal uint MaxFan,MaxTemperature,WarningTemperature;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NodePerformance
    {
        internal uint Ordinal,PhysicalIndex;
        internal ulong Frequency,MaxFrequency,MaxOverclock;
        internal uint Voltage,MaxVoltage,MaxOverclockVoltage;
        internal ulong MaxTransitionLatency;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlFanSpeedInfo { internal uint Version,Index,Rpm; }

    [DllImport("nvml.dll",EntryPoint="nvmlDeviceGetFanSpeedRPM",CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NvmlFanSpeedRpm(IntPtr adapter,ref NvmlFanSpeedInfo speed);
    [DllImport("nvml.dll",EntryPoint="nvmlDeviceGetFanSpeed_v2",CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NvmlFanSpeedPercent(IntPtr adapter,uint fan,out uint speed);
}
