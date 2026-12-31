using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

[assembly: AssemblyTitle("Netzschalter")]
[assembly: AssemblyProduct("Netzschalter")]

static class Farben
{
    public static readonly Color Grund = Color.FromArgb(245, 246, 248), Karte = Color.White, Text = Color.FromArgb(28, 30, 34),
        Leise = Color.FromArgb(98, 104, 114), Rot = Color.FromArgb(200, 40, 45), Gruen = Color.FromArgb(24, 128, 72);
}

// Eine Zeile = ein großer Schalter. Von CheckBox abgeleitet, damit Tastatur und Vorlesehilfen funktionieren.
class Zeile : CheckBox
{
    public readonly Eintrag Eintrag;
    readonly Image bild;
    readonly bool vorhanden;
    bool maus;

    public Zeile(Eintrag e)
    {
        Eintrag = e;
        AutoCheck = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Cursor = Cursors.Hand;
        vorhanden = File.Exists(e.Exe);
        try { using (var i = Icon.ExtractAssociatedIcon(e.Exe)) bild = i.ToBitmap(); }
        catch { bild = SystemIcons.Application.ToBitmap(); }
        Aktualisieren();
    }

    string Status
    {
        get
        {
            string s = Eintrag.Gesperrt ? "Gesperrt – kein Internet" : Eintrag.Teilweise ? "Nur teilweise gesperrt" : "Internet erlaubt";
            return vorhanden ? s : s + " (Programm nicht gefunden)";
        }
    }

    public void Aktualisieren()
    {
        Checked = !Eintrag.Gesperrt;
        AccessibleName = Eintrag.Name + ": " + Status;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { maus = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { maus = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void Dispose(bool d) { if (d) bild.Dispose(); base.Dispose(d); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        float s = g.DpiX / 96f;
        bool an = !Eintrag.Gesperrt;
        g.Clear(maus ? Color.FromArgb(238, 241, 246) : Farben.Karte);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(bild, 16 * s, (Height - 32 * s) / 2, 32 * s, 32 * s);

        // Schalter: rechts/grün = Internet an, links/rot = gesperrt
        float b = 46 * s, h = 24 * s, x = Width - b - 8 * s, y = (Height - h) / 2, k = h - 6 * s;
        using (var p = new GraphicsPath())
        using (var f = new SolidBrush(an ? Farben.Gruen : Farben.Rot))
        {
            p.AddArc(x, y, h, h, 90, 180);
            p.AddArc(x + b - h, y, h, h, 270, 180);
            p.CloseFigure();
            g.FillPath(f, p);
        }
        g.FillEllipse(Brushes.White, an ? x + b - k - 3 * s : x + 3 * s, y + 3 * s, k, k);

        int tx = (int)(62 * s), tb = (int)(x - 12 * s) - tx;
        var flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter;
        using (var fett = new Font(Font.FontFamily, 11f, FontStyle.Bold))
            TextRenderer.DrawText(g, Eintrag.Name, fett, new Rectangle(tx, (int)(11 * s), tb, (int)(24 * s)), Farben.Text, flags);
        TextRenderer.DrawText(g, Status, Font, new Rectangle(tx, (int)(35 * s), tb, (int)(20 * s)), an ? Farben.Gruen : Farben.Rot, flags);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -3, -3));
    }
}

class Fenster : Form
{
    readonly Panel liste = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
    readonly Label warnung = new Label { Dock = DockStyle.Top, Visible = false, ForeColor = Color.White, BackColor = Farben.Rot, TextAlign = ContentAlignment.MiddleCenter };
    readonly ToolTip tipp = new ToolTip();
    readonly Panel meldung = new Panel { Dock = DockStyle.Top, Visible = false, BackColor = Farben.Gruen };
    readonly Label meldungText = new Label { Dock = DockStyle.Fill, ForeColor = Color.White, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    readonly Button meldungKnopf = new Button { Text = "Jetzt aktualisieren", Dock = DockStyle.Right, FlatStyle = FlatStyle.Flat, ForeColor = Color.White, Cursor = Cursors.Hand };
    readonly Updater updater = new Updater();
    readonly Timer uhr = new Timer { Interval = 10000 };
    public bool NeuStarten;   // nach dem Schließen gleich einspielen und die neue Version öffnen
    List<Eintrag> eintraege = new List<Eintrag>();
    readonly float s;

    int S(int px) { return (int)Math.Round(px * s); }

    public Fenster()
    {
        using (Graphics g = CreateGraphics()) s = g.DpiX / 96f;
        AutoScaleMode = AutoScaleMode.None;
        Text = "Netzschalter";
        Font = new Font("Segoe UI", 9.5f);
        BackColor = Farben.Grund;
        ClientSize = new Size(S(440), S(408));
        MinimumSize = new Size(S(360), S(240));
        StartPosition = FormStartPosition.CenterScreen;
#if TESTBAU
        StartPosition = FormStartPosition.Manual;   // Tests stören nicht auf dem Bildschirm
        Location = new Point(-5000, 0);
        ShowInTaskbar = false;
#endif
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        warnung.Height = S(44);
        warnung.Text = "Die Windows-Firewall ist ausgeschaltet.\nSperren wirken gerade nicht.";
        var plus = new Button { Text = "+  Programm hinzufügen", Dock = DockStyle.Bottom, Height = S(48), FlatStyle = FlatStyle.Flat, BackColor = Farben.Karte, ForeColor = Farben.Text, Cursor = Cursors.Hand };
        plus.FlatAppearance.BorderColor = Color.FromArgb(218, 221, 227);
        plus.Click += delegate { Sicher(Hinzufuegen); };
        var netz = new Button { Text = "Wer nutzt gerade das Internet?", Dock = DockStyle.Bottom, Height = S(48), FlatStyle = FlatStyle.Flat, BackColor = Farben.Karte, ForeColor = Farben.Text, Cursor = Cursors.Hand };
        netz.FlatAppearance.BorderColor = plus.FlatAppearance.BorderColor;
        netz.Click += delegate { Sicher(VerkehrZeigen); };
        var fuss = new Button { Text = "Version " + Fassung.Nummer + "  ·  Einstellungen", Dock = DockStyle.Bottom, Height = S(30), FlatStyle = FlatStyle.Flat, BackColor = Farben.Grund, ForeColor = Farben.Leise, Cursor = Cursors.Hand };
        fuss.FlatAppearance.BorderSize = 0;
        fuss.Click += delegate { using (var d = new EinstellungsFenster(updater, JetztAktualisieren, Font, s)) d.ShowDialog(this); };
        meldung.Height = S(40);
        meldung.Padding = new Padding(S(14), S(5), S(8), S(5));
        meldungKnopf.Width = S(140);
        meldungKnopf.Click += delegate { JetztAktualisieren(); };
        meldung.Controls.Add(meldungText);
        meldung.Controls.Add(meldungKnopf);
        Controls.Add(liste);
        Controls.Add(warnung);
        Controls.Add(meldung);
        Controls.Add(netz);
        Controls.Add(plus);
        Controls.Add(fuss);

        Load += delegate
        {
#if !TESTBAU
            Sicher(Start);
            try { messer = new Verkehrsmesser(); } catch { }   // Sperren geht auch ohne; das Verkehrsfenster meldet den Fehler
#endif
        };
        FormClosed += delegate { if (verkehr != null) verkehr.Dispose(); if (messer != null) messer.Dispose(); };   // Messung mit beenden
        updater.Geaendert += () => { try { BeginInvoke((Action)UpdateZeigen); } catch (InvalidOperationException) { } };
        Shown += delegate { NachStart(); };
        FormClosed += delegate { uhr.Dispose(); Updater.Bestaetigen(); };
        Activated += delegate { try { warnung.Visible = !Firewall.Aktiv(); } catch { } };
    }

    // ---- Aktualisierung ----

    void NachStart()
    {
        bool neu = Updater.Unbestaetigt;
        if (neu) Melden("Aktualisiert auf Version " + Fassung.Nummer, false);
        int takt = 0;
#if TESTBAU
        uhr.Interval = 500;
        string ende = Environment.GetEnvironmentVariable("NS_ENDE_MS");
        if (ende != null) { var t = new Timer { Interval = int.Parse(ende) }; t.Tick += delegate { t.Stop(); Close(); }; t.Start(); }
#endif
        uhr.Tick += delegate
        {
            if (takt++ == 0)
            {
                Updater.Bestaetigen();   // das Fenster steht seit einer Weile: die Version funktioniert
                if (neu) meldung.Visible = false;
                uhr.Interval = 3600 * 1000;
                UpdateZeigen();
            }
            updater.TaeglichSuchen();
        };
        uhr.Start();
    }

    void Melden(string text, bool knopf)
    {
        meldungText.Text = text;
        meldungKnopf.Visible = knopf;
        meldung.Visible = true;
    }

    void UpdateZeigen()
    {
        var v = updater.Bereit;
        if (v == null || updater.Sucht) return;
        Melden("Version " + v + " ist bereit" + (Ablage.Automatisch ? ", kommt beim Beenden" : ""), true);
#if TESTBAU
        if (Environment.GetEnvironmentVariable("NS_JETZT") == "1") JetztAktualisieren();
#endif
    }

    void JetztAktualisieren()
    {
        if (updater.Bereit == null) return;
        if (Updater.AndereInstanz()) { MessageBox.Show(this, "Netzschalter ist noch einmal geöffnet. Bitte das andere Fenster zuerst schließen.", Text); return; }
        NeuStarten = true;
        Close();
    }

    void Start()
    {
        eintraege = Firewall.Laden();
        if (eintraege.Count == 0)
            foreach (string exe in Firewall.AbletonSuchen())
                Firewall.Hinzufuegen(exe, Firewall.Programmordner(exe), Firewall.Anzeigename(exe), eintraege);
        else
            Firewall.Ergaenzen(eintraege);
    }

    // Führt etwas aus und zeigt danach immer den echten Stand aus der Firewall, auch nach einem Fehler.
    void Sicher(Action tun)
    {
        Cursor = Cursors.WaitCursor;
        string fehler = null;
        try { tun(); } catch (Exception ex) { fehler = ex.Message; }
        try { eintraege = Firewall.Laden(); } catch (Exception ex) { fehler = fehler ?? ex.Message; }
        Zeigen();
        Cursor = Cursors.Default;
        if (fehler != null) MessageBox.Show(this, "Das hat nicht geklappt:\n\n" + fehler, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    void Zeigen()
    {
        var fokus = ActiveControl as Zeile;
        string vorher = fokus == null ? null : fokus.Eintrag.Exe;
        liste.SuspendLayout();
        foreach (Control c in liste.Controls.Cast<Control>().ToList()) c.Dispose();
        tipp.RemoveAll();

        if (eintraege.Count == 0)
            liste.Controls.Add(new Label { Text = "Noch kein Programm in der Liste.", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Farben.Leise });

        foreach (var e in Enumerable.Reverse(eintraege))   // Dock.Top stapelt von unten
        {
            var eintrag = e;
            var karte = new Panel { Dock = DockStyle.Top, Height = S(67), Padding = new Padding(0, 0, 0, 1) };
            var zeile = new Zeile(e) { Dock = DockStyle.Fill, Font = Font };
            zeile.Click += delegate { BeginInvoke((Action)(() => Sicher(() => Firewall.Schalten(eintrag, !eintrag.Gesperrt)))); };
            var weg = new Button { Text = "×", Dock = DockStyle.Right, Width = S(36), FlatStyle = FlatStyle.Flat, BackColor = Farben.Karte, ForeColor = Farben.Leise, AccessibleName = e.Name + " aus der Liste entfernen", Cursor = Cursors.Hand };
            weg.FlatAppearance.BorderSize = 0;
            weg.Click += delegate { BeginInvoke((Action)(() => Entfernen(eintrag))); };
            tipp.SetToolTip(zeile, e.Exe + (e.Dateien.Count > 1 ? "\nund " + (e.Dateien.Count - 1) + " weitere Programmdateien in " + e.Ordner : ""));
            tipp.SetToolTip(weg, "Aus der Liste entfernen");
            karte.Controls.Add(zeile);
            karte.Controls.Add(weg);
            liste.Controls.Add(karte);
            if (e.Exe == vorher) ActiveControl = zeile;
        }
        liste.ResumeLayout();
    }

    void Entfernen(Eintrag e)
    {
        if ((e.Gesperrt || e.Teilweise) && MessageBox.Show(this, e.Name + " ist gesperrt. Beim Entfernen darf es wieder ins Internet.\n\nEntfernen?",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        Sicher(() => Firewall.Entfernen(e));
    }

    void Hinzufuegen()
    {
        Software neu;
        using (var d = new SuchFenster(Installiert.Suchen(), exe => Finden(exe) != null, Font, s))
        {
            Cursor = Cursors.Default;
            if (d.ShowDialog(this) != DialogResult.OK) return;
            neu = d.Auswahl;
        }
        Aufnehmen(neu);
    }

    VerkehrsFenster verkehr;
    Verkehrsmesser messer;   // läuft ab Programmstart mit, damit Servernamen schon bekannt sind

    void VerkehrZeigen()
    {
        if (verkehr == null || verkehr.IsDisposed)
        {
            if (messer == null) messer = new Verkehrsmesser();
            verkehr = new VerkehrsFenster(messer, Finden, x => Sicher(() => Umschalten(x)), Font, s);
            verkehr.Show();
        }
        verkehr.Activate();
    }

    Eintrag Finden(string exe) { return eintraege.FirstOrDefault(x => x.Dateien.Contains(exe)); }

    // Aus dem Verkehrsfenster: bei Bedarf in die Liste aufnehmen und gleich sperren.
    void Umschalten(Software x)
    {
        var e = Finden(x.Exe);
        if (e != null) Firewall.Schalten(e, !e.Gesperrt);
        else if ((e = Aufnehmen(x)) != null) Firewall.Schalten(e, true);
    }

    Eintrag Aufnehmen(Software neu)
    {
        var schon = eintraege.FirstOrDefault(x => x.Dateien.Contains(neu.Exe));
        if (schon != null) { MessageBox.Show(this, "Das gehört schon zu „" + schon.Name + "“ in der Liste.", Text); return null; }

        string ordner = Firewall.Programmordner(neu.Exe);
        int weitere = Firewall.Programmdateien(neu.Exe, ordner).Count - 1;
        if (weitere > 0)
        {
            var a = MessageBox.Show(this, "Im selben Ordner liegen " + weitere + " weitere Programmdateien:\n" + ordner
                + "\n\nSollen sie mitgeschaltet werden? Meist gehören sie zum Programm (z. B. der Updater).",
                Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question,
                weitere > 50 ? MessageBoxDefaultButton.Button2 : MessageBoxDefaultButton.Button1);
            if (a == DialogResult.Cancel) return null;
            if (a == DialogResult.No) ordner = "";
        }
        Cursor = Cursors.WaitCursor;
        return Firewall.Hinzufuegen(neu.Exe, ordner, neu.Name, eintraege);
    }
}

static class Programm
{
    [STAThread]
    static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        // Wird vom Updater einer älteren Version aufgerufen. Schalter und Rückgabewert müssen deshalb so bleiben.
        if (args.Length == 1 && args[0] == "--selbsttest") return Selbsttest();
        if (!Updater.BeimStart()) return 0;

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (o, e) =>
        {
            if (Updater.StartGescheitert()) Environment.Exit(1);
            MessageBox.Show("Unerwarteter Fehler:\n\n" + e.Exception.Message, "Netzschalter", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        bool neuStarten;
        try
        {
#if KAPUTT_AUSNAHME
            throw new Exception("Testfehler beim Start");
#endif
#if KAPUTT_ABSTURZ
            System.Diagnostics.Process.GetCurrentProcess().Kill();
#endif
            var f = new Fenster();
            Application.Run(f);
            neuStarten = f.NeuStarten;
        }
        catch (Exception)
        {
            if (Updater.StartGescheitert()) return 1;
            throw;
        }

        // Erst hier, wenn alles zu ist, wird die Programmdatei angefasst.
        if (!neuStarten && !Ablage.Automatisch || Ablage.Bereit == null) return 0;
        string grund = Updater.Einspielen();
        if (!neuStarten) return 0;
        if (grund != null) MessageBox.Show("Die neue Version ließ sich nicht einspielen:\n\n" + grund + "\n\nEs bleibt bei Version " + Fassung.Nummer + ".", "Netzschalter");
        Updater.NeueStarten();
        return 0;
    }

    static int Selbsttest()
    {
        try
        {
#if KAPUTT_SELBSTTEST
            throw new Exception("Testfehler");
#endif
            // Nur aufbauen und lesen. Nichts anzeigen, nichts ändern, die laufende Verkehrsmessung nicht stören.
            Firewall.Laden();
            using (var f = new Fenster())
            using (var u = new EinstellungsFenster(new Updater(), () => { }, f.Font, 1f))
                return f.Handle != IntPtr.Zero && u.Handle != IntPtr.Zero ? Updater.SelbsttestOk : 1;
        }
        catch (Exception) { return 1; }
    }
}
