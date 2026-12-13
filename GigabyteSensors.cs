using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal static class GigabyteSensors
{
    internal const int Count=6;
    internal const int FirstSource=4;
    internal const int FlagShift=10;
    internal const int Flags=((1<<Count)-1)<<FlagShift;
    internal const int PackagePowerFlag=1<<30;
    internal const int ServiceFlags=Flags|PackagePowerFlag;
    internal const int PackagePowerSource=WindowsReading.NetReceive+1;
    internal const int UnmappedTemperatureSource=FirstSource+3;
    internal const string ServiceName="TRCCMiniSensor";
    private const string Pipe=@"\\.\pipe\TRCCMini.Sensor.v1";
    private const string FileName="TRCCMiniSensor.exe";
    private const string InstallArgument="--sensor-service-install", RemoveArgument="--sensor-service-remove";
    private const uint Running=4, Stopped=1;
    private static readonly SecurityIdentifier SystemSid=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
    private static readonly SecurityIdentifier AdminSid=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
    private static readonly SecurityIdentifier UsersSid=new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid,null);
    internal static readonly bool CompatibleBoard=ReadBoard();
    private static int server, available;
    internal static int AvailableFlags { get { return Volatile.Read(ref available); } }

    private static bool ReadBoard()
    {
        try
        {
            using(var bios=Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS"))
                return bios!=null && String.Equals(bios.GetValue("BaseBoardManufacturer") as string,"Gigabyte Technology Co., Ltd.",StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(bios.GetValue("BaseBoardProduct") as string,"B550M X AORUS ELITE WIFI7",StringComparison.OrdinalIgnoreCase);
        }
        catch(System.Security.SecurityException){return false;}
        catch(UnauthorizedAccessException){return false;}
        catch(IOException){return false;}
    }

    internal static string Probe(out bool installed)
    {
        ServiceStatus state;
        installed=Installed(out state);
        Volatile.Write(ref server,state.State==Running?(int)state.ProcessId:0);
        byte outcome=2;
        ulong readings;
        int power=-2;
        bool connected=CompatibleBoard && state.State==Running &&
            (Exchange(2,0,3000,out outcome,out readings,out power) ||
             Exchange(1,0,3000,out outcome,out readings,out power));
        bool ready=connected && outcome==0;
        bool powerReady=connected && power!=-2;
        Volatile.Write(ref available,(ready?Flags:0)|(powerReady?PackagePowerFlag:0));
        if(!CompatibleBoard)return "Mainboard nicht unterstützt";
        if(!installed)return "Nicht installiert";
        if(ready)return powerReady?"Bereit · 6 Temperaturen und CPU-Paketleistung":"Bereit · 6 Temperatursensoren";
        if(powerReady)return "Bereit · CPU-Paketleistung";
        if(state.State!=Running)return "Installiert · Dienst gestoppt";
        return outcome==1?"Installiert · Schnittstelle fehlt":"Installiert · Antwort ausstehend";
    }

    internal static ulong Sample(int options,out int power)
    {
        power=-1;
        int needed=options&AvailableFlags;
        int mask=(needed&Flags)>>FlagShift;
        bool wantsPower=(needed&PackagePowerFlag)!=0;
        if(mask==0 && !wantsPower)return 0;
        byte outcome;
        ulong values;
        int result;
        if(!Exchange(wantsPower?(byte)2:(byte)1,(byte)(mask|(wantsPower?0x40:0)),3000,
            out outcome,out values,out result))return 0;
        if(wantsPower && result>=0)power=result;
        return outcome==0?values:0;
    }

    private static unsafe bool Exchange(byte version,byte mask,int timeout,out byte outcome,out ulong readings,out int power)
    {
        outcome=2;readings=0;power=-2;
        // Specific pipe rights exclude FILE_CREATE_PIPE_INSTANCE. Identification prevents impersonation.
        using(var pipe=ConnectPipe())
        {
            if(pipe.IsInvalid)return false;
            uint pid;
            if(!GetNamedPipeServerProcessId(pipe,out pid) || pid==0)return false;
            if(pid!=(uint)Volatile.Read(ref server))
            {
                ServiceStatus state;
                if(!Installed(out state) || state.State!=Running || state.ProcessId!=pid)return false;
                Volatile.Write(ref server,(int)pid);
            }
            uint mode=2;
            if(!SetNamedPipeHandleState(pipe,ref mode,IntPtr.Zero,IntPtr.Zero))return false;
            using(var completed=new EventWaitHandle(false,EventResetMode.ManualReset))
            {
                var io=new NativeOverlapped{EventHandle=completed.SafeWaitHandle.DangerousGetHandle()};
                byte* request=stackalloc byte[4];
                request[0]=(byte)'T';request[1]=(byte)'G';request[2]=version;request[3]=mask;
                uint expected=version==2?14u:11u;
                byte* reply=stackalloc byte[14];
                uint read;
                if(!TransactNamedPipe(pipe,request,4,reply,expected,out read,&io))
                {
                    if(Marshal.GetLastWin32Error()!=997)return false;
                    if(!completed.WaitOne(timeout))
                    {
                        CancelIoEx(pipe,&io);
                        GetOverlappedResult(pipe,&io,out read,true);
                        return false;
                    }
                    if(!GetOverlappedResult(pipe,&io,out read,false))return false;
                }
                if(read!=expected || reply[0]!='T' || reply[1]!='G' || reply[2]!=version || reply[3]>2 ||
                    (reply[4]&~(mask&0x3f))!=0 || (version==2 && (reply[11]>2 || ((mask&0x40)==0 && reply[11]==2))))
                    return false;
                outcome=reply[3];
                readings=(ulong)reply[4]<<48;
                for(int i=0;i<Count;i++)
                    if((reply[4]&(1<<i))!=0)readings|=(ulong)reply[5+i]<<(8*i);
                if(version==2 && reply[11]!=0)power=reply[11]==2?reply[12]|reply[13]<<8:-1;
                return true;
            }
        }
    }

    private static SafeFileHandle ConnectPipe()
    {
        var pipe=OpenPipe(Pipe,0x00100183,0,IntPtr.Zero,3,0x40110000,IntPtr.Zero);
        if(!pipe.IsInvalid || Marshal.GetLastWin32Error()!=231 || !WaitNamedPipe(Pipe,150))return pipe;
        pipe.Dispose();
        return OpenPipe(Pipe,0x00100183,0,IntPtr.Zero,3,0x40110000,IntPtr.Zero);
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern bool WaitNamedPipe(string path,uint timeout);
    [DllImport("kernel32.dll",EntryPoint="OpenProcess")]
    private static extern SafeWaitHandle OpenServiceProcess(uint access,bool inherit,uint id);
    [DllImport("kernel32.dll",EntryPoint="WaitForSingleObject")]
    private static extern uint WaitForServiceProcess(SafeWaitHandle process,uint timeout);

    internal static bool Installed(out ServiceStatus info)
    {
        info=default(ServiceStatus);
        using(var manager=OpenSCManager(null,null,1))
        {
            if(manager.IsInvalid)return false;
            using(var service=OpenService(manager,ServiceName,4))
                return !service.IsInvalid && ReadStatus(service,out info);
        }
    }

    internal static Process RequestManagement(bool install)
    {
        string file=typeof(GigabyteSensors).Assembly.Location;
        return Process.Start(new ProcessStartInfo(file,install?InstallArgument:RemoveArgument){
            Verb="runas",UseShellExecute=true,WorkingDirectory=Environment.SystemDirectory,
            WindowStyle=ProcessWindowStyle.Hidden
        });
    }

    internal static bool Manage(string[] args)
    {
        if(args.Length!=1 || (args[0]!=InstallArgument && args[0]!=RemoveArgument))return false;
        try
        {
            using(var identity=WindowsIdentity.GetCurrent())
                if(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                {Environment.ExitCode=5;return true;}
            string directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"TRCC Mini Sensor Service");
            if(args[0]==InstallArgument)Install(directory);else Remove(directory);
            Environment.ExitCode=0;
        }
        catch(Win32Exception e){Environment.ExitCode=e.NativeErrorCode==0?1:e.NativeErrorCode;}
        catch(UnauthorizedAccessException){Environment.ExitCode=5;}
        catch(IOException){Environment.ExitCode=3;}
        catch(Exception){Environment.ExitCode=1;}
        return true;
    }

    private static bool PrivilegedOwner(FileSystemSecurity security)
    {
        var owner=(SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier));
        return owner.Equals(AdminSid) || owner.Equals(SystemSid);
    }

    private static bool TrustedDirectory(string path)
    {
        return Directory.Exists(path) && (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0 &&
            PrivilegedOwner(Directory.GetAccessControl(path,AccessControlSections.Owner));
    }

    private static void Install(string directory)
    {
        if(!CompatibleBoard)throw new Win32Exception(50);
        using(var manager=OpenSCManager(null,null,3))
        {
            Check(!manager.IsInvalid);
            using(var existing=OpenService(manager,ServiceName,4))
            { if(!existing.IsInvalid || Marshal.GetLastWin32Error()!=1060)throw new Win32Exception(1073); }

            var security=new DirectorySecurity();
            security.SetOwner(AdminSid);
            security.SetAccessRuleProtection(true,false);
            foreach(var principal in new[]{SystemSid,AdminSid,UsersSid})
                security.AddAccessRule(new FileSystemAccessRule(principal,principal.Equals(UsersSid)?FileSystemRights.ReadAndExecute:FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
            if(Directory.Exists(directory))
            {
                if(!TrustedDirectory(directory))throw new UnauthorizedAccessException();
                Directory.SetAccessControl(directory,security);
            }
            else Directory.CreateDirectory(directory,security);

            string path=Path.Combine(directory,FileName);
            // A previous incomplete install may have left an executable. Replace only an ordinary protected file.
            if(File.Exists(path))
            {
                if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0 ||
                    !PrivilegedOwner(File.GetAccessControl(path,AccessControlSections.Owner)))throw new UnauthorizedAccessException();
            }
            ImageSelection.WriteAtomically(path,w=>
            {
                using(var payload=typeof(GigabyteSensors).Assembly.GetManifestResourceStream("TRCCMini.SensorService"))
                {
                    if(payload==null)throw new InvalidDataException("Sensor-Dienst fehlt im Paket.");
                    payload.CopyTo(w.BaseStream);
                }
            });
            var binarySecurity=new FileSecurity();
            binarySecurity.SetOwner(AdminSid);
            binarySecurity.SetAccessRuleProtection(true,false);
            foreach(var principal in new[]{SystemSid,AdminSid,UsersSid})
                binarySecurity.AddAccessRule(new FileSystemAccessRule(principal,principal.Equals(UsersSid)?FileSystemRights.ReadAndExecute:FileSystemRights.FullControl,
                    AccessControlType.Allow));
            File.SetAccessControl(path,binarySecurity);

            using(var service=CreateService(manager,ServiceName,"TRCC Mini Gigabyte Sensor",0xF01FF,0x10,2,1,
                Quote(path),null,IntPtr.Zero,null,null,null))
            {
                Check(!service.IsInvalid);
                try
                {
                    var dacl=new RawSecurityDescriptor("D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;LC;;;IU)");
                    byte[] descriptor=new byte[dacl.BinaryLength];
                    dacl.GetBinaryForm(descriptor,0);
                    Check(SetServiceObjectSecurity(service,4,descriptor));
                    IntPtr privileges=Marshal.StringToHGlobalUni("SeChangeNotifyPrivilege\0\0");
                    try { Check(ChangeServiceConfig2(service,6,ref privileges)); }
                    finally { Marshal.FreeHGlobal(privileges); }
                    Check(StartService(service,0,IntPtr.Zero));
                    WaitState(service,Running);
                }
                catch
                {
                    ServiceStatus status;
                    if(ReadStatus(service,out status) && status.State!=Stopped)
                    {
                        ControlService(service,1,out status);
                        try{WaitState(service,Stopped);}catch(Win32Exception){}
                    }
                    DeleteService(service);
                    throw;
                }
            }
        }
    }

    private static void Remove(string directory)
    {
        string path=Path.Combine(directory,FileName);
        using(var manager=OpenSCManager(null,null,1))
        {
            Check(!manager.IsInvalid);
            using(var service=OpenService(manager,ServiceName,0x10025))
            {
                if(!service.IsInvalid)
                {
                    if(!TrustedDirectory(directory) || !ExpectedPath(service,path))throw new UnauthorizedAccessException();
                    ServiceStatus status;
                    Check(ReadStatus(service,out status));
                    using(var process=status.ProcessId==0?null:OpenServiceProcess(0x100000,false,status.ProcessId))
                    {
                        if(status.State!=Stopped && status.State!=3)
                        {
                            if(!ControlService(service,1,out status) && Marshal.GetLastWin32Error()!=1062)Check(false);
                        }
                        WaitState(service,Stopped);
                        if(process!=null && !process.IsInvalid && WaitForServiceProcess(process,3000)==258)
                            throw new Win32Exception(1460);
                        Check(DeleteService(service));
                    }
                }
                else if(Marshal.GetLastWin32Error()!=1060)Check(false);
            }
        }
        if(!Directory.Exists(directory))return;
        if(!TrustedDirectory(directory))throw new UnauthorizedAccessException();
        if(File.Exists(path))
        {
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new UnauthorizedAccessException();
            File.Delete(path);
        }
        if(Directory.GetFileSystemEntries(directory).Length==0)Directory.Delete(directory);
    }

    private static bool ExpectedPath(ServiceHandle service,string path)
    {
        int bytes;
        QueryServiceConfig(service,IntPtr.Zero,0,out bytes);
        if(bytes<=0 || bytes>65536)return false;
        IntPtr memory=Marshal.AllocHGlobal(bytes);
        try
        {
            if(!QueryServiceConfig(service,memory,bytes,out bytes))return false;
            var config=(ServiceConfig)Marshal.PtrToStructure(memory,typeof(ServiceConfig));
            return config.Type==0x10 && String.Equals(Marshal.PtrToStringUni(config.Path),Quote(path),StringComparison.OrdinalIgnoreCase);
        }
        finally { Marshal.FreeHGlobal(memory); }
    }

    private static string Quote(string path){return "\""+path+"\"";}
    private static void WaitState(ServiceHandle service,uint expect)
    {
        var time=Stopwatch.StartNew();
        do
        {
            ServiceStatus status;
            Check(ReadStatus(service,out status));
            if(status.State==expect)return;
            if(expect==Running && status.State==Stopped)throw new Win32Exception((int)(status.Error==0?1067:status.Error));
            Thread.Sleep(80);
        }while(time.ElapsedMilliseconds<6000);
        throw new Win32Exception(1460);
    }

    private static bool ReadStatus(ServiceHandle handle,out ServiceStatus state)
    {
        int bytes;
        return QueryServiceStatusEx(handle,0,out state,Marshal.SizeOf(typeof(ServiceStatus)),out bytes);
    }
    private static void Check(bool success){if(!success)throw new Win32Exception(Marshal.GetLastWin32Error());}

    internal struct ServiceStatus { internal uint Type,State,Controls,Error,SpecificError,Checkpoint,WaitHint,ProcessId,Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceConfig { internal uint Type,Start,Error; internal IntPtr Path,Group; internal uint Tag; internal IntPtr Dependencies,Account,DisplayName; }
    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    { private ServiceHandle():base(true){} protected override bool ReleaseHandle(){return CloseServiceHandle(handle);} }

    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern ServiceHandle OpenSCManager(string machine,string db,uint access);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern ServiceHandle OpenService(ServiceHandle manager,string name,uint access);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern ServiceHandle CreateService(ServiceHandle manager,string name,string display,uint access,uint type,uint start,uint error,string path,string group,IntPtr tag,string dependencies,string account,string password);
    [DllImport("advapi32.dll",SetLastError=true)] private static extern bool CloseServiceHandle(IntPtr service);
    [DllImport("advapi32.dll",SetLastError=true)] private static extern bool QueryServiceStatusEx(ServiceHandle service,int level,out ServiceStatus status,int bytes,out int used);
    [DllImport("advapi32.dll",SetLastError=true,CharSet=CharSet.Unicode)] private static extern bool QueryServiceConfig(ServiceHandle service,IntPtr buffer,int bytes,out int used);
    [DllImport("advapi32.dll",SetLastError=true)] private static extern bool SetServiceObjectSecurity(ServiceHandle service,uint info,byte[] descriptor);
    [DllImport("advapi32.dll",SetLastError=true,CharSet=CharSet.Unicode)] private static extern bool ChangeServiceConfig2(ServiceHandle service,int level,ref IntPtr info);
    [DllImport("advapi32.dll",SetLastError=true,CharSet=CharSet.Unicode)] private static extern bool StartService(ServiceHandle service,int argc,IntPtr argv);
    [DllImport("advapi32.dll",SetLastError=true)] private static extern bool ControlService(ServiceHandle service,uint code,out ServiceStatus status);
    [DllImport("advapi32.dll",SetLastError=true)] private static extern bool DeleteService(ServiceHandle service);

    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafeFileHandle OpenPipe(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool GetNamedPipeServerProcessId(SafeFileHandle pipe,out uint pid);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool SetNamedPipeHandleState(SafeFileHandle pipe,ref uint mode,IntPtr max,IntPtr timeout);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern unsafe bool TransactNamedPipe(SafeFileHandle pipe,byte* input,uint incoming,byte* output,uint outgoing,out uint read,NativeOverlapped* io);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern unsafe bool CancelIoEx(SafeFileHandle pipe,NativeOverlapped* io);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern unsafe bool GetOverlappedResult(SafeFileHandle pipe,NativeOverlapped* io,out uint read,bool wait);
}
