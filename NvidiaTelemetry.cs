using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

internal unsafe struct NvidiaReading : IEquatable<NvidiaReading>
{
    internal const int FirstSource=GigabyteSensors.FirstSource+GigabyteSensors.Count;
    internal const int Shift=16, Count=11, Flags=((1<<Count)-1)<<Shift;
    internal const int GraphicsClock=1<<Shift, VramClock=GraphicsClock<<1, Used=VramClock<<1, Free=Used<<1,
        Total=Free<<1, Occupancy=Total<<1, MemoryBusy=Occupancy<<1, Power=MemoryBusy<<1,
        MemoryTemperature=Power<<1, Encoder=MemoryTemperature<<1,
        Decoder=Encoder<<1;
    private static readonly string[] Units={" MHz"," MHz"," GiB"," GiB"," GiB"," %"," %"," W"," °C"," %"," %"};
    private fixed int values[Count];
    internal int Valid;

    internal void Set(int flag,int index,int value)
    {
        fixed(int* data=values)data[index]=value;
        Valid|=flag;
    }

    internal int Value(int index)
    {
        if((Valid&(1<<(Shift+index)))==0)return -1;
        fixed(int* data=values)return data[index];
    }

    internal static string Format(int index,int value,bool unit)
    {
        string number=index>=2 && index<=4?(value/1024m).ToString("0.0",CultureInfo.CurrentCulture):
            (1<<(Shift+index))==Power?(value/10m).ToString("0.0",CultureInfo.CurrentCulture):value.ToString(CultureInfo.CurrentCulture);
        return unit?number+Units[index]:number;
    }

    public bool Equals(NvidiaReading other)
    {
        if(Valid!=other.Valid)return false;
        if(Valid==0)return true;
        for(int i=0;i<Count;i++)if(Value(i)!=other.Value(i))return false;
        return true;
    }
}

internal sealed partial class HardwareSampler
{
    private static readonly object NvidiaGate=new object();
    private static NvidiaSensors sharedNvidia;
    private static long nvidiaLuid;
    private static int nvidiaAvailable;
    internal static int NvidiaAvailable { get { return Volatile.Read(ref nvidiaAvailable); } }

    // Both the editor probe and the existing sampler use this same adapter and NVML reference.
    private static NvidiaSensors SharedNvidia(long luid)
    {
        lock(NvidiaGate)
        {
            if(sharedNvidia!=null && luid==nvidiaLuid)return sharedNvidia;
            CloseNvidia();
            nvidiaLuid=luid;
            return sharedNvidia=new NvidiaSensors(luid);
        }
    }

    internal static void ProbeNvidia()
    {
        lock(NvidiaGate)
        {
            AdapterDescription adapter;
            bool attached;
            if(!FindGpu(out adapter,out attached) || !attached || adapter.VendorId!=0x10de)
            {
                CloseNvidia();
                return;
            }
            var nvidia=SharedNvidia(adapter.Luid);
            int ignoredLoad,ignoredTemperature;
            NvidiaReading reading;
            GpuPerformanceReading performance;
            nvidia.Read(false,false,NvidiaReading.Flags&~NvidiaAvailable,GpuPerformanceReading.Options&~PerformanceAvailable,
                out ignoredLoad,out ignoredTemperature,out reading,out performance);
        }
    }

    internal static void CloseNvidia()
    {
        lock(NvidiaGate)
        {
            if(sharedNvidia!=null)sharedNvidia.Dispose();
            sharedNvidia=null;
            Volatile.Write(ref nvidiaAvailable,0);
            Volatile.Write(ref performanceAvailable,0);
        }
    }

    private sealed partial class NvidiaSensors
    {
        private const int NvmlVersionMismatch=25;
        private const int MemoryFields=NvidiaReading.Used|NvidiaReading.Free|NvidiaReading.Total|NvidiaReading.Occupancy;
        private int unsupported;
        private bool legacyMemory, thermalSettings;

        private void Save(int flags,int status,ulong value,ulong maximum,ref NvidiaReading reading)
        {
            if(flags==0)return;
            if(IsUnavailable(status) || status==NvmlVersionMismatch)
            {
                unsupported|=flags;
                Volatile.Write(ref nvidiaAvailable,NvidiaAvailable&~flags);
            }
            if(status==NvmlGpuLost)lost=true;
            if(status!=0 || value>maximum)return;
            for(int i=0;i<NvidiaReading.Count;i++)
                if((flags&(1<<(NvidiaReading.Shift+i)))!=0)
                    reading.Set(1<<(NvidiaReading.Shift+i),i,(int)value);
        }

        private void ReadExtra(int wanted,ref NvidiaReading reading)
        {
            if((wanted&MemoryFields)!=0)ReadMemory(wanted,ref reading);
            const int individual=NvidiaReading.Flags&~(MemoryFields|NvidiaReading.MemoryBusy);
            for(int i=0;i<NvidiaReading.Count && !lost;i++)
            {
                int flag=1<<(NvidiaReading.Shift+i);
                if((wanted&individual&flag)==0)continue;
                try
                {
                    uint value,period;
                    int status;
                    ulong maximum=(flag&(NvidiaReading.Encoder|NvidiaReading.Decoder))!=0?100U:
                        flag==NvidiaReading.MemoryTemperature?150U:Int32.MaxValue;
                    switch(flag)
                    {
                        case NvidiaReading.GraphicsClock: status=NvmlClock(device,0,out value); break;
                        case NvidiaReading.VramClock: status=NvmlClock(device,2,out value); break;
                        case NvidiaReading.Power:
                            status=NvmlPower(device,out value);
                            value=(uint)(((ulong)value+50)/100); // mW to tenths of W
                            break;
                        case NvidiaReading.MemoryTemperature:
                            status=ReadMemoryTemperature(out value);
                            break;
                        case NvidiaReading.Encoder: status=NvmlEncoder(device,out value,out period); break;
                        case NvidiaReading.Decoder: status=NvmlDecoder(device,out value,out period); break;
                        default: continue;
                    }
                    Save(flag,status,value,maximum,ref reading);
                }
                catch(Exception error)
                {
                    if(!MissingNativeCode(error))throw;
                    Save(flag,NvmlFunctionNotFound,0,0,ref reading);
                }
            }
        }

        private unsafe int ReadMemoryTemperature(out uint value)
        {
            value=0;
            if(!thermalSettings)
            {
                var field=new FieldValue { Id=82 }; // NVML_FI_DEV_MEMORY_TEMP
                int result;
                try { result=NvmlFields(device,1,ref field); }
                catch(EntryPointNotFoundException){ result=NvmlFunctionNotFound; }
                if(result==0)result=field.Status;
                if(!IsUnavailable(result))
                {
                    if(result==0)value=FieldTemperature(field);
                    return result;
                }
                thermalSettings=true;
            }
            int* sensors=stackalloc int[16]; // count and three five-field sensors
            int status=NvmlThermalSettings(device,15,sensors); // NVML_THERMAL_TARGET_ALL
            if(status!=0)return status;
            if(sensors[0]<0 || sensors[0]>3)return NvmlNotSupported;
            for(int i=0;i<sensors[0];i++)
                if(sensors[5+5*i]==2) // NVML_THERMAL_TARGET_MEMORY
                {
                    value=unchecked((uint)sensors[4+5*i]);
                    return 0;
                }
            return NvmlNotSupported;
        }

        private static uint FieldTemperature(FieldValue field)
        {
            switch(field.Type)
            {
                case 0:
                    double degrees=BitConverter.Int64BitsToDouble((long)field.Value);
                    return degrees>=0 && degrees<=150?(uint)Math.Round(degrees):UInt32.MaxValue;
                case 1: case 2: case 5: return (uint)field.Value;
                case 3: case 4: return field.Value<=150?(uint)field.Value:UInt32.MaxValue;
                case 6: return (ushort)field.Value;
                default: return UInt32.MaxValue;
            }
        }

        private void ReadMemory(int wanted,ref NvidiaReading reading)
        {
            var info=new MemoryInfoV2 { Version=0x02000028 };
            int status=NvmlFunctionNotFound;
            try
            {
                if(!legacyMemory)
                {
                    try { status=NvmlMemoryV2(device,ref info); }
                    catch(EntryPointNotFoundException){ }
                    legacyMemory=IsUnavailable(status) || status==NvmlVersionMismatch;
                }
                if(legacyMemory)
                {
                    MemoryInfo older;
                    status=NvmlMemory(device,out older);
                    info.Total=older.Total;
                    info.Used=older.Used;
                    info.Free=older.Free;
                }
            }
            catch(Exception error){ if(!MissingNativeCode(error))throw; status=NvmlFunctionNotFound; }
            if(status!=0)
            {
                Save(wanted&MemoryFields,status,0,0,ref reading);
                return;
            }
            Save(wanted&NvidiaReading.Used,0,info.Used>>20,Int32.MaxValue,ref reading);
            Save(wanted&NvidiaReading.Free,0,info.Free>>20,Int32.MaxValue,ref reading);
            Save(wanted&NvidiaReading.Total,0,info.Total>>20,Int32.MaxValue,ref reading);
            if(info.Total!=0 && info.Used<=info.Total)
                Save(wanted&NvidiaReading.Occupancy,0,(uint)Math.Round(100.0*info.Used/info.Total),100,ref reading);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo { internal ulong Total,Free,Used; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfoV2 { internal uint Version; internal ulong Total,Reserved,Free,Used; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FieldValue { internal uint Id,Scope; internal long Timestamp,Latency; internal int Type,Status; internal ulong Value; }

    private static uint FindPciNode(AdapterAddress address)
    {
        const uint presentPci=0x101;
        uint length;
        if(DeviceListSize(out length,"PCI",presentPci)!=0 || length<2 || length>65536)return 0;
        var devices=new char[length];
        if(DeviceList("PCI",devices,length,presentPci)!=0)return 0;
        for(int start=0;start<devices.Length && devices[start]!=0;)
        {
            int end=Array.IndexOf(devices,'\0',start);
            if(end<0)break;
            string id=new string(devices,start,end-start);
            start=end+1;
            uint node,bus,slot;
            if(id.StartsWith(@"PCI\VEN_10DE&",StringComparison.OrdinalIgnoreCase) && LocateDevice(out node,id,0)==0 &&
                DeviceNumber(node,0x16,out bus) && bus==address.Bus && DeviceNumber(node,0x1d,out slot) &&
                slot==(address.Device<<16|address.Function))return node;
        }
        return 0;
    }

    private static unsafe bool DeviceNumber(uint node,uint property,out uint number)
    {
        uint value=0,length=4;
        bool ok=DeviceProperty(node,property,IntPtr.Zero,&value,ref length,0)==0 && length==4;
        number=value;
        return ok;
    }

    // Read the PnP manager's cached CM_POWER_DATA, without opening the device.
    private static unsafe bool DeviceAwake(uint node)
    {
        uint* data=stackalloc uint[16];
        uint length=64;
        return DeviceProperty(node,0x1f,IntPtr.Zero,data,ref length,0)==0 && length>=8 && data[1]==1; // PowerDeviceD0
    }

    [DllImport("cfgmgr32.dll",EntryPoint="CM_Get_Device_ID_List_SizeW",CharSet=CharSet.Unicode)]
    private static extern uint DeviceListSize(out uint length,string filter,uint flags);
    [DllImport("cfgmgr32.dll",EntryPoint="CM_Get_Device_ID_ListW",CharSet=CharSet.Unicode)]
    private static extern uint DeviceList(string filter,[Out] char[] buffer,uint length,uint flags);
    [DllImport("cfgmgr32.dll",EntryPoint="CM_Locate_DevNodeW",CharSet=CharSet.Unicode)]
    private static extern uint LocateDevice(out uint node,string id,uint flags);
    [DllImport("cfgmgr32.dll",EntryPoint="CM_Get_DevNode_Registry_PropertyW")]
    private static extern unsafe uint DeviceProperty(uint node,uint property,IntPtr type,uint* buffer,ref uint length,uint flags);

    [DllImport("nvml.dll",EntryPoint="nvmlDeviceGetClockInfo",CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NvmlClock(IntPtr device,uint clock,out uint value);
    [DllImport("nvml.dll",EntryPoint="nvmlDeviceGetMemoryInfo_v2",CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NvmlMemoryV2(IntPtr device,ref MemoryInfoV2 info);
    [DllImport("nvml.dll",EntryPoint="nvmlDeviceGetMemoryInfo",CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NvmlMemory(IntPtr device,out MemoryInfo info);
    [DllImport("nvml.dll",EntryPoint="nvmlDeviceGetPowerUsage",CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NvmlPower(IntPtr device,out uint value);
    [DllImport("nvml.dll",EntryPoint="nvmlDeviceGetFieldValues",CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NvmlFields(IntPtr device,int count,ref FieldValue field);
    [DllImport("nvml.dll",EntryPoint="nvmlDeviceGetThermalSettings",CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern unsafe int NvmlThermalSettings(IntPtr device,uint selector,int* sensors);
    [DllImport("nvml.dll",EntryPoint="nvmlDeviceGetEncoderUtilization",CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NvmlEncoder(IntPtr device,out uint value,out uint period);
    [DllImport("nvml.dll",EntryPoint="nvmlDeviceGetDecoderUtilization",CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NvmlDecoder(IntPtr device,out uint value,out uint period);
}
