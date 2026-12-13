using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class MiniWindow
{
    private readonly ProfileStore profileStore=new ProfileStore(Path.Combine(ImageSelection.Folder,"Profiles"));
    private readonly ContextMenuStrip profileMenu=new ContextMenuStrip();
    private readonly Label profileNotice=new Label{Height=27,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
    private ProfileState profileWork;
    private byte[] profileBaseline;
    private bool profileDirty;
    private bool workingUsesFallback,profileOperation,profilesLoaded,refreshingProfilePanel,profileSyncPending,profilesDirty;
    private TableLayoutPanel profilePanel;
    private FlowLayoutPanel profileCards;
    private Panel profileViewport;
    private Button profileSave,profileNew,profileActivate,profileMore,editorProfileSave;
    private Guid selectedProfile;

    private string WorkingMedium { get { return profileWork==null?null:profileWork.Medium; } }

    private void SaveProfileWork(ProfileState state,CancellationToken stop=default(CancellationToken))
    {
        profileStore.SaveWorkspace(state,stop);
        profileWork=state;
        RefreshProfileDirty();
    }

    private void SaveDesignPreferences(UserPreferences value)
    {
        if(profileWork==null)value.Save();
        else SaveProfileWork(new ProfileState(profileWork.Id,profileWork.Medium,value,fps,imageBrightness));
    }

    private bool HasActiveProfile { get { return profileWork!=null && profileWork.Id!=Guid.Empty && profileBaseline!=null; } }

    private void RefreshProfileDirty()
    {
        profileDirty=HasActiveProfile && !profileBaseline.SequenceEqual(ProfileStore.Fingerprint(profileWork));
        RefreshEditorProfileSave();
        SyncProfilePanel();
    }

    private bool HasProfileDraft()
    {
        if(!geometryDraft || draft==null || preferences==null)return false;
        var original=preferences.Design;
        if(!original.VisuallyMatches(draft) || (resetToStandard && (!original.Legacy ||
            (preferences.Overlay&~OverlayControl.IntervalMask)!=FactoryOverlays || preferences.Layout!=OverlayLayout.Default)))return true;
        for(int i=0;i<draft.Count;i++)
            if(draft[i].Name!=original.Elements[i].Name || draft[i].Locked!=original.Elements[i].Locked ||
                draft[i].Aspect!=original.Elements[i].Aspect)return true;
        return false;
    }

    private void RefreshEditorProfileSave()
    {
        if(editorProfileSave!=null)editorProfileSave.Enabled=gestureTarget==null && CanSaveProfile && (profileDirty || HasProfileDraft());
    }

    private bool CanSaveProfile { get { return !closing && eligible && preparation==null && preferences!=null &&
        selectedMedia!=null && selectedMedia.Frames!=null && HasActiveProfile; } }

    private void BuildProfilePanel(TableLayoutPanel media,Panel viewport)
    {
        profileViewport=viewport;
        profilePanel=Stack(new Padding(20,16,20,13));
        profilePanel.Tag="card";
        profilePanel.Margin=new Padding(0,12,0,0);
        var title=TextLine("Profile");
        title.Font=sectionFont;
        title.Margin=new Padding(0,0,0,8);
        profileCards=new FlowLayoutPanel{AutoScroll=true,WrapContents=true,Height=112,Margin=new Padding(0,1,0,9),
            AccessibleName="Gespeicherte Profile"};
        profileCards.SizeChanged+=(s,e)=>SizeProfileCards();
        profileSave=ActionButton("Speichern",()=>SaveActiveProfile());
        profileNew=ActionButton("Neues Setup",SaveCurrentProfile);
        profileActivate=ActionButton("Aktivieren",ActivateCurrentProfile);
        profileMore=ActionButton("Mehr …",()=>profileMenu.Show(profileMore,new Point(0,profileMore.Height)));
        profileMenu.Items.Add("Umbenennen",null,(s,e)=>ChangeSelectedProfile(false));
        profileMenu.Items.Add("Duplizieren",null,(s,e)=>ChangeSelectedProfile(true));
        profileMenu.Items.Add("Löschen",null,(s,e)=>DeleteSelectedProfile());
        var actions=Row(profileSave,profileNew,profileActivate,profileMore);
        actions.WrapContents=true;
        StackRow(profilePanel,title,true);
        StackRow(profilePanel,profileCards,true);
        StackRow(profilePanel,actions,true);
        StackRow(profilePanel,profileNotice,true);
        StackRow(media,profilePanel,true);
        viewport.Scroll+=(s,e)=>SyncProfilePanel();
        viewport.SizeChanged+=(s,e)=>SyncProfilePanel();
        profilePanel.LocationChanged+=(s,e)=>SyncProfilePanel();
        Shown+=(s,e)=>SyncProfilePanel();
        // The card strip near the bottom can show more rows when the media tab gains space.
        viewport.SizeChanged+=(s,e)=>SizeProfileCards();
    }

    private void SyncProfilePanel()
    {
        if(profilePanel==null || refreshingProfilePanel || !windowLayoutReady)return;
        if(closing || IsDisposed || !Visible || WindowState==FormWindowState.Minimized || selectedTab!=0)
        {
            ReleaseProfileCards();
            return;
        }
        if(profileSyncPending || !IsHandleCreated)return;
        profileSyncPending=true;
        BeginInvoke(new Action(UpdateProfilePanel));
    }

    private void UpdateProfilePanel()
    {
        profileSyncPending=false;
        if(closing || IsDisposed || !Visible || WindowState==FormWindowState.Minimized || selectedTab!=0 ||
            !profilePanel.Visible || !ProfileCardsInView())
        {
            ReleaseProfileCards();
            return;
        }
        if(profilesDirty)
        {
            ReleaseProfileCards();
            profilesDirty=false;
        }

        if(!profilesLoaded)
        {
            refreshingProfilePanel=true;
            try
            {
                profileStore.EnsureStarters();
                var entries=profileStore.List();
                Guid active=profileWork==null?Guid.Empty:profileWork.Id;
                if(!entries.Exists(e=>e.Id==selectedProfile))
                    selectedProfile=entries.Exists(e=>e.Id==active)?active:entries.Count==0?Guid.Empty:entries[0].Id;
                profileCards.SuspendLayout();
                try
                {
                    foreach(var entry in entries)
                    {
                        Bitmap image=null;
                        try
                        {
                            using(var input=new MemoryStream(profileStore.ReadThumbnail(entry.Id),false))
                            using(var disk=Image.FromStream(input))image=new Bitmap(disk);
                        }
                        catch(ArgumentException) { }
                        catch(IOException) { }
                        catch(InvalidDataException) { }
                        var card=new ProfileCard(entry,image);
                        card.SingleClick+=(s,e)=>{selectedProfile=entry.Id;UpdateProfileButtons();};
                        card.Activation+=(s,e)=>{selectedProfile=entry.Id;ActivateCurrentProfile();};
                        profileCards.Controls.Add(card);
                        if(darkPalette.HasValue)Style(card,panelColor,panelColor,textColor,inputColor,edgeColor);
                    }
                    SizeProfileCards();
                }
                finally {profileCards.ResumeLayout();}
            }
            catch(Exception e) {profileNotice.Text="Profile konnten nicht geladen werden. "+e.Message;}
            finally {profilesLoaded=true;refreshingProfilePanel=false;}
        }
        UpdateProfileButtons();
    }

    private bool ProfileCardsInView()
    {
        Rectangle bounds=profileCards.Bounds;
        for(Control parent=profileCards.Parent;parent!=null && parent!=profileViewport;parent=parent.Parent)
            bounds.Offset(parent.Location);
        return profileViewport.ClientRectangle.IntersectsWith(bounds);
    }

    private void SizeProfileCards()
    {
        if(profileCards==null)return;
        int area=Math.Max(ScaleUi(145),profileCards.ClientSize.Width-SystemInformation.VerticalScrollBarWidth);
        int columns=Math.Max(1,area/ScaleUi(158));
        int width=Math.Min(ScaleUi(235),area/columns-ScaleUi(8));
        foreach(Control card in profileCards.Controls)card.Size=new Size(width,ScaleUi(94));
        int rows=Math.Max(1,(profileCards.Controls.Count+columns-1)/columns);
        int limit=Clamp(profileViewport.ClientSize.Height-ScaleUi(520),ScaleUi(104),ScaleUi(230));
        int height=Math.Min(rows*ScaleUi(104),limit);
        if(profileCards.Height!=height)profileCards.Height=height;
    }

    private void UpdateProfileButtons()
    {
        if(profileSave==null)return;
        bool idle=!closing && preparation==null && eligible && preferences!=null;
        bool exists=SelectedProfileEntry()!=null;
        bool modified=profileDirty || HasActiveProfile && HasProfileDraft();
        profileSave.Enabled=CanSaveProfile && modified;
        profileNew.Enabled=idle && selectedMedia!=null && selectedMedia.Frames!=null;
        Guid active=profileWork==null?Guid.Empty:profileWork.Id;
        profileMore.Enabled=idle && exists;
        bool selectedActive=active!=Guid.Empty && selectedProfile==active;
        profileActivate.Text=selectedActive?"Erneut laden":"Aktivieren";
        profileActivate.Enabled=idle && exists && (!selectedActive || modified);
        foreach(ProfileCard card in profileCards.Controls)
            card.Highlight(card.Entry.Id==selectedProfile,card.Entry.Id==active,card.Entry.Id==active && modified);
    }

    private ProfileStore.Entry SelectedProfileEntry()
    {
        foreach(ProfileCard card in profileCards.Controls)
            if(card.Entry.Id==selectedProfile)return card.Entry;
        return null;
    }

    private void ReleaseProfileCards()
    {
        if(!profilesLoaded || refreshingProfilePanel)return;
        refreshingProfilePanel=true;
        try
        {
            while(profileCards.Controls.Count>0)profileCards.Controls[0].Dispose();
            profilesLoaded=false;
        }
        finally {refreshingProfilePanel=false;}
    }

    private void RefreshProfileCards()
    {
        profilesDirty=true;
        SyncProfilePanel();
    }

    private void SaveCurrentProfile()
    {
        if(preparation!=null || selectedMedia==null || selectedMedia.Frames==null)return;
        string name=AskProfileName("Neues Setup","");
        if(name!=null)SaveNamedProfile(name);
    }

    private void SaveNamedProfile(string name)
    {
        if(closing || preparation!=null || preferences==null || selectedMedia==null || selectedMedia.Frames==null)return;
        if(HasProfileDraft())
        {
            CommitEditor();
            if(geometryDraft)return;
        }
        SaveSetup(name,Guid.NewGuid(),null,null);
    }

    private void SaveActiveProfile(ProfileStore.Entry activateAfter=null)
    {
        if(!CanSaveProfile || !(profileDirty || HasProfileDraft()))return;
        try
        {
            Guid active=profileWork.Id;
            var entry=profileStore.GetEntry(active);
            if(AskProfileAction("Profil überschreiben", "Profil „"+entry.Name+"“ überschreiben?", "Überschreiben",null)!=DialogResult.Yes ||
                !CanSaveProfile || profileWork.Id!=active)return;
            if(HasProfileDraft())
            {
                CommitEditor();
                if(geometryDraft)return;
            }
            if(profileDirty)SaveSetup(entry.Name,entry.Id,entry,activateAfter);
        }
        catch(Exception e){ReportProfileError(e.Message);}
    }

    private void SaveSetup(string name,Guid id,ProfileStore.Entry overwrite,ProfileStore.Entry activateAfter)
    {
        var state=new ProfileState(id,WorkingMedium,preferences,fps,imageBrightness);
        var first=selectedMedia.Frames[0];
        bool fallback=workingUsesFallback;
        RunProfileOperation(async stop=>
        {
            var saved=await Task.Run(()=>
            {
                string key=profileStore.Snapshot(state.Medium,fallback,stop);
                var result=state.With(state.Id,key,state.Preferences,state.Fps,state.Brightness);
                try
                {
                    if(overwrite!=null && key!=state.Medium)profileStore.SaveWorkspace(result,stop);
                    profileStore.Save(name,result,first,stop,overwrite!=null);
                }
                catch {profileStore.ReleaseMedium(key,state.Medium);throw;}
                return result;
            },stop);
            if(overwrite!=null)
            {
                profileWork=saved;
                profileBaseline=ProfileStore.Fingerprint(saved);
                RefreshProfileDirty();
                profileStore.ReleaseMedium(overwrite.Medium,saved.Medium);
            }
            else selectedProfile=state.Id;
            profileNotice.Text="Profil gespeichert.";
            RefreshProfileCards();
            if(activateAfter!=null)await LoadProfileSelection(activateAfter,stop);
        },activateAfter!=null);
    }

    private void ActivateCurrentProfile()
    {
        var entry=SelectedProfileEntry();
        if(entry==null || closing || !eligible || preferences==null || preparation!=null)return;
        if(profileWork!=null && entry.Id==profileWork.Id)
        {
            ReloadActiveProfile(entry);
            return;
        }
        if(profileDirty || HasActiveProfile && HasProfileDraft())
        {
            try
            {
                var active=profileStore.GetEntry(profileWork.Id);
                DialogResult answer=AskProfileAction("Profil wechseln","Änderungen an „"+active.Name+"“ vor dem Wechsel zu „"+
                    entry.Name+"“ speichern?","Speichern","Verwerfen");
                if(answer==DialogResult.Yes){SaveActiveProfile(entry);return;}
                if(answer!=DialogResult.No)return;
            }
            catch(Exception e){ReportProfileError(e.Message);return;}
        }
        RunProfileOperation(stop=>LoadProfileSelection(entry,stop),true);
    }

    private void ReloadActiveProfile(ProfileStore.Entry entry)
    {
        if(!profileDirty && !HasProfileDraft())return;
        if(AskProfileAction("Profil erneut laden","Ungespeicherte Änderungen an „"+entry.Name+
            "“ verwerfen und das Profil erneut laden?","Erneut laden",null)!=DialogResult.Yes ||
            closing || !eligible || preparation!=null || profileWork==null || profileWork.Id!=entry.Id)return;
        if(!profileDirty)
        {
            DiscardOverlayDraft();
            profileNotice.Text="Aktives Profil · "+entry.Name;
            return;
        }
        RunProfileOperation(stop=>LoadProfileSelection(entry,stop),true);
    }

    private async Task LoadProfileSelection(ProfileStore.Entry entry,CancellationToken stop)
    {
        var state=await Task.Run(()=>profileStore.Load(entry.Id),stop);
        stop.ThrowIfCancellationRequested();
        bool reuse=selectedMedia!=null && selectedMedia.Frames!=null && !workingUsesFallback &&
            state.Medium==WorkingMedium && state.Brightness==imageBrightness;
        PreparedMedia medium=selectedMedia;
        if(!reuse)
        {
            if(selectedMedia!=null)selectedMedia=selectedMedia.WithoutFrames(true);
            RequestTransfer();
            if(transferCompletion!=null)await transferCompletion;
            medium=null;
        }
        var retained=medium;
        medium=await Task.Run(()=>
        {
            var ready=retained??profileStore.LoadMedia(state.Medium,true,state.Brightness,stop);
            profileStore.SaveWorkspace(state,stop);
            return ready;
        },stop);
        string previous=WorkingMedium;
        int previousFps=fps;
        var previousPreferences=preferences;
        profileWork=state;workingUsesFallback=false;
        profileBaseline=ProfileStore.Fingerprint(state);
        preferences=state.Preferences;fps=state.Fps;imageBrightness=state.Brightness;
        selectedMedia=eligible && !closing?medium:medium.WithoutFrames(true);
        selectionStatus="Medium aus Profil „"+entry.Name+"“ geladen.";
        overlayStatus="";
        ApplyPreferences();
        RestoreOverlayEditor();
        RefreshProfileDirty();
        if(reuse && selectedMedia.Animated && previousFps!=fps)RequestTransfer();
        else if(reuse && overlayControl!=null)
        {
            if(SameOverlayRendering(previousPreferences,preferences))overlayControl.SetOptions(preferences.Overlay);
            else overlayControl.SetDesign(preferences.Design,preferences.Layout,preferences.Overlay);
        }
        profileNotice.Text="Aktives Profil · "+entry.Name;
        if(previous!=state.Medium)profileStore.ReleaseMedium(previous,state.Medium);
    }

    private static bool SameOverlayRendering(UserPreferences before,UserPreferences after)
    {
        if(before.Design.Legacy!=after.Design.Legacy)return false;
        if(!before.Design.Legacy)return before.Design.VisuallyMatches(after.Design.Elements,true);
        for(int i=0;i<OverlayLayout.Count;i++)
            if(!Object.Equals(before.Layout[i],after.Layout[i]))return false;
        return true;
    }

    private void RunProfileOperation(Func<CancellationToken,Task> operation,bool activate)
    {
        var prior=SynchronizationContext.Current;
        // A modal dialog can finish before WinForms has restored the caller's context.
        if(prior is WindowsFormsSynchronizationContext)RunProfileOperationOnUi(operation,activate);
        else
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            try { RunProfileOperationOnUi(operation,activate); }
            finally { SynchronizationContext.SetSynchronizationContext(prior); }
        }
    }

    private async void RunProfileOperationOnUi(Func<CancellationToken,Task> operation,bool activate)
    {
        if(preparation!=null || closing || !eligible)return;
        profileOperation=true;
        importStop=new CancellationTokenSource();
        preparation=PerformProfileOperation(operation,importStop.Token);
        UpdateControls();
        await preparation;
        preparation=null;profileOperation=false;
        importStop.Dispose();importStop=null;
        if(!ReloadIfNeeded(selectionStatus) && activate && sessionStop==null)RequestTransfer();
        UpdateControls();
    }

    private async Task PerformProfileOperation(Func<CancellationToken,Task> operation,CancellationToken stop)
    {
        try{await operation(stop);}
        catch(OperationCanceledException){profileNotice.Text="Vorgang abgebrochen.";}
        catch(Exception e){ReportProfileError("Profilvorgang fehlgeschlagen. "+e.Message);}
    }

    private void ChangeSelectedProfile(bool duplicate)
    {
        var entry=SelectedProfileEntry();
        if(entry==null || preparation!=null)return;
        string initial=duplicate?(entry.Name.Length<=44?entry.Name:entry.Name.Substring(0,44))+" (Kopie)":entry.Name;
        string name=AskProfileName(duplicate?"Profil duplizieren":"Profil umbenennen",initial);
        if(name==null || closing || preparation!=null)return;
        try
        {
            if(duplicate)selectedProfile=profileStore.Duplicate(entry.Id,name).Id;
            else profileStore.Rename(entry.Id,name);
            profileNotice.Text=duplicate?"Profil dupliziert.":"Profil umbenannt.";
            RefreshProfileCards();
        }
        catch(Exception e){profileNotice.Text=e.Message;}
    }

    private void DeleteSelectedProfile()
    {
        var entry=SelectedProfileEntry();
        if(entry==null || preparation!=null)return;
        if(MessageBox.Show(this,"Profil „"+entry.Name+"“ löschen?","Profil löschen",MessageBoxButtons.YesNo,
            MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes || closing || preparation!=null)return;
        try
        {
            if(profileWork!=null && profileWork.Id==entry.Id)
            {
                SaveProfileWork(profileWork.With(Guid.Empty,profileWork.Medium,preferences,fps,imageBrightness));
                profileBaseline=null;
            }
            profileStore.Delete(entry,WorkingMedium);
            selectedProfile=Guid.Empty;
            profileNotice.Text="Profil gelöscht.";
            RefreshProfileCards();
        }
        catch(Exception e){profileNotice.Text=e.Message;}
    }

    private string AskProfileName(string title,string initial)
    {
        using(var dialog=new Form{Text=title,StartPosition=FormStartPosition.CenterParent,ShowInTaskbar=false,
            FormBorderStyle=FormBorderStyle.FixedDialog,MinimizeBox=false,MaximizeBox=false,Font=Font,AutoScaleMode=AutoScaleMode.Font,
            Width=405,Height=157})
        {
            var name=new TextBox{Text=initial,MaxLength=52,Dock=DockStyle.Top,AccessibleName="Profilname",TabIndex=0};
            var save=new SettingsButton{Text="Speichern",AutoSize=true,DialogResult=DialogResult.OK,Enabled=initial.Trim().Length>0};
            var cancel=new SettingsButton{Text="Abbrechen",AutoSize=true,DialogResult=DialogResult.Cancel};
            var stack=Stack(new Padding(13,10,13,10));
            StackRow(stack,TextLine("Profilname"),true);
            StackRow(stack,name,true);
            StackRow(stack,Row(save,cancel));
            dialog.Controls.Add(stack);
            dialog.AcceptButton=save;dialog.CancelButton=cancel;
            name.TextChanged+=(s,e)=>save.Enabled=name.Text.Trim().Length>0;
            if(darkPalette.HasValue)Style(dialog,canvasColor,panelColor,textColor,inputColor,edgeColor);
            dialog.Shown+=(s,e)=>{name.Focus();name.SelectAll();};
            return dialog.ShowDialog(this)==DialogResult.OK?name.Text.Trim():null;
        }
    }

    private void ReportProfileError(string message)
    {
        profileNotice.Text=message;
        if(selectedTab==1)draftStatus.Text=message;
    }

    private DialogResult AskProfileAction(string title,string message,string confirm,string discard)
    {
        using(var dialog=new Form{Text=title,StartPosition=FormStartPosition.CenterParent,ShowInTaskbar=false,
            FormBorderStyle=FormBorderStyle.FixedDialog,MinimizeBox=false,MaximizeBox=false,Font=Font,
            AutoScaleMode=AutoScaleMode.Font,ClientSize=new Size(410,160)})
        {
            var stack=Stack(new Padding(14));
            var label=TextLine(message,380);
            label.Margin=new Padding(0,0,0,12);
            var yes=new SettingsButton{Text=confirm,AutoSize=true,DialogResult=DialogResult.Yes};
            var cancel=new SettingsButton{Text="Abbrechen",AutoSize=true,DialogResult=DialogResult.Cancel};
            var actions=discard==null?Row(yes,cancel):Row(yes,
                new SettingsButton{Text=discard,AutoSize=true,DialogResult=DialogResult.No},cancel);
            StackRow(stack,label,true);
            StackRow(stack,actions);
            dialog.Controls.Add(stack);
            dialog.AcceptButton=dialog.CancelButton=cancel;
            dialog.ActiveControl=cancel;
            dialog.Shown+=(s,e)=>cancel.Focus();
            if(darkPalette.HasValue)Style(dialog,canvasColor,panelColor,textColor,inputColor,edgeColor);
            return dialog.ShowDialog(this);
        }
    }

    private sealed class ProfileCard : Control
    {
        internal readonly ProfileStore.Entry Entry;
        private readonly Bitmap image;
        private bool selected,active,dirty;
        internal event EventHandler SingleClick,Activation;

        internal ProfileCard(ProfileStore.Entry entry,Bitmap image)
        {
            Entry=entry;this.image=image;
            AccessibleRole=AccessibleRole.PushButton;AccessibleName=entry.Name;
            TabStop=true;Margin=new Padding(0,0,8,7);
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|
                ControlStyles.Selectable|ControlStyles.StandardClick|ControlStyles.StandardDoubleClick,true);
        }

        internal void Highlight(bool select,bool isActive,bool modified)
        {
            if(selected==select && active==isActive && dirty==modified)return;
            selected=select;active=isActive;dirty=modified;
            AccessibleDescription=dirty?"Aktives Profil, ungespeicherte Änderungen":active?"Aktives Profil":"Profil";
            Invalidate();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {base.OnMouseClick(e);if(e.Button==MouseButtons.Left){Focus();if(SingleClick!=null)SingleClick(this,EventArgs.Empty);} }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {base.OnMouseDoubleClick(e);if(e.Button==MouseButtons.Left && Activation!=null)Activation(this,EventArgs.Empty);}

        protected override bool IsInputKey(Keys keys)
        { return keys==Keys.Enter || keys==Keys.Space || base.IsInputKey(keys); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if(e.KeyCode==Keys.Enter || e.KeyCode==Keys.Space)
            {
                var handler=e.KeyCode==Keys.Enter?Activation:SingleClick;
                if(handler!=null)handler(this,EventArgs.Empty);
                e.SuppressKeyPress=true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int pad=Math.Max(6,DeviceDpi/14);
            var graphics=e.Graphics;
            bool dark=BackColor.GetBrightness()<.5f;
            Color accent=SystemInformation.HighContrast?SystemColors.Highlight:Accent(BackColor);
            Color face=SystemInformation.HighContrast?(selected?SystemColors.Highlight:SystemColors.Window):
                active?(dark?Color.FromArgb(50,70,92):Color.FromArgb(221,234,248)):
                dark?Color.FromArgb(43,46,53):Color.FromArgb(236,240,246);
            graphics.Clear(BackColor);
            RoundFill(graphics,ClientRectangle,pad,face);
            int thumbHeight=Height-2*pad, thumbWidth=thumbHeight*480/854;
            if(image!=null)graphics.DrawImage(image,new Rectangle(pad,pad,thumbWidth,thumbHeight));
            var body=new Rectangle(thumbWidth+2*pad,pad,Width-thumbWidth-3*pad,Height-2*pad);
            int textHeight=active?body.Height-Font.Height:body.Height;
            Color text=SystemInformation.HighContrast && selected?SystemColors.HighlightText:ForeColor;
            TextRenderer.DrawText(graphics,dirty?"* "+Entry.Name:Entry.Name,Font,new Rectangle(body.X,body.Y,body.Width,textHeight),text,
                TextFormatFlags.WordBreak|TextFormatFlags.EndEllipsis|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix);
            if(active)TextRenderer.DrawText(graphics,"Aktiv",Font,new Rectangle(body.X,body.Bottom-Font.Height,body.Width,Font.Height),
                text,TextFormatFlags.NoPrefix);
            if(selected || Focused)ControlPaint.DrawBorder(graphics,Rectangle.Inflate(ClientRectangle,-1,-1),accent,ButtonBorderStyle.Solid);
        }

        protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
        protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
        protected override void Dispose(bool disposing){if(disposing && image!=null)image.Dispose();base.Dispose(disposing);}
    }
}
