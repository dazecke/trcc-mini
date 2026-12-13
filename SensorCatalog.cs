internal sealed class SensorChoice
{
    internal readonly int Id;
    internal readonly string Name, Details;
    internal readonly bool Advanced, ExistingOnly;

    internal SensorChoice(int id,string name,string details,bool advanced=false,bool existingOnly=false)
    {
        Id=id; Name=name; Details=details; Advanced=advanced; ExistingOnly=existingOnly;
    }

    public override string ToString() { return Name; }
}

internal static class SensorCatalog
{
    private const int Board=GigabyteSensors.FirstSource, Nvidia=NvidiaReading.FirstSource,
        Gpu=GpuPerformanceReading.FirstSource;
    private static readonly string BoardNotes=L.GigabyteSensorServiceWMITheMappingFor;
    private static readonly string VolumeNotes=L.WindowsVolumeSpaceReportedForTheCurrent;
    private static readonly string DiskNotes=L.WindowsPDHBytesPerSecondForThe;
    private static readonly string NetNotes=L.WindowsGetIfEntry2ChangeInAdapterByteCounts;

    internal static readonly string[] Groups={"CPU","GPU",L.VideoMemory,L.PhysicalMemory,L.Motherboard,L.Storage,L.Network,"System"};
    internal static readonly SensorChoice[][] Choices={
        new[]{
            new SensorChoice(Board+2,L.Temperature,L.GigabyteSensorServiceWMIMotherboardCPUSensor),
            new SensorChoice(0,L.Utilization,L.WindowsGetSystemTimesOrPDHForMultipleProcessor),
            new SensorChoice(WindowsReading.CpuFrequency,L.ClockSpeed,L.WindowsCallNtPowerInformationAverageAcrossLogicalProcessorsReflects),
            new SensorChoice(GigabyteSensors.PackagePowerSource,L.PowerDraw,L.AMDPackagePowerFromTheWindowsEnergy),
            new SensorChoice(1,L.TemperatureLegacy,L.LegacyCPUFieldWithNoSensorSource,existingOnly:true)
        },
        new[]{
            new SensorChoice(3,L.Temperature,L.NVIDIANVMLReportedGPUCoreTemperatureRequires),
            new SensorChoice(2,L.Utilization,L.NVIDIANVMLGPUActivityInTheSampling),
            new SensorChoice(Nvidia,L.ClockSpeed,L.NVIDIANVMLCurrentGPUClockAvailableWhen),
            new SensorChoice(Nvidia+7,L.PowerDraw,L.NVIDIANVMLPowerDrawReportedByThe),
            new SensorChoice(Gpu,L.FanSpeedActual,L.WindowsD3DKMTReportedActualSpeedOfThe),
            new SensorChoice(Gpu+3,L.FanTargetRPM,L.NVIDIANVMLRequestedSpeedOfTheFirst,advanced:true),
            new SensorChoice(Gpu+4,L.FanTarget,L.NVIDIANVMLRequestedFanSpeedRelativeTo,advanced:true),
            new SensorChoice(Nvidia+9,L.EncoderUtilization,L.NVIDIANVMLShareOfTheSamplingWindow265,advanced:true),
            new SensorChoice(Nvidia+10,L.DecoderUtilization,L.NVIDIANVMLShareOfTheSamplingWindow,advanced:true),
            new SensorChoice(Gpu+2,L.EngineClockLegacy,L.WindowsD3DKMTGPUNodeFrequencyEngineMapping,existingOnly:true),
            new SensorChoice(Gpu+1,L.PowerReadingLegacy,L.WindowsD3DKMTPercentageWithNoClearlyDocumented,existingOnly:true)
        },
        new[]{
            new SensorChoice(Nvidia+5,L.Usage,L.NVIDIANVMLUsedShareOfReportedVideo),
            new SensorChoice(Nvidia+2,L.UsedGiB,L.NVIDIANVMLUsedVideoMemoryReportedBy),
            new SensorChoice(Nvidia+1,L.MemoryClock,L.NVIDIANVMLCurrentMemoryClockReportedBy),
            new SensorChoice(Nvidia+3,L.Available,L.NVIDIANVMLFreeVideoMemoryReportedBy,advanced:true),
            new SensorChoice(Nvidia+4,L.Total,L.NVIDIANVMLTotalVideoMemoryReportedBy,advanced:true),
            new SensorChoice(Nvidia+8,L.MemoryTemperature,L.NVIDIANVMLDedicatedMemoryTemperatureSensorAvailable,advanced:true),
            new SensorChoice(Nvidia+6,L.AccessActivity,L.NVIDIANVMLShareOfTheSamplingWindow266,advanced:true)
        },
        new[]{
            new SensorChoice(WindowsReading.RamPercent,L.Usage,L.WindowsGetPerformanceInfoUsedShareOfPhysicalMemory),
            new SensorChoice(WindowsReading.RamUsed,L.UsedGiB,L.WindowsGetPerformanceInfoTotalPhysicalMemoryMinusAvailable),
            new SensorChoice(WindowsReading.RamFree,L.AvailableGiB,L.WindowsGetPerformanceInfoPhysicalMemoryReportedAsAvailable),
            new SensorChoice(WindowsReading.RamTotal,L.Total,L.WindowsGetPerformanceInfoTotalPhysicalMemoryVisibleTo,advanced:true),
            new SensorChoice(WindowsReading.CommitPercent,L.CommitUsage,L.WindowsGetPerformanceInfoCommittedVirtualMemoryRelativeTo,advanced:true),
            new SensorChoice(WindowsReading.CommitUsed,L.CommitUsed,L.WindowsGetPerformanceInfoCommittedVirtualMemory,advanced:true),
            new SensorChoice(WindowsReading.CommitLimit,L.CommitLimit,L.WindowsGetPerformanceInfoCurrentSystemWideCommittedMemory,advanced:true)
        },
        new[]{
            new SensorChoice(Board,L.SystemTemperature,BoardNotes),
            new SensorChoice(Board+5,L.ChipsetTemperature,BoardNotes),
            new SensorChoice(Board+4,L.VRMTemperature,BoardNotes),
            new SensorChoice(Board+1,L.SoCVRMTemperature,BoardNotes),
            new SensorChoice(GigabyteSensors.UnmappedTemperatureSource,L.TemperatureLegacy687,L.GigabyteSensorServiceWMITemperatureReadingWith,existingOnly:true)
        },
        new[]{
            new SensorChoice(WindowsReading.VolumePercent,L.Usage,VolumeNotes),
            new SensorChoice(WindowsReading.VolumeFree,L.FreeSpace,VolumeNotes),
            new SensorChoice(WindowsReading.DiskRead,L.ReadRate,DiskNotes),
            new SensorChoice(WindowsReading.DiskWrite,L.WriteRate,DiskNotes),
            new SensorChoice(WindowsReading.VolumeTotal,L.TotalSpace,VolumeNotes,advanced:true),
            new SensorChoice(WindowsReading.VolumeUsed,L.UsedSpaceLegacy,VolumeNotes,existingOnly:true)
        },
        new[]{
            new SensorChoice(WindowsReading.NetReceive,L.DownloadRate,NetNotes),
            new SensorChoice(WindowsReading.NetSend,L.UploadRate,NetNotes)
        },
        new[]{
            new SensorChoice(WindowsReading.Uptime,L.SystemUptime,L.WindowsGetTickCount64TimeSinceStartupInDays)
        }
    };

    internal static bool IsAvailable(int id,int board,int nvidia,int performance)
    {
        if(id>=Gpu)return (performance&(1<<(id-Gpu)))!=0;
        if(id==GigabyteSensors.PackagePowerSource || ThemeDesign.IsBoardSource(id))return (board&ThemeDesign.ServiceSourceFlag(id))!=0;
        return id<Nvidia || id>=WindowsReading.FirstSource || (nvidia&ThemeDesign.SensorFlag(id))!=0;
    }
}
