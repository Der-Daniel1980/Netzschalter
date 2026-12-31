using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

// Ein Programm in der Liste. Es gibt bewusst keine Konfigurationsdatei:
// Die Firewall-Regeln selbst sind die Liste. Regel aktiv = gesperrt, inaktiv = freigegeben.
class Eintrag
{
    public string Exe;      // die ausgewählte Programmdatei
    public string Ordner;   // mitgesperrter Programmordner, "" = nur die eine Datei
    public string Name;
    public List<dynamic> Regeln = new List<dynamic>();
    public HashSet<string> Dateien = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public bool Gesperrt { get { return Regeln.Count > 0 && Regeln.All(r => (bool)r.Enabled); } }
    public bool Teilweise { get { return !Gesperrt && Regeln.Any(r => (bool)r.Enabled); } }
}

static class Firewall
{
    const string Gruppe = "Netzschalter";
    const int Eingehend = 1, Ausgehend = 2, Blockieren = 0, AlleProfile = 0x7FFFFFFF;

    static dynamic Neu(string progId) { return Activator.CreateInstance(Type.GetTypeFromProgID(progId, true)); }

    public static List<Eintrag> Laden()
    {
        var liste = new Dictionary<string, Eintrag>(StringComparer.OrdinalIgnoreCase);
        foreach (dynamic regel in Neu("HNetCfg.FwPolicy2").Rules)
        {
            if ((string)regel.Grouping != Gruppe) continue;
            string info = regel.Description ?? "";
            string[] teile = info.Split('>');           // "Programmdatei > Ordner > Name"
            string exe = teile[0].Trim();
            if (exe == "") continue;
            Eintrag e;
            if (!liste.TryGetValue(exe, out e))
                liste[exe] = e = new Eintrag { Exe = exe, Ordner = teile.Length > 1 ? teile[1].Trim() : "", Name = teile.Length > 2 ? teile[2].Trim() : Anzeigename(exe) };
            e.Regeln.Add(regel);
            e.Dateien.Add((string)regel.ApplicationName);
        }
        return liste.Values.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // Nimmt Programmdateien auf, die seit dem letzten Mal dazugekommen sind (z. B. durch ein Update).
    public static void Ergaenzen(List<Eintrag> alle)
    {
        foreach (var e in alle.Where(x => x.Ordner != "" && !x.Teilweise))
            RegelnAnlegen(e, alle, e.Gesperrt);
    }

    public static Eintrag Hinzufuegen(string exe, string ordner, string name, List<Eintrag> alle)
    {
        var e = new Eintrag { Exe = exe, Ordner = ordner, Name = name.Replace('|', '-').Replace('>', '-') };
        try { RegelnAnlegen(e, alle, false); }
        catch { try { Entfernen(e); } catch { } throw; }
        alle.Add(e);
        return e;
    }

    static void RegelnAnlegen(Eintrag e, List<Eintrag> alle, bool gesperrt)
    {
        dynamic regeln = Neu("HNetCfg.FwPolicy2").Rules;
        foreach (string datei in Programmdateien(e.Exe, e.Ordner))
        {
            // Jede Datei gehört zu genau einem Eintrag, sonst widersprächen sich zwei Schalter.
            if (alle.Any(x => x.Dateien.Contains(datei)) || e.Dateien.Contains(datei)) continue;
            foreach (int richtung in new[] { Ausgehend, Eingehend })
            {
                dynamic r = Neu("HNetCfg.FWRule");
                r.Name = Gruppe + ": " + datei + (richtung == Ausgehend ? " (ausgehend)" : " (eingehend)");
                r.Description = e.Exe + " > " + e.Ordner + " > " + e.Name;
                r.Grouping = Gruppe;
                r.ApplicationName = datei;
                r.Direction = richtung;
                r.Action = Blockieren;
                r.Profiles = AlleProfile;
                r.Enabled = gesperrt;
                regeln.Add(r);
                e.Regeln.Add(r);
            }
            e.Dateien.Add(datei);
        }
    }

    public static void Schalten(Eintrag e, bool sperren)
    {
        foreach (dynamic r in e.Regeln) r.Enabled = sperren;
    }

    public static void Entfernen(Eintrag e)
    {
        dynamic regeln = Neu("HNetCfg.FwPolicy2").Rules;
        foreach (dynamic r in e.Regeln) regeln.Remove((string)r.Name);
    }

    // Ist die Windows-Firewall aus, wirkt kein Schalter. Das muss man sehen.
    public static bool Aktiv()
    {
        dynamic p = Neu("HNetCfg.FwPolicy2");
        int aktuell = p.CurrentProfileTypes;
        foreach (int profil in new[] { 1, 2, 4 })
            if ((aktuell & profil) != 0 && !(bool)p.FirewallEnabled[profil]) return false;
        return true;
    }

    // ---- Dateien ----

    public static string Anzeigename(string exe)
    {
        try
        {
            string s = FileVersionInfo.GetVersionInfo(exe).FileDescription;
            if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
        }
        catch (IOException) { }
        return Path.GetFileNameWithoutExtension(exe);
    }

    // Der Ordner, der zu diesem Programm gehört, oder "" wenn dort auch Fremdes liegt.
    public static string Programmordner(string exe)
    {
        string dir = Path.GetDirectoryName(exe);
        if (Gemeinsam(dir)) return "";
        string n = Path.GetFileName(dir).ToLowerInvariant();
        bool unterordner = new[] { "program", "bin", "app", "x64", "x86", "win64", "bin64" }.Contains(n) || n.StartsWith("app-");
        string oben = Path.GetDirectoryName(dir);
        return unterordner && !Gemeinsam(oben) ? oben : dir;
    }

    static bool Gemeinsam(string dir)
    {
        if (dir == null) return true;
        string d = dir.TrimEnd('\\') + "\\";
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
        if (d.StartsWith(windows, StringComparison.OrdinalIgnoreCase)) return true;
        string profil = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string lokal = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var orte = new[] {
            windows, profil, lokal, lokal + "\\Programs", profil + "\\Downloads",
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) };
        return d.Length <= 3 || orte.Any(o => (o.TrimEnd('\\') + "\\").StartsWith(d, StringComparison.OrdinalIgnoreCase));
    }

    public static List<string> Programmdateien(string exe, string ordner)
    {
        var liste = new List<string> { exe };
        if (ordner != "") Suchen(ordner, liste);
        return liste.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    static void Suchen(string ordner, List<string> liste)
    {
        try
        {
            liste.AddRange(Directory.GetFiles(ordner, "*.exe").Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)));
            foreach (string d in Directory.GetDirectories(ordner))
                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0) Suchen(d, liste);
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
    }

    public static List<string> AbletonSuchen()
    {
        string wurzel = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Ableton");
        if (!Directory.Exists(wurzel)) return new List<string>();
        return Directory.GetDirectories(wurzel, "Live*")
            .Select(d => Path.Combine(d, "Program")).Where(Directory.Exists)
            .SelectMany(d => Directory.GetFiles(d, "Ableton Live*.exe")).ToList();
    }
}
