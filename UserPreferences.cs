using System;
using System.IO;

internal enum WindowTheme : byte { System, Light, Dark }

internal sealed class UserPreferences
{
    private static readonly string PathName = Path.Combine(ImageSelection.Folder, "settings.bin");
    private const int LegacyFormat = 0x31535254; // TRS1
    private const int PreviousFormat = 0x32535254; // TRS2
    private const int Format = 0x33535254; // TRS3
    private const int ExtendedFormat = 0x34535254; // TRS4, signed positions
    private const int SensorFormat = 0x35535254; // TRS5, signed positions and sensor targets
    internal readonly WindowTheme Theme;
    internal readonly bool Preview;
    internal readonly bool Crop;
    internal readonly int Overlay;
    internal readonly OverlayLayout Layout;
    internal readonly ThemeDesign Design;

    internal UserPreferences(WindowTheme theme, bool preview, bool crop, int overlay, OverlayLayout layout = null, ThemeDesign design = null)
    {
        Theme = theme;
        Preview = preview;
        Crop = crop;
        Overlay = overlay;
        Layout = layout ?? OverlayLayout.Default;
        Design = design ?? ThemeDesign.Migrate(overlay,Layout);
    }

    internal static UserPreferences Load(string path = null, Func<int> legacy = null)
    {
        try
        {
            using (var input = new BinaryReader(new FileStream(path ?? PathName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)))
            {
                long length = input.BaseStream.Length;
                if (length >= 10 && length <= ThemeDesign.AssetBudget + 65536)
                {
                    var loaded=Read(input);
                    if(input.BaseStream.Position==length)return loaded;
                }
            }
        }
        catch (IOException) { }
        catch (InvalidDataException) { }
        catch (FormatException) { }
        catch (ArgumentException) { }
        catch (UnauthorizedAccessException) { }
        return new UserPreferences(WindowTheme.System, true, false, legacy == null ? ImageSelection.LoadOverlay() : legacy());
    }

    internal void Save(string path = null)
    {
        ImageSelection.WriteAtomically(path ?? PathName,Write);
    }

    internal static UserPreferences Read(BinaryReader input)
    {
        int format=input.ReadInt32();
        var theme=(WindowTheme)input.ReadByte();
        int flags=input.ReadByte(), overlay=input.ReadInt32();
        if(theme>WindowTheme.Dark || flags>3 || !OverlayControl.ValidOptions(overlay))throw new InvalidDataException("Ungültige Einstellungen.");
        OverlayLayout layout;
        switch(format)
        {
            case SensorFormat:case ExtendedFormat:case Format:case PreviousFormat: layout=OverlayLayout.Read(input);break;
            case LegacyFormat:layout=OverlayLayout.Default;break;
            default:throw new InvalidDataException("Unbekanntes Einstellungsformat.");
        }
        var design=format==SensorFormat || format==ExtendedFormat || format==Format?
            ThemeDesign.Read(input,format!=Format,format==SensorFormat):null;
        return new UserPreferences(theme,(flags&1)!=0,(flags&2)!=0,overlay,layout,design);
    }

    internal void Write(BinaryWriter writer)
    {
        bool targets=Design.HasWindowsSources;
        writer.Write(targets?SensorFormat:Design.NeedsExtendedGeometry?ExtendedFormat:Format);
        writer.Write((byte)Theme);
        writer.Write((byte)((Preview?1:0)|(Crop?2:0)));
        writer.Write(Overlay);
        Layout.Write(writer);
        Design.Write(writer,targets);
    }
}
