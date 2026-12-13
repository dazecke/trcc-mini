using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

internal sealed class ProfileState
{
    internal readonly Guid Id;
    internal readonly string Medium;
    internal readonly UserPreferences Preferences;
    internal readonly int Fps,Brightness;

    internal ProfileState(Guid id,string medium,UserPreferences preferences,int fps,int brightness)
    { Id=id; Medium=medium; Preferences=preferences; Fps=fps; Brightness=brightness; }

    internal ProfileState With(Guid id,string medium,UserPreferences preferences,int fps,int brightness)
    { return new ProfileState(id,medium,preferences,fps,brightness); }
}

internal sealed class ProfileStore
{
    private const int LegacyFormat=0x31465250, Format=0x32465250;
    private const int MaxThumbnail=256*1024;
    private readonly string root;
    internal ProfileStore(string directory){root=directory;}
    private string Workspace { get { return Path.Combine(root,"current.bin"); } }
    private string Blob(string key){return Path.Combine(root,"media",key+".bin");}
    private string Metadata(Guid id){return Path.Combine(root,id.ToString("N")+".profile");}
    private string LegacyThumbnail(Guid id){return Path.Combine(root,id.ToString("N")+".png");}

    internal sealed class Entry
    {
        internal readonly Guid Id;
        internal readonly string Name, Medium;
        internal Entry(Guid id,string name,string medium){Id=id;Name=name;Medium=medium;}
    }

    internal List<Entry> List()
    {
        var profiles=new List<Entry>();
        if(!Directory.Exists(root))return profiles;
        foreach(string file in Directory.EnumerateFiles(root,"*.profile"))
        {
            Guid id;
            if(!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file),"N",out id))continue;
            try
            {
                using(var input=Open(file))
                {
                    bool embedded;
                    string name=ReadHeader(input,out embedded);
                    profiles.Add(new Entry(id,name,ReadMedium(input)));
                }
            }
            catch(IOException) { }
            catch(InvalidDataException) { }
            catch(FormatException) { }
        }
        profiles.Sort((a,b)=>StringComparer.CurrentCultureIgnoreCase.Compare(a.Name,b.Name));
        return profiles;
    }

    internal ProfileState Load(Guid id)
    {
        using(var input=Open(Metadata(id)))
        {
            bool embedded;
            ReadHeader(input,out embedded);
            return ReadState(id,input,embedded);
        }
    }

    internal Entry GetEntry(Guid id)
    {
        using(var input=Open(Metadata(id)))
        {
            bool embedded;
            return new Entry(id,ReadHeader(input,out embedded),ReadMedium(input));
        }
    }

    internal byte[] ReadThumbnail(Guid id)
    {
        using(var input=Open(Metadata(id)))
        {
            bool embedded;
            ReadHeader(input,out embedded);
            if(embedded)
            {
                long first=input.BaseStream.Position;
                long offset=ThumbnailOffset(input);
                if(offset<first)throw new InvalidDataException("Ungültiges Profilvorschaubild.");
                input.BaseStream.Position=offset;
                return input.ReadBytes((int)(input.BaseStream.Length-4-offset));
            }
        }
        string path=LegacyThumbnail(id);
        using(var file=File.OpenRead(path))
        {
            if(file.Length>MaxThumbnail)throw new InvalidDataException("Profilvorschaubild ist zu groß.");
            using(var input=new BinaryReader(file))return input.ReadBytes((int)file.Length);
        }
    }

    internal static byte[] Fingerprint(ProfileState state)
    {
        using(var hash=SHA256.Create())
        {
            using(var stream=new CryptoStream(Stream.Null,hash,CryptoStreamMode.Write))
            using(var writer=new BinaryWriter(stream))WriteState(writer,state);
            return hash.Hash;
        }
    }

    internal ProfileState LoadWorkspace()
    {
        try
        {
            using(var input=Open(Workspace))
            {
                string id=input.ReadString();
                Guid parsed;
                if(!Guid.TryParseExact(id,"N",out parsed))throw new InvalidDataException("Ungültiges aktives Profil.");
                return ReadState(parsed,input);
            }
        }
        catch(FileNotFoundException){return null;}
        catch(DirectoryNotFoundException){return null;}
    }

    internal void SaveWorkspace(ProfileState state,CancellationToken stop=default(CancellationToken))
    {
        WriteProfileFile(Workspace,w=>{w.Write(state.Id.ToString("N"));WriteState(w,state);},stop);
    }

    internal void Save(string name,ProfileState state,PreparedFrame frame,CancellationToken stop,bool overwrite=false)
    {
        ValidateName(name);
        if(overwrite)
        {
            if(GetEntry(state.Id).Name!=name)throw new InvalidOperationException("Der Profilname hat sich geändert. Bitte erneut speichern.");
        }
        else
        {
            EnsureUniqueName(name,Guid.Empty);
            if(File.Exists(Metadata(state.Id)))throw new InvalidOperationException("Das Profil existiert bereits.");
        }
        using(var image=new MemoryStream())
        {
            ProfileThumbnail.Write(image,frame,state.Preferences,DateTime.Now,HardwareReading.Unavailable);
            WriteProfile(state,name,image.ToArray(),stop);
        }
        DeleteIfPossible(LegacyThumbnail(state.Id));
    }

    internal void Rename(Guid id,string name)
    {
        ValidateName(name);
        EnsureUniqueName(name,id);
        WriteProfile(Load(id),name,ReadThumbnail(id),CancellationToken.None);
        DeleteIfPossible(LegacyThumbnail(id));
    }

    internal ProfileState Duplicate(Guid id,string name)
    {
        ValidateName(name);
        EnsureUniqueName(name,Guid.Empty);
        var original=Load(id);
        var copy=original.With(Guid.NewGuid(),original.Medium,original.Preferences,original.Fps,original.Brightness);
        WriteProfile(copy,name,ReadThumbnail(id),CancellationToken.None);
        return copy;
    }

    internal void Delete(Entry entry,string activeMedium)
    {
        File.Delete(Metadata(entry.Id));
        DeleteIfPossible(LegacyThumbnail(entry.Id));
        ReleaseMedium(entry.Medium,activeMedium);
    }

    internal void ReleaseMedium(string key,string activeMedium)
    {
        if(String.IsNullOrEmpty(key) || StarterProfiles.IsMedium(key) || key==activeMedium)return;
        try {if(!List().Exists(e=>e.Medium==key))DeleteIfPossible(Blob(key));}
        catch(IOException){}catch(UnauthorizedAccessException){}
    }

    internal PreparedMedia LoadMedia(string key,bool animated,int brightness,CancellationToken stop=default(CancellationToken))
    {
        if(key==null)return ImageSelection.LoadMedia(animated,brightness:brightness,stop:stop);
        if(key=="")return ImageSelection.Still(ImageSelection.DefaultImage(),brightness);
        if(StarterProfiles.IsMedium(key))
        {
            var ready=ImageSelection.Still(StarterProfiles.Backdrop(key),brightness);
            return new PreparedMedia(false,ready.Frames,ready.Ends,1,ready.Bytes,sourceName:"Starter-Hintergrund",sourceType:"JPEG");
        }
        ValidateMedium(key);
        return ImageSelection.LoadMedia(animated,Blob(key),brightness,stop);
    }

    internal string Snapshot(string current,bool useDefault,CancellationToken stop)
    {
        if(useDefault)return "";
        if(current!=null)return current;
        string personal=ImageSelection.PersonalMediaPath;
        if(File.Exists(personal))return StoreFile(personal,stop);
        byte[] legacy;
        try { legacy=ImageSelection.LoadLegacy(); }
        catch(FileNotFoundException){return "";}
        catch(DirectoryNotFoundException){return "";}
        Directory.CreateDirectory(root);
        string staged=Path.Combine(root,Guid.NewGuid().ToString("N")+".capture");
        try
        {
            ImageSelection.SaveMedia(ImageSelection.Still(legacy),staged,stop);
            return StoreFile(staged,stop,true);
        }
        finally {DeleteIfPossible(staged);}
    }

    internal Tuple<PreparedMedia,string> ImportSnapshot(string path,bool crop,CancellationToken stop,int videoFps,int brightness,
        OverlayControl.Settings overlay,Action<int> progress)
    {
        Directory.CreateDirectory(root);
        string staged=Path.Combine(root,Guid.NewGuid().ToString("N")+".capture");
        try
        {
            var ready=ImageSelection.Import(path,stop,crop,staged,deferAnimation:true,videoFps:videoFps,brightness:brightness,
                overlay:overlay,progress:progress);
            return Tuple.Create(ready,StoreFile(staged,stop,true));
        }
        finally {DeleteIfPossible(staged);}
    }

    private string StoreFile(string path,CancellationToken stop,bool staged=false)
    {
        string key,target;
        using(var stream=File.OpenRead(path))
        using(var hash=SHA256.Create())
        {
            key=BitConverter.ToString(hash.ComputeHash(stream)).Replace("-","");
            stop.ThrowIfCancellationRequested();
            target=Blob(key);
            if(File.Exists(target))return key;
            if(!staged)
            {
                stream.Position=0;
                ImageSelection.WriteAtomically(target,w=>{
                    var buffer=new byte[65536];
                    int length;
                    while((length=stream.Read(buffer,0,buffer.Length))!=0)
                    {
                        stop.ThrowIfCancellationRequested();
                        w.Write(buffer,0,length);
                    }
                },stop);
                return key;
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target));
        stop.ThrowIfCancellationRequested();
        try { File.Move(path,target); }
        catch(IOException) { if(!File.Exists(target))throw; }
        return key;
    }

    internal void EnsureStarters()
    {
        string seeded=Path.Combine(root,"starters.bin");
        if(File.Exists(seeded))return;
        foreach(var starter in StarterProfiles.All())
        {
            if(File.Exists(Metadata(starter.Item1.Id)))continue;
            using(var image=StarterProfiles.Asset(starter.Item2+".png"))
            using(var buffer=new MemoryStream())
            {
                image.CopyTo(buffer);
                WriteProfile(starter.Item1,starter.Item2,buffer.ToArray(),CancellationToken.None);
            }
        }
        ImageSelection.WriteAtomically(seeded,w=>w.Write((byte)1));
    }

    private void WriteProfile(ProfileState state,string name,byte[] thumbnail,CancellationToken stop)
    {
        if(thumbnail.Length==0 || thumbnail.Length>MaxThumbnail)throw new InvalidDataException("Ungültiges Profilvorschaubild.");
        WriteProfileFile(Metadata(state.Id),w=>{
            w.Write(Format);w.Write(name);WriteState(w,state);w.Write(thumbnail);w.Write(thumbnail.Length);
        },stop);
    }

    private static void WriteProfileFile(string path,Action<BinaryWriter> write,CancellationToken stop)
    {
        for(int attempt=0;;attempt++)
        {
            try { ImageSelection.WriteAtomically(path,write,stop);return; }
            catch(IOException error)
            {
                int code=error.HResult&0xffff;
                if(attempt>=2 || (code!=32 && code!=33 && code!=1175))throw;
                if(stop.WaitHandle.WaitOne(25))stop.ThrowIfCancellationRequested();
            }
        }
    }

    private static BinaryReader Open(string path)
    {
        var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(file.Length<=ThemeDesign.AssetBudget+65536+MaxThumbnail)return new BinaryReader(file);
        file.Dispose();throw new InvalidDataException("Die Profildatei ist zu groß.");
    }

    private static string ReadHeader(BinaryReader input,out bool embedded)
    {
        int format=input.ReadInt32();
        if(format!=Format && format!=LegacyFormat)throw new InvalidDataException("Unbekanntes Profilformat.");
        embedded=format==Format;
        string name=input.ReadString();ValidateName(name);return name;
    }

    private static long ThumbnailOffset(BinaryReader input)
    {
        input.BaseStream.Seek(-4,SeekOrigin.End);
        int length=input.ReadInt32();
        if(length<=0 || length>MaxThumbnail)throw new InvalidDataException("Ungültiges Profilvorschaubild.");
        return input.BaseStream.Length-4-length;
    }

    private static string ReadMedium(BinaryReader input)
    {
        string key=input.ReadBoolean()?input.ReadString():null;
        ValidateMedium(key);
        return key;
    }

    private static ProfileState ReadState(Guid id,BinaryReader input,bool embedded=false)
    {
        string key=ReadMedium(input);
        int fps=input.ReadByte(),brightness=input.ReadByte();
        var settings=UserPreferences.Read(input);
        long dataEnd=input.BaseStream.Position;
        if((fps!=0 && fps!=5 && fps!=10 && fps!=15 && fps!=20 && fps!=24 && fps!=30) ||
            brightness<ImageSelection.MinBrightness || brightness>ImageSelection.MaxBrightness ||
            dataEnd!=(embedded?ThumbnailOffset(input):input.BaseStream.Length))throw new InvalidDataException("Ungültige Profildaten.");
        return new ProfileState(id,key,settings,fps,brightness);
    }

    private static void WriteState(BinaryWriter output,ProfileState state)
    {
        ValidateMedium(state.Medium);
        output.Write(state.Medium!=null);
        if(state.Medium!=null)output.Write(state.Medium);
        output.Write((byte)state.Fps);output.Write((byte)state.Brightness);
        state.Preferences.Write(output);
    }

    private static void ValidateName(string name)
    {
        if(String.IsNullOrWhiteSpace(name) || name.Length>52)throw new InvalidDataException("Profilnamen dürfen höchstens 52 Zeichen haben.");
    }

    private void EnsureUniqueName(string name,Guid except)
    {
        if(List().Exists(e=>e.Id!=except && StringComparer.OrdinalIgnoreCase.Equals(e.Name,name)))
            throw new InvalidOperationException("Der Profilname „"+name+"“ ist bereits vergeben.");
    }

    private static void ValidateMedium(string key)
    {
        if(String.IsNullOrEmpty(key) || StarterProfiles.IsMedium(key))return;
        if(key.Length!=64)throw new InvalidDataException("Ungültige Medienreferenz.");
        foreach(char c in key)if(!Uri.IsHexDigit(c))throw new InvalidDataException("Ungültige Medienreferenz.");
    }

    private static void DeleteIfPossible(string path)
    {
        try{File.Delete(path);}catch(IOException){}catch(UnauthorizedAccessException){}
    }
}

internal static class ProfileThumbnail
{
    internal static void Write(Stream output,PreparedFrame frame,UserPreferences settings,DateTime now,HardwareReading reading)
    {
        Bitmap bitmap=null;
        try
        {
            byte[] jpeg=new byte[frame.Bytes-64];LcdPreview.CopyJpeg(frame,jpeg,jpeg.Length);
            LcdPreview.DrawGdi(jpeg,jpeg.Length,96,ref bitmap);
            using(var g=Graphics.FromImage(bitmap))
            {
                g.ScaleTransform(bitmap.Width/480f,bitmap.Height/854f);
                if(settings.Design.Legacy)
                {
                    using(var layers=new OverlayLayers())
                    {
                        layers.Update(now,settings.Overlay,reading,null,settings.Layout);
                        layers.PaintPortrait(g);
                    }
                }
                else using(var scene=new ThemeScene(true))
                {
                    scene.Update(settings.Design,now,reading,null,ThemeScene.ResourceLimit);
                    scene.Paint(g);
                }
            }
            bitmap.Save(output,ImageFormat.Png);
        }
        finally {if(bitmap!=null)bitmap.Dispose();}
    }
}
