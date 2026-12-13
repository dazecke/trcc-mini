using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyVersion("0.6.6.6")]
[assembly: System.Reflection.AssemblyFileVersion("0.6.6.6")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

internal sealed partial class MiniWindow : Form
{
    private readonly Button choose = new SettingsButton { Text = "Medium &auswählen …", AutoSize = true };
    private readonly Button cancelImport = new SettingsButton { Text = "Import abbrechen", AutoSize = true, Enabled = false };
    private readonly Button send = new SettingsButton { Text = "&Starten", Size = new Size(110,34), AccessibleName = "Übertragung starten" };
    private readonly ComboBox fpsChoice = new SettingsCombo { DropDownStyle = ComboBoxStyle.DropDownList, Width = 222, Enabled = false };
    private static readonly int[] FrameRates = { PreparedMedia.DefaultFps, 5, 10, 15, 20, 24, 30 };
    private readonly ComboBox fitChoice = new SettingsCombo { DropDownStyle = ComboBoxStyle.DropDownList, Width = 153, AccessibleName = "Bildanpassung beim Import" };
    private readonly ComboBox sensorInterval = new SettingsCombo { DropDownStyle = ComboBoxStyle.DropDownList, Width = 137, Enabled = false };
    private static readonly int[] SensorIntervals = { 1, 5, 10, 15, 30, 60 };
    private readonly ToolStripMenuItem trayStart = new ToolStripMenuItem("Übertragung starten");
    private readonly ToolStripMenuItem trayStop = new ToolStripMenuItem("Übertragung stoppen");
    private readonly ContextMenuStrip menu = new ContextMenuStrip();
    private readonly NotifyIcon tray = new NotifyIcon();
    private TrayAppearance trayAppearance;
    private Icon windowIcon;
    private PreparedMedia selectedMedia;
    private int fps = PreparedMedia.DefaultFps;
    private int imageBrightness = 100;
    private UserPreferences preferences;
    private bool applyingPreferences;
    private LcdPreview preview;
    private bool initialPreview, displayActive;
    private PreparedMedia displayedInfo;
    private int displayedFps;
    private OverlayControl overlayControl;
    private Task preparation;
    private bool mediaImportActive;
    private CancellationTokenSource importStop;
    private Task transferCompletion;
    private CancellationTokenSource sessionStop;
    private bool restart;
    private bool enabledByUser = true;
    private bool registered;
    private bool eligible;
    private bool suspended;
    private IntPtr powerRegistration;
    private bool closing;
    private bool readyToClose;
    private string selectionStatus = "Bild wird geladen …";
    private string displayStatus = "";
    private string overlayStatus = "";

    [STAThread]
    private static void Main(string[] args)
    {
        if(GigabyteSensors.Manage(args))return;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        bool first;
        using (var instance = new Mutex(false, @"Local\TRCC-Mini-Window-v1", out first))
        {
            if (!first)
                return;
            using (var context = new ApplicationContext())
            using (var window = new MiniWindow())
            {
                window.FormClosed += (sender, e) => context.ExitThread();
                bool background = Array.IndexOf(args, "--background") >= 0;
                window.BeginInvoke(new Action(() => window.Initialize(background)));
                Application.Run(context);
            }
            HardwareSampler.CloseNvidia();
        }
    }

    private MiniWindow()
    {
        Text = "TRCC Mini";
        ShowInTaskbar = true;
        Icon = windowIcon = TrayAppearance.LoadWindowIcon();
        BuildSettings();
        preview = new LcdPreview(previewSurface, this, UpdatePreview, PreviewFramePublished);
        preview.SetViewport(previewSurface.ClientSize);
        trayStart.Click += StartImage;
        trayStop.Click += StopImage;
        menu.Items.Add("Einstellungen öffnen", null, (sender, args) => ShowSettings());
        menu.Items.Add(trayStart);
        menu.Items.Add(trayStop);
        menu.Items.Add("Beenden", null, (sender, args) => FinishClosing());
        menu.Opening += (sender, args) =>
        {
            trayStart.Enabled = !closing && eligible && preparation == null && selectedMedia != null;
            trayStop.Enabled = !closing && enabledByUser;
        };
        trayAppearance = new TrayAppearance(tray);
        tray.Text = "TRCC Mini";
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (sender, args) => ShowSettings();
        registered = SessionGate.WTSRegisterSessionNotification(Handle, 0);
        powerRegistration = SessionGate.RegisterSuspendResumeNotification(Handle, 0);
    }

    private void Initialize(bool background)
    {
        tray.Visible = true;
        UpdateEligibility(SessionGate.IsUnlockedConsole());
        BeginLoad(true);
        if (!background)
            ShowSettings();
    }

    private async void BeginLoad(bool readFps, string notice = null)
    {
        preparation = LoadSelectionAsync(eligible, readFps);
        UpdateControls();
        await preparation;
        preparation = null;
        if (notice != null)
            selectionStatus = notice;
        if (ReloadIfNeeded())
            return;
        RequestTransfer();
        UpdateControls();
    }

    private async Task LoadSelectionAsync(bool loadAnimation, bool readFps)
    {
        if (readFps)
        {
            try
            {
                profileWork=await Task.Run(()=>profileStore.LoadWorkspace());
                if(profileWork!=null && profileWork.Id!=Guid.Empty)
                    profileBaseline=await Task.Run(()=>ProfileStore.Fingerprint(profileStore.Load(profileWork.Id)));
            }
            catch (Exception error) { profileNotice.Text="Aktives Profil konnte nicht gelesen werden. "+error.Message; }
            if(profileWork==null)
            {
                fps=await Task.Run(()=>ImageSelection.LoadFps());
                imageBrightness=await Task.Run(()=>ImageSelection.LoadBrightness());
                preferences=await Task.Run(()=>UserPreferences.Load());
            }
            else
            {
                fps=profileWork.Fps;imageBrightness=profileWork.Brightness;preferences=profileWork.Preferences;
            }
            ApplyPreferences();
            RefreshProfileDirty();
        }
        Exception loadError;
        try
        {
            string medium=WorkingMedium;
            PreparedMedia loaded = await Task.Run(() => profileStore.LoadMedia(medium,loadAnimation,imageBrightness));
            selectedMedia = eligible && !closing ? loaded : loaded.WithoutFrames();
            workingUsesFallback=false;
            selectionStatus = loaded.Animated ? "Persönliche Animation geladen." : "Persönliches Bild geladen.";
            return;
        }
        catch (Exception error) { loadError = error; }
        workingUsesFallback=true;
        selectedMedia = await Task.Run(() =>
        {
            byte[] image=ImageSelection.DefaultImage();
            try { return ImageSelection.Still(image,imageBrightness); }
            catch(InvalidOperationException) { return ImageSelection.Still(image); }
        });
        selectionStatus = loadError is FileNotFoundException || loadError is DirectoryNotFoundException
            ? "Standardbild geladen."
            : "Standardbild geladen. Das persönliche Bild konnte nicht geladen werden.";
    }

    private void ChangePreferences(object sender, EventArgs args)
    {
        if (applyingPreferences || preferences == null || closing || profileOperation || themeChoice.SelectedIndex < 0 || sensorInterval.SelectedIndex < 0)
            return;
        int value = (preferences.Overlay & ~OverlayControl.IntervalMask) |
            OverlayControl.IntervalOption(SensorIntervals[sensorInterval.SelectedIndex]);
        if (fitChoice.SelectedIndex < 0) return;
        var updated = new UserPreferences((WindowTheme)themeChoice.SelectedIndex, previewChoice.Checked, fitChoice.SelectedIndex == 1, value,
            preferences.Layout,preferences.Design);
        if (value == preferences.Overlay && updated.Theme == preferences.Theme && updated.Preview == preferences.Preview &&
            updated.Crop == preferences.Crop) return;
        try
        {
            SaveDesignPreferences(updated);
            appearanceDirty |= preferences.Theme != updated.Theme;
            if (value != preferences.Overlay)
            {
                overlayStatus = "";
                if (overlayControl != null) overlayControl.SetOptions(value);
            }
            preferences = updated;
        }
        catch (Exception error)
        {
            ApplyPreferences();
            selectionStatus = "Einstellungen konnten nicht gespeichert werden. " + error.Message;
        }
        UpdateControls();
    }

    private void ApplyPreferences()
    {
        applyingPreferences = true;
        fpsChoice.SelectedIndex=Array.IndexOf(FrameRates,fps);
        SetBrightnessDraft(imageBrightness);
        int options = preferences.Overlay;
        sensorInterval.SelectedIndex = Array.IndexOf(SensorIntervals, OverlayControl.IntervalSeconds(options));
        themeChoice.SelectedIndex = (int)preferences.Theme;
        previewChoice.Checked = preferences.Preview;
        fitChoice.SelectedIndex = preferences.Crop ? 1 : 0;
        appearanceDirty = true;
        applyingPreferences = false;
    }

    private async void ShowSettings()
    {
        if (closing)
            return;
        if (WindowState == FormWindowState.Minimized) WindowState = restoreMaximized ? FormWindowState.Maximized : FormWindowState.Normal;
        Show();
        UpdateControls();
        Activate();
        await RefreshSensorService();
    }

    private void ChooseImage(object sender, EventArgs args)
    {
        using (var dialog = new OpenFileDialog())
        {
            dialog.Title = "Medium auswählen";
            dialog.Filter = "Bilder, GIFs und MP4-Videos|*.png;*.jpg;*.jpeg;*.gif;*.mp4";
            if (dialog.ShowDialog(this) != DialogResult.OK || closing)
                return;
            BeginImport(dialog.FileName);
        }
    }

    private async void BeginImport(string path)
    {
        if (closing || preparation != null || profileOperation) return;
        bool video=VideoImport.IsMp4(path);
        int rate=video?AskVideoRate():0;
        if(closing || (video && rate==0))return;
        bool crop=fitChoice.SelectedIndex==1;
        using(var stop=new CancellationTokenSource())
        {
            importStop=stop;
            mediaImportActive=true;
            try
            {
                while(!closing)
                {
                    if(importProgress.Value!=0)importProgress.Value=0;
                    var task=PrepareSelectionAsync(path,stop.Token,crop,rate);
                    preparation=task;
                    UpdateControls();
                    bool overBudget=await task;
                    if(!overBudget || rate<=5 || closing || stop.IsCancellationRequested)break;
                    rate=AskVideoRate(rate);
                    if(rate==0)break;
                }
            }
            finally
            {
                preparation=null;
                importStop=null;
                mediaImportActive=false;
                if(importProgress.Value!=0)importProgress.Value=0;
            }
        }
        ReloadIfNeeded(selectionStatus);
        UpdateControls();
    }

    private async Task<bool> PrepareSelectionAsync(string path, CancellationToken stopToken, bool cropToFill,int videoFps)
    {
        bool video=videoFps!=0;
        bool animated=video || String.Equals(Path.GetExtension(path),".gif",StringComparison.OrdinalIgnoreCase);
        string preparing=video?"MP4 wird mit "+videoFps+" FPS aufbereitet":"Medium wird aufbereitet";
        selectionStatus=preparing+" …";
        bool reporting=true;
        Action<int> report=null;
        if(animated)
        {
            IProgress<int> progress=new Progress<int>(percent=>
            {
                if(!reporting || closing || stopToken.IsCancellationRequested)return;
                UpdateImportProgress(preparing,percent);
            });
            report=progress.Report;
        }
        try
        {
            stopToken.ThrowIfCancellationRequested();
            PreparedMedia imported;
            if(animated && selectedMedia!=null && selectedMedia.Frames!=null)
            {
                selectedMedia=selectedMedia.WithoutFrames(true);
                RequestTransfer();
                if(transferCompletion!=null)await transferCompletion;
                stopToken.ThrowIfCancellationRequested();
            }
            int brightness=imageBrightness;
            var overlay=video && preferences!=null?new OverlayControl.Settings(preferences.Overlay,preferences.Layout,design:preferences.Design):null;
            if(profileWork!=null && (profileWork.Id!=Guid.Empty || video))
            {
                var snapshot=await Task.Run(()=>profileStore.ImportSnapshot(path,cropToFill,stopToken,videoFps,brightness,overlay,report));
                string prior=WorkingMedium;
                try {SaveProfileWork(new ProfileState(profileWork.Id,snapshot.Item2,preferences,fps,imageBrightness),stopToken);}
                catch {profileStore.ReleaseMedium(snapshot.Item2,prior);throw;}
                profileStore.ReleaseMedium(prior,snapshot.Item2);
                imported=snapshot.Item1;
            }
            else
            {
                imported=await Task.Run(()=>ImageSelection.Import(path,stopToken,cropToFill,deferAnimation:true,
                    videoFps:videoFps,brightness:brightness,overlay:overlay,progress:report));
                if(profileWork!=null)
                {
                    string prior=WorkingMedium;
                    SaveProfileWork(new ProfileState(Guid.Empty,null,preferences,fps,imageBrightness));
                    profileStore.ReleaseMedium(prior,null);
                }
            }
            workingUsesFallback=false;
            reporting=false;
            if(imageBrightness!=100) imported=imported.WithoutFrames(true);
            selectedMedia = eligible && !closing ? imported : imported.WithoutFrames();
            selectionStatus = "Gespeichert: " + Path.GetFileName(path);
            RequestTransfer();
            UpdateControls();
            if (imported.Frames == null && transferCompletion != null)
                await transferCompletion;
        }
        catch (VideoBudgetException error)
        {
            selectionStatus = error.Message+" Die bisherige Auswahl bleibt gespeichert.";
            return true;
        }
        catch (OperationCanceledException)
        {
            selectionStatus = "Import abgebrochen. Die bisherige Auswahl bleibt gespeichert.";
        }
        catch (Exception error)
        {
            selectionStatus = "Import fehlgeschlagen. " + error.Message;
        }
        finally { reporting=false; }
        return false;
    }

    private async void BeginBrightness(int value)
    {
        if(closing || !eligible || preparation!=null || selectedMedia==null || selectedMedia.Frames==null || value==imageBrightness) return;
        importStop=new CancellationTokenSource();
        preparation=PrepareBrightnessAsync(value,importStop.Token);
        UpdateControls();
        await preparation;
        preparation=null;
        importStop.Dispose();
        importStop=null;
        SetBrightnessDraft(imageBrightness);
        if(!ReloadIfNeeded(selectionStatus)) RequestTransfer();
        UpdateControls();
    }

    private async Task PrepareBrightnessAsync(int value,CancellationToken token)
    {
        selectionStatus="Bildhelligkeit wird vorbereitet …";
        selectedMedia=selectedMedia.WithoutFrames(true);
        RequestTransfer();
        if(transferCompletion!=null) await transferCompletion;
        try
        {
            string source=workingUsesFallback?"":WorkingMedium;
            var adjusted=await Task.Run(() =>
            {
                var loaded=profileStore.LoadMedia(source,true,value,token);
                token.ThrowIfCancellationRequested();
                if(profileWork==null)ImageSelection.SaveBrightness(value,stop:token);
                return loaded;
            },token);
            if(profileWork!=null)SaveProfileWork(new ProfileState(profileWork.Id,profileWork.Medium,preferences,fps,value),token);
            imageBrightness=value;
            selectedMedia=eligible && !closing ? adjusted : adjusted.WithoutFrames(true);
            selectionStatus="Bildhelligkeit übernommen: "+value+" %";
        }
        catch(OperationCanceledException) { selectionStatus="Bildhelligkeitskorrektur abgebrochen."; }
        catch(Exception error) { selectionStatus="Bildhelligkeit konnte nicht übernommen werden. "+error.Message; }
    }

    private void ChangeFps(object sender, EventArgs args)
    {
        if (fpsChoice.SelectedIndex < 0 || applyingPreferences || profileOperation) return;
        int selectedFps = FrameRates[fpsChoice.SelectedIndex];
        if (selectedFps == fps || selectedMedia == null || !selectedMedia.Animated || selectedMedia.Count < 2)
            return;
        try
        {
            if(profileWork==null)ImageSelection.SaveFps(selectedFps);
            else SaveProfileWork(new ProfileState(profileWork.Id,profileWork.Medium,preferences,selectedFps,imageBrightness));
            fps = selectedFps;
            RequestTransfer();
        }
        catch (Exception error)
        {
            fpsChoice.SelectedIndex = Array.IndexOf(FrameRates, fps);
            selectionStatus = "Bildrate konnte nicht gespeichert werden. " + error.Message;
        }
        UpdateControls();
    }

    private bool ReloadIfNeeded(string notice = null)
    {
        if (!closing && eligible && preparation == null && selectedMedia != null && selectedMedia.Frames == null)
        {
            BeginLoad(false, notice);
            return true;
        }
        return false;
    }

    private bool ShouldTransfer
    {
        get { return !closing && eligible && enabledByUser && selectedMedia != null && selectedMedia.Frames != null; }
    }

    private void RequestTransfer()
    {
        restart = ShouldTransfer;
        if (sessionStop != null)
            sessionStop.Cancel();
        else
            StartPendingTransfer();
    }

    private void StartPendingTransfer()
    {
        if (!restart || !ShouldTransfer)
            return;
        restart = false;
        var source = new CancellationTokenSource();
        sessionStop = source;
        var clock = new OverlayControl(preferences == null ? OverlayControl.DefaultOptions : preferences.Overlay,
            preferences == null ? null : preferences.Layout, preferences == null ? null : preferences.Design);
        overlayControl = clock;
        if(preferences!=null && (preferences.Design.Flags&GigabyteSensors.ServiceFlags&~GigabyteSensors.AvailableFlags)!=0)
            BeginInvoke(new Action(async ()=>await RefreshSensorService()));
        overlayStatus = "";
        displayActive = false;
        PreparedMedia media = selectedMedia;
        int rate = fps;
        tray.Text = "TRCC Mini";
        displayStatus = "USB-Verbindung wird aufgebaut …";
        Task worker = Task.Factory.StartNew(
            () => Display.Refresh(media, rate, source.Token, () => BeginInvoke(new Action(() => FirstTransfer(source))),
                clock, problem => BeginInvoke(new Action(() =>
                {
                    if (overlayControl != clock || source.IsCancellationRequested || closing || overlayStatus==problem) return;
                    overlayStatus = problem;
                    tray.Text = problem.StartsWith("Overlay im GDI+", StringComparison.Ordinal)
                        ? "TRCC Mini – GDI+-Rückfall"
                        : (problem.StartsWith("Overlay nicht verfügbar", StringComparison.Ordinal) ? "TRCC Mini – Overlay-Fehler" : "TRCC Mini");
                    UpdateControls();
                })), frame => preview.Offer(source, frame), connected => BeginInvoke(new Action(() =>
                {
                    if (sessionStop != source || source.IsCancellationRequested || closing || displayStatus==connected) return;
                    displayStatus = connected;
                    UpdateControls();
                }))),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        transferCompletion = ObserveTransfer(worker, source, clock);
    }

    private void FirstTransfer(CancellationTokenSource source)
    {
        if (sessionStop != source || source.IsCancellationRequested || closing)
            return;
        displayActive = true;
        displayStatus = "LCD verbunden · Übertragung aktiv";
        UpdateControls();
    }

    private async Task ObserveTransfer(Task current, CancellationTokenSource source, OverlayControl clock)
    {
        try { await current; }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!source.IsCancellationRequested)
            {
                var usbError = error as Win32Exception;
                displayStatus = usbError != null && (usbError.NativeErrorCode == 2 || usbError.NativeErrorCode == 3 ||
                    usbError.NativeErrorCode == 1167) ? "LCD nicht verfügbar. " + error.Message :
                    "USB-Übertragung beendet. " + error.Message;
                if (!Visible && !closing)
                    tray.Text = "TRCC Mini – USB-Fehler";
            }
        }
        displayActive = false;
        sessionStop = null;
        overlayControl = null;
        clock.Dispose();
        source.Dispose();
        StartPendingTransfer();
        UpdateControls();
    }

    private void StartImage(object sender, EventArgs args)
    {
        enabledByUser = true;
        if (!UpdateEligibility(SessionGate.IsUnlockedConsole()) && !ReloadIfNeeded())
            RequestTransfer();
        UpdateControls();
    }

    private void StopImage(object sender, EventArgs args)
    {
        enabledByUser = false;
        displayActive = false;
        displayStatus = "Übertragung manuell gestoppt.";
        RequestTransfer();
        UpdateControls();
    }

    private bool UpdateEligibility(bool active)
    {
        bool next = registered && active && !suspended;
        if (eligible == next)
            return false;
        eligible = next;
        if (!eligible)
        {
            displayActive = false;
            if (importStop != null)
                importStop.Cancel();
            if (selectedMedia != null)
                selectedMedia = selectedMedia.WithoutFrames();
            displayStatus = "Übertragung pausiert. Die lokale Sitzung ist inaktiv.";
        }
        RequestTransfer();
        ReloadIfNeeded();
        UpdateControls();
        return true;
    }

    protected override void WndProc(ref Message message)
    {
        // The shell broadcasts theme and display changes to the hidden form.
        if (trayAppearance != null && (message.Msg == 0x001A || message.Msg == 0x031A ||
            message.Msg == 0x007E || message.Msg == 0x02E0))
            trayAppearance.Refresh();
        if (message.Msg == 0x001A || message.Msg == 0x031A || message.Msg == 0x0015)
        {
            appearanceDirty = true;
            if (preview != null) ApplyAppearance();
        }
        const int sessionChange = 0x02B1;
        const int powerBroadcast = 0x0218;
        const int timeChange = 0x001E;
        if(message.Msg==0x0219 && (message.WParam.ToInt64()==7 || message.WParam.ToInt64()==0x8000 ||
            message.WParam.ToInt64()==0x8004))HardwareSampler.WindowsDevicesChanged();
        if (message.Msg == timeChange && overlayControl != null && eligible)
            overlayControl.TimeChanged();
        else if (message.Msg == sessionChange && message.LParam.ToInt64() == SessionGate.Id)
        {
            int change = message.WParam.ToInt32();
            switch (change)
            {
                case 1: // Console connect
                case 5: // Logon
                    UpdateEligibility(SessionGate.IsUnlockedConsole());
                    break;
                case 8: // Unlock
                    UpdateEligibility(SessionGate.IsConsole);
                    break;
                case 2: // Console disconnect
                case 3: // Remote connect
                case 6: // Logoff
                case 7: // Lock
                    UpdateEligibility(false);
                    break;
            }
        }
        else if (message.Msg == powerBroadcast)
        {
            switch (message.WParam.ToInt32())
            {
                case 4: // Suspend
                    suspended = true;
                    UpdateEligibility(false);
                    break;
                case 7: // Resume after user interaction
                case 18: // Automatic resume
                    suspended = false;
                    UpdateEligibility(SessionGate.IsUnlockedConsole());
                    break;
            }
        }
        base.WndProc(ref message);
    }

    private void UpdateControls()
    {
        UpdatePreview();
        SyncProfilePanel();
        RefreshEditorProfileSave();
        if (!Visible || WindowState == FormWindowState.Minimized || IsDisposed)
        {
            displayedInfo = null;
            return;
        }
        ApplyAppearance();
        choose.Enabled = !closing && preparation == null && !profileOperation;
        cancelImport.Enabled = !closing && preparation!=null && importStop!=null && !importStop.IsCancellationRequested;
        UpdateBrightnessAction();
        fitChoice.Enabled = choose.Enabled && preferences != null;
        themeChoice.Enabled = previewChoice.Enabled = sensorInterval.Enabled = !closing && !profileOperation && preferences != null;
        bool canStop = CanStopImage;
        send.Enabled = !closing && (canStop || (eligible && selectedMedia != null));
        send.Text = canStop ? "S&toppen" : "&Starten";
        send.AccessibleName = canStop ? "Übertragung stoppen" : "Übertragung starten";
        bool animation = selectedMedia != null && selectedMedia.Animated;
        fpsChoice.Enabled = choose.Enabled && animation && selectedMedia.Count > 1;
        displayLabel.Text = !registered ? "Sitzungsüberwachung konnte nicht gestartet werden." : displayStatus;
        UpdateSelectionStatus();
        if(!mediaImportActive)UpdateMediaInfo();
    }

    private void UpdateImportProgress(string preparing,int percent)
    {
        selectionStatus=percent==100?"Medium wird übernommen …":preparing+" · "+percent+" %";
        if(importProgress.Value!=percent)importProgress.Value=percent;
        if(Visible && WindowState!=FormWindowState.Minimized)UpdateSelectionStatus();
    }

    private void UpdateSelectionStatus()
    {
        string text=overlayStatus.Length==0?selectionStatus:selectionStatus+Environment.NewLine+overlayStatus;
        if(status.Text!=text)status.Text=text;
    }

    private bool CanStopImage { get { return enabledByUser && (sessionStop != null || (eligible && selectedMedia != null)); } }

    private void UpdatePreview()
    {
        if (preview == null || IsDisposed) return;
        bool visible = !closing && Visible && WindowState != FormWindowState.Minimized;
        bool ready = visible && eligible && preferences != null && selectedMedia != null && selectedMedia.Frames != null;
        bool editing = ready && selectedTab==1 && editChoice.Checked;
        SyncEditor(visible && eligible && preferences!=null && selectedTab==1);
        bool enabled = ready && (preferences.Preview || editing);
        bool transferring = sessionStop != null && !sessionStop.IsCancellationRequested;
        object key = !enabled ? null : transferring ? (object)sessionStop : selectedMedia;
        if (preview.SetSource(key, editing)) initialPreview = false;
        if (enabled && !initialPreview && (editing || !displayActive || !transferring))
            initialPreview = preview.Offer(key, new OverlayRenderer.FrameLease(selectedMedia.Frames[0]));
        if (!visible) return;
        previewHint.Text = editing ? "Overlay auswählen und ziehen" : !enabled ? "PNG, JPEG, GIF oder MP4 hier ablegen" :
            displayActive && transferring ? "Live-Vorschau aktiv" : "Statische Vorschau";
    }

    private void UpdateMediaInfo()
    {
        PreparedMedia media = selectedMedia;
        if (ReferenceEquals(media, displayedInfo) && displayedFps == fps) return;
        displayedInfo = media;
        displayedFps = fps;
        if (media == null)
        {
            mediaName.Text = "";
            mediaDetails.Text = "";
            return;
        }
        mediaName.Text = media.SourceName ?? (media.Animated ? "Gespeicherte Animation" : "Gespeichertes oder Standardbild");
        double mib = (media.Bytes - media.Count * 64) / 1048576.0;
        string crop = !media.Cropped.HasValue ? " · Anpassung unbekannt" : media.Cropped.Value ? " · Bildfüllend" : " · Eingepasst";
        if (!media.Animated)
        {
            mediaDetails.Text = String.Format("{0} · {1:N2} MiB JPEG{2}",
                media.SourceType ?? "Statisches Bild", mib, crop);
            return;
        }
        string duration = media.Duration == 0 ? "" : String.Format(" · {0:0.00} s", media.Duration / 1000.0);
        string source = media.SourceFrames == 0 || media.Duration == 0 ? "" :
            String.Format("Quellbildrate: {0:0.##} FPS\n", 1000.0 * media.SourceFrames / media.Duration);
        bool automatic = fps == PreparedMedia.DefaultFps;
        bool limited = Playback.UsesSourceTimeline(fps) && HasShortFrames(media);
        string timeline=media.SourceType=="MP4"?"Import-Timing":"Originaltiming";
        string type=media.SourceType??"GIF";
        if(type=="MP4" && media.Frames!=null && media.Frames[0].BaseQuality!=0)type+=" · Q"+media.Frames[0].BaseQuality;
        string mode = media.Count == 1 ? "Wiedergabe: Einzelbild" : automatic ?
            "Wiedergabe: "+timeline+(limited?", einzelne Bilder können entfallen":"") :
            String.Format("Wiedergabe: maximal {0} FPS{1}", fps, limited ? ", einzelne Bilder können entfallen" : "");
        mediaDetails.Text = String.Format("{0} · {1:N0} Frames{2}\n{3}JPEG-Daten: {4:N2} MiB{5}\n{6}",
            type,media.Count,duration,source,mib,crop,mode);
    }

    private static bool HasShortFrames(PreparedMedia media)
    {
        if (media.Ends == null || media.Count <= 1) return false;
        int previous = 0;
        foreach (int end in media.Ends)
        {
            if ((end - previous) * (long)Playback.NativeMaxFps < 1000) return true;
            previous = end;
        }
        return false;
    }

    protected override void OnVisibleChanged(EventArgs args)
    {
        base.OnVisibleChanged(args);
        if (preview != null) UpdateControls();
    }

    protected override void OnResize(EventArgs args)
    {
        base.OnResize(args);
        if(windowLayoutReady && WindowState != FormWindowState.Minimized) restoreMaximized = WindowState == FormWindowState.Maximized;
        if (preview != null) UpdateControls();
    }

    protected override void OnShown(EventArgs args)
    {
        FitWindow(normalBounds);
        if(restoreMaximized) WindowState = FormWindowState.Maximized;
        windowLayoutReady = true;
        base.OnShown(args);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs args)
    {
        Rectangle area=Screen.FromRectangle(args.SuggestedRectangle).WorkingArea;
        MinimumSize=new Size(Math.Min(args.DeviceDpiNew*960/96,area.Width),Math.Min(args.DeviceDpiNew*720/96,area.Height));
        base.OnDpiChanged(args);
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        SaveWindowLayout();
        if (!readyToClose && args.CloseReason == CloseReason.UserClosing)
        {
            args.Cancel = true;
            Hide();
        }
        else if (!readyToClose)
        {
            closing = true;
            UpdatePreview();
            if (importStop != null) importStop.Cancel();
            RequestTransfer();
        }
        base.OnFormClosing(args);
    }

    private async void FinishClosing()
    {
        if (closing)
            return;
        closing = true;
        if (importStop != null) importStop.Cancel();
        RequestTransfer();
        UpdateControls();
        if (transferCompletion != null)
            await transferCompletion;
        if (preparation != null)
            await preparation;
        await preview.Drain();
        tray.Visible = false;
        readyToClose = true;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ReleaseProfileCards();
            profileMenu.Dispose();
            SyncEditor(false);
            if (preview != null) preview.SetSource(null);
            if (powerRegistration != IntPtr.Zero)
            {
                SessionGate.UnregisterSuspendResumeNotification(powerRegistration);
                powerRegistration = IntPtr.Zero;
            }
            if (registered)
            {
                SessionGate.WTSUnRegisterSessionNotification(Handle);
                registered = false;
            }
            tray.Dispose();
            if (trayAppearance != null)
            {
                trayAppearance.Dispose();
                trayAppearance = null;
            }
            menu.Dispose();
            elementKinds.Dispose();
            detailsTip.Dispose();
        }
        base.Dispose(disposing);
        if (disposing && windowIcon != null)
        {
            windowIcon.Dispose();
            windowIcon = null;
        }
        if (disposing)
        {
            if (sectionFont != null) sectionFont.Dispose();
            if (nameFont != null) nameFont.Dispose();
            if (interfaceFont != null) interfaceFont.Dispose();
        }
    }
}
