using System.Drawing.Printing;
using ScanView.Classes;

namespace ScanView.Forms;

/// <summary>ScanView: Seiten scannen (WIA), als Miniaturen ordnen und per
/// Tesseract + PDFsharp in eine durchsuchbare PDF schreiben.</summary>
public partial class MainForm : Form, IMessageFilter
{
    private const int WM_MOUSEWHEEL = 0x020A;

    /// <summary>Mausrad über der Seitenübersicht: mit Strg durch die Zoomstufen, ohne Strg scrollen —
    /// als Nachrichtenfilter, weil Radnachrichten sonst nur das fokussierte Control erreichen
    /// (und z.B. eine fokussierte Scan-Combo verstellen würden statt die Übersicht zu bewegen).</summary>
    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg != WM_MOUSEWHEEL) { return false; }
        // ActiveForm statt Enabled: ShowDialog deaktiviert den Owner nur nativ, die Enabled-Property bleibt true
        if (Form.ActiveForm != this || !flowPanel.Visible) { return false; } // Dialog offen bzw. Kopiermodus aktiv
        if (!flowPanel.RectangleToScreen(flowPanel.ClientRectangle).Contains(Cursor.Position)) { return false; }
        if ((ModifierKeys & Keys.Control) == 0)
        {
            NativeMethods.SendMessage(flowPanel.Handle, WM_MOUSEWHEEL, m.WParam, m.LParam); // AutoScroll der Übersicht übernimmt
            return true;
        }
        var delta = (short)((long)m.WParam >> 16);
        if (delta > 0) { BtnZoomIn_Click(this, EventArgs.Empty); }
        else { BtnZoomOut_Click(this, EventArgs.Empty); }
        return true; // nicht zusätzlich scrollen
    }

    // Zoomstufen für −/+ im A4-Verhältnis (Breite; Höhe = Breite × 1,4); die oberen Stufen für große Bildschirme
    private static readonly int[] ThumbWidths = [100, 130, 160, 200, 240, 280, 340, 410, 490, 590, 700];
    private const int IconThumbWidth = 160; // Ansicht „Symbole" und Startgröße
    private int thumbWidth = IconThumbWidth; // Ansicht-Modi dürfen von den Zoomstufen abweichen

    private readonly string sessionFolder; // Seitenablage: persistent, damit „Seiten behalten" beim Beenden möglich ist
    private readonly bool selfTest;
    private int scanCounter;
    private const int NumberHeight = 18; // Streifen für die Seitenzahl unter dem Bild
    private const int ThumbImageWidth = 800; // Miniaturbilder verkleinert vorhalten (voller Scan wäre ~25 MB je Seite);
                                             // zugleich die Obergrenze der DARSTELLUNG — so wird nie hochskaliert
    private const int FramePadding = 8;  // Rahmen oben und seitlich um das Seitenbild
    private static readonly Color SelectionColor = Color.FromArgb(0xA6, 0xD0, 0xF1); // Rahmen und Seitenzahl-Streifen der markierten Seite
    private static readonly Color FrameColor = Color.LightGray; // derselbe Rahmen im Ruhezustand

    private Panel? selected; // Anker der Markierung (zuletzt angeklickt): Ziel für Zuschneiden, Verschieben, Einfügen, Statuszeile
    private readonly HashSet<Panel> marked = []; // alle markierten Miniaturen (enthält den Anker) — Löschen, Drehen, Speichern, Drucken, Faxen
    private Panel? cursor; // Tastatur-Position (weicht bei Umschalt+Pfeil vom Anker ab)
    private Point dragStart; // Mausposition beim Drücken — Start des Miniatur-Ziehens
    private string? selectedScannerId; // DeviceID, TestPageId oder null (= noch kein Gerät gewählt)
    private string? selectedScannerName;
    private FormWindowState previousWindowState; // zum Verlassen des Vollbildmodus
    private readonly AppSettings settings;
    private readonly PrinterSettings copyPrinterSettings = new(); // Kopiermodus: gewählter Drucker samt Treiber-Einstellungen
    private readonly List<PaperSize> copyPaperSizes = []; // Papierformate des gewählten Druckers (parallel zur Combo)
    private readonly List<PaperSource> copyPaperSources = []; // Papierzufuhren des gewählten Druckers (parallel zur Combo)
    private Font? copyModeBoldFont; // „Kopiermodus beenden" fett, solange der Modus aktiv ist
    private bool pendingStiScan;   // Start über die Scanner-Taste: nach dem Anzeigen sofort scannen
    private bool ocrBusy;          // Texterkennung läuft im Hintergrund — Beenden solange abweisen

    public MainForm() : this(false) // parameterlos für den Windows-Forms-Designer
    {
    }

    public MainForm(bool selfTest, string? stiDeviceId = null)
    {
        this.selfTest = selfTest;
        settings = AppSettings.Load();
        if (string.IsNullOrEmpty(settings.Language)) // einmalig die Sprachwahl des Installers übernehmen
        {
            try
            {
                var languageDefault = Path.Combine(AppContext.BaseDirectory, "language.default");
                if (File.Exists(languageDefault)) { settings.Language = File.ReadAllText(languageDefault).Trim(); }
            }
            catch (IOException) { }
            if (string.IsNullOrEmpty(settings.Language)) { settings.Language = "de"; }
        }
        Lng.Initialize(selfTest ? "de" : settings.Language); // der Selbsttest-Screenshot bleibt deutsch
        InitializeComponent();
        Lng.Apply(this); // Designer-Texte übersetzen (direkt nach InitializeComponent)
        Lng.Apply(thumbContextMenu);
        Lng.Apply(toolTip, comboDpi, trackBrightness); // ToolTip-Komponente (Designer) — kein Kind des Formulars
        Lng.TranslateItems(comboColor, comboArea, comboFeed, comboCopyDuplex); // alle werden über SelectedIndex ausgewertet
        linkCopyProperties.Left = comboCopyPrinter.Right - linkCopyProperties.Width; // rechtsbündig (Textbreite je Sprache)
        linkProfiles.Left = comboProfile.Right - linkProfiles.Width; // dito — der Text ist seit der Profilverwaltung statisch
        toolStrip.Renderer = new BigArrowRenderer();
        // Eigenes Menü statt des auto-generierten: das erbt in WinForms live die fette
        // 11-pt-Schrift des Toolbar-Buttons (gleiche Lösung wie in PDFlight)
        splitScan.DropDown = new ToolStripDropDownMenu { Font = new Font(Font.FontFamily, 9f) };
        sessionFolder = selfTest // der Selbsttest bleibt in einem Wegwerf-Ordner
            ? Path.Combine(Path.GetTempPath(), "ScanView_" + Guid.NewGuid().ToString("N"))
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScanView", "Seiten");
        Directory.CreateDirectory(sessionFolder);
        foreach (var file in Directory.EnumerateFiles(sessionFolder, "scan_*")) // Zähler hinter vorhandene Seiten setzen
        {
            if (int.TryParse(Path.GetFileNameWithoutExtension(file).AsSpan(5), out var number)) { scanCounter = Math.Max(scanCounter, number); }
        }
        static int Clamped(int value, ComboBox combo, int fallback) => value >= 0 && value < combo.Items.Count ? value : fallback;
        updatingProfiles = true; // Restore ist programmatisch — ScanSetting_Changed liefe sonst vor dem Befüllen der Profil-Combo
        comboDpi.SelectedIndex = Clamped(settings.DpiIndex, comboDpi, 2);      // Standard: 300 dpi — der OCR-Sweet-Spot
        comboColor.SelectedIndex = Clamped(settings.ColorIndex, comboColor, 0);
        comboArea.SelectedIndex = Clamped(settings.AreaIndex, comboArea, 0);
        comboFeed.SelectedIndex = Clamped(settings.FeedIndex, comboFeed, 0);
        trackBrightness.Value = Math.Clamp(settings.Brightness, trackBrightness.Minimum, trackBrightness.Maximum);
        RefreshProfileCombo(settings.ScanProfile); // Profilnamen listen; die Werte kommen aus den Einzel-Settings
        ScanSetting_Changed(this, EventArgs.Empty); // die gemerkte Profilwahl nur behalten, wenn die Werte noch dazu passen
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } // Fenstersymbol = Programmicon der EXE
        catch (Exception ex) when (ex is ArgumentException or IOException) { }
        ApplyToolbarIcons();
        ApplyMenuIcons();
        Application.AddMessageFilter(this); // Strg+Mausrad-Zoom (s. PreFilterMessage)
        if (!selfTest) // der Selbsttest-Screenshot soll deterministisch bleiben
        {
            RestoreWindowBounds();
            flowPanel.BackColor = Color.FromArgb(settings.OverviewBackColor); // Hintergrund der Seitenübersicht
            thumbWidth = Math.Max(ThumbWidths[0], settings.ThumbWidth);
            selectedScannerId = settings.ScannerId; // zuletzt benutzter Scanner; geprüft wird erst beim Scannen
            selectedScannerName = settings.ScannerName;
            foreach (var file in settings.PageFiles.Where(f => File.Exists(f) && ScanService.IsReadableImage(f))) { AddPage(file); } // „Seiten behalten"
            Select(null);
            if (stiDeviceId != null) // Start über die Scanner-Taste: das auslösende Gerät verwenden und sofort scannen
            {
                var device = ScanService.ListScanners(includeTwain: false).FirstOrDefault(s => string.Equals(s.Id, stiDeviceId, StringComparison.OrdinalIgnoreCase)); // die Taste meldet ein WIA-Gerät
                if (device != null)
                {
                    selectedScannerId = device.Id;
                    selectedScannerName = device.Name;
                }
                pendingStiScan = true;
            }
        }
    }

    /// <summary>Beenden-Verhalten aus den Optionen: Seiten behalten, nach Rückfrage leeren oder still leeren.</summary>
    private void MainForm_FormClosing(object sender, FormClosingEventArgs e)
    {
        if (ocrBusy) { e.Cancel = true; return; } // erst die laufende Texterkennung fertigstellen
        if (selfTest) { return; }
        var pages = flowPanel.Controls.Cast<Panel>().Select(p => PathOf(p)).ToList();
        var keep = pages.Count > 0 && (settings.ExitAction == 0
            || (settings.ExitAction == 1 && !TaskDlg.ConfirmTaskDlg(Handle, Lng.T("Seitenübersicht leeren?"),
                Lng.T("Bei Nein stehen die Seiten beim nächsten Programmstart wieder in der Übersicht."))));
        settings.PageFiles = keep ? pages : [];
        try
        {
            if (keep) // nicht mehr referenzierte Dateien (entfernte Seiten, Zwischenablage-Reste) trotzdem aufräumen
            {
                foreach (var file in Directory.EnumerateFiles(sessionFolder).Where(f => !pages.Contains(f, StringComparer.OrdinalIgnoreCase)))
                {
                    File.Delete(file);
                }
            }
            else { Directory.Delete(sessionFolder, true); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Versieht die Toolbar-Buttons mit Symbolen aus der Windows-Symbolschrift
    /// "Segoe MDL2 Assets" — fehlt sie, bleiben es reine Textbuttons.</summary>
    private void ApplyToolbarIcons()
    {
        if (!ToolbarIcons.FontAvailable) { return; }
        var edge = LogicalToDeviceUnits(24);
        toolStrip.ImageScalingSize = new Size(edge, edge);
        var size = toolStrip.ImageScalingSize;
        void Set(ToolStripItem item, char glyph, bool imageOnly = false)
        {
            item.Image = ToolbarIcons.Get(glyph, size);
            item.TextImageRelation = TextImageRelation.ImageAboveText;
            item.DisplayStyle = imageOnly ? ToolStripItemDisplayStyle.Image : ToolStripItemDisplayStyle.ImageAndText;
        }
        Set(splitScan, ToolbarIcons.Scan);
        Set(btnImport, ToolbarIcons.Import);
        Set(btnSave, ToolbarIcons.Save);
        Set(btnPrint, ToolbarIcons.Print);
        Set(btnFax, ToolbarIcons.Fax);
        Set(btnMoveLeft, ToolbarIcons.Previous, imageOnly: true);
        Set(btnMoveRight, ToolbarIcons.Next, imageOnly: true);
        Set(btnRemove, ToolbarIcons.Delete);
        Set(btnCrop, ToolbarIcons.Crop);
        Set(btnCopyMode, ToolbarIcons.Copy);
        Set(btnNew, ToolbarIcons.Page);
        Set(btnZoomIn, ToolbarIcons.ZoomIn, imageOnly: true);
        Set(btnZoomOut, ToolbarIcons.ZoomOut, imageOnly: true);
    }

    /// <summary>Symbole für alle Menüeinträge (16 px, wie in PDFlight).</summary>
    private void ApplyMenuIcons()
    {
        if (!ToolbarIcons.FontAvailable) { return; }
        var size = LogicalToDeviceUnits(new Size(16, 16));
        menuStrip.ImageScalingSize = size;
        Image Icon16(char glyph) => ToolbarIcons.Get(glyph, size);
        menuFileNew.Image = Icon16(ToolbarIcons.Page);
        menuFileImport.Image = Icon16(ToolbarIcons.Import);
        menuFileSave.Image = Icon16(ToolbarIcons.Save);
        menuFilePrint.Image = Icon16(ToolbarIcons.Print);
        menuFileClose.Image = Icon16(ToolbarIcons.Power);
        menuEditUndo.Image = Icon16(ToolbarIcons.Undo);
        menuEditDuplicate.Image = Icon16(ToolbarIcons.Copy);
        menuEditDelete.Image = Icon16(ToolbarIcons.Delete);
        menuEditCrop.Image = Icon16(ToolbarIcons.Crop);
        menuEditRotateLeft.Image = ToolbarIcons.GetMirrored(ToolbarIcons.Rotate, size);
        menuEditRotate180.Image = Icon16(ToolbarIcons.Rotate180);
        menuEditRotateRight.Image = Icon16(ToolbarIcons.Rotate);
        menuEditBacks.Image = Icon16(ToolbarIcons.Interleave);
        menuEditReverse.Image = Icon16(ToolbarIcons.Sort);
        menuViewFitWidth.Image = Icon16(ToolbarIcons.FitFrame);
        menuViewFitPage.Image = Icon16(ToolbarIcons.SinglePage);
        menuViewTwoPages.Image = Icon16(ToolbarIcons.TwoPages);
        menuViewIcons.Image = Icon16(ToolbarIcons.GridView);
        menuViewZoomIn.Image = Icon16(ToolbarIcons.ZoomIn);
        menuViewZoomOut.Image = Icon16(ToolbarIcons.ZoomOut);
        menuViewFullScreen.Image = Icon16(ToolbarIcons.FullScreen);
        menuExtrasScan.Image = Icon16(ToolbarIcons.Scan);
        menuExtrasScanner.Image = Icon16(ToolbarIcons.Scan);
        menuExtrasFax.Image = Icon16(ToolbarIcons.Fax);
        menuExtrasOptions.Image = Icon16(ToolbarIcons.Settings);
        menuHelpShortcuts.Image = Icon16(ToolbarIcons.Help);
        menuHelpUpdate.Image = Icon16(ToolbarIcons.UpdateSearch);
        menuHelpAbout.Image = Icon16(ToolbarIcons.Info);
        thumbContextMenu.ImageScalingSize = size; // Kontextmenü der Miniaturen
        contextCrop.Image = Icon16(ToolbarIcons.Crop);
        contextRotateLeft.Image = ToolbarIcons.GetMirrored(ToolbarIcons.Rotate, size);
        contextRotate180.Image = Icon16(ToolbarIcons.Rotate180);
        contextRotateRight.Image = Icon16(ToolbarIcons.Rotate);
        contextDuplicate.Image = Icon16(ToolbarIcons.Copy);
        contextDelete.Image = Icon16(ToolbarIcons.Delete);
        contextOpenViewer.Image = Icon16(ToolbarIcons.OpenFile);
    }


    private void ContextOpenViewer_Click(object sender, EventArgs e)
    {
        if (selected == null) { return; }
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(PathOf(selected)) { UseShellExecute = true });
    }

    // ------------------------------------------------------------------ Fensterposition merken

    private void RestoreWindowBounds()
    {
        Rectangle bounds = new(settings.WindowX, settings.WindowY, settings.WindowWidth, settings.WindowHeight);
        if (bounds.Width >= MinimumSize.Width && bounds.Height >= MinimumSize.Height
            && Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(bounds))) // Monitor kann inzwischen fehlen
        {
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
        }
        if (settings.WindowMaximized) { WindowState = FormWindowState.Maximized; }
    }

    private void SaveWindowBounds()
    {
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        settings.WindowX = bounds.X;
        settings.WindowY = bounds.Y;
        settings.WindowWidth = bounds.Width;
        settings.WindowHeight = bounds.Height;
        // Vollbild (F11, ohne Rahmen) nicht als "maximiert" einfrieren
        settings.WindowMaximized = WindowState == FormWindowState.Maximized && FormBorderStyle != FormBorderStyle.None;
        settings.Save();
    }

    // ------------------------------------------------------------------ Beenden mit Escape (aus PDFlight übernommen)

    /// <summary>Broadcast einer zweiten Instanz: dieses Fenster in den Vordergrund holen — bei der
    /// Scanner-Taste (WM_SCANSCANVIEW) zusätzlich sofort scannen. Dynamisch registrierte
    /// Nachrichten müssen per 'if' geprüft werden.</summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_SHOWSCANVIEW || m.Msg == NativeMethods.WM_SCANSCANVIEW)
        {
            if (WindowState == FormWindowState.Minimized) { WindowState = FormWindowState.Normal; }
            Activate();
            if (m.Msg == NativeMethods.WM_SCANSCANVIEW && Enabled) // nicht, während ein modaler Dialog offen ist
            {
                StartStiScanDelayed(); // erst den Vordergrundwechsel vollziehen lassen, dann scannen
            }
        }
        base.WndProc(ref m);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Control | Keys.Add when !panelCopyMode.Visible: BtnZoomIn_Click(this, EventArgs.Empty); return true; // Ziffernblock; Strg+± liegt auf den Menükürzeln
            case Keys.Control | Keys.Subtract when !panelCopyMode.Visible: BtnZoomOut_Click(this, EventArgs.Empty); return true;
            case Keys.Alt | Keys.Left when !panelCopyMode.Visible: MoveSelected(-1); return true;
            case Keys.Alt | Keys.Right when !panelCopyMode.Visible: MoveSelected(1); return true;
            case Keys.Control | Keys.Home when !panelCopyMode.Visible: return NavigateSelection(Keys.Home);
            case Keys.Control | Keys.End when !panelCopyMode.Visible: return NavigateSelection(Keys.End);
            // Pfeil-, Bild- und Pos1/Ende-Tasten nur, wenn die Übersicht den Fokus hat (Klick auf eine Miniatur) —
            // sonst gehören sie der fokussierten Scan-Combo bzw. dem Helligkeitsregler
            case Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown
                when flowPanel.Focused && !panelCopyMode.Visible:
                return NavigateSelection(keyData);
            case Keys.Shift | Keys.Left or Keys.Shift | Keys.Right or Keys.Shift | Keys.Up or Keys.Shift | Keys.Down
                or Keys.Shift | Keys.Home or Keys.Shift | Keys.End or Keys.Shift | Keys.PageUp or Keys.Shift | Keys.PageDown
                when flowPanel.Focused && !panelCopyMode.Visible:
                return NavigateSelection(keyData & ~Keys.Shift, extend: true); // Bereich vom Anker bis zur neuen Position
            case Keys.Escape | Keys.Shift when settings.CloseOnEscape: Close(); return true; // Umschalt+Esc beendet sofort
            case Keys.Escape when menuViewFullScreen.Checked: MenuViewFullScreen_Click(this, EventArgs.Empty); return true;
            case Keys.Escape when settings.CloseOnEscape: return HandleEscapeToClose();
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private DateTime lastEscape = DateTime.MinValue;

    /// <summary>Beenden erst beim zweiten Esc kurz hintereinander.</summary>
    private bool HandleEscapeToClose()
    {
        var now = DateTime.UtcNow;
        if ((now - lastEscape).TotalMilliseconds <= 1500) { Close(); return true; }
        lastEscape = now;
        statusLabel.Text = Lng.T("Esc erneut drücken, um das Programm zu beenden");
        return true;
    }

    /// <summary>Startet den Tasten-Scan erst, nachdem das Fenster gezeichnet und aktiviert ist —
    /// der Scan blockiert den UI-Thread; ein sofortiger Start ließe das Fenster bis zum
    /// Scan-Ende unsichtbar im Hintergrund hängen.</summary>
    private void StartStiScanDelayed()
    {
        var timer = new System.Windows.Forms.Timer { Interval = 250 };
        timer.Tick += (s, e) =>
        {
            timer.Stop();
            timer.Dispose();
            SplitScan_ButtonClick(this, EventArgs.Empty);
        };
        timer.Start();
    }

    private void MainForm_Shown(object sender, EventArgs e)
    {
        if (pendingStiScan) // Scanner-Taste: erst das Fenster anzeigen, dann scannen
        {
            pendingStiScan = false;
            Activate();
            StartStiScanDelayed();
            return;
        }
        if (!selfTest) { return; }
        // Selbsttest für die Werkzeugkette: zwei Testseiten, PDF erstellen, Ergebnis melden, beenden
        AddPage(ScanService.RenderTestPage(NextScanPath(), "Selbsttest Seite eins", "Der Blutdruck lag bei 120 zu 80 mmHg."));
        AddPage(ScanService.RenderTestPage(NextScanPath(), "Selbsttest Seite zwei", "Prüfung der Umlaute: Ärzte, Öfen, Übungen."));
        // Import-Einpassung: eine 600×400-Grafik (96 dpi, kein Papierformat) muss als A4-Querseite mit 300 dpi landen
        var graphic = Path.Combine(sessionFolder, "grafik.png");
        using (Bitmap small = new(600, 400)) { small.SetResolution(96, 96); using (var g = Graphics.FromImage(small)) { g.Clear(Color.LightSteelBlue); } small.Save(graphic, System.Drawing.Imaging.ImageFormat.Png); }
        var placed = Path.Combine(sessionFolder, "grafik-a4.png");
        var placedOk = false;
        if (IsOffPaperFormat(graphic))
        {
            ScanService.PlaceOnPage(graphic, placed, new SizeF(210, 297));
            using var check = ScanService.LoadUnlocked(placed);
            placedOk = check.Width == 3508 && check.Height == 2480 && Math.Round(check.HorizontalResolution) == 300 && !IsOffPaperFormat(placed);
        }
        var output = Path.Combine(sessionFolder, "Selbsttest.pdf");
        // synchron direkt über den Service — ein GetResult auf CreatePdfAsync würde den UI-Thread deadlocken
        OcrPdfService.CreateSearchablePdf([.. flowPanel.Controls.Cast<Panel>().Select(b => PathOf(b))], output, "deu", 75, null);
        var pageCount = 0;
        try
        {
            using var check = PdfSharp.Pdf.IO.PdfReader.Open(output, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            pageCount = check.PageCount;
        }
        catch (Exception ex) when (ex is PdfSharp.PdfSharpException or IOException or InvalidOperationException) { }
        // Seitengröße folgt der Scan-Auflösung: eine A4-Seite mit 150 dpi muss auch als A4 in der PDF landen
        var halfRes = Path.Combine(sessionFolder, "a4-150dpi.tif");
        using (var full = ScanService.LoadUnlocked(PathOf((Panel)flowPanel.Controls[0])))
        using (Bitmap half = new(1240, 1754))
        {
            half.SetResolution(150, 150);
            using (var g = Graphics.FromImage(half)) { g.DrawImage(full, 0, 0, 1240, 1754); }
            half.Save(halfRes, System.Drawing.Imaging.ImageFormat.Tiff);
        }
        var outputHalf = Path.Combine(sessionFolder, "Selbsttest150.pdf");
        OcrPdfService.CreateSearchablePdf([halfRes], outputHalf, "deu", 75, null);
        var a4At150 = false;
        try
        {
            using var check = PdfSharp.Pdf.IO.PdfReader.Open(outputHalf, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            a4At150 = Math.Abs(check.Pages[0].Width.Point - 595) < 3 && Math.Abs(check.Pages[0].Height.Point - 842) < 3; // A4 = 595 × 842 pt
        }
        catch (Exception ex) when (ex is PdfSharp.PdfSharpException or IOException or InvalidOperationException) { }
        OcrPdfService.CreateImagePdf([halfRes], outputHalf, 75, null); // derselbe Test für den Weg ohne Texterkennung
        try
        {
            using var check = PdfSharp.Pdf.IO.PdfReader.Open(outputHalf, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            a4At150 &= Math.Abs(check.Pages[0].Width.Point - 595) < 3 && Math.Abs(check.Pages[0].Height.Point - 842) < 3;
        }
        catch (Exception ex) when (ex is PdfSharp.PdfSharpException or IOException or InvalidOperationException) { a4At150 = false; }
        var outputA = Path.Combine(sessionFolder, "SelbsttestA.pdf"); // PDF/A: reiner Bild-PDF-Weg
        OcrPdfService.CreateImagePdf([.. flowPanel.Controls.Cast<Panel>().Select(b => PathOf(b))], outputA, 75, null,
            new PdfMeta("Selbsttest", "PDF/A-Prüfung", "Scan, Test", "ScanView", PdfA: true));
        var pageCountA = 0;
        try
        {
            using var check = PdfSharp.Pdf.IO.PdfReader.Open(outputA, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            pageCountA = check.PageCount;
            if (!PdfAHelper.Verify(outputA)) { pageCountA = 0; } // PDF/A-Bausteine müssen die Byte-Patches überstanden haben
        }
        catch (Exception ex) when (ex is PdfSharp.PdfSharpException or IOException or InvalidOperationException) { }
        using (var shot = new Bitmap(Width, Height))
        {
            DrawToBitmap(shot, new Rectangle(Point.Empty, Size));
            shot.Save(Path.Combine(AppContext.BaseDirectory, "selftest.png"));
        }
        BtnCopyMode_Click(this, EventArgs.Empty); // Kopiermodus-Ansicht ebenfalls festhalten
        using (var shot = new Bitmap(Width, Height))
        {
            DrawToBitmap(shot, new Rectangle(Point.Empty, Size));
            shot.Save(Path.Combine(AppContext.BaseDirectory, "selftest-copymode.png"));
        }
        using (SettingsForm settingsDialog = new("de", true, 0, "", Color.White, "deu", 75)) // und der Optionen-Dialog
        {
            settingsDialog.StartPosition = FormStartPosition.Manual;
            settingsDialog.Show(this);
            using var shot = new Bitmap(settingsDialog.Width, settingsDialog.Height);
            settingsDialog.DrawToBitmap(shot, new Rectangle(Point.Empty, settingsDialog.Size));
            shot.Save(Path.Combine(AppContext.BaseDirectory, "selftest-settings.png"));
        }
        using (SaveForm saveDialog = new(2, sessionFolder, "Selbsttest", "deu", 75, "ScanView", true)) // und der Speichern-Dialog
        {
            saveDialog.StartPosition = FormStartPosition.Manual;
            saveDialog.Show(this);
            using var shot = new Bitmap(saveDialog.Width, saveDialog.Height);
            saveDialog.DrawToBitmap(shot, new Rectangle(Point.Empty, saveDialog.Size));
            shot.Save(Path.Combine(AppContext.BaseDirectory, "selftest-save.png"));
        }
        using (var image = ScanService.LoadUnlocked(PathOf((Panel)flowPanel.Controls[0]))) // und der Zuschneide-Dialog
        using (CropForm cropDialog = new(image, Rectangle.Empty))
        {
            cropDialog.StartPosition = FormStartPosition.Manual;
            cropDialog.Show(this);
            Application.DoEvents(); // Shown-Ereignis (Startauswahl) braucht die Nachrichtenschleife
            using var shot = new Bitmap(cropDialog.Width, cropDialog.Height);
            cropDialog.DrawToBitmap(shot, new Rectangle(Point.Empty, cropDialog.Size));
            shot.Save(Path.Combine(AppContext.BaseDirectory, "selftest-crop.png"));
        }
        // WIA: Aufzählung mit einer unbekannten Geräte-ID (kein Scan) — die Objekte werden freigegeben, gemeldet wird „nicht gefunden"
        var wiaOk = ScanService.ScanFromDevice("selftest-kein-geraet", NextScanPath(), 300, 1, null, 0, false, null, out var wiaError) == null
            && (wiaError == Lng.T("Der gewählte Scanner wurde nicht gefunden. Ist er angeschlossen und eingeschaltet?")
                || wiaError == Lng.T("Die Windows-Bilderfassung (WIA) ist nicht verfügbar."));
        TwainService.ListSources(refresh: true); // TWAIN-Helfer: startet und listet (auch ohne Scanner), löst keinen Scan aus
        wiaOk &= TwainService.LastListSucceeded;
        // Mehrfachauswahl: Strg+A, Strg+Klick (abwählen), Umschalt (Bereich), Entfernen aller markierten Seiten und Rückgängig
        if (panelCopyMode.Visible) { BtnCopyMode_Click(this, EventArgs.Empty); } // Rückgängig ist im Kopiermodus gesperrt
        SelectAll();
        var firstThumb = (Panel)flowPanel.Controls[0];
        var multiOk = marked.Count == 2;
        ToggleSelect(firstThumb);
        multiOk &= marked.Count == 1 && !ReferenceEquals(selected, firstThumb);
        SelectRange(firstThumb);
        multiOk &= marked.Count == 2 && SelectedThumbs.Count == 2;
        BtnRemove_Click(this, EventArgs.Empty);
        multiOk &= flowPanel.Controls.Count == 0 && marked.Count == 0;
        MenuEditUndo_Click(this, EventArgs.Empty);
        multiOk &= flowPanel.Controls.Count == 2;
        SelectAll(); // Duplizieren: beide Seiten als Block dahinter, die Kopien sind markiert
        MenuEditDuplicate_Click(this, EventArgs.Empty);
        multiOk &= flowPanel.Controls.Count == 4 && marked.Count == 2 && selected != null && flowPanel.Controls.GetChildIndex(selected) == 3;
        MoveSelected(-1); // Block-Verschieben: beide markierten Kopien rücken gemeinsam eine Position vor
        multiOk &= SelectedThumbs.Select(t => flowPanel.Controls.GetChildIndex(t)).SequenceEqual([1, 2]);
        MoveSelected(-1);
        MoveSelected(-1); // am Anfang angekommen: kein weiterer Schritt
        multiOk &= SelectedThumbs.Select(t => flowPanel.Controls.GetChildIndex(t)).SequenceEqual([0, 1]) && !CanMoveSelected(-1);
        MenuEditUndo_Click(this, EventArgs.Empty);
        MenuEditUndo_Click(this, EventArgs.Empty); // beide Verschiebungen zurück
        multiOk &= SelectedThumbs.Select(t => flowPanel.Controls.GetChildIndex(t)).SequenceEqual([2, 3]);
        MenuEditUndo_Click(this, EventArgs.Empty);
        multiOk &= flowPanel.Controls.Count == 2;
        Application.RemoveMessageFilter(this);
        Hide(); // keine Paint-Zyklen mehr, während der Prozess mitten im Nachrichtenbetrieb endet
        Environment.Exit(pageCount == 2 && pageCountA == 2 && placedOk && multiOk && a4At150 && wiaOk ? 0 : 1);
    }

    private string NextScanPath() => Path.Combine(sessionFolder, $"scan_{++scanCounter:D3}.tif");

    private int SelectedDpi => int.Parse(comboDpi.Text.Split(' ')[0]);

    private int SelectedColorIntent => comboColor.SelectedIndex switch { 1 => 2, 2 => 4, _ => 1 }; // WIA: 1 Farbe, 2 Grau, 4 SW

    /// <summary>Zielformat fürs Einpassen importierter Grafiken: der eingestellte Scanbereich, sofern er
    /// ein Seitenformat ist — bei „maximal" und „Visitenkarte" bleibt es A4 (FromScanArea = false).</summary>
    private (string Name, SizeF Mm, bool FromScanArea) ImportPageFormat => comboArea.SelectedIndex switch
    {
        1 => ("A4", new SizeF(210, 297), true),
        2 => ("A5", new SizeF(148, 210), true),
        3 => ("A6", new SizeF(105, 148), true),
        4 => ("US-Letter", new SizeF(215.9f, 279.4f), true),
        _ => ("A4", new SizeF(210, 297), false),
    };

    /// <summary>Scanfenster in Millimetern — null steht für „maximal" (Gerätestandard).</summary>
    private SizeF? SelectedAreaMm => comboArea.SelectedIndex switch
    {
        1 => new SizeF(210, 297),       // A4
        2 => new SizeF(148, 210),       // A5
        3 => new SizeF(105, 148),       // A6
        4 => new SizeF(215.9f, 279.4f), // US-Letter
        5 => new SizeF(85, 54),         // Visitenkarte
        _ => null,                      // maximal
    };


    /// <summary>Helligkeit ist die Abweichung von der Mitte: der Wert mit Vorzeichen und
    /// Prozentzeichen, in Neutralstellung ganz ohne Zahl. Ruft auch die Profil-Prüfung auf —
    /// der VS-Designer verwaltet nur EINEN Handler je Ereignis, ein zweites Wiring
    /// (ScanSetting_Changed) würde er beim Regenerieren verwerfen.</summary>
    /// <summary>Die flachen Endmarken ⊖/⊕ unter dem Regler: ein Schritt dunkler bzw. heller.</summary>
    private void BtnDarker_Click(object sender, EventArgs e) => trackBrightness.Value = Math.Max(trackBrightness.Minimum, trackBrightness.Value - trackBrightness.SmallChange);

    private void BtnBrighter_Click(object sender, EventArgs e) => trackBrightness.Value = Math.Min(trackBrightness.Maximum, trackBrightness.Value + trackBrightness.SmallChange);

    private void TrackBrightness_ValueChanged(object sender, EventArgs e)
    {
        labelBrightness.Text = trackBrightness.Value == 0
            ? Lng.T("&Helligkeit:")
            : string.Format(Lng.T("&Helligkeit: {0} %"), trackBrightness.Value.ToString("+0;-0"));
        ScanSetting_Changed(sender, e);
    }

    // ------------------------------------------------------------------ Scannen

    private void SplitScan_ButtonClick(object sender, EventArgs e)
    {
        if (selectedScannerId == null) // noch kein Gerät gewählt: einzigen Scanner automatisch nehmen
        {
            var scanners = ScanService.ListScanners();
            if (scanners.Count == 1)
            {
                selectedScannerId = scanners[0].Id;
                selectedScannerName = scanners[0].Name;
                UpdateUiState();
            }
            else if (scanners.Count > 1) { splitScan.ShowDropDown(); return; } // Auswahl im Gerätemenü statt Windows-Dialog
            else
            {
                TaskDlg.MsgTaskDlg(Handle, Lng.T("Kein Scanner gefunden."),
                    Lng.T("Bitte schließe einen Scanner an oder schalte ihn ein."), TaskDialogIcon.Warning);
                return;
            }
        }
        statusLabel.Text = Lng.T("Scanne …");
        statusStrip.Refresh();
        // UseWaitCursor statt Cursor.Current: der Fortschritt pumpt Nachrichten und würde Cursor.Current sofort zurücksetzen
        Application.UseWaitCursor = true;
        // Eigene Fortschrittsanzeige mit Abbrechen (die WIA-Anzeige gibt es beim Speicher-Weg nicht); das
        // Hauptfenster ist währenddessen gesperrt, weil der Fortschritt über DoEvents Nachrichten verarbeitet –
        // per EnableWindow wie bei einem modalen Dialog, nicht per Enabled (das zeichnet alle Steuerelemente neu)
        using ProgressForm progressForm = new();
        progressForm.Text = Lng.T("Scannen");
        progressForm.CanCancel = true;
        progressForm.SetProgress(Lng.T("Scanne …"), 0, 100);
        NativeMethods.EnableWindow(Handle, false);
        progressForm.Show(this);
        progressForm.Activate(); // Fokus auf den Dialog, sonst bleibt das gesperrte Hauptfenster aktiv
        progressForm.Refresh();
        bool ScanProgress(int percent)
        {
            if (percent < 0) { progressForm.SetIndeterminate(Lng.T("Scanne …")); } // TWAIN: Fortschritt unbekannt
            else if (percent >= 100) { progressForm.SetProgress(Lng.T("Fertig"), 100, 100); } // alle Daten da – der Schlitten fährt nur noch zurück
            else { progressForm.SetProgress(string.Format(Lng.T("Scanne … {0} %"), percent), percent, 100); }
            Application.DoEvents();
            return !progressForm.CancelRequested;
        }
        string? scanned;
        string? scanError;
        try
        {
            scanned = ScanService.ScanFromDevice(selectedScannerId, NextScanPath(), SelectedDpi, SelectedColorIntent, SelectedAreaMm, trackBrightness.Value, comboFeed.SelectedIndex == 1, ScanProgress, out scanError);
        }
        finally
        {
            NativeMethods.EnableWindow(Handle, true); // vor dem Schließen freigeben, sonst springt die Aktivierung zu einem anderen Programm
            progressForm.Close();
            Activate();
            Application.UseWaitCursor = false;
        }
        if (scanned == null)
        {
            statusLabel.Text = Lng.T("Scan abgebrochen oder fehlgeschlagen");
            if (scanError != null) // echter Fehler — der Nutzer-Abbruch bleibt ohne Dialog
            {
                TaskDlg.MsgTaskDlg(Handle, Lng.T("Scannen fehlgeschlagen."), scanError, TaskDialogIcon.Error);
            }
            return;
        }
        if (panelCopyMode.Visible) { PrintCopy(scanned); return; } // Kopiermodus: direkt drucken statt sammeln
        AddPage(scanned);
        PushUndo(Lng.T("Seite gescannt"), () => RemovePageByPath(scanned));
    }

    // ------------------------------------------------------------------ Kopiermodus

    /// <summary>Kopiermodus umschalten: statt der Seitenübersicht erscheinen die Druckoptionen,
    /// und jeder Scan geht direkt an den Drucker.</summary>
    private void BtnCopyMode_Click(object sender, EventArgs e)
    {
        var active = !panelCopyMode.Visible;
        if (active && comboCopyPrinter.Items.Count == 0) // Druckerliste erst beim ersten Aufruf füllen
        {
            foreach (string printer in PrinterSettings.InstalledPrinters) { comboCopyPrinter.Items.Add(printer); }
            var storedIndex = settings.CopyPrinter != null ? comboCopyPrinter.Items.IndexOf(settings.CopyPrinter) : -1;
            var defaultIndex = storedIndex >= 0 ? storedIndex : comboCopyPrinter.Items.IndexOf(copyPrinterSettings.PrinterName); // sonst Standarddrucker
            comboCopyPrinter.SelectedIndex = defaultIndex >= 0 ? defaultIndex : (comboCopyPrinter.Items.Count > 0 ? 0 : -1);
            ApplyStoredCopySelections(); // gespeicherte Einstellungen (nach dem Laden der Druckerfähigkeiten)
        }
        panelCopyMode.Visible = active;
        flowPanel.Visible = !active;
        // Aktiv: zweizeilig, fett und ohne Symbol — inaktiv: einzeilig mit Symbol
        btnCopyMode.Text = active ? Lng.T("CopyMode.Stop", "Kopiermodus\nbeenden") : Lng.T("&Kopiermodus");
        copyModeBoldFont ??= new Font(toolStrip.Font, FontStyle.Bold);
        btnCopyMode.Font = active ? copyModeBoldFont : null; // null = ToolStrip-Schrift
        btnCopyMode.DisplayStyle = active || !ToolbarIcons.FontAvailable
            ? ToolStripItemDisplayStyle.Text
            : ToolStripItemDisplayStyle.ImageAndText;
        menuExtrasCopyMode.Checked = active;
        if (!active) { StoreCopyUiInSettings(); } // Änderungen sofort als gemeinsame Vorgabe übernehmen
        UpdateUiState(); // sperrt bzw. reaktiviert alles Seitenbezogene
        if (active) { statusLabel.Text = Lng.T("Kopiermodus: jeder Scan wird direkt gedruckt"); }
    }

    /// <summary>Überträgt die gespeicherten Druckvorgaben auf die Kopiermodus-Controls
    /// (nachdem die Fähigkeiten des gewählten Druckers geladen sind).</summary>
    private void ApplyStoredCopySelections()
    {
        var paperIndex = copyPaperSizes.FindIndex(p => p.RawKind == settings.CopyPaperRawKind);
        if (paperIndex >= 0) { comboCopyPaper.SelectedIndex = paperIndex; }
        var sourceIndex = copyPaperSources.FindIndex(s => s.RawKind == settings.CopyPaperSourceRawKind);
        if (sourceIndex >= 0) { comboCopySource.SelectedIndex = sourceIndex; }
        if (comboCopyDuplex.Enabled) { comboCopyDuplex.SelectedIndex = Math.Clamp(settings.CopyDuplexIndex, 0, comboCopyDuplex.Items.Count - 1); }
        numCopies.Value = Math.Clamp(settings.CopyCopies, (int)numCopies.Minimum, (int)numCopies.Maximum);
        if (chkCopyColor.Enabled) { chkCopyColor.Checked = settings.CopyColor; }
        chkCopyFit.Checked = settings.CopyFit;
    }

    /// <summary>Wendet die gespeicherten Druckvorgaben (Drucker, Exemplare, Duplex, Papier, Zufuhr,
    /// Farbe) auf ein Druckdokument an — dieselbe Voreinstellung wie im Kopiermodus.</summary>
    private void ApplySharedPrinterSettings(PrintDocument document)
    {
        var printerSettings = document.PrinterSettings;
        if (!string.IsNullOrEmpty(settings.CopyPrinter)
            && PrinterSettings.InstalledPrinters.Cast<string>().Contains(settings.CopyPrinter))
        {
            printerSettings.PrinterName = settings.CopyPrinter;
        }
        printerSettings.Copies = (short)Math.Clamp(settings.CopyCopies, 1, 99);
        try
        {
            if (printerSettings.CanDuplex)
            {
                printerSettings.Duplex = settings.CopyDuplexIndex switch { 1 => Duplex.Vertical, 2 => Duplex.Horizontal, _ => Duplex.Simplex };
            }
            foreach (PaperSize paper in printerSettings.PaperSizes)
            {
                if (paper.RawKind == settings.CopyPaperRawKind) { document.DefaultPageSettings.PaperSize = paper; break; }
            }
            foreach (PaperSource source in printerSettings.PaperSources)
            {
                if (source.RawKind == settings.CopyPaperSourceRawKind) { document.DefaultPageSettings.PaperSource = source; break; }
            }
            if (printerSettings.SupportsColor) { document.DefaultPageSettings.Color = settings.CopyColor; }
        }
        catch (InvalidPrinterException) { }
    }

    /// <summary>Schreibt die Kopiermodus-Controls in die gespeicherten Druckvorgaben —
    /// dieselben Werte nutzt auch der normale Drucken-Dialog als Voreinstellung.</summary>
    private void StoreCopyUiInSettings()
    {
        if (comboCopyPrinter.SelectedItem is not string copyPrinter) { return; } // Kopiermodus wurde nie benutzt
        settings.CopyPrinter = copyPrinter;
        settings.CopyPaperRawKind = comboCopyPaper.SelectedIndex >= 0 && comboCopyPaper.SelectedIndex < copyPaperSizes.Count
            ? copyPaperSizes[comboCopyPaper.SelectedIndex].RawKind : -1;
        settings.CopyPaperSourceRawKind = comboCopySource.SelectedIndex >= 0 && comboCopySource.SelectedIndex < copyPaperSources.Count
            ? copyPaperSources[comboCopySource.SelectedIndex].RawKind : -1;
        settings.CopyDuplexIndex = Math.Max(0, comboCopyDuplex.SelectedIndex);
        settings.CopyCopies = (int)numCopies.Value;
        settings.CopyColor = chkCopyColor.Checked;
        settings.CopyFit = chkCopyFit.Checked;
    }

    /// <summary>Gleicht die Kopiermodus-Controls an die (z.B. vom Druckdialog geänderten) Vorgaben an.</summary>
    private void SyncCopyModeUi()
    {
        if (comboCopyPrinter.Items.Count == 0) { return; } // Kopiermodus wurde noch nie geöffnet
        var index = comboCopyPrinter.Items.IndexOf(settings.CopyPrinter);
        if (index >= 0 && index != comboCopyPrinter.SelectedIndex) { comboCopyPrinter.SelectedIndex = index; } // lädt die Fähigkeiten neu
        ApplyStoredCopySelections();
    }

    /// <summary>Lädt Papierformate, Duplex- und Farbfähigkeit des gewählten Druckers in die Controls —
    /// die Einstellungen stehen direkt auf dem Panel, ein Treiber-Dialog ist nicht mehr nötig.</summary>
    private void ComboCopyPrinter_SelectedIndexChanged(object sender, EventArgs e)
    {
        if (comboCopyPrinter.SelectedItem is not string printer) { return; }
        copyPrinterSettings.PrinterName = printer;
        comboCopyPaper.Items.Clear();
        copyPaperSizes.Clear();
        comboCopySource.Items.Clear();
        copyPaperSources.Clear();
        try
        {
            foreach (PaperSize paper in copyPrinterSettings.PaperSizes)
            {
                copyPaperSizes.Add(paper);
                comboCopyPaper.Items.Add(paper.PaperName);
            }
            var defaultPaper = copyPrinterSettings.DefaultPageSettings.PaperSize;
            var index = defaultPaper != null ? copyPaperSizes.FindIndex(p => p.RawKind == defaultPaper.RawKind) : -1;
            if (comboCopyPaper.Items.Count > 0) { comboCopyPaper.SelectedIndex = Math.Max(0, index); }
            foreach (PaperSource source in copyPrinterSettings.PaperSources)
            {
                copyPaperSources.Add(source);
                comboCopySource.Items.Add(source.SourceName);
            }
            var defaultSource = copyPrinterSettings.DefaultPageSettings.PaperSource;
            var sourceIndex = defaultSource != null ? copyPaperSources.FindIndex(s => s.RawKind == defaultSource.RawKind) : -1;
            if (comboCopySource.Items.Count > 0) { comboCopySource.SelectedIndex = Math.Max(0, sourceIndex); }
            comboCopyDuplex.Enabled = copyPrinterSettings.CanDuplex;
            comboCopyDuplex.SelectedIndex = 0; // Einseitig
            chkCopyColor.Enabled = copyPrinterSettings.SupportsColor;
            chkCopyColor.Checked = copyPrinterSettings.SupportsColor && copyPrinterSettings.DefaultPageSettings.Color;
        }
        catch (InvalidPrinterException) { } // Drucker gerade entfernt — die Combos bleiben leer
    }

    /// <summary>Öffnet den Treiber-Eigenschaften-Dialog des Kopiermodus-Druckers und gleicht danach
    /// die Panel-Controls an die dort geänderten Werte an.</summary>
    private void LinkCopyProperties_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
    {
        if (comboCopyPrinter.SelectedItem is not string) { return; }
        if (!PrinterDialog.ShowProperties(this, copyPrinterSettings)) { return; }
        var paper = copyPrinterSettings.DefaultPageSettings.PaperSize;
        var paperIndex = paper != null ? copyPaperSizes.FindIndex(p => p.RawKind == paper.RawKind) : -1;
        if (paperIndex >= 0) { comboCopyPaper.SelectedIndex = paperIndex; }
        var source = copyPrinterSettings.DefaultPageSettings.PaperSource;
        var sourceIndex = source != null ? copyPaperSources.FindIndex(s => s.RawKind == source.RawKind) : -1;
        if (sourceIndex >= 0) { comboCopySource.SelectedIndex = sourceIndex; }
        if (comboCopyDuplex.Enabled)
        {
            comboCopyDuplex.SelectedIndex = copyPrinterSettings.Duplex switch
            {
                Duplex.Vertical => 1,
                Duplex.Horizontal => 2,
                _ => 0
            };
        }
        if (chkCopyColor.Enabled) { chkCopyColor.Checked = copyPrinterSettings.DefaultPageSettings.Color; }
        if (copyPrinterSettings.Copies >= numCopies.Minimum && copyPrinterSettings.Copies <= numCopies.Maximum) { numCopies.Value = copyPrinterSettings.Copies; }
    }

    /// <summary>Druckt einen frischen Scan sofort mit den Kopiermodus-Einstellungen.</summary>
    private void PrintCopy(string tiffPath)
    {
        StoreCopyUiInSettings(); // die aktuellen Werte sind zugleich die gemeinsame Druckvorgabe
        using PrintDocument document = new();
        document.DocumentName = "ScanView Kopie";
        if (comboCopyPrinter.SelectedItem is string printer) { copyPrinterSettings.PrinterName = printer; }
        copyPrinterSettings.Copies = (short)numCopies.Value;
        copyPrinterSettings.Duplex = comboCopyDuplex.Enabled
            ? comboCopyDuplex.SelectedIndex switch
            {
                1 => Duplex.Vertical,
                2 => Duplex.Horizontal,
                _ => Duplex.Simplex
            }
            : Duplex.Default;
        document.PrinterSettings = copyPrinterSettings;
        document.DefaultPageSettings.Color = chkCopyColor.Checked;
        if (comboCopyPaper.SelectedIndex >= 0 && comboCopyPaper.SelectedIndex < copyPaperSizes.Count)
        {
            document.DefaultPageSettings.PaperSize = copyPaperSizes[comboCopyPaper.SelectedIndex];
        }
        if (comboCopySource.SelectedIndex >= 0 && comboCopySource.SelectedIndex < copyPaperSources.Count)
        {
            document.DefaultPageSettings.PaperSource = copyPaperSources[comboCopySource.SelectedIndex];
        }
        document.PrintPage += (s, args) =>
        {
            using var image = ScanService.LoadUnlocked(tiffPath);
            if (chkCopyFit.Checked)
            {
                args.Graphics!.DrawImage(image, args.MarginBounds); // in die Ränder eingepasst
            }
            else
            {
                // Originalgröße: die Druck-Graphics rechnet in 1/100 Zoll
                args.Graphics!.DrawImage(image, 0, 0, image.Width * 100f / image.HorizontalResolution, image.Height * 100f / image.VerticalResolution);
            }
            args.HasMorePages = false;
        };
        try
        {
            document.Print();
            statusLabel.Text = string.Format(Lng.T("Kopie ({0}×) an {1} übergeben"), numCopies.Value, document.PrinterSettings.PrinterName);
        }
        catch (InvalidPrinterException ex)
        {
            TaskDlg.ErrTaskDlg(Handle, Lng.T("Drucken fehlgeschlagen."), ex);
        }
    }

    /// <summary>Baut das Geräte-Menü auf: alle Scanner, Auswahl per Häkchen.</summary>
    private void SplitScan_DropDownOpening(object sender, EventArgs e)
    {
        splitScan.DropDownItems.Clear();
        foreach (var scanner in ScanService.ListScanners())
        {
            ToolStripMenuItem item = new(scanner.Name) { Checked = scanner.Id == selectedScannerId, Tag = scanner };
            item.Click += (s, args) =>
            {
                selectedScannerId = scanner.Id;
                selectedScannerName = scanner.Name;
                UpdateUiState();
            };
            splitScan.DropDownItems.Add(item);
        }
        if (splitScan.DropDownItems.Count == 0)
        {
            splitScan.DropDownItems.Add(new ToolStripMenuItem(Lng.T("(kein Scanner gefunden)")) { Enabled = false });
        }
    }

    // ------------------------------------------------------------------ Menü „Datei"

    /// <summary>Bilddateien als Seiten aufnehmen — Kopien im Sitzungsordner, damit die
    /// Originale unangetastet bleiben und die Aufräumlogik beim Beenden greift.</summary>
    private void MenuImport_Click(object sender, EventArgs e)
    {
        using OpenFileDialog dialog = new()
        {
            Filter = Lng.T("Bilddateien") + " (*.tif;*.tiff;*.png;*.jpg;*.jpeg;*.bmp)|*.tif;*.tiff;*.png;*.jpg;*.jpeg;*.bmp|" + Lng.T("Alle Dateien") + " (*.*)|*.*",
            Multiselect = true,
            Title = Lng.T("Bilder importieren"),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) { return; }
        // Über „Alle Dateien" lässt sich alles wählen, etwa eine PDF-Datei – was kein lesbares Bild ist, überspringen und nennen
        var skipped = dialog.FileNames.Where(f => !ScanService.IsReadableImage(f)).ToList();
        var files = dialog.FileNames.Except(skipped).ToArray();
        if (skipped.Count > 0)
        {
            TaskDlg.MsgTaskDlg(Handle, Lng.T("Nur Bilddateien lassen sich importieren."),
                Lng.T("Übersprungen – kein lesbares Bild (etwa eine PDF-Datei):") + "\n" + string.Join("\n", skipped.Select(Path.GetFileName)),
                TaskDialogIcon.Warning);
            if (files.Length == 0) { return; }
        }
        // Bilder ohne Papierformat (kleine Grafiken, Screenshots) ergäben winzige PDF-Seiten — einmal je Import nachfragen
        var offFormat = files.Where(IsOffPaperFormat).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fitToPage = false;
        var (formatName, formatMm, formatFromScanArea) = ImportPageFormat;
        if (offFormat.Count > 0)
        {
            var answer = TaskDlg.FitToPageTaskDlg(Handle, Icon, formatName, formatFromScanArea, offFormat.Count, files.Length);
            if (answer == null) { return; }
            fitToPage = answer.Value;
        }
        List<string> imported = []; // der ganze Import ist EIN Rückgängig-Schritt
        foreach (var file in files)
        {
            var copy = Path.Combine(sessionFolder, $"scan_{++scanCounter:D3}{Path.GetExtension(file).ToLowerInvariant()}");
            try
            {
                if (fitToPage && offFormat.Contains(file)) { ScanService.PlaceOnPage(file, copy, formatMm); }
                else { File.Copy(file, copy); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
            {
                TaskDlg.ErrTaskDlg(Handle, Lng.T("Importieren fehlgeschlagen."), ex);
                continue;
            }
            AddPage(copy);
            imported.Add(copy);
        }
        if (imported.Count > 0)
        {
            PushUndo(Lng.T("Seite(n) importiert"), () => { foreach (var copy in imported) { RemovePageByPath(copy); } });
        }
    }

    private void MenuClose_Click(object sender, EventArgs e)
    {
        Close();
    }

    // ------------------------------------------------------------------ Rückgängig (Strg+Z)

    private readonly List<(string Text, Action Revert)> undoStack = []; // [^1] = jüngster Schritt
    private int undoFileCounter; // eindeutige Namen für Sicherungskopien überschriebener Seiten
    private const int UndoLimit = 20;

    /// <summary>Merkt einen Rückgängig-Schritt (LIFO, gedeckelt) — der Menüeintrag nennt ihn beim Namen.</summary>
    private void PushUndo(string text, Action revert)
    {
        undoStack.Add((text, revert));
        if (undoStack.Count > UndoLimit) { undoStack.RemoveAt(0); } // verwaiste .bak-Dateien räumt das Beenden auf
        UpdateUndoUi();
    }

    private void MenuEditUndo_Click(object sender, EventArgs e)
    {
        if (undoStack.Count == 0 || panelCopyMode.Visible) { return; }
        var (text, revert) = undoStack[^1];
        undoStack.RemoveAt(undoStack.Count - 1);
        revert();
        statusLabel.Text = string.Format(Lng.T("Rückgängig gemacht: {0}"), text);
        UpdateUndoUi();
    }

    /// <summary>Der Menüeintrag nennt den nächsten Rückgängig-Schritt beim Namen (oder ist gegraut).</summary>
    private void UpdateUndoUi()
    {
        menuEditUndo.Enabled = !panelCopyMode.Visible && undoStack.Count > 0;
        menuEditUndo.Text = undoStack.Count > 0
            ? string.Format(Lng.T("&Rückgängig: {0}"), undoStack[^1].Text)
            : Lng.T("&Rückgängig");
    }

    private List<string> CurrentPageOrder() => [.. flowPanel.Controls.Cast<Panel>().Select(t => PathOf(t))];

    /// <summary>Merkt die aktuelle Seitenreihenfolge als Rückgängig-Schritt (vor dem Umsortieren aufrufen).</summary>
    private void PushOrderUndo(string text)
    {
        var order = CurrentPageOrder();
        PushUndo(text, () => RestorePageOrder(order));
    }

    /// <summary>Stellt eine gemerkte Reihenfolge wieder her — über die Dateipfade, damit auch nach
    /// zwischenzeitlichem Entfernen und Wiederherstellen die richtigen Kacheln greifen.</summary>
    private void RestorePageOrder(List<string> order)
    {
        var byPath = flowPanel.Controls.Cast<Panel>().ToDictionary(t => PathOf(t), StringComparer.OrdinalIgnoreCase);
        ReorderPages([.. order.Where(byPath.ContainsKey).Select(p => byPath[p])]);
    }

    /// <summary>Sichert die Seitendateien vor dem Überschreiben (Drehen/Zuschneiden) und merkt das
    /// Zurückkopieren als EINEN Rückgängig-Schritt — verlustfrei auch bei JPEG-Seiten.</summary>
    private void PushOverwriteUndo(string text, params string[] paths)
    {
        var reverts = paths.Select(BackupPage).OfType<Action>().ToList();
        if (reverts.Count == 0) { return; } // Sicherung fehlgeschlagen — dann eben ohne Undo
        PushUndo(text, () => { foreach (var revert in reverts) { revert(); } });
    }

    /// <summary>Legt die Sicherungskopie einer Seitendatei an und liefert die Rücknahme (null, wenn das Kopieren scheitert).</summary>
    private Action? BackupPage(string path)
    {
        var backup = Path.Combine(sessionFolder, $"undo_{++undoFileCounter}.bak");
        try { File.Copy(path, backup, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return () =>
        {
            try
            {
                File.Copy(backup, path, true);
                File.Delete(backup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            var thumb = FindThumb(path);
            if (thumb == null) { return; } // Seite ist gerade entfernt — die Datei selbst ist wiederhergestellt
            ReloadThumbnail(thumb);
        };
    }

    /// <summary>Der Dateipfad einer Miniatur — jede Kachel trägt ihn seit AddPage im Tag.</summary>
    private static string PathOf(Panel thumb) => (string)thumb.Tag!;

    private Panel? FindThumb(string path) => flowPanel.Controls.Cast<Panel>()
        .FirstOrDefault(t => string.Equals(PathOf(t), path, StringComparison.OrdinalIgnoreCase));

    /// <summary>Nimmt eine hinzugekommene Seite wieder aus der Übersicht (die Datei bleibt liegen).</summary>
    private void RemovePageByPath(string path)
    {
        var thumb = FindThumb(path);
        if (thumb == null) { return; }
        Forget(thumb);
        flowPanel.Controls.Remove(thumb);
        PicOf(thumb).Image?.Dispose();
        thumb.Dispose();
        UpdateUiState();
    }

    /// <summary>Fügt eine entfernte Seite an ihrer alten Position wieder ein.</summary>
    private void RestorePage(string path, int index)
    {
        if (!File.Exists(path)) { return; } // Dateien bleiben bis zum Beenden liegen — nur zur Sicherheit
        AddPage(path);
        flowPanel.Controls.SetChildIndex(flowPanel.Controls[flowPanel.Controls.Count - 1], Math.Min(index, flowPanel.Controls.Count - 1));
        UpdateUiState();
    }

    // ------------------------------------------------------------------ Menü „Bearbeiten"

    /// <summary>Strg+D: legt Kopien der markierten Seiten als Block direkt hinter der letzten markierten
    /// Seite an und markiert die Kopien (ein Rückgängig-Schritt) – so verdoppelt ein zweites Strg+D weiter.</summary>
    private void MenuEditDuplicate_Click(object sender, EventArgs e)
    {
        var thumbs = SelectedThumbs;
        if (thumbs.Count == 0 || panelCopyMode.Visible) { return; }
        var insertAt = flowPanel.Controls.GetChildIndex(thumbs[^1]) + 1;
        List<string> copies = [];
        List<Panel> added = [];
        foreach (var thumb in thumbs)
        {
            var source = PathOf(thumb);
            var copy = Path.Combine(sessionFolder, $"scan_{++scanCounter:D3}{Path.GetExtension(source)}");
            try { File.Copy(source, copy); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TaskDlg.ErrTaskDlg(Handle, Lng.T("Duplizieren fehlgeschlagen."), ex);
                break;
            }
            AddPage(copy);
            var panel = (Panel)flowPanel.Controls[flowPanel.Controls.Count - 1];
            flowPanel.Controls.SetChildIndex(panel, insertAt++);
            copies.Add(copy);
            added.Add(panel);
        }
        if (added.Count == 0) { return; }
        PushUndo(added.Count == 1 ? Lng.T("Seite dupliziert") : string.Format(Lng.T("{0} Seiten dupliziert"), added.Count),
            () => { foreach (var copy in copies) { RemovePageByPath(copy); } });
        marked.Clear();
        marked.UnionWith(added);
        selected = added[^1];
        cursor = selected;
        ApplySelectionColors();
        flowPanel.ScrollControlIntoView(selected);
    }

    private void MenuEditRotateLeft_Click(object sender, EventArgs e)
    {
        RotateSelected(RotateFlipType.Rotate270FlipNone);
    }

    private void MenuEditRotate180_Click(object sender, EventArgs e)
    {
        RotateSelected(RotateFlipType.Rotate180FlipNone);
    }

    private void MenuEditRotateRight_Click(object sender, EventArgs e)
    {
        RotateSelected(RotateFlipType.Rotate90FlipNone);
    }

    private static System.Drawing.Imaging.ImageFormat ImageFormatFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => System.Drawing.Imaging.ImageFormat.Png,
        ".jpg" or ".jpeg" => System.Drawing.Imaging.ImageFormat.Jpeg,
        ".bmp" => System.Drawing.Imaging.ImageFormat.Bmp,
        _ => System.Drawing.Imaging.ImageFormat.Tiff,
    };

    /// <summary>Lädt die Miniatur des Ankers neu — nach dem Zuschneiden.</summary>
    private void ReloadSelectedThumbnail()
    {
        if (selected == null) { return; }
        ReloadThumbnail(selected);
    }

    /// <summary>Lädt eine Miniatur aus ihrer Seitendatei neu und zieht die Format- und Maßanzeige nach.</summary>
    private void ReloadThumbnail(Panel thumb)
    {
        var pic = PicOf(thumb);
        var old = pic.Image;
        pic.Image = ScanService.LoadThumbnail(PathOf(thumb), ThumbImageWidth);
        old?.Dispose();
        UpdateUiState();
    }

    /// <summary>Dreht die Seitendateien aller markierten Seiten (nicht nur die Miniaturen), damit
    /// auch OCR und PDF die Drehung sehen — ein Rückgängig-Schritt für die ganze Markierung.</summary>
    private void RotateSelected(RotateFlipType rotation)
    {
        var thumbs = SelectedThumbs;
        if (thumbs.Count == 0) { return; }
        PushOverwriteUndo(thumbs.Count == 1 ? Lng.T("Seite gedreht") : string.Format(Lng.T("{0} Seiten gedreht"), thumbs.Count),
            [.. thumbs.Select(PathOf)]);
        foreach (var thumb in thumbs)
        {
            var path = PathOf(thumb);
            using (var image = ScanService.LoadUnlocked(path))
            {
                image.RotateFlip(rotation);
                image.Save(path, ImageFormatFor(path));
            }
            ReloadThumbnail(thumb);
        }
    }

    /// <summary>Zuschneide-Dialog für die markierte Seite: die Aktionen (Freistellen/Zuschneiden/
    /// Ausschneiden) wirken dort sofort auf die Vorschau; „Übernehmen" ersetzt die Seitendatei.</summary>
    private void MenuEditCrop_Click(object sender, EventArgs e)
    {
        if (selected == null) { return; }
        var sourceThumb = selected; // die bearbeitete Seite — „Als neue Seite speichern" markiert zwischenzeitlich die Kopien
        var path = PathOf(selected);
        using var image = ScanService.LoadUnlocked(path);
        using CropForm dialog = new(image, new Rectangle(settings.CropX, settings.CropY, settings.CropWidth, settings.CropHeight));
        dialog.SaveAsNewPageRequested += SaveCropAsNewPage; // der Dialog bleibt dabei offen (Fotos vereinzeln)
        var result = dialog.ShowDialog(this);
        var bounds = dialog.WindowState == FormWindowState.Normal ? dialog.Bounds : dialog.RestoreBounds;
        settings.CropX = bounds.X; // Größe/Position des Dialogs merken — auch bei Abbruch
        settings.CropY = bounds.Y;
        settings.CropWidth = bounds.Width;
        settings.CropHeight = bounds.Height;
        if (result != DialogResult.OK || !dialog.Edited) { return; }
        PushOverwriteUndo(Lng.T("Seite bearbeitet"), path);
        dialog.ResultImage.Save(path, ImageFormatFor(path));
        if (!ReferenceEquals(selected, sourceThumb)) { Select(sourceThumb); } // „Als neue Seite" hat inzwischen umgekehrt markiert
        ReloadSelectedThumbnail();
        statusLabel.Text = string.Format(Lng.T("Seite bearbeitet übernommen ({0} × {1} Pixel)"), dialog.ResultImage.Width, dialog.ResultImage.Height);

        // Fügt das Zwischenergebnis als zusätzliche Seite hinter der Markierung ein (Original bleibt) —
        // AddPage markiert die neue Seite, weitere Fotos reihen sich dadurch dahinter ein
        void SaveCropAsNewPage(Image cropResult)
        {
            var insertAt = flowPanel.Controls.GetChildIndex(selected) + 1;
            var copy = Path.Combine(sessionFolder, $"scan_{++scanCounter:D3}{Path.GetExtension(path)}");
            cropResult.Save(copy, ImageFormatFor(copy));
            AddPage(copy);
            flowPanel.Controls.SetChildIndex(flowPanel.Controls[flowPanel.Controls.Count - 1], insertAt);
            PushUndo(Lng.T("Als neue Seite gespeichert"), () => RemovePageByPath(copy));
            UpdateUiState();
            statusLabel.Text = string.Format(Lng.T("Als neue Seite gespeichert ({0} × {1} Pixel)"), cropResult.Width, cropResult.Height);
        }
    }

    /// <summary>Duplex von Hand: erst alle Vorderseiten scannen, dann den Stapel gewendet — die
    /// Rückseiten liegen dadurch in umgekehrter Reihenfolge und werden hier verzahnt einsortiert.</summary>
    private void MenuEditBacks_Click(object sender, EventArgs e)
    {
        var panels = flowPanel.Controls.Cast<Panel>().ToList();
        var half = panels.Count / 2;
        List<Panel> order = [];
        for (var i = 0; i < half; i++)
        {
            order.Add(panels[i]);
            order.Add(panels[panels.Count - 1 - i]);
        }
        PushOrderUndo(Lng.T("Rückseiten einsortiert"));
        ReorderPages(order);
    }

    private void MenuEditReverse_Click(object sender, EventArgs e)
    {
        PushOrderUndo(Lng.T("Sortierung umgekehrt"));
        ReorderPages([.. flowPanel.Controls.Cast<Panel>().Reverse()]);
    }

    private void ReorderPages(List<Panel> order)
    {
        flowPanel.SuspendLayout();
        for (var i = 0; i < order.Count; i++)
        {
            flowPanel.Controls.SetChildIndex(order[i], i);
        }
        flowPanel.ResumeLayout();
        UpdateUiState();
    }

    // ------------------------------------------------------------------ Menü „Ansicht"

    private void MenuViewFitWidth_Click(object sender, EventArgs e) => ApplyThumbWidth(ColumnThumbWidth(1));

    private void MenuViewTwoPages_Click(object sender, EventArgs e) => ApplyThumbWidth(ColumnThumbWidth(2));

    private void MenuViewFitPage_Click(object sender, EventArgs e)
    {
        // Miniaturhöhe = Rahmen + Bild (Breite−16 × 7/5) + Seitenzahl-Streifen — nach der Breite aufgelöst
        ApplyThumbWidth((flowPanel.ClientSize.Height - 32 - FramePadding - NumberHeight) * 5 / 7 + 2 * FramePadding);
    }

    private void MenuViewIcons_Click(object sender, EventArgs e)
    {
        ApplyThumbWidth(IconThumbWidth);
    }

    /// <summary>Miniaturbreite, bei der genau so viele Spalten in die Übersicht passen.</summary>
    private int ColumnThumbWidth(int columns)
    {
        var scrollbar = flowPanel.VerticalScroll.Visible ? 0 : SystemInformation.VerticalScrollBarWidth;
        return (flowPanel.ClientSize.Width - 16 - scrollbar) / columns - 16; // Panel-Padding bzw. Miniatur-Margins
    }

    private void MenuViewFullScreen_Click(object sender, EventArgs e)
    {
        if (!menuViewFullScreen.Checked)
        {
            previousWindowState = WindowState;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Normal; // erzwingt die Neuberechnung, falls schon maximiert
            WindowState = FormWindowState.Maximized;
            menuViewFullScreen.Checked = true;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            WindowState = previousWindowState;
            menuViewFullScreen.Checked = false;
        }
    }

    // ------------------------------------------------------------------ Menüs „Extras" und „?"

    /// <summary>Extras → Scanner: Gerät wählen; die Gerätetasten verwaltet der Windows-Dialog.</summary>
    private void MenuExtrasScanner_Click(object sender, EventArgs e)
    {
        using ScannerForm dialog = new(selectedScannerId);
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.SelectedScanner == null) { return; }
        selectedScannerId = dialog.SelectedScanner.Id;
        selectedScannerName = dialog.SelectedScanner.Name;
        UpdateUiState();
    }

    private void MenuExtrasOptions_Click(object sender, EventArgs e)
    {
        using SettingsForm dialog = new(settings.Language, settings.CloseOnEscape, settings.ExitAction, settings.SaveDirectory,
            Color.FromArgb(settings.OverviewBackColor), settings.OcrLanguage, settings.OcrJpgQuality);
        if (dialog.ShowDialog(this) != DialogResult.OK) { return; }
        var languageChanged = dialog.LanguageCode != settings.Language;
        settings.Language = dialog.LanguageCode;
        settings.CloseOnEscape = dialog.CloseOnEscape;
        settings.ExitAction = dialog.ExitAction;
        settings.SaveDirectory = dialog.SaveDirectory;
        settings.OverviewBackColor = dialog.OverviewBackColor.ToArgb();
        flowPanel.BackColor = dialog.OverviewBackColor; // sofort anwenden
        settings.OcrLanguage = dialog.OcrLanguage;
        settings.OcrJpgQuality = dialog.OcrJpgQuality;
        settings.Save();
        if (languageChanged) // kein automatischer Neustart — der würde mit der Einmal-Instanz kollidieren
        {
            TaskDlg.MsgTaskDlg(Handle, Lng.T("Sprache geändert."),
                Lng.T("Die neue Sprache gilt nach dem nächsten Programmstart."), TaskDialogIcon.Information);
        }
    }

    private void MenuHelpShortcuts_Click(object sender, EventArgs e)
    {
        TaskDlg.ShowShortcutsPdf(Handle, Icon);
    }

    private async void MenuHelpUpdate_Click(object sender, EventArgs e)
    {
        await TaskDlg.UpdateTaskDlg(Handle);
    }

    private void MenuHelpAbout_Click(object sender, EventArgs e)
    {
        TaskDlg.AboutTaskDlg(Handle, Icon);
    }

    // ------------------------------------------------------------------ Seitenverwaltung

    /// <summary>Hängt einen Scan als Miniatur (Bild mit Seitenzahl darunter) an die Übersicht an.</summary>
    private void AddPage(string tiffPath)
    {
        if (tiffPath == null) { return; }
        Panel thumb = new()
        {
            BackColor = FrameColor,
            Margin = new Padding(8),
            Tag = tiffPath,
        };
        PictureBox pic = new()
        {
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.GhostWhite, // hebt sich vom weißen Seiteninhalt ab — das echte Seitenformat bleibt erkennbar
            Image = ScanService.LoadThumbnail(tiffPath, ThumbImageWidth),
            Cursor = Cursors.Hand,
        };
        Label num = new()
        {
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.Black,
            BackColor = Color.Transparent,
        };
        thumb.Controls.Add(pic);
        thumb.Controls.Add(num);
        LayoutThumb(thumb);
        thumb.Paint += (s, e) => // kleiner Schlagschatten des Seitenbilds auf dem Rahmen (rechts und unten)
        {
            var r = pic.Bounds;
            using SolidBrush shadowBrush = new(Color.FromArgb(45, 0, 0, 0));
            e.Graphics.FillRectangle(shadowBrush, r.Right, r.Top + 3, 3, r.Height);
            e.Graphics.FillRectangle(shadowBrush, r.Left + 3, r.Bottom, r.Width - 3, 3);
        };
        pic.Click += (s, e) => ClickThumb(thumb);
        num.Click += (s, e) => ClickThumb(thumb);
        pic.DoubleClick += (s, e) => { Select(thumb); MenuEditCrop_Click(thumb, EventArgs.Empty); }; // direkt in den Zuschneiden-Dialog
        pic.MouseDown += (s, e) =>
        {
            flowPanel.Focus(); // Tastaturnavigation (Pfeile, Bild↑/↓, Pos1/Ende) gilt ab jetzt der Übersicht
            dragStart = e.Location;
            if (e.Button == MouseButtons.Right && !marked.Contains(thumb)) { Select(thumb); } // fürs Kontextmenü zuerst markieren (eine bestehende Mehrfachauswahl bleibt)
        };
        num.MouseDown += (s, e) => { flowPanel.Focus(); if (e.Button == MouseButtons.Right && !marked.Contains(thumb)) { Select(thumb); } };
        thumb.ContextMenuStrip = thumbContextMenu;
        pic.ContextMenuStrip = thumbContextMenu;
        num.ContextMenuStrip = thumbContextMenu;
        pic.MouseMove += (s, e) =>
        {
            // Ziehen erst ab der System-Schwelle starten, damit ein normaler Klick ein Klick bleibt
            if (e.Button != MouseButtons.Left
                || (Math.Abs(e.X - dragStart.X) < SystemInformation.DragSize.Width
                    && Math.Abs(e.Y - dragStart.Y) < SystemInformation.DragSize.Height))
            {
                return;
            }
            if (!marked.Contains(thumb)) { Select(thumb); } // eine Mehrfachauswahl übersteht das Ziehen (verschoben wird nur diese Seite)
            var orderBefore = CurrentPageOrder(); // DoDragDrop blockiert bis zum Loslassen
            pic.DoDragDrop(thumb, DragDropEffects.Move);
            if (!orderBefore.SequenceEqual(CurrentPageOrder()))
            {
                PushUndo(Lng.T("Reihenfolge geändert"), () => RestorePageOrder(orderBefore));
            }
            UpdateUiState();
        };
        flowPanel.Controls.Add(thumb);
        Select(thumb);
    }

    /// <summary>Setzt Panel-, Bild- und Seitenzahl-Bounds passend zur aktuellen Miniaturbreite.</summary>
    private void LayoutThumb(Panel thumb)
    {
        var picWidth = thumbWidth - 2 * FramePadding;
        var picHeight = picWidth * 7 / 5; // A4-Verhältnis
        thumb.Size = new Size(thumbWidth, FramePadding + picHeight + NumberHeight);
        PicOf(thumb).Bounds = new Rectangle(FramePadding, FramePadding, picWidth, picHeight);
        NumOf(thumb).Bounds = new Rectangle(0, FramePadding + picHeight, thumbWidth, NumberHeight);
        thumb.Invalidate(); // Schatten an der neuen Bildkante nachzeichnen
    }

    private static PictureBox PicOf(Panel thumb) => (PictureBox)thumb.Controls[0];

    private static Label NumOf(Panel thumb) => (Label)thumb.Controls[1];

    /// <summary>Schreibt die laufenden Seitenzahlen unter alle Miniaturen.</summary>
    private void RenumberPages()
    {
        for (var i = 0; i < flowPanel.Controls.Count; i++)
        {
            NumOf((Panel)flowPanel.Controls[i]).Text = (i + 1).ToString();
        }
    }

    private void FlowPanel_DragEnter(object sender, DragEventArgs e)
    {
        e.Effect = e.Data?.GetDataPresent(typeof(Panel)) == true ? DragDropEffects.Move : DragDropEffects.None;
    }

    /// <summary>Sortiert die gezogene Miniatur schon während des Ziehens live an die Zielposition.</summary>
    private void FlowPanel_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data?.GetData(typeof(Panel)) is not Panel dragged) { return; }
        e.Effect = DragDropEffects.Move;
        var point = flowPanel.PointToClient(new Point(e.X, e.Y));
        if (point.Y < 40 || point.Y > flowPanel.Height - 40) // am Rand weiterscrollen
        {
            var offset = -flowPanel.AutoScrollPosition.Y + (point.Y < 40 ? -20 : 20);
            flowPanel.AutoScrollPosition = new Point(-flowPanel.AutoScrollPosition.X, Math.Max(0, offset));
        }
        if (flowPanel.GetChildAtPoint(point) is not Panel target || target == dragged) { return; }
        if (marked.Count > 1 && marked.Contains(dragged)) // Mehrfachauswahl: alle markierten Seiten wandern als Block
        {
            if (marked.Contains(target)) { return; } // über der eigenen Markierung ändert sich nichts
            var order = flowPanel.Controls.Cast<Panel>().ToList();
            var forward = order.IndexOf(dragged) < order.IndexOf(target);
            var block = order.Where(marked.Contains).ToList();
            var rest = order.Where(p => !marked.Contains(p)).ToList();
            rest.InsertRange(rest.IndexOf(target) + (forward ? 1 : 0), block); // wie beim Einzelziehen: vorwärts hinter, rückwärts vor das Ziel
            flowPanel.SuspendLayout();
            for (var i = 0; i < rest.Count; i++) { flowPanel.Controls.SetChildIndex(rest[i], i); }
            flowPanel.ResumeLayout();
        }
        else
        {
            flowPanel.Controls.SetChildIndex(dragged, flowPanel.Controls.GetChildIndex(target));
        }
        RenumberPages();
    }

    private void BtnZoomOut_Click(object sender, EventArgs e)
    {
        ApplyThumbWidth(ThumbWidths.LastOrDefault(w => w < thumbWidth)); // nächstkleinere Zoomstufe
    }

    private void BtnZoomIn_Click(object sender, EventArgs e)
    {
        ApplyThumbWidth(ThumbWidths.FirstOrDefault(w => w > thumbWidth)); // nächstgrößere Zoomstufe
    }

    private void ApplyThumbWidth(int width)
    {
        if (width < ThumbWidths[0]) { return; } // 0 = keine passende Zoomstufe mehr
        width = Math.Min(width, ThumbImageWidth); // nie größer darstellen, als das Miniaturbild Daten hat
        thumbWidth = width;
        flowPanel.SuspendLayout();
        foreach (var thumb in flowPanel.Controls.Cast<Panel>())
        {
            LayoutThumb(thumb);
        }
        flowPanel.ResumeLayout();
        UpdateUiState();
    }

    // ------------------------------------------------------------------ Markierung (Explorer-Bedienung)

    /// <summary>Alle markierten Miniaturen in Übersichtsreihenfolge.</summary>
    private List<Panel> SelectedThumbs => [.. flowPanel.Controls.Cast<Panel>().Where(marked.Contains)];

    /// <summary>Klick auf eine Miniatur: Strg schaltet einzeln zu/ab, Umschalt markiert den Bereich
    /// ab dem Anker, sonst wird nur diese Seite markiert.</summary>
    private void ClickThumb(Panel thumb)
    {
        if ((ModifierKeys & Keys.Control) != 0) { ToggleSelect(thumb); }
        else if ((ModifierKeys & Keys.Shift) != 0) { SelectRange(thumb); }
        else { Select(thumb); }
    }

    /// <summary>Klick auf die leere Fläche der Übersicht hebt die Markierung auf (wie im Explorer).</summary>
    private void FlowPanel_MouseDown(object sender, MouseEventArgs e)
    {
        flowPanel.Focus();
        if (e.Button == MouseButtons.Left && (ModifierKeys & (Keys.Control | Keys.Shift)) == 0) { Select(null); }
    }

    /// <summary>Markiert genau diese Seite (null: nichts) — sie wird Anker und Tastatur-Position.</summary>
    private void Select(Panel? thumb)
    {
        marked.Clear();
        if (thumb != null) { marked.Add(thumb); }
        selected = thumb;
        cursor = thumb;
        ApplySelectionColors();
    }

    /// <summary>Strg+Klick: Seite zur Markierung hinzunehmen bzw. herausnehmen; der Anker folgt dem Klick.</summary>
    private void ToggleSelect(Panel thumb)
    {
        if (!marked.Remove(thumb)) { marked.Add(thumb); selected = thumb; }
        else if (ReferenceEquals(selected, thumb)) { selected = SelectedThumbs.LastOrDefault(); }
        cursor = thumb;
        ApplySelectionColors();
    }

    /// <summary>Umschalt+Klick bzw. Umschalt+Pfeil: Bereich vom Anker bis zu dieser Seite (ohne Anker: ab der ersten).</summary>
    private void SelectRange(Panel thumb)
    {
        var from = selected != null ? flowPanel.Controls.GetChildIndex(selected) : 0;
        var to = flowPanel.Controls.GetChildIndex(thumb);
        marked.Clear();
        for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++) { marked.Add((Panel)flowPanel.Controls[i]); }
        selected ??= (Panel)flowPanel.Controls[0];
        cursor = thumb;
        ApplySelectionColors();
    }

    /// <summary>Strg+A: alle Seiten markieren; der Anker bleibt (ohne Anker: die erste Seite).</summary>
    private void SelectAll()
    {
        if (flowPanel.Controls.Count == 0) { return; }
        marked.Clear();
        marked.UnionWith(flowPanel.Controls.Cast<Panel>());
        selected ??= (Panel)flowPanel.Controls[0];
        cursor ??= selected;
        ApplySelectionColors();
    }

    /// <summary>Nimmt eine Miniatur aus Markierung, Anker und Tastatur-Position — vor dem Entfernen aus der Übersicht.</summary>
    private void Forget(Panel thumb)
    {
        marked.Remove(thumb);
        if (ReferenceEquals(selected, thumb)) { selected = SelectedThumbs.LastOrDefault(); }
        if (ReferenceEquals(cursor, thumb)) { cursor = selected; }
    }

    /// <summary>Der Rahmen (samt Seitenzahl-Streifen) bleibt immer stehen und wechselt nur die Farbe.</summary>
    private void ApplySelectionColors()
    {
        foreach (Panel thumb in flowPanel.Controls) { thumb.BackColor = marked.Contains(thumb) ? SelectionColor : FrameColor; }
        UpdateUiState();
    }

    private void MenuEditSelectAll_Click(object sender, EventArgs e)
    {
        if (!panelCopyMode.Visible) { SelectAll(); }
    }

    private void UpdateUiState()
    {
        RenumberPages();
        var count = flowPanel.Controls.Count;
        var pagesVisible = !panelCopyMode.Visible; // im Kopiermodus ist die Übersicht ausgeblendet — alles Seitenbezogene sperren
        btnSave.Enabled = pagesVisible && count > 0;
        btnPrint.Enabled = pagesVisible && count > 0;
        btnFax.Visible = !string.IsNullOrEmpty(settings.FaxPrinter); // ohne Faxdrucker (Extras → Faxprogramm) keine Schaltfläche
        btnFax.Enabled = pagesVisible && count > 0;
        btnNew.Enabled = pagesVisible && count > 0;
        menuFileSave.Enabled = pagesVisible && count > 0;
        menuFilePrint.Enabled = pagesVisible && count > 0;
        menuFileNew.Enabled = pagesVisible && count > 0;
        menuFileImport.Enabled = pagesVisible;
        btnImport.Enabled = pagesVisible;
        btnRemove.Enabled = pagesVisible && selected != null;
        btnMoveLeft.Enabled = pagesVisible && CanMoveSelected(-1);
        btnMoveRight.Enabled = pagesVisible && CanMoveSelected(1);
        btnZoomOut.Enabled = pagesVisible && thumbWidth > ThumbWidths[0];
        btnZoomIn.Enabled = pagesVisible && thumbWidth < ThumbWidths[^1];
        menuViewZoomOut.Enabled = btnZoomOut.Enabled;
        menuViewZoomIn.Enabled = btnZoomIn.Enabled;
        menuViewFitWidth.Enabled = pagesVisible;
        menuViewFitPage.Enabled = pagesVisible;
        menuViewTwoPages.Enabled = pagesVisible;
        menuViewIcons.Enabled = pagesVisible;
        UpdateUndoUi(); // Rückgängig ist im Kopiermodus gesperrt
        menuEditDuplicate.Enabled = pagesVisible && marked.Count > 0;
        menuEditSelectAll.Enabled = pagesVisible && count > 0;
        menuEditDelete.Enabled = pagesVisible && selected != null;
        menuEditRotateLeft.Enabled = pagesVisible && selected != null;
        menuEditRotate180.Enabled = pagesVisible && selected != null;
        menuEditRotateRight.Enabled = pagesVisible && selected != null;
        menuEditCrop.Enabled = pagesVisible && selected != null;
        btnCrop.Enabled = pagesVisible && selected != null;
        menuEditBacks.Enabled = pagesVisible && count >= 2 && count % 2 == 0; // Vorder- und Rückseiten paarweise
        menuEditReverse.Enabled = pagesVisible && count >= 2;
        if (pagesVisible) // im Kopiermodus gehört die Statuszeile dem Kopiermodus
        {
            statusPages.Text = marked.Count > 1
                ? string.Format(Lng.T("{0} von {1} Seiten markiert"), marked.Count, count)
                : selected != null
                ? string.Format(Lng.T("Seite {0} von {1}"), flowPanel.Controls.IndexOf(selected) + 1, count)
                : count == 0 ? Lng.T("Noch keine Seiten") : count == 1 ? Lng.T("1 Seite") : string.Format(Lng.T("{0} Seiten"), count);
            UpdateSelectedPageStatus();
        }
        else // Kopiermodus: die Seitenbereiche leeren, die Meldung setzt der Kopiermodus selbst
        {
            statusPages.Text = string.Empty;
            statusSize.Text = string.Empty;
            statusSize.ToolTipText = null;
        }
        statusScanner.Text = selectedScannerName != null ? string.Format(Lng.T("Scanner: {0}"), selectedScannerName) : string.Empty;
    }

    /// <summary>Zweiter Statusbereich: Papierformat (bzw. Maße in Millimetern), Pixelmaße und
    /// Auflösung der markierten Seite — gelesen aus den Kopfdaten der Originaldatei.</summary>
    private void UpdateSelectedPageStatus()
    {
        statusSize.Text = string.Empty;
        statusSize.ToolTipText = null;
        if (selected == null) { return; }
        try
        {
            using var stream = File.OpenRead(PathOf(selected));
            using var image = Image.FromStream(stream, false, false); // validateImageData=false: nur die Kopfdaten lesen
            if (image.HorizontalResolution < 1 || image.VerticalResolution < 1) // ohne dpi keine physischen Maße
            {
                statusSize.Text = $"{image.Width} × {image.Height} px";
                return;
            }
            var mmWidth = image.Width / (double)image.HorizontalResolution * 25.4;
            var mmHeight = image.Height / (double)image.VerticalResolution * 25.4;
            var millimeters = $"{mmWidth:0} × {mmHeight:0} mm";
            var format = DescribePaperFormat(mmWidth, mmHeight);
            statusSize.Text = $"{format ?? millimeters}   ·   {image.Width} × {image.Height} px   ·   {image.HorizontalResolution:0} dpi";
            if (format != null) { statusSize.ToolTipText = millimeters; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OutOfMemoryException) { }
    }

    /// <summary>True, wenn die Bilddatei physisch keinem gängigen Papierformat entspricht (z. B. eine
    /// kleine Grafik) — Kandidat fürs Einpassen auf eine A4-Seite beim Import. Unlesbare Dateien
    /// gelten als passend, ihr Fehler kommt dann beim Kopieren zur Sprache.</summary>
    private static bool IsOffPaperFormat(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var image = Image.FromStream(stream, false, false); // nur die Kopfdaten lesen
            if (image.HorizontalResolution < 1 || image.VerticalResolution < 1) { return true; } // ohne dpi keine physischen Maße
            var mmWidth = image.Width / (double)image.HorizontalResolution * 25.4;
            var mmHeight = image.Height / (double)image.VerticalResolution * 25.4;
            return DescribePaperFormat(mmWidth, mmHeight) == null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OutOfMemoryException) { return false; }
    }

    /// <summary>Erkennt gängige Papierformate mit Scan-Toleranz (±4 mm); null, wenn keines passt.</summary>
    private static string? DescribePaperFormat(double widthMm, double heightMm)
    {
        (string Name, double W, double H)[] formats =
        [
            ("A3", 297, 420), ("A4", 210, 297), ("A5", 148, 210), ("A6", 105, 148),
            ("Letter", 215.9, 279.4), ("Legal", 215.9, 355.6),
        ];
        foreach (var (name, w, h) in formats)
        {
            if (Math.Abs(widthMm - w) <= 4 && Math.Abs(heightMm - h) <= 4) { return name; }
            if (Math.Abs(widthMm - h) <= 4 && Math.Abs(heightMm - w) <= 4) { return name + " " + Lng.T("quer"); }
        }
        return null;
    }

    private void BtnMoveLeft_Click(object sender, EventArgs e)
    {
        MoveSelected(-1);
    }

    private void BtnMoveRight_Click(object sender, EventArgs e)
    {
        MoveSelected(1);
    }

    /// <summary>Tastaturnavigation in der Seitenübersicht: ←/→ zur Nachbarseite, ↑/↓ zeilenweise,
    /// Bild↑/↓ um eine sichtbare Höhe, Pos1/Ende an den Anfang bzw. ans Ende. Ohne Markierung
    /// beginnt die Bewegung am passenden Rand; die markierte Seite wird in den sichtbaren Bereich gerollt.</summary>
    private bool NavigateSelection(Keys key, bool extend = false)
    {
        var count = flowPanel.Controls.Count;
        if (count == 0) { return true; }
        var index = cursor != null ? flowPanel.Controls.GetChildIndex(cursor) : -1;
        var first = flowPanel.Controls[0];
        var perRow = Math.Max(1, flowPanel.Controls.Cast<Control>().TakeWhile(t => t.Top == first.Top).Count());
        var pageRows = Math.Max(1, flowPanel.ClientSize.Height / (first.Height + first.Margin.Vertical));
        var target = key switch
        {
            Keys.Home => 0,
            Keys.End => count - 1,
            Keys.Left => index - 1,
            Keys.Right => index + 1,
            Keys.Up => index - perRow,
            Keys.Down => index + perRow,
            Keys.PageUp => index - perRow * pageRows,
            Keys.PageDown => index + perRow * pageRows,
            _ => index,
        };
        if (index < 0) { target = key is Keys.End or Keys.Left or Keys.Up or Keys.PageUp ? count - 1 : 0; } // ohne Markierung am Rand beginnen
        else if (target >= count && index / perRow < (count - 1) / perRow) { target = count - 1; } // aus einer vollen in die letzte, kürzere Zeile
        target = Math.Clamp(target, 0, count - 1);
        if (target == index && !extend) { return true; }
        var thumb = (Panel)flowPanel.Controls[target];
        if (extend) { SelectRange(thumb); } else { Select(thumb); }
        flowPanel.ScrollControlIntoView(thumb);
        return true;
    }

    /// <summary>Alt+←/→ und die Pfeil-Buttons: verschiebt alle markierten Seiten um eine Position.
    /// Lücken in der Markierung bleiben erhalten; eine Seite, die am Rand oder an einer anderen
    /// markierten Seite ansteht, bleibt stehen (ein Rückgängig-Schritt).</summary>
    private void MoveSelected(int delta)
    {
        if (!CanMoveSelected(delta)) { return; }
        var count = marked.Count;
        PushOrderUndo(count == 1 ? Lng.T("Seite verschoben") : string.Format(Lng.T("{0} Seiten verschoben"), count));
        var order = flowPanel.Controls.Cast<Panel>().ToList();
        var indices = delta < 0 ? Enumerable.Range(0, order.Count) : Enumerable.Range(0, order.Count).Reverse(); // von der Zielseite her, damit ein Block geschlossen wandert
        foreach (var i in indices)
        {
            var j = i + delta;
            if (!marked.Contains(order[i]) || j < 0 || j >= order.Count || marked.Contains(order[j])) { continue; }
            (order[i], order[j]) = (order[j], order[i]);
        }
        ReorderPages(order);
        if (selected != null) { flowPanel.ScrollControlIntoView(selected); }
    }

    /// <summary>True, wenn mindestens eine markierte Seite in diese Richtung einen unmarkierten Nachbarn hat.</summary>
    private bool CanMoveSelected(int delta)
    {
        var order = flowPanel.Controls.Cast<Panel>().ToList();
        for (var i = 0; i < order.Count; i++)
        {
            var j = i + delta;
            if (marked.Contains(order[i]) && j >= 0 && j < order.Count && !marked.Contains(order[j])) { return true; }
        }
        return false;
    }

    /// <summary>Entfernt alle markierten Seiten (ein Rückgängig-Schritt); die nachrückende Seite übernimmt die Markierung.</summary>
    private void BtnRemove_Click(object sender, EventArgs e)
    {
        var boxes = SelectedThumbs;
        if (boxes.Count == 0) { return; }
        var removed = boxes.Select(b => (Path: PathOf(b), Index: flowPanel.Controls.GetChildIndex(b))).ToList(); // aufsteigend — so stellt RestorePage die alten Positionen wieder her
        var first = removed[0].Index;
        PushUndo(boxes.Count == 1 ? Lng.T("Seite entfernt") : string.Format(Lng.T("{0} Seiten entfernt"), boxes.Count),
            () => { foreach (var (path, index) in removed) { RestorePage(path, index); } }); // die Dateien bleiben bis zum Beenden liegen
        Select(null);
        foreach (var box in boxes)
        {
            flowPanel.Controls.Remove(box);
            PicOf(box).Image?.Dispose();
            box.Dispose();
        }
        if (flowPanel.Controls.Count > 0)
        {
            Select((Panel)flowPanel.Controls[Math.Min(first, flowPanel.Controls.Count - 1)]); // war es die letzte: die davor
        }
        UpdateUiState();
    }

    private void BtnNew_Click(object sender, EventArgs e)
    {
        if (flowPanel.Controls.Count > 0 && !TaskDlg.ConfirmTaskDlg(Handle, Lng.T("Alle Seiten aus der Übersicht entfernen?"),
            Lng.T("Die gescannten Seiten dieser Sitzung gehen verloren."), TaskDialogIcon.ShieldWarningYellowBar, defaultNo: true))
        {
            return;
        }
        var cleared = CurrentPageOrder();
        if (cleared.Count > 0)
        {
            PushUndo(Lng.T("Übersicht geleert"), () =>
            {
                foreach (var path in cleared.Where(File.Exists)) { AddPage(path); }
                UpdateUiState();
            });
        }
        Select(null);
        foreach (var box in flowPanel.Controls.Cast<Panel>().ToList())
        {
            flowPanel.Controls.Remove(box);
            PicOf(box).Image?.Dispose();
            box.Dispose();
        }
        UpdateUiState();
    }

    // ------------------------------------------------------------------ Speichern und Drucken

    private async void BtnSave_Click(object sender, EventArgs e)
    {
        var folder = Directory.Exists(settings.SaveDirectory) // bevorzugter Speicherort, sonst Dokumente
            ? settings.SaveDirectory : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var author = string.IsNullOrWhiteSpace(settings.SaveAuthor) ? Environment.UserName : settings.SaveAuthor;
        using SaveForm dialog = new(marked.Count, folder, DateTime.Now.ToString("yyyy-MM-dd") + "_" + Lng.T("Scan"),
            settings.OcrLanguage, settings.OcrJpgQuality, author, settings.OpenAfterSave); // Vorauswahl: bevorzugte Sprache aus den Optionen
        if (dialog.ShowDialog(this) != DialogResult.OK) { return; }
        settings.SaveAuthor = dialog.MetaAuthor; // Verfasser und Öffnen-Wahl fürs nächste Mal vorbelegen
        settings.OpenAfterSave = dialog.OpenAfter;
        settings.Save();
        var extension = dialog.FileType switch { SaveFileType.Jpeg => ".jpg", SaveFileType.Png => ".png", SaveFileType.Tiff => ".tif", _ => ".pdf" };
        var outputPath = Path.Combine(dialog.Folder, dialog.FileName + extension);
        try { Directory.CreateDirectory(dialog.Folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            TaskDlg.ErrTaskDlg(Handle, Lng.T("Der Ordner konnte nicht erstellt werden."), ex);
            return;
        }
        List<string> files = dialog.AllPages
            ? [.. flowPanel.Controls.Cast<Panel>().Select(PathOf)]
            : [.. SelectedThumbs.Select(PathOf)]; // „Nur markierte Seiten" ist ohne Markierung nicht wählbar
        // JPEG/PNG mit „Alle Seiten": jede Seite wird eine eigene nummerierte Datei (Foto-Workflow)
        var imageSeries = dialog.FileType is SaveFileType.Jpeg or SaveFileType.Png && files.Count > 1;
        List<string> targets = imageSeries
            ? [.. files.Select((_, i) => Path.Combine(dialog.Folder, $"{dialog.FileName}_{i + 1:D3}{extension}"))]
            : [outputPath];
        if (targets.Any(File.Exists) && !TaskDlg.ConfirmTaskDlg(Handle,
            Lng.T(imageSeries ? "Mindestens eine Zieldatei existiert bereits." : "Die Datei existiert bereits."),
            Lng.T(imageSeries ? "Sollen die vorhandenen Dateien ersetzt werden?" : "Soll die vorhandene Datei ersetzt werden?"),
            TaskDialogIcon.Warning, defaultNo: true))
        {
            return;
        }
        if (dialog.FileType is SaveFileType.Jpeg or SaveFileType.Png or SaveFileType.Tiff)
        {
            try
            {
                if (dialog.FileType == SaveFileType.Jpeg) // eine Datei je Seite (targets[0] ist sonst outputPath)
                {
                    for (var i = 0; i < files.Count; i++) { ScanService.SaveAsJpeg(files[i], targets[i], dialog.JpgQuality); }
                }
                else if (dialog.FileType == SaveFileType.Png)
                {
                    for (var i = 0; i < files.Count; i++) { ScanService.SaveAsPng(files[i], targets[i]); }
                }
                else { ScanService.SaveAsMultipageTiff(files, outputPath); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
            {
                TaskDlg.ErrTaskDlg(Handle, Lng.T("Speichern fehlgeschlagen."), ex);
                return;
            }
        }
        else
        {
            // PDF/A: OcrLanguage ist dann null — CreatePdfAsync nimmt den Bild-PDF-Weg (s. PdfAHelper)
            PdfMeta meta = new(dialog.MetaTitle, dialog.MetaSubject, dialog.MetaKeywords, dialog.MetaAuthor,
                dialog.FileType == SaveFileType.PdfA);
            await CreatePdfAsync(files, outputPath, dialog.OcrLanguage, dialog.JpgQuality, meta);
        }
        statusLabel.Text = imageSeries
            ? string.Format(Lng.T("{0} Seiten als einzelne Bilddateien gespeichert in {1}"), files.Count, dialog.Folder)
            : string.Format(Lng.T("Gespeichert: {0}"), outputPath);
        if (dialog.OpenAfter) // bei der Bilddatei-Serie öffnet sich der Ordner statt einer Einzeldatei
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(imageSeries ? dialog.Folder : outputPath) { UseShellExecute = true });
        }
    }

    /// <summary>PDF über die übergebenen Seiten in der aktuellen Reihenfolge — je nach Auswahl im
    /// Speichern-Dialog mit Texterkennung (durchsuchbar) oder als reine Bild-PDF.
    /// Läuft im Hintergrund (die Seiten werden parallel erkannt); die Oberfläche bleibt
    /// bedienbar-gesperrt und zeigt den Fortschritt aus den Worker-Threads.</summary>
    private async Task CreatePdfAsync(List<string> tiffFiles, string outputPdf, string? language, int jpgQuality, PdfMeta meta)
    {
        ocrBusy = true; // FormClosing-Guard: nicht mitten in der Texterkennung beenden
        toolStrip.Enabled = false;
        menuStrip.Enabled = false;
        Application.UseWaitCursor = true;
        using ProgressForm progressForm = new();
        try
        {
            string ProgressText(int done, int total) =>
                string.Format(Lng.T("{0} von {1} Seiten verarbeitet"), done, total); // passt mit und ohne Texterkennung
            progressForm.Text = Lng.T(language != null ? "Texterkennung" : "PDF erstellen"); // Titelzeile
            progressForm.Show(this);
            progressForm.SetProgress(ProgressText(0, tiffFiles.Count), 0, tiffFiles.Count);
            void Progress(int done, int total) => BeginInvoke(() => // kommt aus den Worker-Threads
            {
                statusLabel.Text = ProgressText(done, total);
                progressForm.SetProgress(statusLabel.Text, done, total);
            });
            await Task.Run(() =>
            {
                if (language != null) { OcrPdfService.CreateSearchablePdf(tiffFiles, outputPdf, language, jpgQuality, Progress, meta); }
                else { OcrPdfService.CreateImagePdf(tiffFiles, outputPdf, jpgQuality, Progress, meta); }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Tesseract.TesseractException)
        {
            TaskDlg.ErrTaskDlg(Handle, Lng.T("PDF erstellen fehlgeschlagen."), ex);
        }
        finally
        {
            progressForm.Close();
            ocrBusy = false;
            Application.UseWaitCursor = false;
            toolStrip.Enabled = true;
            menuStrip.Enabled = true;
            UpdateUiState();
        }
    }

    private void BtnPrint_Click(object sender, EventArgs e)
    {
        var pages = flowPanel.Controls.Cast<Panel>().Select(b => PathOf(b)).ToList();
        if (pages.Count == 0) { return; }
        using PrintDocument document = new();
        document.DocumentName = "ScanView";
        using PrintForm dialog = new(marked.Count, settings);
        if (dialog.ShowDialog(this) != DialogResult.OK) { return; }
        // die Dialog-Einstellungen als gemeinsame Vorgabe übernehmen (gilt auch für den Kopiermodus)
        settings.CopyPrinter = dialog.PrinterName;
        settings.CopyPaperRawKind = dialog.SelectedPaper?.RawKind ?? -1;
        settings.CopyPaperSourceRawKind = dialog.SelectedSource?.RawKind ?? -1;
        settings.CopyDuplexIndex = dialog.DuplexIndex;
        settings.CopyCopies = dialog.Copies;
        settings.CopyColor = dialog.PrintColor;
        settings.CopyFit = dialog.FitToPage;
        settings.Save();
        SyncCopyModeUi();
        if (!dialog.AllPages) { pages = [.. SelectedThumbs.Select(PathOf)]; } // „Nur markierte Seiten" ist ohne Markierung nicht wählbar
        document.PrinterSettings = dialog.DriverSettings; // Treiber-Extras aus dem Eigenschaften-Dialog mitnehmen
        ApplySharedPrinterSettings(document); // wendet die eben übernommenen Vorgaben an
        var pageIndex = 0;
        document.PrintPage += (s, args) =>
        {
            using var image = ScanService.LoadUnlocked(pages[pageIndex]);
            if (dialog.FitToPage)
            {
                args.Graphics!.DrawImage(image, args.MarginBounds); // in die Ränder eingepasst
            }
            else
            {
                // Originalgröße: die Druck-Graphics rechnet in 1/100 Zoll
                args.Graphics!.DrawImage(image, 0, 0, image.Width * 100f / image.HorizontalResolution, image.Height * 100f / image.VerticalResolution);
            }
            pageIndex++;
            args.HasMorePages = pageIndex < pages.Count;
        };
        try
        {
            document.Print();
            statusLabel.Text = string.Format(Lng.T("{0} Seite(n) an {1} übergeben"), pages.Count, document.PrinterSettings.PrinterName);
        }
        catch (InvalidPrinterException ex)
        {
            TaskDlg.ErrTaskDlg(Handle, Lng.T("Drucken fehlgeschlagen."), ex);
        }
    }

    // ------------------------------------------------------------------ Scan-Profile

    private bool updatingProfiles; // programmatisches Befüllen der Profil-Combo löst kein Anwenden aus

    /// <summary>Füllt die Profil-Combo neu und selektiert den Namen STILL (ohne die Werte anzuwenden).</summary>
    private void RefreshProfileCombo(string selectName)
    {
        updatingProfiles = true;
        comboProfile.BeginUpdate();
        comboProfile.Items.Clear();
        foreach (var profile in settings.ScanProfiles) { comboProfile.Items.Add(profile.Name); }
        comboProfile.SelectedIndex = settings.ScanProfiles.FindIndex(p => p.Name == selectName);
        comboProfile.EndUpdate();
        updatingProfiles = false;
    }

    /// <summary>Die aktuellen Werte des Scan-Panels als (namenloses) Profil — Vorlage fürs Speichern.</summary>
    private ScanProfile CurrentScanProfile() => new()
    {
        DpiIndex = comboDpi.SelectedIndex,
        ColorIndex = comboColor.SelectedIndex,
        AreaIndex = comboArea.SelectedIndex,
        FeedIndex = comboFeed.SelectedIndex,
        Brightness = trackBrightness.Value,
    };

    /// <summary>Gewähltes Profil auf das Scan-Panel anwenden.</summary>
    private void ComboProfile_SelectedIndexChanged(object sender, EventArgs e)
    {
        if (updatingProfiles || comboProfile.SelectedIndex < 0) { return; }
        var profile = settings.ScanProfiles[comboProfile.SelectedIndex];
        static int Clamped(int value, ComboBox combo, int fallback) => value >= 0 && value < combo.Items.Count ? value : fallback;
        updatingProfiles = true; // die Einzel-Änderungen sollen die Profilwahl nicht gleich wieder leeren
        comboDpi.SelectedIndex = Clamped(profile.DpiIndex, comboDpi, 2);
        comboColor.SelectedIndex = Clamped(profile.ColorIndex, comboColor, 0);
        comboArea.SelectedIndex = Clamped(profile.AreaIndex, comboArea, 0);
        comboFeed.SelectedIndex = Clamped(profile.FeedIndex, comboFeed, 0);
        trackBrightness.Value = Math.Clamp(profile.Brightness, trackBrightness.Minimum, trackBrightness.Maximum);
        updatingProfiles = false;
    }

    /// <summary>Hält die Profil-Combo synchron zu den Scan-Einstellungen: Sie zeigt das Profil,
    /// dem die aktuellen Werte entsprechen — beim Abweichen leert sie sich, beim Zurückstellen
    /// (oder zufälligen Treffen) eines Profils erscheint dessen Name wieder.</summary>
    private void ScanSetting_Changed(object sender, EventArgs e)
    {
        if (updatingProfiles) { return; }
        bool Matches(ScanProfile p) => comboDpi.SelectedIndex == p.DpiIndex
            && comboColor.SelectedIndex == p.ColorIndex
            && comboArea.SelectedIndex == p.AreaIndex
            && comboFeed.SelectedIndex == p.FeedIndex
            && trackBrightness.Value == p.Brightness;
        // die aktuelle Wahl behalten, solange sie passt; sonst das erste passende Profil (oder keins)
        var index = comboProfile.SelectedIndex >= 0 && Matches(settings.ScanProfiles[comboProfile.SelectedIndex])
            ? comboProfile.SelectedIndex
            : settings.ScanProfiles.FindIndex(Matches);
        if (index == comboProfile.SelectedIndex) { return; }
        updatingProfiles = true;
        comboProfile.SelectedIndex = index;
        updatingProfiles = false;
    }

    /// <summary>Link über der Profil-Combo: Profile verwalten (speichern, umbenennen, löschen, sortieren).</summary>
    private void LinkProfiles_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
    {
        var summary = string.Join(" · ", comboDpi.Text, comboColor.Text, comboArea.Text, comboFeed.Text);
        // Kurzform für den Fall, dass die volle Aufzählung nicht in die Dialogbreite passt
        var compactColor = comboColor.SelectedIndex switch { 1 => Lng.T("Grau"), 2 => Lng.T("SW"), _ => comboColor.Text };
        var compactArea = comboArea.SelectedIndex switch { 0 => Lng.T("max."), 5 => Lng.T("Visitenk."), _ => comboArea.Text };
        var compactFeed = comboFeed.SelectedIndex == 1 ? Lng.T("Einzug") : comboFeed.Text;
        var compact = string.Join(" · ", comboDpi.Text, compactColor, compactArea, compactFeed);
        if (trackBrightness.Value != 0)
        {
            var brightness = trackBrightness.Value.ToString("+0;-0");
            summary += " · " + string.Format(Lng.T("Helligkeit {0} %"), brightness);
            compact += " · " + string.Format(Lng.T("Hell. {0} %"), brightness);
        }
        // Namensvorschlag im Stil der üblichen Profilnamen („Grau 300 dpi A4") — Zufuhr und Helligkeit nur bei Abweichung
        var suggestion = string.Join(" ", compactColor, comboDpi.Text, compactArea);
        if (comboFeed.SelectedIndex == 1) { suggestion += " " + Lng.T("Einzug"); }
        if (trackBrightness.Value != 0) { suggestion += " " + trackBrightness.Value.ToString("+0;-0"); }
        using ProfileForm dialog = new(settings.ScanProfiles, CurrentScanProfile(), summary, compact, suggestion, comboProfile.Text);
        if (dialog.ShowDialog(this) != DialogResult.OK) { return; }
        settings.ScanProfiles = dialog.Profiles;
        settings.Save();
        RefreshProfileCombo(dialog.TrackedName ?? comboProfile.Text); // das gewählte Profil überlebt Umbenennen (Fallback: Ersetzen unter gleichem Namen)
        ScanSetting_Changed(sender, e); // … aber nur, wenn die Panel-Werte noch zum (evtl. ersetzten) Profil passen
    }

    /// <summary>Extras → Faxprogramm: virtuellen Faxdrucker festlegen (z.B. FRITZ!fax-Drucker).</summary>
    private void MenuExtrasFax_Click(object sender, EventArgs e)
    {
        using FaxPrinterForm dialog = new(settings.FaxPrinter);
        if (dialog.ShowDialog(this) != DialogResult.OK) { return; }
        settings.FaxPrinter = dialog.FaxPrinter;
        settings.Save();
        UpdateUiState(); // blendet den Faxen-Button ein bzw. aus
    }

    /// <summary>Faxen: alle oder nur die markierte Seite an den virtuellen Faxdrucker drucken —
    /// das Faxprogramm (z.B. FRITZ!fax) öffnet sich dann für Empfänger und Versand.</summary>
    private void BtnFax_Click(object sender, EventArgs e)
    {
        if (flowPanel.Controls.Count == 0) { return; }
        if (string.IsNullOrEmpty(settings.FaxPrinter)
            || !PrinterSettings.InstalledPrinters.Cast<string>().Contains(settings.FaxPrinter))
        {
            MenuExtrasFax_Click(sender, e); // erst den Faxdrucker festlegen
            if (string.IsNullOrEmpty(settings.FaxPrinter)) { return; }
        }
        using FaxForm dialog = new(marked.Count);
        if (dialog.ShowDialog(this) != DialogResult.OK) { return; }
        List<string> pages = dialog.AllPages
            ? [.. flowPanel.Controls.Cast<Panel>().Select(b => PathOf(b))]
            : [.. SelectedThumbs.Select(PathOf)]; // „Nur markierte Seiten" ist ohne Markierung nicht wählbar
        using PrintDocument document = new();
        document.DocumentName = "ScanView";
        document.PrinterSettings.PrinterName = settings.FaxPrinter;
        var pageIndex = 0;
        document.PrintPage += (s, args) =>
        {
            using var image = ScanService.LoadUnlocked(pages[pageIndex]);
            args.Graphics!.DrawImage(image, args.MarginBounds); // in die Ränder eingepasst
            pageIndex++;
            args.HasMorePages = pageIndex < pages.Count;
        };
        try
        {
            document.Print();
            statusLabel.Text = string.Format(Lng.T("{0} Seite(n) an {1} übergeben"), pages.Count, settings.FaxPrinter);
        }
        catch (InvalidPrinterException ex)
        {
            TaskDlg.ErrTaskDlg(Handle, Lng.T("Faxen fehlgeschlagen."), ex);
        }
    }

    private void MainForm_FormClosed(object sender, FormClosedEventArgs e)
    {
        Application.RemoveMessageFilter(this);
        settings.DpiIndex = comboDpi.SelectedIndex;
        settings.ColorIndex = comboColor.SelectedIndex;
        settings.AreaIndex = comboArea.SelectedIndex;
        settings.FeedIndex = comboFeed.SelectedIndex;
        settings.Brightness = trackBrightness.Value;
        settings.ScanProfile = comboProfile.Text; // nur die Combo-Anzeige — die Werte stehen einzeln daneben
        settings.ThumbWidth = thumbWidth;
        settings.ScannerId = selectedScannerId;
        settings.ScannerName = selectedScannerName;
        StoreCopyUiInSettings();
        SaveWindowBounds(); // ruft settings.Save()
        if (selfTest) { try { Directory.Delete(sessionFolder, true); } catch (IOException) { } } // Wegwerf-Ordner des Selbsttests
    }

    /// <summary>Zeichnet den Aufklapp-Pfeil des Scannen-SplitButtons größer, als der Standard-Renderer es tut.</summary>
    private sealed class BigArrowRenderer : ToolStripProfessionalRenderer
    {
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            if (e.Item is not ToolStripSplitButton) { base.OnRenderArrow(e); return; }
            var mid = new Point(e.ArrowRectangle.Left + e.ArrowRectangle.Width / 2, e.ArrowRectangle.Top + e.ArrowRectangle.Height / 2);
            using SolidBrush brush = new(e.ArrowColor);
            var smoothing = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.FillPolygon(brush, [new Point(mid.X - 6, mid.Y - 3), new Point(mid.X + 6, mid.Y - 3), new Point(mid.X, mid.Y + 4)]);
            e.Graphics.SmoothingMode = smoothing;
        }
    }
}
