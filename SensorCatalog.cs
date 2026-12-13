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
    private const string BoardNotes="Gigabyte-Sensordienst (WMI). Zuordnung für B550M X AORUS ELITE WIFI7 anhand des BIOS plausibel.";
    private const string VolumeNotes="Windows-Volume. Gemeldeter Speicherplatz des laufenden Benutzers, ggf. mit Kontingent.";
    private const string DiskNotes="Windows-PDH: Bytes pro Sekunde für den ausgewählten physischen Datenträger.";
    private const string NetNotes="Windows GetIfEntry2: Differenz der Bytezähler des Adapters pro verstrichener Zeit. Erste Abfrage liefert nur die Basis.";

    internal static readonly string[] Groups={"CPU","GPU","Grafikspeicher","Arbeitsspeicher","Mainboard","Datenträger","Netzwerk","System"};
    internal static readonly SensorChoice[][] Choices={
        new[]{
            new SensorChoice(Board+2,"Temperatur","Gigabyte-Sensordienst (WMI): CPU-Fühler des Mainboards. Übereinstimmung mit CPU-Tdie nicht bestätigt."),
            new SensorChoice(0,"Auslastung","Windows GetSystemTimes, bei mehreren Prozessorgruppen PDH. Anteil der aktiven Prozessorzeit."),
            new SensorChoice(WindowsReading.CpuFrequency,"Takt","Windows CallNtPowerInformation: Mittelwert über logische Prozessoren. Folgt der Leistungsdrosselung, kein gemessener effektiver Takt."),
            new SensorChoice(GigabyteSensors.PackagePowerSource,"Leistungsaufnahme","AMD-Paketleistung aus dem Windows-Energiezähler (EMI) über den Sensordienst. Benötigt einen passenden Energiezähler."),
            new SensorChoice(1,"Temperatur (Altbestand)","Früheres CPU-Feld ohne Messquelle. Es zeigt den eingestellten Platzhalter.",existingOnly:true)
        },
        new[]{
            new SensorChoice(3,"Temperatur","NVIDIA NVML: gemeldete GPU-Kerntemperatur. Benötigt eine unterstützte, aktive GPU."),
            new SensorChoice(2,"Auslastung","NVIDIA NVML: GPU-Aktivität im Messfenster. Bei nicht unterstützter NVML-Abfrage Windows-GPU-Engine-Zähler (PDH)."),
            new SensorChoice(Nvidia,"Takt","NVIDIA NVML: aktueller Grafiktakt. Verfügbar, wenn der Treiber den Wert liefert."),
            new SensorChoice(Nvidia+7,"Leistungsaufnahme","NVIDIA NVML: vom Treiber gemeldete Leistungsaufnahme. Das Messfenster hängt von der GPU ab."),
            new SensorChoice(Gpu,"Lüfterdrehzahl (Ist)","Windows D3DKMT: gemeldete Ist-Drehzahl des GPU-Hauptlüfters. Nur bei bestätigter Treiberunterstützung."),
            new SensorChoice(Gpu+3,"Lüfter 1 (Soll, RPM)","NVIDIA NVML: angeforderte Drehzahl des ersten Lüfters. Keine Tachometermessung.",advanced:true),
            new SensorChoice(Gpu+4,"Lüfter 1 (Soll, %)","NVIDIA NVML: angeforderte Lüfterleistung relativ zur Geräuschgrenze. Keine gemessene Drehzahl.",advanced:true),
            new SensorChoice(Nvidia+9,"Encoder-Auslastung","NVIDIA NVML: Anteil des Messfensters mit aktivem Videoencoder.",advanced:true),
            new SensorChoice(Nvidia+10,"Decoder-Auslastung","NVIDIA NVML: Anteil des Messfensters mit aktivem Videodecoder.",advanced:true),
            new SensorChoice(Gpu+2,"Engine-Takt (Altbestand)","Windows D3DKMT: Frequenz von GPU-Knoten 0. Die Engine-Zuordnung ist treiberabhängig.",existingOnly:true),
            new SensorChoice(Gpu+1,"Leistungswert (Altbestand)","Windows D3DKMT: Prozentwert ohne eindeutig dokumentierte Bezugsleistung in Watt.",existingOnly:true)
        },
        new[]{
            new SensorChoice(Nvidia+5,"Belegung (%)","NVIDIA NVML: belegter Anteil am gemeldeten Gesamtspeicher. Treiberreservierungen sind möglich."),
            new SensorChoice(Nvidia+2,"Belegt (GiB)","NVIDIA NVML: vom Treiber gemeldeter belegter Grafikspeicher."),
            new SensorChoice(Nvidia+1,"Speichertakt","NVIDIA NVML: vom Treiber gemeldeter aktueller Speichertakt."),
            new SensorChoice(Nvidia+3,"Verfügbar","NVIDIA NVML: vom Treiber gemeldeter freier Grafikspeicher. Reservierungen können die verfügbare Größe verringern.",advanced:true),
            new SensorChoice(Nvidia+4,"Gesamt","NVIDIA NVML: vom Treiber gemeldeter Gesamtspeicher.",advanced:true),
            new SensorChoice(Nvidia+8,"Speichertemperatur","NVIDIA NVML: expliziter Speicherfühler. Wird nur angezeigt, wenn der Treiber einen Wert liefert.",advanced:true),
            new SensorChoice(Nvidia+6,"Zugriffsaktivität","NVIDIA NVML: Anteil des Messfensters mit Speicherzugriffen. Dieser Wert beschreibt die Aktivität, die Belegung steht separat zur Wahl.",advanced:true)
        },
        new[]{
            new SensorChoice(WindowsReading.RamPercent,"Belegung (%)","Windows GetPerformanceInfo: belegter Anteil des physischen Speichers."),
            new SensorChoice(WindowsReading.RamUsed,"Belegt (GiB)","Windows GetPerformanceInfo: physischer Gesamtspeicher abzüglich verfügbarem Speicher."),
            new SensorChoice(WindowsReading.RamFree,"Verfügbar (GiB)","Windows GetPerformanceInfo: physischer Speicher, den Windows als verfügbar meldet."),
            new SensorChoice(WindowsReading.RamTotal,"Gesamt","Windows GetPerformanceInfo: für Windows sichtbarer physischer Gesamtspeicher.",advanced:true),
            new SensorChoice(WindowsReading.CommitPercent,"Commit-Belegung","Windows GetPerformanceInfo: zugesicherter virtueller Speicher relativ zum Commit-Limit.",advanced:true),
            new SensorChoice(WindowsReading.CommitUsed,"Commit belegt","Windows GetPerformanceInfo: zugesicherter virtueller Speicher.",advanced:true),
            new SensorChoice(WindowsReading.CommitLimit,"Commit-Limit","Windows GetPerformanceInfo: aktuelles systemweites Limit für zugesicherten Speicher.",advanced:true)
        },
        new[]{
            new SensorChoice(Board,"Systemtemperatur",BoardNotes),
            new SensorChoice(Board+5,"Chipsatztemperatur",BoardNotes),
            new SensorChoice(Board+4,"VRM-Temperatur",BoardNotes),
            new SensorChoice(Board+1,"SoC-VRM-Temperatur",BoardNotes),
            new SensorChoice(GigabyteSensors.UnmappedTemperatureSource,"Temperatur 3 (Altbestand)","Gigabyte-Sensordienst (WMI): Temperaturwert ohne bestätigte Zuordnung.",existingOnly:true)
        },
        new[]{
            new SensorChoice(WindowsReading.VolumePercent,"Belegung (%)",VolumeNotes),
            new SensorChoice(WindowsReading.VolumeFree,"Freier Speicher",VolumeNotes),
            new SensorChoice(WindowsReading.DiskRead,"Leserate",DiskNotes),
            new SensorChoice(WindowsReading.DiskWrite,"Schreibrate",DiskNotes),
            new SensorChoice(WindowsReading.VolumeTotal,"Gesamtspeicher",VolumeNotes,advanced:true),
            new SensorChoice(WindowsReading.VolumeUsed,"Belegter Speicher (Altbestand)",VolumeNotes,existingOnly:true)
        },
        new[]{
            new SensorChoice(WindowsReading.NetReceive,"Downloadrate",NetNotes),
            new SensorChoice(WindowsReading.NetSend,"Uploadrate",NetNotes)
        },
        new[]{
            new SensorChoice(WindowsReading.Uptime,"Systemlaufzeit","Windows GetTickCount64: Zeit seit dem Systemstart, in Tagen und Stunden:Minuten:Sekunden.")
        }
    };

    internal static bool IsAvailable(int id,int board,int nvidia,int performance)
    {
        if(id>=Gpu)return (performance&(1<<(id-Gpu)))!=0;
        if(id==GigabyteSensors.PackagePowerSource || ThemeDesign.IsBoardSource(id))return (board&ThemeDesign.ServiceSourceFlag(id))!=0;
        return id<Nvidia || id>=WindowsReading.FirstSource || (nvidia&ThemeDesign.SensorFlag(id))!=0;
    }
}
