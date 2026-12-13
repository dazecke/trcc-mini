using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal sealed class WindowsReading
{
    internal const int FirstSource=NvidiaReading.FirstSource+NvidiaReading.Count;
    internal const int Flag=1<<29;
    internal const int RamUsed=FirstSource, RamFree=RamUsed+1, RamTotal=RamFree+1, RamPercent=RamTotal+1,
        Uptime=RamPercent+1, CommitUsed=Uptime+1, CommitLimit=CommitUsed+1, CommitPercent=CommitLimit+1,
        VolumeUsed=CommitPercent+1, VolumeFree=VolumeUsed+1, VolumeTotal=VolumeFree+1, VolumePercent=VolumeTotal+1,
        DiskRead=VolumePercent+1, DiskWrite=DiskRead+1, NetSend=DiskWrite+1, NetReceive=NetSend+1;
    internal const int CpuFrequency=GigabyteSensors.PackagePowerSource+1;
    internal const int Volume=1, Disk=2, Network=3;

    internal struct Metric
    {
        internal int Source;
        internal string Target;
    }
    private readonly Metric[] metrics;
    private readonly int[] values;

    internal WindowsReading(Metric[] metrics,int[] values)
    {
        this.metrics=metrics;
        this.values=(int[])values.Clone();
    }

    internal int Value(ThemeElement element)
    {
        for(int i=0;i<metrics.Length;i++)
            if(metrics[i].Source==element.Source && String.Equals(metrics[i].Target,element.Target,StringComparison.OrdinalIgnoreCase))
                return values[i];
        return -1;
    }

    internal bool Matches(int[] next)
    {
        for(int i=0;i<values.Length;i++)if(values[i]!=next[i])return false;
        return true;
    }

    internal static int Family(int source)
    {
        if(source<VolumeUsed || source>NetReceive)return 0;
        if(source<=VolumePercent)return Volume;
        if(source<=DiskWrite)return Disk;
        return Network;
    }

    internal static bool ValidTarget(int source,string target)
    {
        if(target==null || target.Length>512)return false;
        if(target.Length==0)return true;
        Guid id;
        switch(Family(source))
        {
            case Volume:
                return target.Length==49 && target.StartsWith(@"\\?\Volume{",StringComparison.OrdinalIgnoreCase) &&
                    target.EndsWith(@"}\",StringComparison.Ordinal) && Guid.TryParseExact(target.Substring(11,36),"D",out id);
            case Disk:
                return target.StartsWith(@"\\?\",StringComparison.Ordinal) && target.IndexOf('\0')<0;
            case Network:
                return Guid.TryParseExact(target,"D",out id);
            default:
                return false;
        }
    }

    internal static string Format(int source,int value,bool unit)
    {
        if(source==CpuFrequency)return value.ToString(CultureInfo.CurrentCulture)+(unit?" MHz":"");
        if(source==Uptime)
        {
            int days=value/86400;
            var time=TimeSpan.FromSeconds(value%86400);
            return (days==0?"":days.ToString(CultureInfo.CurrentCulture)+(unit?" d ":" "))+time.ToString(@"hh\:mm\:ss");
        }
        if(source==RamPercent || source==CommitPercent || source==VolumePercent)
            return value.ToString(CultureInfo.CurrentCulture)+(unit?" %":"");
        if(source==NetSend || source==NetReceive)
            return (value*0.008192m).ToString("0.###",CultureInfo.CurrentCulture)+(unit?" Mbit/s":"");
        if(source==DiskRead || source==DiskWrite)
            return (value/1024m).ToString("0.###",CultureInfo.CurrentCulture)+(unit?" MiB/s":"");
        return (value/10m).ToString("0.0",CultureInfo.CurrentCulture)+(unit?" GiB":"");
    }
}

internal sealed partial class HardwareSampler
{
    internal sealed class WindowsDevice
    {
        internal readonly string Id, Label;
        internal readonly uint Number;
        internal WindowsDevice(string id,string label,uint number=0) { Id=id; Label=label; Number=number; }
    }

    private static int devicesChanged;
    internal static int WindowsDeviceRevision { get { return Volatile.Read(ref devicesChanged); } }
    internal static void WindowsDevicesChanged() { Interlocked.Increment(ref devicesChanged); }

    internal static WindowsDevice[] WindowsTargets(int family)
    {
        var devices=new List<WindowsDevice>();
        if(family==WindowsReading.Volume)
        {
            var name=new StringBuilder(64);
            foreach(var drive in DriveInfo.GetDrives())
                if((drive.DriveType==DriveType.Fixed || drive.DriveType==DriveType.Removable) &&
                    VolumeName(drive.Name,name,(uint)name.Capacity))
                    devices.Add(new WindowsDevice(name.ToString(),drive.Name));
        }
        else if(family==WindowsReading.Network)
        {
            foreach(var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                Guid id;
                if(adapter.NetworkInterfaceType!=NetworkInterfaceType.Loopback && Guid.TryParse(adapter.Id,out id))
                    devices.Add(new WindowsDevice(id.ToString("D"),adapter.Name));
            }
        }
        else
        {
            var names=DiskInstances();
            if(names.Count==0)return devices.ToArray();
            foreach(string path in DiskInterfaces())
            {
                uint number;
                string instance;
                if(DiskNumber(path,out number) && names.TryGetValue(number,out instance))
                    devices.Add(new WindowsDevice(path,"Datenträger "+instance,number));
            }
            devices.Sort((left,right)=>left.Number.CompareTo(right.Number));
        }
        return devices.ToArray();
    }

    private sealed class WindowsSampler : IDisposable
    {
        private sealed class Target
        {
            internal string Id;
            internal int Family, Wanted;
            internal Guid Adapter;
            internal ulong Luid;
            internal ulong Total, Free, ReadBytes, WriteBytes;
            internal long Stamp;
            internal int ReadRate, WriteRate;
            internal IntPtr ReadCounter, WriteCounter;
            internal bool VolumeReady, TotalKnown;
        }

        private readonly WindowsReading.Metric[] metrics;
        private readonly Target[] targets, groups;
        private readonly int[] scratch;
        private readonly int wanted;
        private IntPtr diskQuery;
        private bool diskPrimed;
        private ulong ramTotal;
        private bool ramTotalKnown;
        private ProcessorPower[] cpuPower;
        private int cpuFrequency;
        private int revision=int.MinValue;
        private WindowsReading previous;

        internal WindowsSampler(ThemeDesign design)
        {
            var entries=new List<WindowsReading.Metric>();
            var matches=new List<Target>();
            var shared=new List<Target>();
            for(int i=0;i<design.Elements.Length;i++)
            {
                var e=design.Elements[i];
                int source=e.Source;
                if(!design.OnScreen[i] || e.Kind!=ElementKind.Sensor || source<WindowsReading.FirstSource ||
                    (source>WindowsReading.NetReceive && source!=WindowsReading.CpuFrequency))
                    continue;
                int family=WindowsReading.Family(source);
                if(family!=0 && e.Target.Length==0)continue;
                if(entries.Exists(key=>key.Source==source && String.Equals(key.Target,e.Target,StringComparison.OrdinalIgnoreCase)))continue;
                entries.Add(new WindowsReading.Metric {Source=source,Target=e.Target});
                int bit=Bit(source);
                wanted|=bit;
                Target target=null;
                if(family!=0)
                {
                    target=shared.Find(item=>item.Family==family && String.Equals(item.Id,e.Target,StringComparison.OrdinalIgnoreCase));
                    if(target==null)
                    {
                        target=new Target {Id=e.Target,Family=family};
                        if(family==WindowsReading.Network)Guid.TryParse(e.Target,out target.Adapter);
                        shared.Add(target);
                    }
                    target.Wanted|=bit;
                }
                matches.Add(target);
            }
            metrics=entries.ToArray();
            targets=matches.ToArray();
            groups=shared.ToArray();
            scratch=new int[metrics.Length];
        }

        private static int Bit(int source) { return 1<<(source-WindowsReading.FirstSource); }

        internal WindowsReading Sample()
        {
            if(metrics.Length==0)return null;
            int generation=Volatile.Read(ref devicesChanged);
            if(revision!=generation)
            {
                revision=generation;
                ConfigureDisks();
            }
            int memoryWanted=wanted&(Bit(WindowsReading.VolumeUsed)-1)&~Bit(WindowsReading.Uptime);
            PerfInfo memory=default(PerfInfo);
            bool hasMemory=(memoryWanted&~Bit(WindowsReading.RamTotal))!=0 || (memoryWanted!=0 && !ramTotalKnown);
            hasMemory=hasMemory && PerformanceInfo(out memory,104) && memory.PageSize!=0;
            if(hasMemory){ramTotal=memory.PhysicalTotal*memory.PageSize;ramTotalKnown=true;}
            if((wanted&Bit(WindowsReading.CpuFrequency))!=0)cpuFrequency=ReadCpuFrequency();
            ulong uptime=(wanted&Bit(WindowsReading.Uptime))!=0?TickCount()/1000:0;
            bool diskReady=false;
            if(diskQuery!=IntPtr.Zero)
            {
                bool collected=PdhCollectQueryData(diskQuery)==0;
                diskReady=collected && diskPrimed;
                diskPrimed=collected;
            }
            foreach(var group in groups)
            {
                switch(group.Family)
                {
                    case WindowsReading.Volume:
                        if(group.Wanted!=Bit(WindowsReading.VolumeTotal) || !group.TotalKnown)
                        {
                            ulong available, total, free;
                            group.VolumeReady=DiskFree(group.Id,out available,out total,out free) && available<=total;
                            if(group.VolumeReady){group.Free=available;group.Total=total;group.TotalKnown=true;}
                        }
                        break;
                    case WindowsReading.Disk:
                        group.ReadRate=diskReady?PdhRate(group.ReadCounter):-1;
                        group.WriteRate=diskReady?PdhRate(group.WriteCounter):-1;
                        break;
                    case WindowsReading.Network:
                        ReadNetwork(group);
                        break;
                }
            }
            for(int i=0;i<metrics.Length;i++)scratch[i]=Value(metrics[i].Source,targets[i],hasMemory,memory,uptime);
            if(previous==null || !previous.Matches(scratch))previous=new WindowsReading(metrics,scratch);
            return previous;
        }

        private int Value(int source,Target target,bool hasMemory,PerfInfo memory,ulong uptime)
        {
            switch(source)
            {
                case WindowsReading.RamUsed:
                    return hasMemory && memory.PhysicalTotal>=memory.PhysicalAvailable?GiB((memory.PhysicalTotal-memory.PhysicalAvailable)*memory.PageSize):-1;
                case WindowsReading.RamFree: return hasMemory?GiB(memory.PhysicalAvailable*memory.PageSize):-1;
                case WindowsReading.RamTotal: return ramTotalKnown?GiB(ramTotal):-1;
                case WindowsReading.RamPercent:
                    return hasMemory && memory.PhysicalTotal>=memory.PhysicalAvailable?
                        Percentage(memory.PhysicalTotal-memory.PhysicalAvailable,memory.PhysicalTotal):-1;
                case WindowsReading.Uptime: return Whole(uptime);
                case WindowsReading.CpuFrequency: return cpuFrequency;
                case WindowsReading.CommitUsed: return hasMemory?GiB(memory.CommitTotal*memory.PageSize):-1;
                case WindowsReading.CommitLimit: return hasMemory?GiB(memory.CommitLimit*memory.PageSize):-1;
                case WindowsReading.CommitPercent: return hasMemory?Percentage(memory.CommitTotal,memory.CommitLimit):-1;
                case WindowsReading.VolumeUsed: return target.VolumeReady?GiB(target.Total-target.Free):-1;
                case WindowsReading.VolumeFree: return target.VolumeReady?GiB(target.Free):-1;
                case WindowsReading.VolumeTotal: return target.VolumeReady?GiB(target.Total):-1;
                case WindowsReading.VolumePercent: return target.VolumeReady?Percentage(target.Total-target.Free,target.Total):-1;
                case WindowsReading.DiskRead: case WindowsReading.NetReceive: return target.ReadRate;
                default: return target.WriteRate;
            }
        }

        private int ReadCpuFrequency()
        {
            uint count=GetActiveProcessorCount(0xffff);
            if(count==0 || count>4096)return -1;
            if(cpuPower==null || cpuPower.Length!=count)cpuPower=new ProcessorPower[count];
            if(CallNtPowerInformation(11,IntPtr.Zero,0,cpuPower,count*24)!=0)return -1;
            long sum=0;
            foreach(var processor in cpuPower)
            {
                if(processor.CurrentMHz==0)return -1;
                sum+=processor.CurrentMHz;
            }
            return (int)((sum+count/2)/count);
        }

        private void ConfigureDisks()
        {
            Dispose();
            foreach(var group in groups)
            {
                group.TotalKnown=group.VolumeReady=false;
                group.Stamp=0;
                group.Luid=0;
                group.ReadCounter=group.WriteCounter=IntPtr.Zero;
            }
            if((wanted&(Bit(WindowsReading.DiskRead)|Bit(WindowsReading.DiskWrite)))==0)return;
            var names=DiskInstances((wanted&Bit(WindowsReading.DiskRead))!=0);
            if(names.Count==0 || PdhOpenQuery(null,IntPtr.Zero,out diskQuery)!=0)return;
            foreach(string path in DiskInterfaces())
            {
                var group=Array.Find(groups,item=>item.Family==WindowsReading.Disk &&
                    String.Equals(item.Id,path,StringComparison.OrdinalIgnoreCase));
                uint number;
                string instance;
                if(group==null || !DiskNumber(path,out number) || !names.TryGetValue(number,out instance))continue;
                string prefix=@"\PhysicalDisk("+instance+@")\Disk ";
                if((group.Wanted&Bit(WindowsReading.DiskRead))!=0)AddDiskCounter(prefix+"Read Bytes/sec",out group.ReadCounter);
                if((group.Wanted&Bit(WindowsReading.DiskWrite))!=0)AddDiskCounter(prefix+"Write Bytes/sec",out group.WriteCounter);
            }
            if(Array.TrueForAll(groups,group=>group.ReadCounter==IntPtr.Zero && group.WriteCounter==IntPtr.Zero))Dispose();
        }

        private void AddDiskCounter(string path,out IntPtr counter)
        {
            if(PdhAddEnglishCounter(diskQuery,path,IntPtr.Zero,out counter)!=0)counter=IntPtr.Zero;
        }

        private static int PdhRate(IntPtr counter)
        {
            Value value;
            return counter!=IntPtr.Zero && PdhGetFormattedCounterValue(counter,0x200,IntPtr.Zero,out value)==0 &&
                value.Status<=1?Whole(value.Number/1024):-1;
        }

        private static void ReadNetwork(Target target)
        {
            IfRow row=default(IfRow);
            target.ReadRate=target.WriteRate=-1;
            if(target.Luid==0 && (target.Adapter==Guid.Empty || InterfaceLuid(ref target.Adapter,out target.Luid)!=0))return;
            row.Luid=target.Luid;
            if(IfEntry(ref row)!=0 || row.Id!=target.Adapter)
            {
                target.Stamp=0;
                target.Luid=0;
                return;
            }
            long now=Stopwatch.GetTimestamp();
            if(target.Stamp!=0 && now>target.Stamp)
            {
                double factor=(double)Stopwatch.Frequency/(now-target.Stamp)/1024;
                if((target.Wanted&Bit(WindowsReading.NetReceive))!=0 && row.In>=target.ReadBytes)
                    target.ReadRate=Whole((row.In-target.ReadBytes)*factor);
                if((target.Wanted&Bit(WindowsReading.NetSend))!=0 && row.Out>=target.WriteBytes)
                    target.WriteRate=Whole((row.Out-target.WriteBytes)*factor);
            }
            target.Stamp=now;
            target.ReadBytes=row.In;
            target.WriteBytes=row.Out;
        }

        private static int Percentage(ulong used,ulong total) { return total==0?-1:Whole(100.0*used/total); }
        private static int GiB(ulong bytes) { return Whole(bytes/1073741824.0*10); }
        private static int Whole(double value) { return value>=0 && value<=Int32.MaxValue?(int)Math.Round(value,MidpointRounding.AwayFromZero):-1; }

        public void Dispose()
        {
            if(diskQuery!=IntPtr.Zero)PdhCloseQuery(diskQuery);
            diskQuery=IntPtr.Zero;
            diskPrimed=false;
        }
    }

    private static Dictionary<uint,string> DiskInstances(bool read=true)
    {
        var names=new Dictionary<uint,string>();
        IntPtr query;
        if(PdhOpenQuery(null,IntPtr.Zero,out query)!=0)return names;
        try
        {
            IntPtr counter;
            string path=read?@"\PhysicalDisk(*)\Disk Read Bytes/sec":@"\PhysicalDisk(*)\Disk Write Bytes/sec";
            if(PdhAddEnglishCounter(query,path,IntPtr.Zero,out counter)!=0 ||
                PdhCollectQueryData(query)!=0)return names;
            uint size=0,count=0;
            if(PdhRawArray(counter,ref size,out count,IntPtr.Zero)!=0x800007d2 || size==0 || size>1048576)return names;
            uint capacity=size;
            IntPtr data=Marshal.AllocHGlobal((int)size);
            try
            {
                int stride=Marshal.SizeOf(typeof(RawDiskItem));
                if(PdhRawArray(counter,ref size,out count,data)!=0 || count>capacity/(uint)stride)return names;
                var ambiguous=new HashSet<uint>();
                for(int i=0;i<count;i++)
                {
                    string name=Marshal.PtrToStringUni(Marshal.ReadIntPtr(data,i*stride));
                    if(String.IsNullOrEmpty(name) || name.IndexOfAny(new[]{'(',')','\\','*','#'})>=0)continue;
                    int space=name.IndexOf(' ');
                    uint number;
                    if(!UInt32.TryParse(space<0?name:name.Substring(0,space),NumberStyles.None,CultureInfo.InvariantCulture,out number))continue;
                    if(ambiguous.Contains(number))continue;
                    if(names.ContainsKey(number)){names.Remove(number);ambiguous.Add(number);}
                    else names.Add(number,name);
                }
            }
            finally{Marshal.FreeHGlobal(data);}
        }
        finally{PdhCloseQuery(query);}
        return names;
    }

    private static IEnumerable<string> DiskInterfaces()
    {
        var diskClass=new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
        uint size;
        if(InterfaceListSize(out size,ref diskClass,null,0)!=0 || size<2 || size>65536)yield break;
        var paths=new char[size];
        if(InterfaceList(ref diskClass,null,paths,size,0)!=0)yield break;
        for(int start=0;start<paths.Length && paths[start]!=0;)
        {
            int end=Array.IndexOf(paths,'\0',start);
            if(end<0)yield break;
            yield return new string(paths,start,end-start);
            start=end+1;
        }
    }

    private static bool DiskNumber(string path,out uint number)
    {
        number=0;
        using(var disk=OpenDisk(path,0,7,IntPtr.Zero,3,0,IntPtr.Zero))
        {
            DiskId identity;
            uint returned;
            if(disk.IsInvalid || !DiskControl(disk,0x2d1080,IntPtr.Zero,0,out identity,12,out returned,IntPtr.Zero) ||
                returned!=12 || identity.Type!=7)return false;
            number=identity.Number;
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerfInfo
    {
        internal uint Size;
        internal ulong CommitTotal,CommitLimit,CommitPeak,PhysicalTotal,PhysicalAvailable,SystemCache,
            KernelTotal,KernelPaged,KernelNonpaged,PageSize;
        internal uint Handles,Processes,Threads;
    }
    // MIB_IF_ROW2 offsets and size for Windows x64.
    [StructLayout(LayoutKind.Explicit,Size=1352)]
    private struct IfRow
    {
        [FieldOffset(0)] internal ulong Luid;
        [FieldOffset(12)] internal Guid Id;
        [FieldOffset(1208)] internal ulong In;
        [FieldOffset(1280)] internal ulong Out;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct DiskId { internal uint Type,Number,Partition; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPower
    {
        internal uint Number,MaximumMHz,CurrentMHz,LimitMHz,MaximumIdle,CurrentIdle;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort group);
    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(int level,IntPtr input,uint inputSize,[Out] ProcessorPower[] output,uint outputSize);
    [StructLayout(LayoutKind.Sequential)]
    private struct RawDiskItem
    {
        internal IntPtr Name;
        internal uint Status,TimeLow,TimeHigh;
        internal long First,Second;
        internal uint Multi;
    }

    [DllImport("kernel32.dll",EntryPoint="K32GetPerformanceInfo")]
    private static extern bool PerformanceInfo(out PerfInfo info,uint size);
    [DllImport("kernel32.dll",EntryPoint="GetTickCount64")]
    private static extern ulong TickCount();
    [DllImport("kernel32.dll",EntryPoint="GetVolumeNameForVolumeMountPointW",CharSet=CharSet.Unicode)]
    private static extern bool VolumeName(string path,StringBuilder name,uint size);
    [DllImport("kernel32.dll",EntryPoint="GetDiskFreeSpaceExW",CharSet=CharSet.Unicode)]
    private static extern bool DiskFree(string path,out ulong available,out ulong total,out ulong free);
    [DllImport("iphlpapi.dll",EntryPoint="GetIfEntry2")]
    private static extern uint IfEntry(ref IfRow row);
    [DllImport("iphlpapi.dll",EntryPoint="ConvertInterfaceGuidToLuid")]
    private static extern uint InterfaceLuid(ref Guid id,out ulong luid);
    [DllImport("pdh.dll",EntryPoint="PdhGetRawCounterArrayW")]
    private static extern uint PdhRawArray(IntPtr counter,ref uint size,out uint count,IntPtr data);
    [DllImport("cfgmgr32.dll",EntryPoint="CM_Get_Device_Interface_List_SizeW",CharSet=CharSet.Unicode)]
    private static extern uint InterfaceListSize(out uint size,ref Guid deviceClass,string instance,uint flags);
    [DllImport("cfgmgr32.dll",EntryPoint="CM_Get_Device_Interface_ListW",CharSet=CharSet.Unicode)]
    private static extern uint InterfaceList(ref Guid deviceClass,string instance,[Out] char[] devices,uint size,uint flags);
    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode)]
    private static extern SafeFileHandle OpenDisk(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",EntryPoint="DeviceIoControl")]
    private static extern bool DiskControl(SafeFileHandle handle,uint code,IntPtr input,uint inBytes,out DiskId data,uint bytes,out uint returned,IntPtr operation);
}
