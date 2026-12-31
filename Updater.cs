using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

class UpdateFehler : Exception { public UpdateFehler(string text) : base(text) { } }

// Was der Updater auf der Platte ablegt: ein Ordner neben der EXE. Er hat damit dieselben Zugriffsrechte wie die EXE
// selbst und liegt auf demselben Laufwerk, was das Ersetzen in einem Schritt erst möglich macht.
static class Ablage
{
    public static readonly string Exe = Application.ExecutablePath;
    public static readonly string Ordner = Path.Combine(Path.GetDirectoryName(Exe), "Netzschalter-Update");
    public static readonly string Neu = Pfad("neu.exe"), Alt = Pfad("alt.exe"), Pruefling = Pfad("pruefung.exe"), Kaputt = Pfad("kaputt.exe");
    static readonly string bereit = Pfad("bereit.txt"), probe = Pfad("probe.txt"), gescheitert = Pfad("gescheitert.txt"), ausgeschaltet = Pfad("automatik-aus.txt");

    static string Pfad(string name) { return Path.Combine(Ordner, name); }

    static string Lesen(string datei)
    {
        try { return File.Exists(datei) && new FileInfo(datei).Length < 1000 ? File.ReadAllText(datei).Trim() : ""; }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    // Erst vollständig daneben schreiben, dann in einem Schritt umbenennen: nie eine halbe Datei.
    public static void Schreiben(string datei, byte[] inhalt)
    {
        Directory.CreateDirectory(Ordner);
        string teil = datei + ".teil";
        using (var f = new FileStream(teil, FileMode.Create, FileAccess.Write, FileShare.None)) { f.Write(inhalt, 0, inhalt.Length); f.Flush(true); }
        Ersetzen(teil, datei);
    }
    static void Schreiben(string datei, string text) { Schreiben(datei, Encoding.ASCII.GetBytes(text)); }

    public static void Ersetzen(string von, string nach)
    {
        // Virenscanner halten frische Dateien gern kurz offen (Fehler 5 und 32): bis zu 3 Sekunden lang noch einmal versuchen.
        for (int i = 0; !MoveFileEx(von, nach, 1 | 8); i++)   // ersetzen, auf Platte warten
        {
            int fehler = Marshal.GetLastWin32Error();
            if (i >= 20 || fehler != 5 && fehler != 32) throw new System.ComponentModel.Win32Exception(fehler);
            Thread.Sleep(150);
        }
    }

    public static void Verknuepfen(string neuerName, string datei)
    {
        File.Delete(neuerName);
        if (!CreateHardLink(neuerName, datei, IntPtr.Zero)) throw new System.ComponentModel.Win32Exception();
    }

    public static bool Automatisch
    {
        get { return !File.Exists(ausgeschaltet); }
        set { if (value) File.Delete(ausgeschaltet); else Schreiben(ausgeschaltet, "1"); }
    }

    public static Version Gescheitert { get { return Updater.Lesen(Lesen(gescheitert)); } }
    public static void AlsGescheitertMerken(Version v) { Schreiben(gescheitert, v.ToString()); }

    // Fertig geladene und geprüfte Version: "1.7.0 <sha256>"
    public static KeyValuePair<Version, string>? Bereit
    {
        get
        {
            string[] t = Lesen(bereit).Split(' ');
            Version v = Updater.Lesen(t[0]);
            if (t.Length != 2 || v == null || !File.Exists(Neu)) return null;
            return new KeyValuePair<Version, string>(v, t[1]);
        }
    }
    public static void BereitSetzen(Version v, string summe) { Schreiben(bereit, v + " " + summe); }
    public static void BereitLoeschen() { File.Delete(bereit); File.Delete(Neu); }

    // Probelauf nach dem Einspielen: "1.7.0 <Zahl der Startversuche>"
    public static KeyValuePair<Version, int>? Probe
    {
        get
        {
            string[] t = Lesen(probe).Split(' ');
            Version v = Updater.Lesen(t[0]);
            int n;
            if (t.Length != 2 || v == null || !int.TryParse(t[1], out n)) return null;
            return new KeyValuePair<Version, int>(v, n);
        }
    }
    public static void ProbeSetzen(Version v, int versuche) { Schreiben(probe, v + " " + versuche); }
    public static void ProbeLoeschen() { File.Delete(probe); }

    // Nur eine Instanz darf laden oder einspielen. Windows gibt die Sperre auch nach einem Absturz frei.
    public static FileStream Sperre()
    {
        try
        {
            Directory.CreateDirectory(Ordner);
            return new FileStream(Pfad("sperre"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    // Kann hier ohne Umwege ersetzt werden? Nein z. B. bei schreibgeschütztem Ordner oder USB-Stick mit FAT.
    public static bool Ersetzbar()
    {
        try
        {
            Directory.CreateDirectory(Ordner);
            string test = Pfad("test.tmp");
            Verknuepfen(test, Exe);
            File.Delete(test);
            return true;
        }
        catch (Exception) { return false; }
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "MoveFileExW")] static extern bool MoveFileEx(string von, string nach, int f);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateHardLinkW")] static extern bool CreateHardLink(string neu, string alt, IntPtr s);
}

// Holt Dateien von GitHub: nur HTTPS, nur GitHub-Adressen (auch nach Weiterleitungen), mit Zeit- und Größengrenze.
static class Netz
{
    public static byte[] Holen(string adresse, int hoechstens)
    {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;   // TLS 1.2; Zertifikate prüft Windows
        var uhr = Stopwatch.StartNew();
        var uri = new Uri(adresse);
        for (int i = 0; i < 6; i++)
        {
            if (!Erlaubt(uri)) throw new UpdateFehler("Unerwartete Download-Adresse.");
            var a = (HttpWebRequest)WebRequest.Create(uri);
            a.UserAgent = "Netzschalter/" + Fassung.Nummer;
            a.Accept = "*/*";
            a.AllowAutoRedirect = false;
            a.Timeout = a.ReadWriteTimeout = 15000;
            using (var r = (HttpWebResponse)a.GetResponse())
            {
                if ((int)r.StatusCode >= 300 && (int)r.StatusCode < 400)
                {
                    uri = new Uri(uri, r.Headers["Location"] ?? "");
                    continue;
                }
                if (r.StatusCode != HttpStatusCode.OK) throw new UpdateFehler("GitHub antwortet unerwartet (" + (int)r.StatusCode + ").");
                if (r.ContentLength > hoechstens) throw new UpdateFehler("Die Datei ist unerwartet groß.");
                using (var s = r.GetResponseStream())
                using (var m = new MemoryStream())
                {
                    var b = new byte[65536];
                    int n;
                    while ((n = s.Read(b, 0, b.Length)) > 0)
                    {
                        if (m.Length + n > hoechstens) throw new UpdateFehler("Die Datei ist unerwartet groß.");
                        if (uhr.Elapsed.TotalMinutes > 5) throw new UpdateFehler("Der Download dauert zu lange.");
                        m.Write(b, 0, n);
                    }
                    if (r.ContentLength >= 0 && m.Length != r.ContentLength) throw new UpdateFehler("Der Download wurde abgebrochen.");
                    return m.ToArray();
                }
            }
        }
        throw new UpdateFehler("Zu viele Weiterleitungen.");
    }

    static bool Erlaubt(Uri u)
    {
#if TESTBAU
        if (u.IsLoopback) return true;
#endif
        return u.Scheme == "https" && u.IsDefaultPort
            && (u.Host == "api.github.com" || u.Host == "github.com" || u.Host.EndsWith(".githubusercontent.com", StringComparison.Ordinal));
    }
}

class Updater
{
    const string Repo = "Der-Daniel1980/Netzschalter", Datei = "Netzschalter.exe", Summen = "SHA256SUMS";
    public const string Seite = "https://github.com/" + Repo + "/releases/latest";
#if TESTBAU
    static readonly string Api = Environment.GetEnvironmentVariable("NS_TESTSERVER") + "/latest", Download = Environment.GetEnvironmentVariable("NS_TESTSERVER") + "/download/";
#else
    const string Api = "https://api.github.com/repos/" + Repo + "/releases/latest", Download = "https://github.com/" + Repo + "/releases/download/";
#endif
    public const int SelbsttestOk = 77;

    public static readonly Version Aktuell = Lesen(Fassung.Nummer);
    public string Status = "";
    public event Action Geaendert;   // kommt aus einem Hintergrund-Thread
    int beschaeftigt;
    DateTime zuletzt = DateTime.MinValue;

    public bool Sucht { get { return beschaeftigt != 0; } }

    public Version Bereit
    {
        get { var b = Ablage.Bereit; return b != null && b.Value.Key > Aktuell && !b.Value.Key.Equals(Ablage.Gescheitert) ? b.Value.Key : null; }
    }

    // Nur "1.2.3" oder "v1.2.3". Alles andere, etwa "v1.2.3-beta", ist für den Updater keine Version.
    public static Version Lesen(string text)
    {
        var m = Regex.Match(text ?? "", @"\Av?(\d{1,5})\.(\d{1,5})\.(\d{1,5})\z", RegexOptions.CultureInvariant);
        return m.Success ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)) : null;
    }

    // ---- Suchen und Laden, immer im Hintergrund ----

    public void TaeglichSuchen() { if (Ablage.Automatisch && (DateTime.UtcNow - zuletzt).TotalHours >= 24) Suchen(false); }

    public void Suchen(bool vonHand)
    {
        if (Interlocked.Exchange(ref beschaeftigt, 1) != 0) return;
        zuletzt = DateTime.UtcNow;
        Melden("Suche nach einer neuen Version …");
        ThreadPool.QueueUserWorkItem(delegate
        {
            string ergebnis;
            try { ergebnis = SuchenUndLaden(); }
            catch (UpdateFehler f) { ergebnis = f.Message; }
            catch (WebException f)
            {
                var r = f.Response as HttpWebResponse;
                ergebnis = r != null && r.StatusCode == HttpStatusCode.NotFound ? "Auf GitHub gibt es noch keine Veröffentlichung."
                    : r != null ? "GitHub antwortet gerade nicht richtig. Später noch einmal versuchen." : "Keine Verbindung zu GitHub.";
            }
            catch (Exception f) { ergebnis = "Die Suche hat nicht geklappt: " + f.Message; }
            beschaeftigt = 0;
            Melden(ergebnis);
        });
    }

    void Melden(string text)
    {
        Status = text;
        Testhaken.Notieren("status " + text);
        var g = Geaendert;
        if (g != null) g();
    }

    string SuchenUndLaden()
    {
        var json = new JavaScriptSerializer().DeserializeObject(Encoding.UTF8.GetString(Netz.Holen(Api, 1 << 20))) as Dictionary<string, object>;
        object x;
        if (json == null || !json.TryGetValue("tag_name", out x)) throw new UpdateFehler("GitHub hat unerwartet geantwortet.");
        string tag = x as string;
        Version neu = Lesen(tag);
        bool vorab = json.TryGetValue("prerelease", out x) && !false.Equals(x) || json.TryGetValue("draft", out x) && !false.Equals(x);
        if (neu == null || vorab || !tag.StartsWith("v") || neu <= Aktuell) return "Netzschalter ist aktuell.";
        if (neu.Equals(Ablage.Gescheitert)) return "Version " + neu + " startet auf diesem PC nicht und wird ausgelassen.";
        if (neu.Equals(Bereit)) return "Version " + neu + " ist bereit.";
        if (!Ablage.Ersetzbar()) return "Version " + neu + " ist da, lässt sich hier aber nicht automatisch einspielen:\n" + Seite;

        var namen = json.TryGetValue("assets", out x) && x is object[] ? ((object[])x).OfType<Dictionary<string, object>>().Select(d => d.ContainsKey("name") ? d["name"] as string : null).ToList() : new List<string>();
        if (!namen.Contains(Datei) || !namen.Contains(Summen)) throw new UpdateFehler("Version " + neu + " ist unvollständig veröffentlicht.");

        using (var sperre = Ablage.Sperre())
        {
            if (sperre == null) throw new UpdateFehler("Ein anderes Netzschalter-Fenster aktualisiert gerade.");
            Melden("Version " + neu + " wird geladen …");
            string soll = SummeFinden(Encoding.UTF8.GetString(Netz.Holen(Download + tag + "/" + Summen, 1 << 16)));
            if (soll == null) throw new UpdateFehler("Zur neuen Version fehlt die Prüfsumme. Nichts geändert.");
            byte[] inhalt = Netz.Holen(Download + tag + "/" + Datei, 20 << 20);   // erst auf die Platte, wenn geprüft
            if (Summe(inhalt) != soll) throw new UpdateFehler("Die Prüfsumme stimmt nicht. Nichts geändert.");
            try
            {
                Ablage.Schreiben(Ablage.Pruefling, inhalt);
                var info = FileVersionInfo.GetVersionInfo(Ablage.Pruefling);
                if (info.ProductName != "Netzschalter" || info.FileVersion != neu + ".0") throw new UpdateFehler("Die geladene Datei ist nicht Version " + neu + ". Nichts geändert.");
                if (!Selbsttest(Ablage.Pruefling))
                {
                    Ablage.AlsGescheitertMerken(neu);
                    throw new UpdateFehler("Version " + neu + " startet auf diesem PC nicht und wird ausgelassen.");
                }
                Ablage.BereitLoeschen();
                Ablage.Ersetzen(Ablage.Pruefling, Ablage.Neu);
                Ablage.BereitSetzen(neu, soll);
            }
            finally { Loeschen(Ablage.Pruefling); }
        }
        return "Version " + neu + " ist bereit.";
    }

    static string SummeFinden(string text)
    {
        // Zeilen wie "<64 Hexzeichen>  Netzschalter.exe"; genau eine muss passen.
        var t = text.Split('\n').Select(z => Regex.Match(z.TrimEnd('\r'), @"\A([0-9a-fA-F]{64}) [ *](.+)\z")).Where(m => m.Success && m.Groups[2].Value == Datei).ToList();
        return t.Count == 1 ? t[0].Groups[1].Value.ToLowerInvariant() : null;
    }

    static string Summe(byte[] b) { using (var s = SHA256.Create()) return BitConverter.ToString(s.ComputeHash(b)).Replace("-", "").ToLowerInvariant(); }

    static void Loeschen(string datei) { try { File.Delete(datei); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    // Lässt die neue EXE einmal unsichtbar alles aufbauen, was sie zum Start braucht.
    static bool Selbsttest(string exe)
    {
        uint vorher = SetErrorMode(0x8003);   // kein "funktioniert nicht mehr"-Fenster, wenn sie abstürzt
        try
        {
            using (var p = Process.Start(new ProcessStartInfo(exe, "--selbsttest") { UseShellExecute = false, CreateNoWindow = true }))
            {
                if (p.WaitForExit(30000)) return p.ExitCode == SelbsttestOk;
                try { p.Kill(); p.WaitForExit(5000); } catch (InvalidOperationException) { }
                return false;
            }
        }
        catch (System.ComponentModel.Win32Exception) { return false; }   // keine gültige Programmdatei
        finally { SetErrorMode(vorher); }
    }

    // ---- Einspielen und Rückweg ----

    // Läuft dieselbe EXE noch einmal? Dann bleibt alles, wie es ist, bis das letzte Fenster zu ist.
    public static bool AndereInstanz()
    {
        int ich = Process.GetCurrentProcess().Id;
        foreach (string pfad in new[] { Ablage.Exe, Ablage.Alt })
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(pfad)))
                using (p)
                {
                    if (p.Id == ich) continue;
                    try { if (p.MainModule.FileName.Equals(Ablage.Exe, StringComparison.OrdinalIgnoreCase) || p.MainModule.FileName.Equals(Ablage.Alt, StringComparison.OrdinalIgnoreCase)) return true; }
                    catch (InvalidOperationException) { }                    // gerade beendet
                    catch (System.ComponentModel.Win32Exception) { if (pfad == Ablage.Exe) return true; }   // nicht lesbar: lieber warten
                }
        return false;
    }

    // Ersetzt die (laufende) EXE. Unter ihrem Namen liegt zu jedem Zeitpunkt ein vollständiges Programm:
    // Die alte Datei bekommt erst einen zweiten Namen, dann wandert die neue in einem Schritt an ihre Stelle.
    // Ergebnis: null = eingespielt, sonst der Grund.
    public static string Einspielen()
    {
        try
        {
            using (var sperre = Ablage.Sperre())
            {
                if (sperre == null) return "Es wird gerade noch geladen.";
                var b = Ablage.Bereit;
                if (b == null || b.Value.Key <= Aktuell || b.Value.Key.Equals(Ablage.Gescheitert)) return "Es ist keine neue Version bereit.";
                if (AndereInstanz()) return "Netzschalter ist noch einmal geöffnet.";
                if (Summe(File.ReadAllBytes(Ablage.Neu)) != b.Value.Value) { Ablage.BereitLoeschen(); return "Die geladene Datei ist beschädigt."; }
                Ablage.Verknuepfen(Ablage.Alt, Ablage.Exe);
                Ablage.ProbeSetzen(b.Value.Key, 0);
                Testhaken.Abbruch("vor");
                try { Ablage.Ersetzen(Ablage.Neu, Ablage.Exe); }
                catch { Ablage.ProbeLoeschen(); throw; }
                Testhaken.Abbruch("nach");
                Ablage.BereitLoeschen();
                Testhaken.Notieren("eingespielt " + b.Value.Key);
                return null;
            }
        }
        catch (Exception f) { Testhaken.Notieren("einspielen: " + f.Message); return f.Message; }
    }

    static bool Zurueck(Version schlecht)
    {
        try
        {
            Ablage.AlsGescheitertMerken(schlecht);   // zuerst, damit sie auf keinen Fall noch einmal kommt
            if (!File.Exists(Ablage.Alt)) { Ablage.ProbeLoeschen(); return false; }
            Ablage.Verknuepfen(Ablage.Kaputt, Ablage.Exe);
            Ablage.Ersetzen(Ablage.Alt, Ablage.Exe);
            Ablage.ProbeLoeschen();
            Testhaken.Notieren("zurueck von " + schlecht);
            return true;
        }
        catch (Exception f) { Testhaken.Notieren("rueckweg fehlgeschlagen " + f.Message); return false; }
    }

    static void Starten() { Process.Start(new ProcessStartInfo(Ablage.Exe) { UseShellExecute = false }).Dispose(); }

    // Startet die neue Version und wartet höchstens 20 Sekunden, bis sie sich meldet. Stirbt sie vorher, kommt die alte zurück.
    public static void NeueStarten()
    {
        var probe = Ablage.Probe;
        try
        {
            uint vorher = SetErrorMode(0x8003);
            using (var p = Process.Start(new ProcessStartInfo(Ablage.Exe) { UseShellExecute = false }))
            {
                SetErrorMode(vorher);
                for (int i = 0; i < 200; i++)
                {
                    if (Ablage.Probe == null) return;
                    if (p.WaitForExit(100)) break;
                }
                if (!p.HasExited) return;   // läuft, ist nur langsam; der nächste Start entscheidet
            }
        }
        catch (System.ComponentModel.Win32Exception) { }
        if (probe != null && Ablage.Probe != null && Zurueck(probe.Value.Key)) Starten();
    }

    public static bool Unbestaetigt { get; private set; }

    // Als Allererstes beim Programmstart. false = dieses Programm soll sich gleich wieder beenden.
    public static bool BeimStart()
    {
        Testhaken.Notieren("pid " + Process.GetCurrentProcess().Id);
        try
        {
            if (!Directory.Exists(Ablage.Ordner)) return true;
            var probe = Ablage.Probe;
            if (probe != null && !probe.Value.Key.Equals(Aktuell)) { Ablage.ProbeLoeschen(); probe = null; }   // Einspielen war unterbrochen
            if (probe != null)
            {
                if (probe.Value.Value == 0) { Ablage.ProbeSetzen(Aktuell, 1); Unbestaetigt = true; return true; }
                if (AndereInstanz()) return true;
                if (Zurueck(Aktuell)) { Starten(); return false; }   // der letzte Start kam nie bis zum Fenster
                return true;
            }
            using (var sperre = Ablage.Sperre())
                if (sperre != null)
                {
                    foreach (string f in Directory.GetFiles(Ablage.Ordner, "*.teil").Concat(new[] { Ablage.Pruefling, Ablage.Kaputt })) Loeschen(f);
                    var b = Ablage.Bereit;
                    if (b == null || b.Value.Key <= Aktuell) Ablage.BereitLoeschen();
                }
            if (Ablage.Automatisch && Ablage.Bereit != null && Einspielen() == null) { NeueStarten(); return false; }
        }
        catch (Exception f) { Testhaken.Notieren("start " + f.Message); }   // der Updater darf den Start nie verhindern
        return true;
    }

    public static void Bestaetigen()
    {
        if (!Unbestaetigt) return;
        Unbestaetigt = false;
        try { Ablage.ProbeLoeschen(); } catch (IOException) { }
        Testhaken.Notieren("bestaetigt " + Aktuell);
    }

    // Fehler, bevor sich die neue Version bestätigt hat: sofort zurück zur alten.
    public static bool StartGescheitert()
    {
        if (!Unbestaetigt) return false;
        Unbestaetigt = false;
        if (!Zurueck(Aktuell)) return false;
        Starten();
        return true;
    }

    [DllImport("kernel32")] static extern uint SetErrorMode(uint modus);
}

// Nur in Testbauten (Compilerschalter TESTBAU) aktiv, sonst leer.
static class Testhaken
{
    [Conditional("TESTBAU")]
    public static void Notieren(string text)
    {
#if TESTBAU
        string log = Environment.GetEnvironmentVariable("NS_LOG");
        if (log != null) lock (typeof(Testhaken)) File.AppendAllText(log, Fassung.Nummer + " " + text.Replace('\n', ' ') + "\r\n");
#endif
    }

    [Conditional("TESTBAU")]
    public static void Abbruch(string wo)
    {
#if TESTBAU
        if (Environment.GetEnvironmentVariable("NS_ABBRUCH") == wo) Process.GetCurrentProcess().Kill();
#endif
    }
}

class EinstellungsFenster : Form
{
    public EinstellungsFenster(Updater u, Action jetzt, Font schrift, float s)
    {
        AutoScaleMode = AutoScaleMode.None;
        Font = schrift;
        Text = "Einstellungen";
        BackColor = Farben.Karte;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = ShowInTaskbar = ShowIcon = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size((int)(400 * s), (int)(212 * s));

        Func<int, int, int, int, Rectangle> r = (x, y, b, h) => new Rectangle((int)(x * s), (int)(y * s), (int)(b * s), (int)(h * s));
        var version = new Label { Text = "Netzschalter " + Fassung.Nummer, Font = new Font(schrift.FontFamily, 11f, FontStyle.Bold), ForeColor = Farben.Text, Bounds = r(18, 16, 364, 24) };
        var auto = new CheckBox { Text = "Automatisch aktualisieren", Checked = Ablage.Automatisch, ForeColor = Farben.Text, Bounds = r(18, 48, 364, 26) };
        var erklaerung = new Label { Text = "Neue Versionen kommen von GitHub und werden erst beim Beenden eingespielt.", ForeColor = Farben.Leise, Bounds = r(18, 76, 364, 38) };
        var status = new TextBox { ReadOnly = true, Multiline = true, BorderStyle = BorderStyle.None, BackColor = Farben.Karte, ForeColor = Farben.Text, TabStop = false, Bounds = r(20, 118, 360, 40) };
        var suchen = new Button { Text = "Jetzt suchen", Bounds = r(18, 168, 130, 30) };
        var neu = new Button { Text = "Jetzt aktualisieren", Bounds = r(232, 168, 150, 30) };
        Controls.AddRange(new Control[] { version, auto, erklaerung, status, suchen, neu });
        ActiveControl = suchen;

        Action zeigen = () =>
        {
            var b = u.Bereit;
            status.Text = (b != null && !u.Sucht ? "Version " + b + " ist bereit." : u.Status).Replace("\n", "\r\n");
            suchen.Enabled = !u.Sucht;
            neu.Enabled = b != null && !u.Sucht;
        };
        Action melden = () => { try { BeginInvoke(zeigen); } catch (InvalidOperationException) { } };   // Fenster schon zu
        auto.CheckedChanged += delegate
        {
            try { Ablage.Automatisch = auto.Checked; }
            catch (Exception f) { MessageBox.Show(this, "Das ließ sich nicht speichern:\n\n" + f.Message, Text); }
        };
        suchen.Click += delegate { u.Suchen(true); };
        neu.Click += delegate { Close(); jetzt(); };
        Load += delegate { u.Geaendert += melden; zeigen(); };
        FormClosed += delegate { u.Geaendert -= melden; };
    }
}
