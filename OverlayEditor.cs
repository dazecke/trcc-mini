using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class MiniWindow
{
    private sealed class EditorSurface : PictureBox
    {
        internal EditorSurface(){SetStyle(ControlStyles.Selectable,true);}
        internal event MouseEventHandler PointerReleased;

        protected override void WndProc(ref Message message)
        {
            // Complete the gesture before the default mouse-up processing can release capture.
            if(message.Msg==0x0202 && PointerReleased!=null)
            {
                int point=unchecked((int)message.LParam.ToInt64());
                PointerReleased(this,new MouseEventArgs(MouseButtons.Left,1,(short)point,(short)(point>>16),0));
            }
            base.WndProc(ref message);
        }
    }

    private readonly CheckBox editChoice=new CheckBox {Text="&Auf der Vorschau bearbeiten",AutoSize=true,Checked=true};
    private readonly CheckBox snapChoice=new CheckBox {Text="Einrasten",AutoSize=true,Checked=true};
    private readonly CheckBox gridChoice=new CheckBox {Text="Raster",AutoSize=true};
    private readonly NumericUpDown gridSize=new ThemeNumber {Minimum=4,Maximum=160,Value=24,Width=57,AccessibleName="Rasterabstand in LCD-Pixeln",Enabled=false};
    private readonly Label draftStatus=TextLine("");
    private Button discardOverlayButton;
    private readonly ContextMenuStrip elementKinds=new ContextMenuStrip();
    private ElementList elements;
    private TableLayoutPanel properties;
    private Control editorFields;
    private SplitContainer editorSplit;
    private FlowLayoutPanel propertyTabs;
    private SettingsButton[] categoryButtons;
    private SettingsButton addOverlay;
    private Label propertyTitle;
    private int selectedProperty = 1;
    private bool showAdvancedSensors;
    private bool arrangingSplit;
    private List<ThemeElement> draft;
    private Guid? retainedSelection;
    private ThemeDesign draftScene;
    private ThemeScene editingScene;
    private OverlayLayers migratedPreview;
    private PreparedMedia editorMedia;
    private string[] fontNames;
    private const int FactoryOverlays=OverlayControl.Time|OverlayControl.Date|OverlayControl.Hardware;
    private bool updatingList, geometryDraft, arrowHeld, updatingFields, editError, resetToStandard, gestureChanged;
    private Point mouseStart;
    private Rectangle gestureView, gestureInk;
    private ThemeElement gestureTarget, gestureOriginal;
    private int gestureCorner;
    private OverlayGuides gestureGuides;
    private OverlayGuides.Match? guideX,guideY;
    private bool pendingBeforeGesture, resetBeforeGesture;
    private string statusBeforeGesture;
    private NumericUpDown positionX,positionY,extentWidth,extentHeight;

    private Control BuildOverlayEditor()
    {
        elements = new ElementList(detailsTip) { Dock = DockStyle.Fill };
        elements.SelectedIndexChanged += (s,e) =>
        {
            if(!updatingList && draft != null) { ShowProperties(); previewSurface.Invalidate(); }
        };
        elements.Toggle += (index, visibility) =>
        {
            if(draft == null || index < 0 || index >= draft.Count) return;
            var entry = draft[index];
            if(visibility) entry.Visible = !entry.Visible;
            else { entry.Locked = !entry.Locked; ShowProperties(); }
            elements.Invalidate();
            ChangedDraft();
        };
        elements.Reorder += MoveElement;
        var host = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        properties = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        properties.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,34));
        properties.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,66));
        properties.SizeChanged += (s,e) =>
        {
            int width = PropertyCaptionWidth;
            foreach(Control child in properties.Controls)
                if(child is Label && properties.GetColumn(child)==0 && child.MaximumSize.Width!=width)
                    child.MaximumSize = new Size(width,0);
        };
        host.Controls.Add(properties);
        foreach(ElementKind kind in Enum.GetValues(typeof(ElementKind)))
        {
            ElementKind captured = kind;
            elementKinds.Items.Add(ThemeDesign.Kinds[(int)kind],null,(s,e) =>
            {
                var target = draft;
                BeginInvoke(new Action(() => { if(!closing && ReferenceEquals(draft,target)) CreateElement(captured); }));
            });
        }

        var title = TextLine("Elemente");
        title.Font = sectionFont;
        title.Location = new Point(1,9);
        addOverlay = (SettingsButton)ActionButton("+  Hinzufügen",AddElement);
        addOverlay.Primary = true;
        var header = new Panel { Dock = DockStyle.Top, Height = 46, Padding = new Padding(0,0,0,8) };
        addOverlay.Dock = DockStyle.Right;
        header.Controls.Add(addOverlay);
        header.Controls.Add(title);

        var actions = Row(SymbolButton("▣","Duplizieren",DuplicateElement), SymbolButton("↑","Nach oben",()=>MoveList(-1)),
            SymbolButton("↓","Nach unten",()=>MoveList(1)), SymbolButton("×","Entfernen",RemoveElement));
        actions.Dock = DockStyle.Right;
        var orderNote = TextLine("Vordergrund unten");
        orderNote.Location = new Point(4,8);
        var actionsBar = new Panel { Dock = DockStyle.Bottom, Height = 40 };
        actionsBar.Controls.Add(actions);
        actionsBar.Controls.Add(orderNote);
        var listCard = new SurfacePanel { Dock = DockStyle.Fill, Padding = new Padding(8) };
        listCard.Controls.Add(elements);
        listCard.Controls.Add(actionsBar);
        var heading = Stack(new Padding(0,0,0,4));
        propertyTitle = TextLine("Eigenschaften");
        propertyTitle.Font = nameFont;
        StackRow(heading, propertyTitle, true);
        BindWrap(heading,propertyTitle);
        propertyTabs = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, WrapContents = false };
        var categories = new[] { "Geometrie", "Inhalt", "Gestaltung", "Effekte" };
        categoryButtons = new SettingsButton[categories.Length];
        for(int i=0;i<categories.Length;i++)
        {
            int tab=i;
            var button=new SettingsButton {Text=categories[i],Navigation=true,AutoSize=true,MinimumSize=new Size(70,32)};
            button.Click += (s,e) => { selectedProperty=tab; ShowProperties(); };
            categoryButtons[i]=button;
            propertyTabs.Controls.Add(button);
        }
        var propertyCard = new SurfacePanel { Dock = DockStyle.Fill, Padding = new Padding(13) };
        propertyCard.Controls.Add(host);
        propertyCard.Controls.Add(propertyTabs);
        propertyCard.Controls.Add(heading);
        editorSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
            SplitterWidth = 9, Panel1MinSize = 0, Panel2MinSize = 0, TabStop = true,
            AccessibleName = "Höhe von Elementliste und Eigenschaften" };
        editorSplit.Panel1.Controls.Add(listCard);
        editorSplit.Panel2.Controls.Add(propertyCard);
        editorSplit.SizeChanged += (s,e) => ArrangeEditorSplit();
        editorSplit.SplitterMoved += (s,e) =>
        {
            if(!arrangingSplit && editorSplit.Height > 0)
                listShare = Clamp(editorSplit.SplitterDistance * 100 / editorSplit.Height,20,75);
        };

        var footer = Stack(new Padding(0,9,0,0));
        footer.Dock = DockStyle.Bottom;
        var footerOptions = Row(editChoice,ActionButton("Standardlayout",ResetTheme),ActionButton("Alle entfernen",RemoveAll));
        footerOptions.WrapContents = true;
        editChoice.Margin = new Padding(0,7,14,5);
        var apply = (SettingsButton)ActionButton("Übernehmen",CommitEditor);
        apply.Primary = true;
        apply.MinimumSize = new Size(112,33);
        apply.Anchor = AnchorStyles.Right | AnchorStyles.Top;
        apply.Margin = new Padding(10,0,0,0);
        discardOverlayButton=ActionButton("Verwerfen",DiscardOverlayDraft);
        discardOverlayButton.Visible=false;
        discardOverlayButton.Margin=new Padding(8,0,0,0);
        discardOverlayButton.Anchor=AnchorStyles.Top|AnchorStyles.Right;
        editorProfileSave=ActionButton("Profil speichern",()=>SaveActiveProfile());
        editorProfileSave.Enabled=false;
        editorProfileSave.Anchor=AnchorStyles.Top|AnchorStyles.Right;
        editorProfileSave.Margin=new Padding(8,0,0,0);
        draftStatus.Font = nameFont;
        draftStatus.Margin = new Padding(0,7,0,3);
        var commitRow = new TableLayoutPanel { AutoSize=true, AutoSizeMode=AutoSizeMode.GrowAndShrink,
            ColumnCount=4, RowCount=1, Margin = new Padding(0,4,0,0) };
        commitRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        commitRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        commitRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        commitRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        commitRow.Controls.Add(draftStatus,0,0);
        commitRow.Controls.Add(apply,1,0);
        commitRow.Controls.Add(discardOverlayButton,2,0);
        commitRow.Controls.Add(editorProfileSave,3,0);
        EventHandler sizeStatus=(s,e)=>{
            int width=commitRow.ClientSize.Width-apply.Width-apply.Margin.Horizontal-editorProfileSave.Width-editorProfileSave.Margin.Horizontal;
            if(discardOverlayButton.Visible)width-=discardOverlayButton.Width+discardOverlayButton.Margin.Horizontal;
            draftStatus.MaximumSize=new Size(Math.Max(1,width),0);
        };
        commitRow.SizeChanged+=sizeStatus;
        discardOverlayButton.VisibleChanged+=sizeStatus;
        StackRow(footer,footerOptions,true);
        var guideOptions=Row(snapChoice,gridChoice,gridSize,TextLine("px"));
        guideOptions.WrapContents=true;
        detailsTip.SetToolTip(snapChoice,"Alt setzt das Einrasten während des Ziehens aus.");
        gridChoice.CheckedChanged+=(s,e)=>{gridSize.Enabled=gridChoice.Checked;previewSurface.Invalidate();};
        gridSize.ValueChanged+=(s,e)=>previewSurface.Invalidate();
        StackRow(footer,guideOptions,true);
        StackRow(footer,commitRow,true);
        var fields = new Panel { Dock = DockStyle.Fill };
        fields.Controls.Add(editorSplit);
        fields.Controls.Add(footer);
        fields.Controls.Add(header);
        editChoice.CheckedChanged += (s,e) => UpdateControls();
        return fields;
    }

    private void ArrangeEditorSplit()
    {
        int height = editorSplit.ClientSize.Height;
        if(height < editorSplit.SplitterWidth+2) return;
        int available = height-editorSplit.SplitterWidth;
        int listMin = Math.Min(ScaleUi(115),available/3);
        int propertiesMin = Math.Min(ScaleUi(185),available/2);
        int distance = Clamp(height * listShare / 100,listMin,available-propertiesMin);
        arrangingSplit = true;
        try
        {
            editorSplit.Panel1MinSize = editorSplit.Panel2MinSize = 0;
            editorSplit.SplitterDistance = distance;
            editorSplit.Panel1MinSize = listMin;
            editorSplit.Panel2MinSize = propertiesMin;
        }
        finally { arrangingSplit = false; }
    }

    private Button SymbolButton(string symbol,string caption,Action action)
    {
        var button=ActionButton(symbol,action);
        button.AccessibleName=caption;
        detailsTip.SetToolTip(button,caption);
        return button;
    }

    private Button ActionButton(string caption,Action action)
    {
        var button=new SettingsButton {Text=caption,AutoSize=true,MinimumSize=new Size(36,32)};
        button.Click+=(s,e)=>action();
        return button;
    }

    private int SelectedIndex {get{return elements==null?-1:elements.SelectedIndex;}}
    private ThemeElement SelectedElement
    {
        get
        {
            int index=SelectedIndex;
            return draft==null || index<0 || index>=draft.Count?null:draft[index];
        }
    }

    private void SyncEditor(bool active)
    {
        editChoice.Enabled=!closing && eligible && preferences!=null && selectedTab==1;
        if(!active)
        {
            if(draft==null)return;
            var selected=SelectedElement;
            if(selected!=null)retainedSelection=selected.Id;
            ReleaseEditorPreview();
            if(selectedTab==0 && Visible && WindowState!=FormWindowState.Minimized && !closing && eligible &&
                HasActiveProfile && ReferenceEquals(editorMedia,selectedMedia) && HasProfileDraft())return;
            draft=null;draftScene=null;editorMedia=null;fontNames=null;
            updatingList=true;
            elements.Items.Clear();
            updatingList=false;
            ClearProperties();
            return;
        }
        if(draft==null || !ReferenceEquals(editorMedia,selectedMedia))
        {
            CancelGesture();
            previewSurface.Capture=false;
            editorMedia=selectedMedia;
            int index=Array.FindIndex(preferences.Design.Elements,e=>e.Id==retainedSelection);
            LoadDraft(preferences.Design,Math.Max(0,index));
        }
        if(!editChoice.Checked)
        {
            ReleaseEditorPreview();
            return;
        }
        if(editingScene!=null)return;
        editingScene=new ThemeScene(true);
        previewSurface.TabStop=true;
        previewSurface.Paint+=PaintEditor;
        previewSurface.MouseDown+=StartGesture;
        previewSurface.MouseMove+=MoveGesture;
        ((EditorSurface)previewSurface).PointerReleased+=FinishGesture;
        previewSurface.MouseCaptureChanged+=LoseCapture;
        previewSurface.PreviewKeyDown+=CatchArrows;
        previewSurface.KeyDown+=MoveKeys;
        previewSurface.KeyUp+=CommitKeys;
    }

    private void ReleaseEditorPreview()
    {
        if(editingScene==null)return;
        CancelGesture();
        arrowHeld=false;
        previewSurface.Capture=false;previewSurface.TabStop=false;
        previewSurface.Paint-=PaintEditor;
        previewSurface.MouseDown-=StartGesture;
        previewSurface.MouseMove-=MoveGesture;
        ((EditorSurface)previewSurface).PointerReleased-=FinishGesture;
        previewSurface.MouseCaptureChanged-=LoseCapture;
        previewSurface.PreviewKeyDown-=CatchArrows;
        previewSurface.KeyDown-=MoveKeys;
        previewSurface.KeyUp-=CommitKeys;
        editingScene.Dispose();editingScene=null;
        if(migratedPreview!=null){migratedPreview.Dispose();migratedPreview=null;}
    }

    private void LoadDraft(ThemeDesign design,int index)
    {
        draft=design.Elements.Select(e=>e.Copy()).ToList();
        draftScene=design;geometryDraft=false;editError=false;resetToStandard=false;draftStatus.Text="";
        RefreshOverlayDraftActions();
        RefreshRows(index);
    }

    private void RefreshOverlayDraftActions()
    {
        if(discardOverlayButton!=null)discardOverlayButton.Visible=gestureTarget!=null?geometryDraft:HasProfileDraft();
        RefreshEditorProfileSave();
    }

    private void DiscardOverlayDraft()
    {
        if(!HasProfileDraft() || closing || profileOperation)return;
        RestoreOverlayEditor();
        SyncProfilePanel();
    }

    private void RestoreOverlayEditor()
    {
        if(draft==null)return;
        Guid? selected=SelectedElement==null?retainedSelection:(Guid?)SelectedElement.Id;
        int index=SelectedIndex;
        CancelGesture();
        arrowHeld=false;
        previewSurface.Capture=false;
        geometryDraft=false;
        if(selectedTab!=1 || !Visible || WindowState==FormWindowState.Minimized)
        {
            SyncEditor(false);
            RefreshOverlayDraftActions();
            return;
        }
        int matching=Array.FindIndex(preferences.Design.Elements,e=>e.Id==selected);
        editorMedia=selectedMedia;
        LoadDraft(preferences.Design,matching<0?index:matching);
    }

    private void RefreshRows(int index)
    {
        updatingList=true;
        try
        {
            elements.Items.Clear();
            foreach(var e in draft)
                elements.Items.Add(e);
            if(draft.Count!=0)
                elements.SelectedIndex=Clamp(index,0,draft.Count-1);
        }
        finally {updatingList=false;}
        ShowProperties();
        previewSurface.Invalidate();
    }

    private void AddElement()
    {
        if(draft==null)return;
        if(draft.Count==ThemeDesign.MaxElements){draftStatus.Text="Maximal 32 Elemente.";return;}
        elementKinds.Show(addOverlay,new Point(0,addOverlay.Height));
    }

    private void CreateElement(ElementKind kind)
    {
        if(draft==null || draft.Count==ThemeDesign.MaxElements)return;
        var entry=new ThemeElement {Kind=kind,Name=ThemeDesign.Kinds[(int)kind]};
        if(kind==ElementKind.Text)entry.Text="Text";
        if(kind==ElementKind.Line){entry.Stroke=4;entry.Outline=Color.White;}
        if(kind==ElementKind.Icon){entry.Icon=7;entry.Width=entry.Height=45;}
        if(kind==ElementKind.Image && !ChooseAsset(entry))return;
        draft.Add(entry);
        ChangedDraft();RefreshRows(draft.Count-1);
    }

    private bool ChooseAsset(ThemeElement item)
    {
        using(var dialog=new OpenFileDialog {Filter="Grafiken (PNG, JPEG)|*.png;*.jpg;*.jpeg",Title="Overlay-Grafik öffnen"})
        {
            if(dialog.ShowDialog(this)!=DialogResult.OK || draft==null)return false;
            try
            {
                var asset=ThemeAsset.Import(dialog.FileName);
                foreach(var e in draft)
                    if(e.Asset!=null && e.Asset.Width==asset.Width && e.Asset.Height==asset.Height && e.Asset.Data.SequenceEqual(asset.Data))
                    {asset=e.Asset;break;}
                item.Asset=asset;
                item.Width=asset.Width;item.Height=asset.Height;
                return true;
            }
            catch(Exception error){draftStatus.Text="Grafik konnte nicht übernommen werden. "+error.Message;return false;}
        }
    }

    private void DuplicateElement()
    {
        var current=SelectedElement;
        if(current==null)return;
        if(draft.Count==ThemeDesign.MaxElements){draftStatus.Text="Maximal 32 Elemente.";return;}
        var copy=current.Copy();
        copy.Id=Guid.NewGuid();
        copy.Name=(current.Name.Length>56?current.Name.Substring(0,56):current.Name)+" (Kopie)";
        int index=SelectedIndex+1;
        draft.Insert(index,copy);
        ChangedDraft();RefreshRows(index);
    }

    private void RemoveElement()
    {
        if(SelectedElement==null)return;
        if(draft.Count==1){RemoveAll();return;}
        int index=SelectedIndex;
        draft.RemoveAt(index);ChangedDraft();RefreshRows(index);
    }
    private void RemoveAll()
    {
        if(draft==null || draft.Count==0)return;
        if(MessageBox.Show(this,"Alle Overlay-Elemente aus dem Entwurf entfernen?","Overlays",
            MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
        draft.Clear();ChangedDraft();RefreshRows(0);
    }
    private void MoveList(int direction)
    {
        int index=SelectedIndex;
        MoveElement(index,index+direction);
    }

    private void MoveElement(int index,int target)
    {
        if(draft==null || index<0 || target<0 || target>=draft.Count)return;
        if(index==target)return;
        var value=draft[index];draft.RemoveAt(index);draft.Insert(target,value);
        ChangedDraft();RefreshRows(target);
    }
    private void ResetTheme()
    {
        if(draft==null)return;
        var standard=ThemeDesign.Migrate(FactoryOverlays,OverlayLayout.Default);
        draft=standard.Elements.Select(e=>e.Copy()).ToList();
        ChangedDraft();
        resetToStandard=true;draftScene=standard;
        draftStatus.Text=HasProfileDraft()?"Nicht übernommene Änderungen":"";
        RefreshOverlayDraftActions();
        RefreshRows(0);
    }

    private void ChangedDraft()
    {
        geometryDraft=true;draftScene=null;editError=false;resetToStandard=false;
        bool modified=gestureTarget!=null || HasProfileDraft();
        draftStatus.Text=modified?"Nicht übernommene Änderungen":"";
        RefreshOverlayDraftActions();
        previewSurface.Invalidate();
    }

    private void CommitEditor()
    {
        if(!geometryDraft || draft==null || closing || profileOperation)return;
        if(!HasProfileDraft())
        {
            geometryDraft=false;resetToStandard=false;draftScene=preferences.Design;draftStatus.Text="";
            RefreshOverlayDraftActions();
            return;
        }
        try
        {
            int options=resetToStandard?(preferences.Overlay&OverlayControl.IntervalMask)|FactoryOverlays:preferences.Overlay;
            OverlayLayout legacy=resetToStandard?OverlayLayout.Default:preferences.Layout;
            var design=new ThemeDesign(draft,resetToStandard || (preferences.Design.Legacy && preferences.Design.VisuallyMatches(draft)));
            var next=new UserPreferences(preferences.Theme,preferences.Preview,preferences.Crop,options,legacy,design);
            SaveDesignPreferences(next);
            preferences=next;
            if(overlayControl!=null)overlayControl.SetDesign(design,legacy,options);
            // Keep the selected controls alive so Enter and keyboard focus behave normally.
            geometryDraft=false;resetToStandard=false;draftScene=design;draftStatus.Text="";
            RefreshOverlayDraftActions();
            previewSurface.Invalidate();
        }
        catch(Exception error){draftStatus.Text=error.Message;}
    }

    private void ClearProperties()
    {
        if(properties==null)return;
        while(properties.Controls.Count!=0)properties.Controls[0].Dispose();
        properties.RowStyles.Clear();properties.RowCount=0;
    }

    private void ShowProperties()
    {
        if(properties == null) return;
        updatingFields = true;
        properties.SuspendLayout();
        try
        {
            ClearProperties();
            positionX=positionY=extentWidth=extentHeight=null;
            var e=SelectedElement;
            propertyTitle.Text=e==null?"Eigenschaften":e.Name;
            propertyTabs.Visible=e!=null;
            if(e==null) { AddProperty("",TextLine("Ein Element hinzufügen oder auswählen.")); return; }
            bool[] available={true,true,e.Kind!=ElementKind.Line,e.Kind!=ElementKind.Image};
            if(!available[selectedProperty]) selectedProperty=1;
            for(int i=0;i<categoryButtons.Length;i++)
            {
                categoryButtons[i].Visible=available[i];
                categoryButtons[i].Active=i==selectedProperty;
            }
            switch(selectedProperty)
            {
                case 0: GeometryProperties(e); break;
                case 1: ContentProperties(e); break;
                case 2: AppearanceProperties(e); break;
                case 3: EffectProperties(e); break;
            }
        }
        finally
        {
            if(darkPalette.HasValue)Style(properties,properties.Parent==null?panelColor:properties.Parent.BackColor,panelColor,textColor,inputColor,edgeColor);
            properties.ResumeLayout(true);
            updatingFields=false;
        }
    }

    private void GeometryProperties(ThemeElement e)
    {
        positionX=NumberField("Position X",e.X,ThemeDesign.MinCoordinate,ThemeDesign.MaxCoordinate,value=>e.X=value);
        positionY=NumberField("Position Y",e.Y,ThemeDesign.MinCoordinate,ThemeDesign.MaxCoordinate,value=>e.Y=value);
        positionX.Enabled=positionY.Enabled=!e.Locked;
        AddProperty("Position · X / Y",Row(positionX,positionY));
        if(e.IsText)
        {
            extentWidth=Number("Schriftgröße (px)",e.Size,8,112,v=>e.Size=v);
            extentWidth.Enabled=!e.Locked;
        }
        else
        {
            extentWidth=NumberField("Breite",e.Width,1,ThemeDesign.MaxExtent,v=>ResizeElement(e,v,null));
            extentHeight=NumberField("Höhe",e.Height,1,ThemeDesign.MaxExtent,v=>ResizeElement(e,null,v));
            extentWidth.Enabled=extentHeight.Enabled=!e.Locked;
            AddProperty("Größe · B / H",Row(extentWidth,extentHeight));
        }
        Number("Drehung °",e.Angle,-180,180,value=>e.Angle=value).Enabled=!e.Locked;
        if(e.IsText) EditChoice("Ausrichtung",new[]{"Links","Zentriert","Rechts"},e.Align,v=>e.Align=v);
        if(!e.IsText) Check("Seitenverhältnis halten",e.Aspect,v=>e.Aspect=v);
    }

    private void ContentProperties(ThemeElement e)
    {
        EditText("Name",e.Name,64,value=> { e.Name=value; propertyTitle.Text=value; elements.Invalidate(); });
        switch(e.Kind)
        {
            case ElementKind.Text: EditText("Text",e.Text,160,v=>e.Text=v); break;
            case ElementKind.Clock:
                EditChoice("Uhrzeitformat",new[]{
                    "09:05 · 24 Stunden, mit führender Null",
                    "9:05 · 24 Stunden, ohne führende Null",
                    "09:05:07 · 24 Stunden, mit Sekunden und führender Null",
                    "9:05:07 · 24 Stunden, mit Sekunden, ohne führende Null",
                    "9:05 PM · 12 Stunden (AM/PM), ohne führende Null",
                    "09:05 PM · 12 Stunden (AM/PM), mit führender Null"
                },e.Format,v=>e.Format=v);
                break;
            case ElementKind.Date:
                var labels=new string[ThemeDesign.Dates.Length];
                var sample=e.Copy();
                DateTime now=DateTime.Now;
                for(int i=0;i<labels.Length;i++) { sample.Format=i; labels[i]=ThemeDesign.TimeText(sample,now); }
                EditChoice("Format",labels,e.Format,v=>e.Format=v);
                break;
            case ElementKind.Sensor:
                EditSensorSource(e);
                EditText("Beschriftung",e.Text,160,v=>e.Text=v);
                EditText("Präfix",e.Prefix,24,v=>e.Prefix=v);
                EditText("Suffix",e.Suffix,24,v=>e.Suffix=v);
                EditText("Platzhalter",e.Missing,24,v=>e.Missing=v);
                Check("Einheit anzeigen",e.Unit,v=>e.Unit=v);
                var placement=ChoiceField("Symbolposition",new[]{"Präfix · vor dem Sensor-Text","Suffix · nach dem Sensor-Text"},
                    e.IconRight?1:0,v=>e.IconRight=v==1);
                placement.Enabled=e.Icon!=0;
                EditChoice("Sensor-Symbol",ThemeDesign.Icons,e.Icon,v=>{e.Icon=v;placement.Enabled=v!=0;});
                AddProperty("Symbolposition",placement);
                break;
            case ElementKind.Icon:
                EditChoice("Symbol",ThemeDesign.Icons.Skip(1).ToArray(),Math.Max(0,e.Icon-1),v=>e.Icon=v+1);
                break;
            case ElementKind.Image:
                AddProperty("Grafik",ActionButton("Datei ersetzen",()=>{if(ChooseAsset(e)){ChangedDraft();ShowProperties();}}));
                break;
        }
    }

    private void AppearanceProperties(ThemeElement e)
    {
        Slider("Deckkraft %",Percent(e.Opacity),0,100,value=>e.Opacity=Alpha(value));
        if(e.IsText)
        {
            if(fontNames==null)
            {
                var names=new List<string>();
                foreach(FontFamily font in FontFamily.Families)
                    using(font) { if(font.Name.Length<=100) names.Add(font.Name); }
                names.Sort(StringComparer.CurrentCultureIgnoreCase);
                fontNames=names.ToArray();
            }
            var families=fontNames.Contains(e.FontName)?fontNames:fontNames.Concat(new[]{e.FontName}).ToArray();
            EditChoice("Schriftfamilie",families,Array.IndexOf(families,e.FontName),v=>e.FontName=families[v]);
            EditChoice("Schriftschnitt",new[]{"Normal","Fett","Kursiv","Fett kursiv"},(e.Bold?1:0)|(e.Italic?2:0),
                v=>{e.Bold=(v&1)!=0;e.Italic=(v&2)!=0;});
            EditColor("Textfarbe",e.Fill,v=>e.Fill=v);
            if(e.Kind==ElementKind.Sensor && e.Icon>0)
            {
                Number("Symbolgröße",e.IconSize,8,112,v=>e.IconSize=v);
                Number("Abstand",e.IconGap,0,40,v=>e.IconGap=v);
                EditColor("Symbolfarbe",e.IconColor,v=>e.IconColor=v);
            }
        }
        else if(e.Kind==ElementKind.Icon)
            EditColor("Symbolfarbe",e.Fill,v=>e.Fill=v);
        else if(e.Kind==ElementKind.Rectangle || e.Kind==ElementKind.Ellipse)
        {
            EditColor("Füllfarbe",e.Fill,v=>e.Fill=v);
            Slider("Füll-Deckkraft %",Percent(e.Fill.A),0,100,v=>e.Fill=Color.FromArgb(Alpha(v),e.Fill));
        }
    }

    private void EffectProperties(ThemeElement e)
    {
        if(e.Kind==ElementKind.Line) Slider("Deckkraft %",Percent(e.Opacity),0,100,value=>e.Opacity=Alpha(value));
        OutlineFields(e);
        if(!e.SupportsShadow) return;
        Check("Schatten",e.Shadow.A!=0,v=>{e.Shadow=Color.FromArgb(v?180:0,e.Shadow);ShowProperties();});
        if(e.Shadow.A==0) return;
        EditColor("Schattenfarbe",e.Shadow,v=>e.Shadow=v);
        Slider("Schatten-Deckkraft %",Percent(e.Shadow.A),0,100,v=>e.Shadow=Color.FromArgb(Alpha(v),e.Shadow));
        var x=NumberField("Schatten X",e.ShadowX,-24,24,v=>e.ShadowX=(sbyte)v);
        var y=NumberField("Schatten Y",e.ShadowY,-24,24,v=>e.ShadowY=(sbyte)v);
        AddProperty("Schattenversatz · X / Y",Row(x,y));
        Slider("Weichheit",e.Blur,0,8,v=>e.Blur=(byte)v);
        Slider("Ausdehnung",e.Spread,0,6,v=>e.Spread=(byte)v);
    }

    private void ResizeElement(ThemeElement e,int? w,int? h)
    {
        int oldW=e.Width,oldH=e.Height;
        e.Width=w??e.Width;e.Height=h??e.Height;
        if(!e.Aspect || (ModifierKeys&Keys.Alt)!=0)return;
        double factor=w.HasValue?e.Width/(double)oldW:e.Height/(double)oldH;
        ScaleProportional(oldW,oldH,factor,out e.Width,out e.Height);
        UpdateGeometryFields(e);
    }

    private void OutlineFields(ThemeElement e)
    {
        if(e.Kind!=ElementKind.Line)
            Check("Kontur",e.Stroke>0,v=>
            {e.Stroke=v?2:0;if(v && e.Outline.A==0)e.Outline=Color.Black;ShowProperties();});
        if(e.Stroke==0 && e.Kind!=ElementKind.Line)return;
        Slider("Konturstärke (px)",e.Stroke,0,24,v=>e.Stroke=v,true);
        EditColor("Konturfarbe",e.Outline,v=>e.Outline=v);
        Slider("Konturdeckkraft %",Percent(e.Outline.A),0,100,v=>e.Outline=Color.FromArgb(Alpha(v),e.Outline));
    }

    private static int Clamp(int n,int lo,int hi){return Math.Max(lo,Math.Min(hi,n));}
    private static int Percent(byte a){return (a*100+127)/255;}
    private static byte Alpha(int percent){return (byte)((percent*255+50)/100);}

    private int PropertyCaptionWidth { get { return Math.Max(1,properties.ClientSize.Width*34/100-ScaleUi(5)); } }

    private void AddProperty(string label,Control field)
    {
        int row=properties.RowCount++;
        properties.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var caption=TextLine(label,PropertyCaptionWidth);
        caption.Margin=new Padding(0,6,4,5);
        field.Margin=new Padding(0,3,1,5);
        if(field is TextBox || field is ComboBox) field.Dock=DockStyle.Fill;
        properties.Controls.Add(caption,0,row);
        properties.Controls.Add(field,1,row);
    }

    private NumericUpDown Number(string label,int initial,int min,int max,Action<int> set,bool half=false)
    {
        var box=NumberField(label,initial,min,max,set,half);
        AddProperty(label,box);
        return box;
    }

    private NumericUpDown NumberField(string label,int initial,int min,int max,Action<int> set,bool half=false)
    {
        decimal factor=half?2:1;
        var box=new ThemeNumber {AccessibleName=label,Minimum=min/factor,Maximum=max/factor,BorderStyle=BorderStyle.FixedSingle,
            Value=initial/factor,DecimalPlaces=half?1:0,Increment=1/factor,Width=ScaleUi(73)};
        box.ValueChanged+=(s,e)=>{if(!updatingFields){set((int)(box.Value*factor));ChangedDraft();}};
        box.KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Enter){CommitEditor();e.SuppressKeyPress=true;}};
        return box;
    }

    private void Slider(string label,int initial,int min,int max,Action<int> set,bool half=false)
    {
        decimal factor=half?2:1;
        var slider=new ThemeSlider {AccessibleName=label,Minimum=min,Maximum=max,Value=initial,TickStyle=TickStyle.None,
            AutoSize=false,Height=ScaleUi(26),Dock=DockStyle.Fill,SmallChange=1,LargeChange=Math.Max(1,(max-min)/10)};
        bool fromSlider=false;
        var box=NumberField(label,initial,min,max,v=>{
            if(!fromSlider)slider.Value=v;
            set(v);
        },half);
        EventHandler syncNumber=(s,e)=>
        {
            if(updatingFields)return;
            fromSlider=true;
            try { box.Value=slider.Value/factor; }
            finally { fromSlider=false; }
        };
        slider.Scroll+=syncNumber;
        slider.ValueChanged+=syncNumber;
        box.Dock=DockStyle.Right;
        var row=new Panel {Dock=DockStyle.Top,Height=ScaleUi(29)};
        row.Controls.Add(slider);row.Controls.Add(box);
        AddProperty(label,row);
    }

    private void EditText(string label,string value,int limit,Action<string> set)
    {
        var box=new TextBox {AccessibleName=label,Text=value,MaxLength=limit,Width=235,BorderStyle=BorderStyle.FixedSingle};
        box.TextChanged+=(s,e)=>{if(!updatingFields){set(box.Text);ChangedDraft();}};
        box.KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Enter){CommitEditor();e.SuppressKeyPress=true;}};
        AddProperty(label,box);
    }

    private void EditChoice(string label,string[] values,int index,Action<int> set)
    {
        AddProperty(label,ChoiceField(label,values,index,set));
    }

    private void EditSensorSource(ThemeElement element)
    {
        var groups=new SettingsCombo {AccessibleName="Sensorgruppe",DropDownStyle=ComboBoxStyle.DropDownList,Width=235};
        var box=new SettingsCombo {AccessibleName="Datenquelle",DropDownStyle=ComboBoxStyle.DropDownList,Width=235};
        var advanced=new CheckBox {Text="Erweiterte Sensoren anzeigen",AutoSize=true,Checked=showAdvancedSensors};
        var current=SensorCatalog.Choices.SelectMany(choices=>choices).First(choice=>choice.Id==element.Source);
        int currentGroup=Array.FindIndex(SensorCatalog.Choices,choices=>Array.IndexOf(choices,current)>=0);
        int group=currentGroup;
        int board=GigabyteSensors.AvailableFlags,nvidia=HardwareSampler.NvidiaAvailable,performance=HardwareSampler.PerformanceAvailable;
        var groupIds=new List<int>();
        Func<SensorChoice,bool> available=choice=>SensorCatalog.IsAvailable(choice.Id,board,nvidia,performance);
        Func<SensorChoice,bool> offered=choice=>!choice.ExistingOnly && (showAdvancedSensors || !choice.Advanced) && available(choice);
        Action updateTip=()=>
        {
            string tip=group==currentGroup?current.Details:"Aktive Quelle: "+SensorCatalog.Groups[currentGroup]+" · "+current.Name;
            if(group==currentGroup && !available(current))tip+=" Derzeit nicht verfügbar.";
            if(box.AccessibleDescription!=tip)
            {
                detailsTip.SetToolTip(box,tip);
                box.AccessibleDescription=tip;
            }
        };
        Action fillSources=()=>
        {
            bool wasUpdating=updatingFields;
            updatingFields=true;
            try
            {
                var items=new List<object>();
                if(group!=currentGroup)items.Add("Quelle wählen …");
                else if(!offered(current))
                    items.Add(current.Name+(available(current)?" · gespeichert":" · nicht verfügbar"));
                foreach(var choice in SensorCatalog.Choices[group])
                    if(offered(choice))items.Add(choice);
                box.SetChoices(items.ToArray(),group==currentGroup && offered(current)?items.IndexOf(current):0);
            }
            finally { updatingFields=wasUpdating; }
            updateTip();
        };
        Action fillGroups=()=>
        {
            bool wasUpdating=updatingFields;
            updatingFields=true;
            try
            {
                groupIds.Clear();
                for(int i=0;i<SensorCatalog.Groups.Length;i++)
                    if(i==currentGroup || SensorCatalog.Choices[i].Any(offered))
                        groupIds.Add(i);
                if(!groupIds.Contains(group))group=currentGroup;
                groups.SetChoices(groupIds.Select(i=>(object)SensorCatalog.Groups[i]).ToArray(),groupIds.IndexOf(group));
            }
            finally { updatingFields=wasUpdating; }
            fillSources();
        };
        groups.SelectedIndexChanged+=(sender,args)=>
        {
            if(updatingFields || groups.SelectedIndex<0)return;
            group=groupIds[groups.SelectedIndex];
            fillSources();
        };
        advanced.CheckedChanged+=(sender,args)=>
        {
            showAdvancedSensors=advanced.Checked;
            fillGroups();
        };
        box.SelectedIndexChanged+=(sender,args)=>
        {
            var choice=box.SelectedItem as SensorChoice;
            if(updatingFields || choice==null || choice==current)return;
            int oldFamily=WindowsReading.Family(element.Source);
            int family=WindowsReading.Family(choice.Id);
            int oldGroup=currentGroup;
            element.Source=choice.Id;
            if(oldFamily!=family)element.Target="";
            current=choice;
            currentGroup=group;
            if(oldGroup!=group && !SensorCatalog.Choices[oldGroup].Any(offered))box.AfterClose(fillGroups);
            else if(box.Items[0] is string)box.AfterClose(fillSources);
            updateTip();
            ChangedDraft();
            if(oldFamily==family)return;
            box.AfterClose(()=>BeginInvoke(new Action(()=>
            {
                if(!closing && selectedTab==1 && Visible && WindowState!=FormWindowState.Minimized &&
                    family==WindowsReading.Family(element.Source) && ReferenceEquals(SelectedElement,element))ShowProperties();
            })));
        };
        bool checking=false;
        box.DropDown+=async (sender,args)=>
        {
            if(checking || closing || !eligible || !Visible || WindowState==FormWindowState.Minimized)return;
            checking=true;
            try { await Task.Run((Action)HardwareSampler.ProbeNvidia); }
            finally { checking=false; }
            if(box.IsDisposed || closing || !Visible || WindowState==FormWindowState.Minimized)return;
            int nextBoard=GigabyteSensors.AvailableFlags,nextNvidia=HardwareSampler.NvidiaAvailable,nextPerformance=HardwareSampler.PerformanceAvailable;
            if(board==nextBoard && nvidia==nextNvidia && performance==nextPerformance)return;
            board=nextBoard; nvidia=nextNvidia; performance=nextPerformance;
            box.AfterClose(fillGroups);
        };
        AddProperty("Sensorgruppe",groups);
        AddProperty("Datenquelle",box);
        AddProperty("",advanced);
        fillGroups();
        if(WindowsReading.Family(element.Source)!=0)EditWindowsTarget(element);
    }

    private void EditWindowsTarget(ThemeElement element)
    {
        int family=WindowsReading.Family(element.Source);
        string label=family==WindowsReading.Volume?"Laufwerk":family==WindowsReading.Disk?"Datenträger":"Netzwerkadapter";
        var box=new SettingsCombo {AccessibleName=label,DropDownStyle=ComboBoxStyle.DropDownList,Width=235};
        AddProperty(label,box);
        HardwareSampler.WindowsDevice[] choices=null;
        int revision=int.MinValue;
        bool loading=false;
        Action fill=()=>
        {
            bool before=updatingFields;
            updatingFields=true;
            try
            {
                var items=new List<object>{"Auswählen …"};
                int selected=0;
                if(choices!=null)
                {
                    for(int i=0;i<choices.Length;i++)
                    {
                        items.Add(choices[i].Label);
                        if(String.Equals(choices[i].Id,element.Target,StringComparison.OrdinalIgnoreCase))selected=i+1;
                    }
                }
                if(selected==0 && element.Target.Length!=0)
                {
                    selected=items.Count;
                    items.Add(choices==null?"Gespeicherte Auswahl":"Gespeichert · nicht verfügbar");
                }
                box.SetChoices(items.ToArray(),selected);
            }
            finally{updatingFields=before;}
        };
        EventHandler refresh=async (sender,args)=>
        {
            int current=HardwareSampler.WindowsDeviceRevision;
            if(loading || revision==current || closing || !Visible || WindowState==FormWindowState.Minimized)return;
            loading=true;
            try
            {
                var devices=await Task.Run(()=>HardwareSampler.WindowsTargets(family));
                if(box.IsDisposed || closing)return;
                box.AfterClose(()=>
                {
                    if(revision>current)return;
                    choices=devices;
                    revision=current;
                    fill();
                });
            }
            catch(IOException){ }
            catch(System.Net.NetworkInformation.NetworkInformationException){ }
            finally{loading=false;}
        };
        box.SelectedIndexChanged+=(sender,args)=>
        {
            if(updatingFields || box.SelectedIndex<0)return;
            if(box.SelectedIndex==0)element.Target="";
            else if(choices!=null && box.SelectedIndex<=choices.Length)element.Target=choices[box.SelectedIndex-1].Id;
            else return;
            ChangedDraft();
        };
        fill();
        box.DropDown+=refresh;
        refresh(box,EventArgs.Empty);
    }

    private ComboBox ChoiceField(string label,string[] values,int index,Action<int> set)
    {
        var box=new SettingsCombo {AccessibleName=label,DropDownStyle=ComboBoxStyle.DropDownList,Width=235};
        box.Items.AddRange(values);box.SelectedIndex=index;
        int width=box.Width;
        foreach(string item in values)width=Math.Max(width,TextRenderer.MeasureText(item,Font).Width+26);
        box.DropDownWidth=width;
        box.SelectedIndexChanged+=(s,e)=>
        {
            if(updatingFields || box.SelectedIndex<0)return;
            set(box.SelectedIndex);ChangedDraft();
        };
        return box;
    }

    private void Check(string label,bool value,Action<bool> set)
    {
        var box=new CheckBox {AccessibleName=label,Checked=value,AutoSize=true};
        box.CheckedChanged+=(s,e)=>{if(!updatingFields){set(box.Checked);ChangedDraft();}};
        AddProperty(label,box);
    }

    private void EditColor(string label,Color value,Action<Color> set)
    {
        Color color=value;
        var hex=new TextBox {AccessibleName=label+" HEX",Text=Hex(color),Width=94,MaxLength=7,CharacterCasing=CharacterCasing.Upper};
        var swatch=new SettingsButton {AccessibleName=label+" auswählen",Size=new Size(41,26),MinimumSize=new Size(41,26)};
        swatch.Paint+=(s,e)=>
        {
            using(var brush=new SolidBrush(Color.FromArgb(255,color)))e.Graphics.FillRectangle(brush,8,7,swatch.Width-16,swatch.Height-14);
        };
        hex.TextChanged+=(s,e)=>
        {
            if(updatingFields)return;
            string rgb=hex.Text.TrimStart('#');
            int data;
            if(rgb.Length!=6 || !Int32.TryParse(rgb,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out data))return;
            color=Color.FromArgb(color.A,(data>>16)&255,(data>>8)&255,data&255);
            set(color);ChangedDraft();swatch.Invalidate();
        };
        swatch.Click+=(s,e)=>
        {
            using(var picker=new ColorDialog {Color=Color.FromArgb(255,color),FullOpen=true})
                if(picker.ShowDialog(this)==DialogResult.OK)hex.Text=Hex(picker.Color);
        };
        AddProperty(label,Row(swatch,hex));
    }
    private static string Hex(Color c){return "#"+(c.ToArgb()&0xffffff).ToString("X6",CultureInfo.InvariantCulture);}

    private Rectangle PreviewArea()
    {
        Image image=previewSurface.Image;
        Size size=previewSurface.ClientSize;
        if(size.Width==0 || size.Height==0)return Rectangle.Empty;
        int width=image==null?480:image.Width, height=image==null?854:image.Height;
        float ratio=Math.Min(size.Width/(float)width,size.Height/(float)height);
        int w=(int)(width*ratio),h=(int)(height*ratio);
        return new Rectangle((size.Width-w)/2,(size.Height-h)/2,w,h);
    }

    private static Point Logical(Point point,Rectangle view)
    {
        return new Point((point.X-view.X)*480/view.Width,(point.Y-view.Y)*854/view.Height);
    }

    private Rectangle ElementInk(ThemeElement e)
    {
        if(draftScene!=null && draftScene.Legacy && migratedPreview!=null)
        {
            int legacy=e.Id.ToByteArray()[0]-1;
            if(legacy>=0 && legacy<OverlayLayout.Count)return migratedPreview.ElementBounds(legacy,resetToStandard?FactoryOverlays:preferences.Overlay);
        }
        return editingScene==null?Rectangle.Empty:editingScene.Bounds(e.Id);
    }

    private bool RefreshEditorScene()
    {
        if(draft==null || editingScene==null || editError)return false;
        try
        {
            if(draftScene==null)draftScene=new ThemeDesign(draft,editor:true);
            if(draftScene.Legacy)
            {
                if(migratedPreview==null)migratedPreview=new OverlayLayers();
                migratedPreview.Update(DateTime.Now,resetToStandard?FactoryOverlays:preferences.Overlay,preview.Reading,
                    null,resetToStandard?OverlayLayout.Default:preferences.Layout);
            }
            else editingScene.Update(draftScene,DateTime.Now,preview.Reading,null,ThemeScene.ResourceLimit);
            return true;
        }
        catch(Exception error)
        {
            editError=true;
            draftStatus.Text=error.Message;
            return false;
        }
    }

    private Rectangle SelectionFrame(ThemeElement e,Rectangle view)
    {
        Rectangle ink=ElementInk(e);
        if(ink.IsEmpty)ink=new Rectangle(e.X-4,e.Y-4,8,8);
        int gap=ScaleUi(4);
        int left=view.X+ink.Left*view.Width/480-gap, top=view.Y+ink.Top*view.Height/854-gap;
        int right=view.X+(ink.Right*view.Width+479)/480+gap, bottom=view.Y+(ink.Bottom*view.Height+853)/854+gap;
        int inset=Math.Min(ScaleUi(7),(Math.Min(view.Width,view.Height)-1)/2);
        return Rectangle.FromLTRB(Clamp(left,view.Left+inset,view.Right-inset-1),Clamp(top,view.Top+inset,view.Bottom-inset-1),
            Clamp(right,view.Left+inset,view.Right-inset-1),Clamp(bottom,view.Top+inset,view.Bottom-inset-1));
    }

    private static Point Corner(Rectangle frame,int index)
    {
        return new Point((index&1)==0?frame.Left:frame.Right,(index&2)==0?frame.Top:frame.Bottom);
    }

    private void PaintEditor(object sender,PaintEventArgs args)
    {
        Rectangle view=PreviewArea();
        if(view.Width<1 || view.Height<1 || !RefreshEditorScene())return;
        GraphicsState clipped=args.Graphics.Save();
        try
        {
            args.Graphics.SetClip(view,CombineMode.Intersect);
            GraphicsState transform=args.Graphics.Save();
            try
            {
                args.Graphics.TranslateTransform(view.X,view.Y);
                args.Graphics.ScaleTransform(view.Width/480f,view.Height/854f);
                if(draftScene.Legacy)migratedPreview.PaintPortrait(args.Graphics);else editingScene.Paint(args.Graphics);
            }
            finally { args.Graphics.Restore(transform); }

            PaintGuides(args.Graphics,view);
            var e=SelectedElement;
            if(e==null || ElementInk(e).IsEmpty)return;
            Rectangle frame=SelectionFrame(e,view);
            int size=ScaleUi(10), edge=ScaleUi(1);
            Color color=SystemInformation.HighContrast?SystemColors.Highlight:Color.FromArgb(153,207,255);
            using(var halo=new Pen(Color.FromArgb(210,15,24,34),ScaleUi(3)))
            using(var outline=new Pen(color,edge))
            using(var handle=new SolidBrush(color))
            {
                if(e.Locked)outline.DashStyle=DashStyle.Dash;
                args.Graphics.DrawRectangle(halo,frame);
                args.Graphics.DrawRectangle(outline,frame);
                if(!e.Locked)
                    for(int i=0;i<4;i++)
                    {
                        Point p=Corner(frame,i);
                        var rect=new Rectangle(p.X-size/2,p.Y-size/2,size,size);
                        args.Graphics.FillRectangle(handle,rect);
                        args.Graphics.DrawRectangle(halo,rect);
                    }
            }
        }
        finally { args.Graphics.Restore(clipped); }
    }

    private void PreviewFramePublished()
    { if(editingScene!=null)previewSurface.Invalidate(); }

    private void PaintGuides(Graphics g,Rectangle view)
    {
        if(gridChoice.Checked)
        {
            int spacing=(int)gridSize.Value;
            using(var pen=new Pen(Color.FromArgb(75,167,200,226)))
            {
                for(int x=240%spacing;x<480;x+=spacing)
                    g.DrawLine(pen,view.X+x*view.Width/480,view.Top,view.X+x*view.Width/480,view.Bottom);
                for(int y=427%spacing;y<854;y+=spacing)
                    g.DrawLine(pen,view.Left,view.Y+y*view.Height/854,view.Right,view.Y+y*view.Height/854);
            }
        }
        if(!guideX.HasValue && !guideY.HasValue)return;
        using(var pen=new Pen(SystemInformation.HighContrast?SystemColors.Highlight:Color.FromArgb(210,154,214,243),ScaleUi(1)))
        {
            pen.DashStyle=DashStyle.Dash;
            if(guideX.HasValue)
            {
                int x=Clamp(view.X+guideX.Value.Line*view.Width/480,view.Left,view.Right-1);
                g.DrawLine(pen,x,view.Top,x,view.Bottom);
            }
            if(guideY.HasValue)
            {
                int y=Clamp(view.Y+guideY.Value.Line*view.Height/854,view.Top,view.Bottom-1);
                g.DrawLine(pen,view.Left,y,view.Right,y);
            }
        }
    }

    private void StartGesture(object sender,MouseEventArgs args)
    {
        if(args.Button!=MouseButtons.Left || gestureTarget!=null)return;
        Rectangle view=PreviewArea();
        if(!view.Contains(args.Location) || !RefreshEditorScene())return;
        Point logical=Logical(args.Location,view);
        ThemeElement e=SelectedElement;
        int handle=-1;
        if(e!=null && !e.Locked && !ElementInk(e).IsEmpty)
        {
            Rectangle frame=SelectionFrame(e,view);
            int radius=ScaleUi(9), nearest=2*radius*radius+1;
            for(int i=0;i<4;i++)
            {
                Point p=Corner(frame,i);
                int x=args.X-p.X, y=args.Y-p.Y, distance=x*x+y*y;
                if(Math.Abs(x)>radius || Math.Abs(y)>radius || distance>=nearest)continue;
                nearest=distance; handle=i;
            }
        }
        if(handle<0)
        {
            e=null;
            for(int i=draft.Count-1;i>=0;i--)
                if(ElementInk(draft[i]).Contains(logical)){elements.SelectedIndex=i;e=draft[i];break;}
            if(e==null)return;
        }
        previewSurface.Focus();
        if(e.Locked)return;
        gestureTarget=e; gestureOriginal=e.Copy();
        gestureInk=draftScene.Legacy?ElementInk(e):editingScene.Geometry(e.Id);
        if(gestureInk.IsEmpty)gestureInk=ElementInk(e);
        gestureGuides=new OverlayGuides();
        foreach(var other in draft)
            if(!ReferenceEquals(other,e))gestureGuides.Add(ElementInk(other));
        mouseStart=args.Location; gestureView=view; gestureCorner=handle;
        pendingBeforeGesture=geometryDraft; resetBeforeGesture=resetToStandard; statusBeforeGesture=draftStatus.Text;
        gestureChanged=false;
        previewSurface.Capture=true;
    }

    private void MoveGesture(object sender,MouseEventArgs args)
    {
        var e=gestureTarget;
        if(e==null || e.Locked)return;
        var original=gestureOriginal;
        // Use the transform from mouse-down. JPEG scale rounding and new frames cannot shift the drag anchor.
        double dx=(args.X-mouseStart.X)*480.0/gestureView.Width;
        double dy=(args.Y-mouseStart.Y)*854.0/gestureView.Height;
        Keys modifiers=ModifierKeys;
        if(dx==0 && dy==0 && !gestureChanged)return;
        bool proportional=KeepProportions(original,modifiers);
        bool snap=snapChoice.Checked && (modifiers&Keys.Alt)==0;
        AlignGesture(ref dx,ref dy,snap,gestureCorner>=0 && proportional && original.Angle==0);
        int x=original.X, y=original.Y, width=original.Width, height=original.Height, size=original.Size;
        if(gestureCorner<0)
        {
            x=Coordinate(original.X+dx);
            y=Coordinate(original.Y+dy);
        }
        else
        {
            int sx=(gestureCorner&1)==0?-1:1, sy=(gestureCorner&2)==0?-1:1;
            double angle=original.Angle*Math.PI/180, cos=Math.Cos(angle), sin=Math.Sin(angle);
            double horizontal=sx*(dx*cos+dy*sin), vertical=sy*(dy*cos-dx*sin);
            if(e.IsText)
            {
                double change=ResizeFraction(horizontal/Math.Max(1,gestureInk.Width),vertical/Math.Max(1,gestureInk.Height));
                size=Clamp((int)Math.Round(original.Size*(1+change)),8,112);
            }
            else
            {
                if(proportional)
                {
                    double fraction=snap && original.Angle==0 && guideX.HasValue?horizontal/original.Width:
                        snap && original.Angle==0 && guideY.HasValue?vertical/original.Height:
                        ResizeFraction(horizontal/original.Width,vertical/original.Height);
                    ScaleProportional(original.Width,original.Height,1+fraction,out width,out height);
                }
                else
                {
                    width=Clamp((int)Math.Round(original.Width+horizontal),1,ThemeDesign.MaxExtent);
                    height=Clamp((int)Math.Round(original.Height+vertical),1,ThemeDesign.MaxExtent);
                }
                int offsetX=sx<0?original.Width-width:0, offsetY=sy<0?original.Height-height:0;
                x=Coordinate(original.X+offsetX*cos-offsetY*sin);
                y=Coordinate(original.Y+offsetX*sin+offsetY*cos);
            }
        }
        if(e.X==x && e.Y==y && e.Width==width && e.Height==height && e.Size==size)return;
        e.X=x; e.Y=y; e.Width=width; e.Height=height; e.Size=size;
        if(selectedProperty!=0) { selectedProperty=0; ShowProperties(); }
        gestureChanged=true;
        if(ReferenceEquals(e,SelectedElement))UpdateGeometryFields(e);
        ChangedDraft();
    }

    private static double ResizeFraction(double x,double y)
    { return Math.Abs(x)>=Math.Abs(y)?x:y; }

    private static int Coordinate(double value)
    { return Clamp((int)Math.Round(value),ThemeDesign.MinCoordinate,ThemeDesign.MaxCoordinate); }

    private static bool KeepProportions(ThemeElement e,Keys modifiers)
    { return (modifiers&Keys.Alt)==0 && (e.Aspect || (modifiers&Keys.Shift)!=0); }

    private static void ScaleProportional(int originalWidth,int originalHeight,double factor,out int width,out int height)
    {
        factor=Math.Max(Math.Max(1.0/originalWidth,1.0/originalHeight),
            Math.Min(factor,ThemeDesign.MaxExtent/(double)Math.Max(originalWidth,originalHeight)));
        width=Clamp((int)Math.Round(originalWidth*factor),1,ThemeDesign.MaxExtent);
        height=Clamp((int)Math.Round(originalHeight*factor),1,ThemeDesign.MaxExtent);
    }

    private void AlignGesture(ref double dx,ref double dy,bool snap,bool singleAxis)
    {
        int grid=gridChoice.Checked?(int)gridSize.Value:0;
        int? oldX=guideX.HasValue?(int?)guideX.Value.Line:null, oldY=guideY.HasValue?(int?)guideY.Value.Line:null;
        int tolerance=ScaleUi(6);
        int? anchorX=null,anchorY=null;
        Rectangle bounds=gestureInk;
        if(gestureCorner<0)
        {
            anchorX=gestureOriginal.X; anchorY=gestureOriginal.Y;
        }
        else
        {
            Point corner=Corner(bounds,gestureCorner);
            if(!gestureOriginal.IsText && gestureOriginal.Angle==0)
                corner=new Point(gestureOriginal.X+((gestureCorner&1)!=0?gestureOriginal.Width:0),
                    gestureOriginal.Y+((gestureCorner&2)!=0?gestureOriginal.Height:0));
            bounds=new Rectangle(corner,Size.Empty);
        }
        guideX=gestureGuides.Find(true,bounds.Left,bounds.Right,anchorX,dx,tolerance*480.0/gestureView.Width,grid);
        guideY=gestureGuides.Find(false,bounds.Top,bounds.Bottom,anchorY,dy,tolerance*854.0/gestureView.Height,grid);
        if(snap)
        {
            if(singleAxis && guideX.HasValue && guideY.HasValue)
            {
                if(Math.Abs(guideX.Value.Offset)*gestureView.Width/480 <= Math.Abs(guideY.Value.Offset)*gestureView.Height/854)guideY=null;
                else guideX=null;
            }
            if(guideX.HasValue)dx+=guideX.Value.Offset;
            if(guideY.HasValue)dy+=guideY.Value.Offset;
        }
        if(oldX!=(guideX.HasValue?(int?)guideX.Value.Line:null) || oldY!=(guideY.HasValue?(int?)guideY.Value.Line:null))
            previewSurface.Invalidate();
    }

    private void ClearGuides()
    {
        if(guideX.HasValue || guideY.HasValue)previewSurface.Invalidate();
        guideX=guideY=null; gestureGuides=null;
    }

    private void UpdateGeometryFields(ThemeElement e)
    {
        updatingFields=true;
        try
        {
            if(positionX!=null)positionX.Value=e.X;
            if(positionY!=null)positionY.Value=e.Y;
            if(extentWidth!=null)extentWidth.Value=e.IsText?e.Size:e.Width;
            if(extentHeight!=null)extentHeight.Value=e.Height;
        }
        finally {updatingFields=false;}
    }
    private void FinishGesture(object sender,MouseEventArgs args)
    {
        if(gestureTarget==null || args.Button!=MouseButtons.Left)return;
        MoveGesture(sender,args);
        var current=gestureTarget;
        var before=gestureOriginal;
        if(!gestureChanged || (current.X==before.X && current.Y==before.Y && current.Width==before.Width &&
            current.Height==before.Height && current.Size==before.Size)) CancelGesture();
        else
        {
            gestureTarget=gestureOriginal=null;
            ClearGuides();
            CommitEditor();
        }
        previewSurface.Capture=false;
    }
    private void LoseCapture(object sender,EventArgs args)
    {
        if(!previewSurface.Capture)CancelGesture();
    }
    private void CancelGesture()
    {
        var current=gestureTarget;
        var before=gestureOriginal;
        gestureTarget=gestureOriginal=null;
        ClearGuides();
        if(current==null || !gestureChanged)return;
        current.X=before.X;current.Y=before.Y;current.Width=before.Width;current.Height=before.Height;current.Size=before.Size;
        geometryDraft=pendingBeforeGesture;
        resetToStandard=resetBeforeGesture;
        draftScene=resetToStandard?ThemeDesign.Migrate(FactoryOverlays,OverlayLayout.Default):geometryDraft?null:preferences.Design;
        editError=false;
        draftStatus.Text=statusBeforeGesture;
        RefreshOverlayDraftActions();
        if(ReferenceEquals(current,SelectedElement))UpdateGeometryFields(current);
        previewSurface.Invalidate();
    }
    private static bool IsArrow(Keys k){return k==Keys.Left||k==Keys.Right||k==Keys.Up||k==Keys.Down;}
    private static void CatchArrows(object sender,PreviewKeyDownEventArgs e){if(IsArrow(e.KeyCode))e.IsInputKey=true;}
    private void MoveKeys(object sender,KeyEventArgs args)
    {
        var e=SelectedElement;
        if(e==null || e.Locked || gestureTarget!=null || !IsArrow(args.KeyCode))return;
        int step=args.Shift?10:1;
        if(selectedProperty!=0) { selectedProperty=0; ShowProperties(); }
        e.X=Coordinate(e.X+(args.KeyCode==Keys.Right?step:args.KeyCode==Keys.Left?-step:0));
        e.Y=Coordinate(e.Y+(args.KeyCode==Keys.Down?step:args.KeyCode==Keys.Up?-step:0));
        arrowHeld=true;args.Handled=true;UpdateGeometryFields(e);ChangedDraft();
    }
    private void CommitKeys(object sender,KeyEventArgs e)
    { if(arrowHeld && IsArrow(e.KeyCode)){arrowHeld=false;e.Handled=true;CommitEditor();} }
}
