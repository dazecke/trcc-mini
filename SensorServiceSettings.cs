using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class MiniWindow
{
    private readonly Label sensorServiceStatus=TextLine("Sensor-Dienst");
    private Button installSensorService,removeSensorService;
    private bool checkingSensorService,managingSensorService,sensorServiceInstalled;

    private void BuildSensorServiceSettings(TableLayoutPanel options)
    {
        if(!GigabyteSensors.CompatibleBoard)return;
        installSensorService=ActionButton("Sensor-Dienst installieren",()=>ManageSensors(true));
        removeSensorService=ActionButton("Sensor-Dienst deinstallieren",()=>ManageSensors(false));
        installSensorService.Enabled=removeSensorService.Enabled=false;
        installSensorService.Visible=removeSensorService.Visible=false;
        StackRow(options,sensorServiceStatus,true);
        StackRow(options,installSensorService);
        StackRow(options,removeSensorService);
    }

    private async Task RefreshSensorService()
    {
        if(!GigabyteSensors.CompatibleBoard || checkingSensorService || closing)return;
        checkingSensorService=true;
        int priorFlags=GigabyteSensors.AvailableFlags;
        string state;
        try
        {
            var result=await Task.Run(()=>
            {
                bool installed;
                return Tuple.Create(GigabyteSensors.Probe(out installed),installed);
            });
            if(closing || IsDisposed)return;
            sensorServiceInstalled=result.Item2;
            state=result.Item1;
        }
        catch(Exception error){state="Abfrage fehlgeschlagen. "+error.Message;}
        finally {checkingSensorService=false;}
        if(closing || IsDisposed)return;
        sensorServiceStatus.Text="Sensor-Dienst · "+state;
        if(overlayControl!=null)overlayControl.RefreshSensors();
        if(priorFlags!=GigabyteSensors.AvailableFlags)
            WhenEditorChoicesClosed(()=>
            {
                if(closing || selectedTab!=1 || draft==null || !Visible || WindowState==FormWindowState.Minimized)return;
                ShowProperties();
                previewSurface.Invalidate();
            });
        UpdateSensorServiceButtons();
    }

    private void UpdateSensorServiceButtons()
    {
        if(installSensorService==null)return;
        var enabled=!closing && !checkingSensorService && !managingSensorService;
        installSensorService.Visible=!sensorServiceInstalled;
        removeSensorService.Visible=sensorServiceInstalled;
        installSensorService.Enabled=removeSensorService.Enabled=enabled;
    }

    private async void ManageSensors(bool install)
    {
        if(managingSensorService || checkingSensorService || closing)return;
        managingSensorService=true;
        UpdateSensorServiceButtons();
        string notice=null;
        try
        {
            using(var helper=GigabyteSensors.RequestManagement(install))
            {
                if(helper==null)notice="Dienstverwaltung konnte nicht gestartet werden.";
                else
                {
                    int result=await Task.Run(()=>{helper.WaitForExit();return helper.ExitCode;});
                    if(result!=0)notice="Dienstverwaltung fehlgeschlagen. "+new Win32Exception(result).Message;
                }
            }
        }
        catch(Win32Exception error)
        { notice=error.NativeErrorCode==1223?"UAC abgebrochen.":error.Message; }
        catch(Exception error){notice=error.Message;}
        finally {managingSensorService=false;}
        if(closing || IsDisposed)return;
        await RefreshSensorService();
        if(notice!=null && !closing && !IsDisposed)sensorServiceStatus.Text+=" · "+notice;
    }
}
