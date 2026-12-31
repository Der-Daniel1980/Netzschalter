using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;

class Software { public string Name, Exe; }

static class Installiert
{
    // Quellen: Startmenü (alle + eigenes) und die Windows-Liste installierter Programme.
    public static List<Software> Suchen()
    {
        var funde = new Dictionary<string, Software>(StringComparer.OrdinalIgnoreCase);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
        foreach (var ort in new[] { Environment.SpecialFolder.CommonStartMenu, Environment.SpecialFolder.StartMenu })
            foreach (string lnk in Verknuepfungen(Environment.GetFolderPath(ort)))
                try { Merken(funde, Path.GetFileNameWithoutExtension(lnk), (string)shell.CreateShortcut(lnk).TargetPath); }
                catch { }   // defekte Verknüpfung

        foreach (var wurzel in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            foreach (var sicht in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                using (var basis = RegistryKey.OpenBaseKey(wurzel, sicht))
                using (var k = basis.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                {
                    if (k == null) continue;
                    foreach (string n in k.GetSubKeyNames())
                        using (var p = k.OpenSubKey(n))
                        {
                            string symbol = p == null ? null : p.GetValue("DisplayIcon") as string, name = p == null ? null : p.GetValue("DisplayName") as string;
                            if (symbol == null || name == null) continue;
                            int ende = symbol.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                            if (ende > 0) Merken(funde, name, symbol.Substring(0, ende + 4).Trim('"', ' '));
                        }
                }
        return funde.Values.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    static void Merken(Dictionary<string, Software> funde, string name, string exe)
    {
        if (string.IsNullOrEmpty(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
        exe = Path.GetFullPath(exe);
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
        string datei = Path.GetFileName(exe).ToLowerInvariant();
        if (exe.StartsWith(windows, StringComparison.OrdinalIgnoreCase) || exe.IndexOf("\\Package Cache\\", StringComparison.OrdinalIgnoreCase) >= 0) return;
        if (datei.StartsWith("unins") || datei.Contains("uninstall") || datei == "setup.exe" || !File.Exists(exe)) return;
        // Mehrere Verknüpfungen auf dieselbe Datei: der kürzeste Name ist der eigentliche ("VLC" statt "VLC – Einstellungen zurücksetzen").
        Software da;
        if (!funde.TryGetValue(exe, out da) || name.Trim().Length < da.Name.Length) funde[exe] = new Software { Name = name.Trim(), Exe = exe };
    }

    static IEnumerable<string> Verknuepfungen(string ordner)
    {
        string[] dateien, unter;
        try { dateien = Directory.GetFiles(ordner, "*.lnk"); unter = Directory.GetDirectories(ordner); }
        catch (UnauthorizedAccessException) { return new string[0]; }
        catch (IOException) { return new string[0]; }
        return dateien.Concat(unter.Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0).SelectMany(Verknuepfungen));
    }
}

class SuchFenster : Form
{
    public Software Auswahl;
    readonly TextBox feld = new TextBox { Dock = DockStyle.Top, AccessibleName = "Installierte Software durchsuchen" };
    readonly ListView treffer = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, HeaderStyle = ColumnHeaderStyle.None, BorderStyle = BorderStyle.None, ShowItemToolTips = true };
    readonly Button ok = new Button { Text = "Hinzufügen", Dock = DockStyle.Right, Enabled = false };
    readonly Label leer = new Label { Text = "Nichts gefunden. Über „Datei wählen …“ geht jedes Programm.", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Farben.Leise, Visible = false };
    readonly List<Software> alle;
    readonly Func<string, bool> schonDrin;

    public SuchFenster(List<Software> software, Func<string, bool> schonDrin, Font schrift, float s)
    {
        alle = software;
        this.schonDrin = schonDrin;
        AutoScaleMode = AutoScaleMode.None;
        Font = schrift;
        Text = "Programm hinzufügen";
        BackColor = Farben.Karte;
        ClientSize = new Size((int)(420 * s), (int)(440 * s));
        MinimumSize = new Size((int)(340 * s), (int)(280 * s));
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = MinimizeBox = MaximizeBox = false;
        ShowIcon = false;
        Padding = new Padding((int)(12 * s));

        feld.Font = new Font(schrift.FontFamily, 12f);
        var hinweis = new Label { Text = "Name eingeben, z. B. Ableton", Dock = DockStyle.Top, Height = (int)(24 * s), ForeColor = Farben.Leise };
        var luft = new Panel { Dock = DockStyle.Top, Height = (int)(8 * s) };
        var unten = new Panel { Dock = DockStyle.Bottom, Height = (int)(44 * s), Padding = new Padding(0, (int)(10 * s), 0, 0) };
        var datei = new Button { Text = "Datei wählen …", Dock = DockStyle.Left, Width = (int)(130 * s) };
        ok.Width = (int)(130 * s);
        unten.Controls.Add(ok);
        unten.Controls.Add(datei);
        treffer.Columns.Add("");
        treffer.SmallImageList = new ImageList { ImageSize = new Size((int)(20 * s), (int)(20 * s)), ColorDepth = ColorDepth.Depth32Bit };

        Controls.Add(treffer);
        Controls.Add(leer);
        Controls.Add(luft);
        Controls.Add(feld);
        Controls.Add(hinweis);
        Controls.Add(unten);
        AcceptButton = ok;

        feld.TextChanged += delegate { Filtern(); };
        feld.KeyDown += (o, e) =>
        {
            if (e.KeyCode == Keys.Down && treffer.Items.Count > 0) { treffer.Focus(); e.Handled = true; }
            if (e.KeyCode == Keys.Escape) Close();
        };
        treffer.KeyDown += (o, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        treffer.SelectedIndexChanged += delegate { ok.Enabled = Gewaehlt() != null; };
        treffer.DoubleClick += delegate { Fertig(Gewaehlt()); };
        treffer.Resize += delegate { Spalte(); };
        ok.Click += delegate { Fertig(Gewaehlt()); };
        datei.Click += delegate { DateiWaehlen(); };
        Shown += delegate { feld.Focus(); };
        Filtern();
    }

    void Spalte() { treffer.Columns[0].Width = treffer.ClientSize.Width - 2; }

    Software Gewaehlt()
    {
        var x = treffer.SelectedItems.Count == 0 ? null : (Software)treffer.SelectedItems[0].Tag;
        return x == null || schonDrin(x.Exe) ? null : x;
    }

    void Fertig(Software x)
    {
        if (x == null) return;
        Auswahl = x;
        DialogResult = DialogResult.OK;
    }

    public void Suche(string text) { feld.Text = text; }

    void Filtern()
    {
        string[] worte = feld.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        treffer.BeginUpdate();
        treffer.Items.Clear();
        foreach (var x in alle.Where(a => worte.All(w => a.Name.IndexOf(w, StringComparison.CurrentCultureIgnoreCase) >= 0
                                                 || Path.GetFileName(a.Exe).IndexOf(w, StringComparison.CurrentCultureIgnoreCase) >= 0)))
        {
            bool drin = schonDrin(x.Exe);
            if (!treffer.SmallImageList.Images.ContainsKey(x.Exe))
                try { using (var i = Icon.ExtractAssociatedIcon(x.Exe)) treffer.SmallImageList.Images.Add(x.Exe, i.ToBitmap()); } catch { }
            treffer.Items.Add(new ListViewItem(x.Name + (drin ? "  (schon in der Liste)" : ""), x.Exe) { Tag = x, ToolTipText = x.Exe, ForeColor = drin ? Farben.Leise : Farben.Text });
        }
        // Ersten wählbaren Treffer vormerken, damit Tippen + Enter reicht.
        var erster = worte.Length == 0 ? null : treffer.Items.Cast<ListViewItem>().FirstOrDefault(i => !schonDrin(((Software)i.Tag).Exe));
        if (erster != null) erster.Selected = true;
        treffer.EndUpdate();
        Spalte();
        leer.Visible = treffer.Items.Count == 0;
        treffer.Visible = !leer.Visible;
        ok.Enabled = Gewaehlt() != null;
    }

    void DateiWaehlen()
    {
        using (var d = new OpenFileDialog { Title = "Programmdatei auswählen", Filter = "Programme|*.exe" })
            if (d.ShowDialog(this) == DialogResult.OK)
                Fertig(new Software { Exe = d.FileName, Name = Firewall.Anzeigename(d.FileName) });
    }
}
