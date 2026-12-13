using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

internal sealed partial class MiniWindow
{
    private readonly PictureBox previewSurface = new EditorSurface
    {
        Size = new Size(204, 363), SizeMode = PictureBoxSizeMode.Zoom,
        AccessibleName = L.LCDPreviewAndImageDropArea,
        TabStop = false, AllowDrop = true, Margin = new Padding(0, 0, 0, 8)
    };
    private readonly Label displayLabel = TextLine("");
    private readonly Label mediaName = TextLine("");
    private readonly Label mediaDetails = TextLine("");
    private readonly ToolTip detailsTip = new ToolTip();
    private readonly Label previewHint = TextLine(L.DropPNGJPEGGIFOrMP4Here);
    private readonly Label status = TextLine("");
    private readonly ProgressBar importProgress = new ProgressBar
    {
        Height=10,Style=ProgressBarStyle.Continuous,AccessibleName=L.ImportProgress,
        Margin=new Padding(0,0,0,4)
    };
    private readonly Label fitHint = TextLine(L.ReimportTheOriginalToUseADifferent);
    private readonly CheckBox previewChoice = new CheckBox { Text = L.LivePreview, Checked = true, AutoSize = true };
    private readonly TrackBar brightnessChoice = new TrackBar { Minimum=ImageSelection.MinBrightness,
        Maximum=ImageSelection.MaxBrightness, Value=100, TickStyle=TickStyle.None, SmallChange=5, LargeChange=10,
        Width=250, Height=38, AutoSize=false, AccessibleName=L.ImageBrightnessSlider };
    private readonly NumericUpDown brightnessValue = new ThemeNumber { Minimum=ImageSelection.MinBrightness,
        Maximum=ImageSelection.MaxBrightness, Value=100, Width=67, AccessibleName=L.ImageBrightnessPercentage };
    private readonly Button applyBrightness = new SettingsButton { Text=L.ApplyImageBrightness, AutoSize=true };
    private bool synchronizingBrightness, validBrightness=true;
    private int pendingBrightness=100;
    private readonly ComboBox themeChoice = new SettingsCombo
    { DropDownStyle = ComboBoxStyle.DropDownList, Width = 156, AccessibleName = L.Appearance };
    private readonly ComboBox languageChoice = new SettingsCombo
    { DropDownStyle = ComboBoxStyle.DropDownList, Width = 156, AccessibleName = L.Language };
    private readonly Label languageStatus = TextLine("");
    private LanguageMode pendingLanguage = AppLanguage.Mode;
    private Font sectionFont, nameFont, interfaceFont;
    private Rectangle normalBounds;
    private bool restoreMaximized, windowLayoutReady;
    private int layoutDpi = 96, listShare = 43;
    private bool appearanceDirty = true;
    private bool? darkPalette, highContrastPalette;
    private int selectedTab;
    private Control[] pages;
    private Button[] tabButtons;
    private Color canvasColor, panelColor, textColor, inputColor, edgeColor;

    private void BuildSettings()
    {
        Font = new Font("Segoe UI Variable Text", 10f);
        if (!Font.Name.StartsWith("Segoe UI", StringComparison.Ordinal))
        {
            Font.Dispose();
            Font = new Font("Segoe UI", 10f);
        }
        interfaceFont = Font;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(1200, 900);
        StartPosition = FormStartPosition.Manual;
        ReadWindowLayout();

        fpsChoice.Items.AddRange(new object[] { L.AutomaticSourceTiming, L.UpToFPS647, L.UpToFPS,
            L.UpToFPS642, L.UpToFPS643, L.UpToFPS644, L.UpToFPS645 });
        fpsChoice.SelectedIndex = 0;
        fpsChoice.AccessibleName = L.PlaybackMode;
        sensorInterval.Items.AddRange(new object[] { L.Second, L.Seconds553, L.Seconds546, L.Seconds547, L.Seconds550, L.Seconds555 });
        sensorInterval.SelectedIndex = 2;
        themeChoice.Items.AddRange(new object[] { L.SystemSetting, L.Light, L.Dark });
        themeChoice.SelectedIndex = 0;
        languageChoice.Items.AddRange(new object[] { L.Automatic, L.GermanLanguage, L.EnglishLanguage });
        languageChoice.SelectedIndex = (int)pendingLanguage;
        languageStatus.Visible = false;
        fitChoice.Items.AddRange(new object[] { L.Fit, L.Fill66 });
        fitChoice.SelectedIndex = 0;
        foreach (ComboBox choice in new[] { fpsChoice, fitChoice, sensorInterval, themeChoice, languageChoice }) { FitChoice(choice); choice.FontChanged += (s,e) => FitChoice((ComboBox)s); }

        sectionFont = new Font(Font.FontFamily, 15f, FontStyle.Bold);
        nameFont = new Font(Font, FontStyle.Bold);
        mediaName.Font = nameFont;
        displayLabel.TextAlign = ContentAlignment.TopLeft;
        displayLabel.Padding = new Padding(17, 0, 0, 0);
        displayLabel.Margin = new Padding(0, 0, 0, 10);
        ReserveLines(displayLabel,3);
        ReserveLines(previewHint,2);
        ReserveLines(sensorServiceStatus,2);
        displayLabel.Paint += (s,e) =>
        {
            Color dot = displayActive ? Color.FromArgb(109,166,137) :
                displayStatus.IndexOf("USB",StringComparison.OrdinalIgnoreCase)>=0 || displayStatus.StartsWith(L.LCDUnavailable221,StringComparison.Ordinal)
                    ? Color.FromArgb(192,129,106) : DisabledColor(displayLabel.BackColor);
            if(SystemInformation.HighContrast) dot=SystemColors.WindowText;
            int side=ScaleUi(7);
            using(var brush=new SolidBrush(dot)) e.Graphics.FillEllipse(brush,0,(displayLabel.Font.Height-side)/2,side,side);
        };
        previewSurface.Dock = DockStyle.Fill;
        var previewCard = new SurfacePanel { Height = 450, Padding = new Padding(10) };
        previewCard.Controls.Add(previewSurface);
        previewSurface.SizeChanged += (s,e) => { if(preview!=null) preview.SetViewport(previewSurface.ClientSize); };
        previewCard.AllowDrop = true;
        previewCard.DragEnter += CheckDrop;
        previewCard.DragDrop += DropImage;
        previewSurface.DragEnter += CheckDrop;
        previewSurface.DragDrop += DropImage;

        var appVersion=GetType().Assembly.GetName().Version;
        var version=TextLine("TRCC Mini · "+appVersion.ToString(appVersion.Revision==0?3:4));
        version.Margin = new Padding(0, 10, 0, 0);
        var sidebar = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(0, 0, 9, 0) };
        var sideBody = Stack(Padding.Empty);
        previewCard.Margin = new Padding(0, 0, 0, 9);
        StackRow(sideBody, previewCard, true);
        var options = Stack(new Padding(12, 10, 12, 10));
        options.Tag = "card";
        send.Margin = new Padding(0, 0, 0, 9);
        previewChoice.Margin = new Padding(0, 0, 0, 3);
        previewHint.Margin = new Padding(0, 0, 0, 9);
        sensorInterval.Margin = themeChoice.Margin = languageChoice.Margin = new Padding(0, 0, 0, 7);
        StackRow(options, displayLabel, true);
        StackRow(options, send, true);
        StackRow(options, previewChoice);
        StackRow(options, previewHint, true);
        StackRow(options, TextLine(L.SensorInterval), true);
        StackRow(options, sensorInterval, true);
        StackRow(options, TextLine(L.Appearance), true);
        StackRow(options, themeChoice, true);
        StackRow(options, TextLine(L.Language), true);
        StackRow(options, languageChoice, true);
        StackRow(options, languageStatus, true);
        BindWrap(options,languageStatus);
        languageChoice.SelectedIndexChanged += ChangeLanguage;
        BuildSensorServiceSettings(options);
        StackRow(options, version, true);
        BindWrap(options,version);
        StackRow(sideBody, options, true);
        sidebar.Controls.Add(sideBody);
        EventHandler sizePreview = (s,e) =>
        {
            int ideal = Math.Max(0, sideBody.ClientSize.Width - previewCard.Padding.Horizontal) * 854 / 480
                + previewCard.Padding.Vertical;
            int available = sidebar.ClientSize.Height - sidebar.Padding.Vertical - options.Height
                - previewCard.Margin.Vertical - options.Margin.Vertical - ScaleUi(6);
            int height = Clamp(ideal, ScaleUi(150), Math.Max(ScaleUi(150), available));
            if(previewCard.Height != height) previewCard.Height = height;
        };
        sidebar.SizeChanged += sizePreview;
        sideBody.SizeChanged += sizePreview;
        options.SizeChanged += sizePreview;
        brightnessChoice.Scroll += (s,e) => SetBrightnessDraft(brightnessChoice.Value);
        brightnessChoice.ValueChanged += (s,e) => SetBrightnessDraft(brightnessChoice.Value);
        brightnessValue.ValueChanged += (s,e) => SetBrightnessDraft((int)brightnessValue.Value);
        brightnessValue.TextChanged += (s,e) =>
        {
            if(synchronizingBrightness) return;
            int percent;
            validBrightness=Int32.TryParse(brightnessValue.Text,out percent) &&
                percent>=ImageSelection.MinBrightness && percent<=ImageSelection.MaxBrightness;
            if(validBrightness) SetBrightnessDraft(percent,false);
            else UpdateBrightnessAction();
        };
        KeyEventHandler applyWithEnter = (s,e) =>
        {
            if(e.KeyCode!=Keys.Enter) return;
            if(validBrightness) BeginBrightness(pendingBrightness);
            e.SuppressKeyPress=true;
        };
        brightnessChoice.KeyDown += applyWithEnter;
        brightnessValue.KeyDown += applyWithEnter;
        applyBrightness.Click += (s,e) => { if(validBrightness) BeginBrightness(pendingBrightness); };
        var media = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var mediaCard = Stack(new Padding(20, 17, 20, 18));
        mediaCard.Tag = "card";
        var heading = TextLine(L.PersonalMedia);
        heading.Font = sectionFont;
        var importHeading = GroupHeading(L.ImageFitOnImport);
        var playbackHeading = GroupHeading(L.Playback);
        var brightnessHeading = GroupHeading(L.ImageBrightness);
        var neutralHint = TextLine(L.MatchesTheOriginalImage);
        cancelImport.Click+=(s,e)=>{if(importStop!=null){importStop.Cancel();cancelImport.Enabled=false;}};
        var importActions=Row(choose,cancelImport);
        importActions.WrapContents=true;
        importActions.Margin=new Padding(0,6,0,2);
        fitHint.Margin = new Padding(0, 4, 0, 4);
        applyBrightness.Margin = new Padding(0, 4, 0, 0);
        status.Margin = new Padding(0, 12, 0, 0);
        status.Font = nameFont;
        ReserveLines(mediaName,1);
        ReserveLines(mediaDetails,4);
        ReserveLines(status,3);
        foreach(Control item in new Control[] { heading, mediaName, mediaDetails, importActions, importHeading,
            fitChoice, fitHint, playbackHeading, fpsChoice, brightnessHeading, Row(brightnessChoice,brightnessValue,TextLine("%")),
            neutralHint, applyBrightness, status, importProgress })
            StackRow(mediaCard,item,item is Label || item==importProgress || item==importActions);
        BindWrap(mediaCard,heading,importHeading,fitHint,playbackHeading,brightnessHeading,neutralHint);
        mediaCard.SizeChanged += (s,e) =>
        {
            int width = Math.Max(1,mediaCard.ClientSize.Width - mediaCard.Padding.Horizontal);
            FitChoice(fitChoice,width);
            FitChoice(fpsChoice,width);
            brightnessChoice.Width = Clamp(width - brightnessValue.Width - ScaleUi(56),ScaleUi(95),ScaleUi(280));
        };
        var mediaSections=Stack(Padding.Empty);
        StackRow(mediaSections,mediaCard,true);
        BuildProfilePanel(mediaSections,media);
        media.Controls.Add(mediaSections);
        editorFields = BuildOverlayEditor();
        pages = new Control[] { media, editorFields };
        tabButtons = new Button[2];
        var tabs = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 49, WrapContents = false, AccessibleName = L.Sections };
        var names = new[] { L.Media, "&Overlays" };
        for(int i = 0; i < names.Length; i++)
        {
            int index = i;
            var tab = new SettingsButton { Text = names[i], Navigation = true, AutoSize = true, MinimumSize = new Size(86, 42) };
            tab.Click += (s,e) => SelectTab(index);
            tabButtons[i] = tab;
            tabs.Controls.Add(tab);
            pages[i].Visible = i == 0;
        }

        var content = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 0, 0, 0) };
        content.Controls.Add(editorFields);
        content.Controls.Add(media);
        content.Controls.Add(tabs);
        var viewport = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(20, 12, 20, 16) };
        viewport.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 350));
        viewport.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        viewport.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        viewport.Controls.Add(sidebar, 0, 0);
        viewport.Controls.Add(content, 1, 0);
        viewport.SizeChanged += (s,e) => viewport.ColumnStyles[0].Width =
            Clamp((int)(viewport.ClientSize.Width * .31), ScaleUi(235), ScaleUi(410));
        Controls.Add(viewport);

        choose.Click += ChooseImage;
        send.Click += (s,e) => { if (CanStopImage) StopImage(s,e); else StartImage(s,e); };
        fpsChoice.SelectedIndexChanged += ChangeFps;
        sensorInterval.SelectedIndexChanged += ChangePreferences;
        themeChoice.SelectedIndexChanged += ChangePreferences;
        previewChoice.CheckedChanged += ChangePreferences;
        fitChoice.SelectedIndexChanged += ChangePreferences;
    }

    private int ScaleUi(int value) { return (int)Math.Round(value * DeviceDpi / 96.0); }

    private void UpdateBrightnessAction()
    {
        brightnessChoice.Enabled=brightnessValue.Enabled=!closing && eligible && preparation==null && selectedMedia!=null && selectedMedia.Frames!=null;
        applyBrightness.Enabled=brightnessChoice.Enabled && validBrightness && pendingBrightness!=imageBrightness;
    }

    private void SetBrightnessDraft(int percent,bool updateNumber=true)
    {
        if(synchronizingBrightness) return;
        synchronizingBrightness=true;
        try
        {
            pendingBrightness=percent;
            validBrightness=true;
            brightnessChoice.Value=percent;
            if(updateNumber) brightnessValue.Value=percent;
        }
        finally { synchronizingBrightness=false; }
        UpdateBrightnessAction();
    }

    private void ChangeLanguage(object sender, EventArgs args)
    {
        int selection = languageChoice.SelectedIndex;
        if (selection < 0 || selection == (int)pendingLanguage) return;
        try
        {
            AppLanguage.Save((LanguageMode)selection);
            pendingLanguage = (LanguageMode)selection;
            languageStatus.Text = pendingLanguage == AppLanguage.Mode ? "" : L.RestartForLanguage;
            languageStatus.Visible = pendingLanguage != AppLanguage.Mode;
        }
        catch (Exception error)
        {
            languageChoice.SelectedIndex = (int)pendingLanguage;
            languageStatus.Text = L.CouldNotSaveLanguage + error.Message;
            languageStatus.Visible = true;
        }
    }

    private void ReadWindowLayout()
    {
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        var defaults = new Rectangle(area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2, Width, Height);
        normalBounds = defaults;
        try
        {
            using (var reader = new BinaryReader(File.OpenRead(Path.Combine(ImageSelection.Folder,"window-812.bin"))))
            {
                if(reader.BaseStream.Length != 29 || reader.ReadInt32() != 2) return;
                var saved = new Rectangle(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
                int split = reader.ReadInt32();
                bool maximize = reader.ReadBoolean();
                int dpi = reader.ReadInt32();
                if(saved.Width < 400 || saved.Width > 16000 || saved.Height < 300 || saved.Height > 16000) return;
                if(Screen.AllScreens.Any(s => Rectangle.Intersect(s.WorkingArea, saved).Width >= 96 &&
                    Rectangle.Intersect(s.WorkingArea, saved).Height >= 48))
                {
                    normalBounds = saved;
                    layoutDpi = Clamp(dpi,96,480);
                }
                listShare = Clamp(split, 20, 75);
                restoreMaximized = maximize;
            }
        }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
        finally { Location=normalBounds.Location; }
    }

    private void FitWindow(Rectangle bounds)
    {
        Rectangle area = Screen.FromRectangle(bounds).WorkingArea;
        MinimumSize = new Size(Math.Min(ScaleUi(960), area.Width), Math.Min(ScaleUi(720), area.Height));
        int width = Clamp(bounds.Width*DeviceDpi/layoutDpi, MinimumSize.Width, area.Width);
        int height = Clamp(bounds.Height*DeviceDpi/layoutDpi, MinimumSize.Height, area.Height);
        Bounds = new Rectangle(Clamp(bounds.X, area.Left, area.Right-width), Clamp(bounds.Y, area.Top, area.Bottom-height), width, height);
    }

    private void SaveWindowLayout()
    {
        if(!windowLayoutReady) return;
        Rectangle bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        if(bounds.Width < 400 || bounds.Height < 300) bounds = normalBounds;
        bool maximize = WindowState == FormWindowState.Maximized || (WindowState == FormWindowState.Minimized && restoreMaximized);
        try
        {
            ImageSelection.WriteAtomically(Path.Combine(ImageSelection.Folder,"window-812.bin"), writer =>
            {
                writer.Write(2); writer.Write(bounds.X); writer.Write(bounds.Y);
                writer.Write(bounds.Width); writer.Write(bounds.Height); writer.Write(listShare); writer.Write(maximize); writer.Write(DeviceDpi);
            });
        }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
    }

    private void SelectTab(int index)
    {
        if(index==selectedTab)return;
        var host=pages[index].Parent;
        host.SuspendLayout();
        try
        {
            pages[selectedTab].Visible=false;
            selectedTab=index;
            pages[index].Visible=true;
        }
        finally { host.ResumeLayout(true); }
        StyleTabs();
        UpdateControls();
    }

    protected override bool ProcessCmdKey(ref Message m,Keys key)
    {
        if(pages!=null && (key==(Keys.Control|Keys.Tab) || key==(Keys.Control|Keys.Shift|Keys.Tab)))
        {
            SelectTab(1-selectedTab);
            tabButtons[selectedTab].Focus();
            return true;
        }
        return base.ProcessCmdKey(ref m,key);
    }

    private void StyleTabs()
    {
        if(tabButtons==null || !darkPalette.HasValue)return;
        for(int i=0;i<tabButtons.Length;i++)((SettingsButton)tabButtons[i]).Active=i==selectedTab;
    }

    private void WhenEditorChoicesClosed(Action update)
    {
        var open=properties==null?null:properties.Controls.OfType<SettingsCombo>().FirstOrDefault(combo=>combo.DroppedDown);
        if(open==null)update();
        else open.AfterClose(update);
    }

    private static TableLayoutPanel Stack(Padding padding)
    {
        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, Padding = padding, Margin = Padding.Empty
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        return stack;
    }

    private static void StackRow(TableLayoutPanel stack, Control item, bool stretch = false)
    {
        int row = stack.RowCount++;
        stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        item.Anchor = stretch ? AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right : AnchorStyles.Top | AnchorStyles.Left;
        stack.Controls.Add(item,0,row);
    }

    private static void BindWrap(Control parent, params Label[] labels)
    {
        parent.SizeChanged += (s,e) =>
        {
            foreach(var label in labels)
            {
                var size = new Size(Math.Max(1,parent.ClientSize.Width-parent.Padding.Horizontal-label.Margin.Horizontal),0);
                if(size != label.MaximumSize) label.MaximumSize = size;
            }
        };
    }

    private static void ReserveLines(Label label,int lines)
    {
        label.AutoSize=false;
        label.AutoEllipsis=true;
        label.Height=label.Font.Height*lines+label.Padding.Vertical;
    }

    private Label GroupHeading(string text)
    {
        var title = TextLine(text);
        title.Font = nameFont;
        title.Margin = new Padding(0, 13, 0, 4);
        return title;
    }
    private static FlowLayoutPanel Row(params Control[] elements)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false, Margin = new Padding(0, 1, 0, 2)
        };
        foreach (Control element in elements)
        {
            element.Margin = element is Label ? new Padding(0, 6, 8, 0) : new Padding(0, 0, 7, 3);
            row.Controls.Add(element);
        }
        return row;
    }

    private static Label TextLine(string text, int width = 0)
    {
        return new Label
        {
            Text = text, AutoSize = true, MaximumSize = new Size(width, 0),
            Margin = new Padding(0, 0, 0, 4), UseMnemonic = false
        };
    }

    private void ApplyAppearance()
    {
        if (!appearanceDirty || !Visible || WindowState == FormWindowState.Minimized) return;
        appearanceDirty = false;
        bool contrast = SystemInformation.HighContrast;
        WindowTheme theme = preferences == null ? WindowTheme.System : preferences.Theme;
        bool dark = !contrast && (theme == WindowTheme.Dark ||
            (theme == WindowTheme.System && !TrayAppearance.ReadLightTheme("AppsUseLightTheme", true)));
        if (darkPalette != dark || highContrastPalette != contrast || contrast)
        {
            darkPalette = dark;
            highContrastPalette = contrast;
            SuspendLayout();
            try
            {
                canvasColor = contrast ? SystemColors.Window : dark ? Color.FromArgb(21, 22, 25) : Color.FromArgb(242,244,247);
                panelColor = contrast ? SystemColors.Window : dark ? Color.FromArgb(30, 32, 36) : Color.White;
                textColor = contrast ? SystemColors.WindowText : dark ? Color.FromArgb(234, 236, 240) : Color.FromArgb(33, 41, 53);
                inputColor = contrast ? SystemColors.Control : dark ? Color.FromArgb(41, 44, 49) : Color.FromArgb(235, 239, 245);
                edgeColor = contrast ? SystemColors.WindowText : dark ? Color.FromArgb(58, 63, 71) : Color.FromArgb(202, 210, 221);
                Style(this, canvasColor, panelColor, textColor, inputColor, edgeColor);
                StyleTabs();
            }
            finally { ResumeLayout(true); }
        }
        // The standard frame keeps system chrome. Explicit caption colors also
        // let Windows 11 show a dark caption when the system itself is light.
        CaptionAttribute(20, dark ? 1 : 0);
        bool customCaption = !contrast && theme != WindowTheme.System;
        CaptionAttribute(35, customCaption ? ColorTranslator.ToWin32(dark ? Color.FromArgb(24, 25, 28) : Color.White) : -1);
        CaptionAttribute(36, customCaption ? ColorTranslator.ToWin32(dark ? Color.White : Color.FromArgb(31, 41, 55)) : -1);
    }

    private void CaptionAttribute(int attribute, int value)
    {
        if (IsHandleCreated) DwmSetWindowAttribute(Handle, attribute, ref value, sizeof(int));
    }

    private static void Style(Control control, Color background, Color card, Color text, Color field, Color border)
    {
        if (Equals(control.Tag, "card") || control is SurfacePanel) background = card;
        control.ForeColor = text;
        if (control is PictureBox) control.BackColor = Color.FromArgb(12, 14, 17);
        else if (control is SettingsButton)
        {
            var button = (SettingsButton)control;
            button.UseVisualStyleBackColor = false;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = border;
            button.BackColor = background;
            button.Fill = field;
        }
        else if (control is ComboBox)
        {
            var combo = (ComboBox)control;
            combo.FlatStyle = FlatStyle.Flat;
            combo.BackColor = field;
            var mode=SystemInformation.HighContrast?DrawMode.Normal:DrawMode.OwnerDrawFixed;
            if(combo.DrawMode!=mode)
            {
                combo.DrawItem-=DrawChoice;
                combo.DrawMode=mode;
                if(mode!=DrawMode.Normal)combo.DrawItem+=DrawChoice;
            }
            if (combo.DrawMode != DrawMode.Normal)
            {
                int height=combo.Font.Height+2;
                if(combo.ItemHeight!=height)combo.ItemHeight=height;
            }
        }
        else if (control is NumericUpDown || control is TextBox)
            control.BackColor = field;
        else
        {
            if (control is CheckBox)
            {
                ((CheckBox)control).UseVisualStyleBackColor = false;
                ((CheckBox)control).FlatStyle = FlatStyle.Flat;
            }
            control.BackColor = background;
        }
        if (control is ScrollableControl || control is ListBox || control is ComboBox) ApplyScrollTheme(control);
        foreach (Control child in control.Controls) Style(child, background, card, text, field, border);
    }

    private static void FitChoice(ComboBox choice,int maximumWidth=int.MaxValue)
    {
        int text = 0;
        foreach (object item in choice.Items)
            text = Math.Max(text, TextRenderer.MeasureText(choice.GetItemText(item), choice.Font).Width);
        int required = text + SystemInformation.VerticalScrollBarWidth + 16;
        choice.Width = Math.Min(maximumWidth,Math.Max(choice.Width,required));
        choice.DropDownWidth = Math.Max(choice.Width,required);
    }

    private static void DrawChoice(object sender, DrawItemEventArgs args)
    {
        var combo = (ComboBox)sender;
        bool field = (args.State & DrawItemState.ComboBoxEdit) != 0;
        bool selected = !field && (args.State & DrawItemState.Selected) != 0;
        using (var brush = new SolidBrush(selected ? SystemColors.Highlight : combo.BackColor))
            args.Graphics.FillRectangle(brush, args.Bounds);
        if (args.Index < 0) return;
        Color color = selected ? SystemColors.HighlightText : combo.ForeColor;
        if (!combo.Enabled) color = DisabledColor(combo.BackColor);
        TextRenderer.DrawText(args.Graphics, combo.GetItemText(combo.Items[args.Index]), combo.Font,
            args.Bounds, color, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if (selected) args.DrawFocusRectangle();
    }

    private static Color DisabledColor(Color background)
    {
        return background.GetBrightness() < 0.5 ? Color.FromArgb(162, 170, 184) : Color.FromArgb(101, 113, 128);
    }

    private static Color Accent(Color background)
    {
        return background.GetBrightness() < .5 ? Color.FromArgb(146,180,225) : Color.FromArgb(44,91,145);
    }

    private static void RoundFill(Graphics g, Rectangle box, int radius, Color color)
    {
        if (box.Width < 1 || box.Height < 1) return;
        using (var brush = new SolidBrush(color))
        {
            radius = Math.Min(radius, Math.Min(box.Width,box.Height)/2);
            if (radius < 2) { g.FillRectangle(brush,box); return; }
            using (var path = new GraphicsPath())
            {
                int d = radius * 2;
                path.AddArc(box.X, box.Y, d, d, 180, 90);
                path.AddArc(box.Right-d, box.Y, d, d, 270, 90);
                path.AddArc(box.Right-d, box.Bottom-d, d, d, 0, 90);
                path.AddArc(box.X, box.Bottom-d, d, d, 90, 90);
                path.CloseFigure();
                var mode = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillPath(brush,path);
                g.SmoothingMode = mode;
            }
        }
    }

    private sealed class SurfacePanel : Panel
    {
        internal SurfacePanel() { DoubleBuffered = true; }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent == null ? BackColor : Parent.BackColor);
            RoundFill(e.Graphics,ClientRectangle,Math.Max(4,DeviceDpi/12),BackColor);
        }
    }

    private sealed class ScrollTheme
    {
        internal bool? Dark;
        internal ScrollTheme(Control control) { control.HandleCreated+=OnHandleCreated; }
        private void OnHandleCreated(object sender,EventArgs e)
        {
            Dark=null;
            Apply((Control)sender);
        }
        internal void Apply(Control control)
        {
            if(!control.IsHandleCreated)return;
            bool dark=!SystemInformation.HighContrast && control.BackColor.GetBrightness()<.5;
            if(Dark==dark)return;
            Dark=dark;
            SetWindowTheme(control.Handle,dark?"DarkMode_Explorer":null,null);
        }
    }

    private static readonly ConditionalWeakTable<Control,ScrollTheme> scrollThemes=new ConditionalWeakTable<Control,ScrollTheme>();
    private static void ApplyScrollTheme(Control control)
    {
        scrollThemes.GetValue(control,item=>new ScrollTheme(item)).Apply(control);
    }

    private sealed class SettingsButton : Button
    {
        internal Color Fill;
        internal bool Navigation, Primary;
        private bool hovered,active;
        internal bool Active
        {
            get { return active; }
            set { if(active!=value){active=value;Invalidate();} }
        }
        internal SettingsButton()
        {
            Padding = new Padding(7, 1, 7, 1);
            MinimumSize = new Size(74, 34);
            FlatStyle = FlatStyle.Flat;
        }

        protected override void OnMouseEnter(EventArgs e) { if(!hovered){hovered=true;Invalidate();}base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { if(hovered){hovered=false;Invalidate();}base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs args)
        {
            if (SystemInformation.HighContrast)
            {
                base.OnPaint(args);
                return;
            }
            args.Graphics.Clear(BackColor);
            Color accent=Accent(BackColor);
            Color fill=Primary ? (BackColor.GetBrightness()<.5 ? Color.FromArgb(49,69,93) : Color.FromArgb(221,234,250)) : Fill;
            if(hovered && Enabled) fill=ControlPaint.Light(fill,.18f);
            if(!Navigation || hovered) RoundFill(args.Graphics,ClientRectangle,Math.Max(4,DeviceDpi/14),fill);
            Color text=Enabled ? (Navigation && !Active ? DisabledColor(BackColor) : ForeColor) : DisabledColor(BackColor);
            TextRenderer.DrawText(args.Graphics, Text, Font, ClientRectangle, text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                (ShowKeyboardCues ? (TextFormatFlags)0 : TextFormatFlags.HidePrefix));
            if(Navigation && Active)
            {
                int width=Math.Min(Width-10,TextRenderer.MeasureText(Text.Replace("&",""),Font).Width-4);
                RoundFill(args.Graphics,new Rectangle((Width-width)/2,Height-5,width,3),2,accent);
            }
            if(Focused && ShowFocusCues)
            {
                var box=Rectangle.Inflate(ClientRectangle,-2,-2);
                ControlPaint.DrawBorder(args.Graphics,box,accent,ButtonBorderStyle.Solid);
            }
            // Button.Paint subscribers provide compact color swatches.
            RaisePaintEvent(this,args);
        }
    }

    private sealed class SettingsCombo : ComboBox
    {
        private Action afterClose;

        internal void AfterClose(Action update)
        {
            if(!DroppedDown){update();return;}
            afterClose-=update;
            afterClose+=update;
        }

        protected override void OnDropDownClosed(EventArgs e)
        {
            base.OnDropDownClosed(e);
            var update=afterClose;
            afterClose=null;
            if(update!=null && !IsDisposed && IsHandleCreated)
                BeginInvoke(new Action(()=>
                {
                    if(!IsDisposed)AfterClose(update);
                }));
        }

        internal void SetChoices(object[] choices,int selected)
        {
            bool same=Items.Cast<object>().SequenceEqual(choices);
            if(same && SelectedIndex==selected)return;
            if(!same)BeginUpdate();
            try
            {
                if(!same)
                {
                    Items.Clear();
                    Items.AddRange(choices);
                    if(choices.Length!=0)
                        DropDownWidth=Math.Max(Width,choices.Max(item=>TextRenderer.MeasureText(GetItemText(item),Font).Width+26));
                }
                if(SelectedIndex!=selected)SelectedIndex=selected;
            }
            finally { if(!same)EndUpdate(); }
        }
    }

    private static Color ControlPaintDarkEdge(Color background)
    {
        return background.GetBrightness()<.5 ? Color.FromArgb(63,68,76) : Color.FromArgb(181,193,208);
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct NativePaintState
    {
        internal IntPtr Dc;
        internal int Erase;
        internal Rectangle Area;
        internal int Restore,Update;
        internal fixed byte Reserved[32];
    }

    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr window,out NativePaintState state);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr window,ref NativePaintState state);

    private static bool PaintSkinnedControl(Control control,ref Message message,Action<Graphics> draw)
    {
        if(message.Msg==0x14) { message.Result=new IntPtr(1);return true; } // The skin paints the background.
        bool paint=message.Msg==0xF;
        if(!paint && (message.Msg!=0x318 || message.WParam==IntPtr.Zero))return false;
        var state=default(NativePaintState);
        IntPtr dc=paint?BeginPaint(control.Handle,out state):message.WParam;
        try
        {
            if(dc!=IntPtr.Zero)
            using(var target=Graphics.FromHdc(dc))
            {
                if(!paint)draw(target);
                else using(var buffer=BufferedGraphicsManager.Current.Allocate(target,control.ClientRectangle))
                {
                    draw(buffer.Graphics);
                    buffer.Render(target);
                }
            }
        }
        finally { if(paint)EndPaint(control.Handle,ref state); }
        message.Result=IntPtr.Zero;
        return true;
    }

    private sealed class ThemeSlider : TrackBar
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SliderRect { internal int Left,Top,Right,Bottom; }

        [DllImport("user32.dll",EntryPoint="SendMessageW")]
        private static extern IntPtr ReadSliderRect(IntPtr window,int message,IntPtr ignored,out SliderRect bounds);

        protected override void WndProc(ref Message message)
        {
            if(!SystemInformation.HighContrast && IsHandleCreated && Width>=6 && Height>=6 &&
                (message.Msg==0xF || message.Msg==0x14 || message.Msg==0x318) &&
                PaintSkinnedControl(this,ref message,DrawTrack))return;
            base.WndProc(ref message);
        }

        private void DrawTrack(Graphics surface)
        {
            // Query native geometry. The managed Value getter synchronizes the cached
            // value and can consume the change before WinForms raises ValueChanged.
            SliderRect channel,handle;
            ReadSliderRect(Handle,0x41A,IntPtr.Zero,out channel); // TBM_GETCHANNELRECT
            ReadSliderRect(Handle,0x419,IntPtr.Zero,out handle); // TBM_GETTHUMBRECT
            int x=(handle.Left+handle.Right)/2, y=(handle.Top+handle.Bottom)/2;
            surface.Clear(BackColor);
            if(channel.Right<=channel.Left || handle.Right<=handle.Left || handle.Bottom<=handle.Top)return;
            int thumb=Math.Min(Math.Max(10,DeviceDpi/9),Math.Min(handle.Right-handle.Left,handle.Bottom-handle.Top));
            Color accent=Enabled?Accent(BackColor):DisabledColor(BackColor);
            RoundFill(surface,new Rectangle(channel.Left,y-2,channel.Right-channel.Left,4),2,ControlPaintDarkEdge(BackColor));
            RoundFill(surface,new Rectangle(channel.Left,y-2,x-channel.Left,4),2,accent);
            RoundFill(surface,new Rectangle(x-thumb/2,y-thumb/2,thumb,thumb),thumb/2,accent);
            if(Focused && ShowFocusCues)
                ControlPaint.DrawBorder(surface,Rectangle.Inflate(ClientRectangle,-1,-1),accent,ButtonBorderStyle.Dotted);
        }
    }

    private sealed class ThemeNumber : NumericUpDown
    {
        private readonly SpinSkin skin;
        internal ThemeNumber()
        {
            foreach(Control child in Controls)
                if(!(child is TextBox))
                {
                    skin=new SpinSkin(this,child);
                    break;
                }
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing && skin!=null)skin.Dispose();
            base.Dispose(disposing);
        }

        private sealed class SpinSkin : NativeWindow,IDisposable
        {
            private readonly ThemeNumber owner;
            private readonly Control child;
            internal SpinSkin(ThemeNumber owner,Control child)
            {
                this.owner=owner;this.child=child;
                child.HandleCreated+=Attach;child.HandleDestroyed+=Detach;
                if(child.IsHandleCreated)Attach(child,EventArgs.Empty);
            }
            private void Attach(object sender,EventArgs args){AssignHandle(child.Handle);}
            private void Detach(object sender,EventArgs args){if(Handle!=IntPtr.Zero)ReleaseHandle();}
            protected override void WndProc(ref Message m)
            {
                if((m.Msg==0xF || m.Msg==0x14 || m.Msg==0x318) && Handle!=IntPtr.Zero &&
                    owner.BackColor.GetBrightness()<.5f && !SystemInformation.HighContrast && child.Width>=6 && child.Height>=6 &&
                    PaintSkinnedControl(child,ref m,DrawArrows))return;
                base.WndProc(ref m);
            }
            private void DrawArrows(Graphics graphics)
            {
                int w=child.Width,h=child.Height;
                using(var pen=new Pen(owner.Enabled?owner.ForeColor:DisabledColor(owner.BackColor)))
                {
                    graphics.Clear(owner.BackColor);
                    int x=w/2,y=h/4;
                    graphics.DrawLines(pen,new[]{new Point(x-3,y+1),new Point(x,y-2),new Point(x+3,y+1)});
                    y=h*3/4;
                    graphics.DrawLines(pen,new[]{new Point(x-3,y-1),new Point(x,y+2),new Point(x+3,y-1)});
                }
            }
            public void Dispose()
            {
                child.HandleCreated-=Attach;child.HandleDestroyed-=Detach;Detach(child,EventArgs.Empty);
            }
        }
    }

    private static string[] DroppedPaths(IDataObject data)
    {
        return data != null && data.GetDataPresent(DataFormats.FileDrop, false) ?
            data.GetData(DataFormats.FileDrop, false) as string[] : null;
    }

    internal static bool SupportedFile(string path)
    {
        if (String.IsNullOrWhiteSpace(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".mp4": case ".gif": case ".png": case ".jpg": case ".jpeg": return true;
            default: return false;
        }
    }

    private void CheckDrop(object sender, DragEventArgs args)
    {
        args.Effect = choose.Enabled && DroppedPaths(args.Data) != null ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void DropImage(object sender, DragEventArgs args)
    {
        if (!choose.Enabled) return;
        string[] files = DroppedPaths(args.Data);
        if (files == null || files.Length != 1 || !SupportedFile(files[0]))
        {
            selectionStatus = L.DropASinglePNGJPEGGIFOr;
            UpdateControls();
            return;
        }
        BeginImport(files[0]);
    }

    private int AskVideoRate(int failedRate=0)
    {
        using(var dialog=new Form {Text=L.ImportMP4,StartPosition=FormStartPosition.CenterParent,ShowInTaskbar=false,
            FormBorderStyle=FormBorderStyle.FixedDialog,MinimizeBox=false,MaximizeBox=false,Font=Font,
            AutoScaleMode=AutoScaleMode.Font,ClientSize=new Size(425,failedRate==0?150:205)})
        {
            var stack=Stack(new Padding(14));
            if(failedRate!=0)StackRow(stack,TextLine(L.At+failedRate+L.FPSExceedsTheMemoryBudgetChooseA,380),true);
            StackRow(stack,TextLine(L.ImportFrameRate),true);
            var rate=new SettingsCombo { DropDownStyle=ComboBoxStyle.DropDownList,AccessibleName=L.ImportFrameRate,Width=150 };
            var rates=Array.FindAll(FrameRates,n=>n>0 && (failedRate==0 || n<failedRate));
            foreach(int value in rates)rate.Items.Add(value+" FPS");
            rate.SelectedIndex=failedRate==0?Array.IndexOf(rates,15):rates.Length-1;
            StackRow(stack,rate);
            var ok=new SettingsButton {Text=L.Import,AutoSize=true,DialogResult=DialogResult.OK};
            var cancel=new SettingsButton {Text=L.Cancel,AutoSize=true,DialogResult=DialogResult.Cancel};
            StackRow(stack,Row(ok,cancel));
            dialog.Controls.Add(stack);
            dialog.AcceptButton=ok;dialog.CancelButton=cancel;dialog.ActiveControl=rate;
            if(darkPalette.HasValue)Style(dialog,canvasColor,panelColor,textColor,inputColor,edgeColor);
            return dialog.ShowDialog(this)==DialogResult.OK?rates[rate.SelectedIndex]:0;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("uxtheme.dll",CharSet=CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr window,string appName,string idList);
}
