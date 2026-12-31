using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

// Eine Gegenstelle im Internet: Servername, oder die IP-Adresse wenn der Name nicht bekannt ist.
class Ziel
{
    public string Name;
    public bool NurAdresse;
    public HashSet<string> Adressen = new HashSet<string>();
    public long Empfangen, Gesendet;
    public DateTime Zuletzt;
}

class Verbrauch
{
    public string Exe;      // voller Pfad, oder Ersatzname wenn Windows keinen verrät
    public string Name;
    public long Empfangen, Gesendet;
    public long RateEmpfangen, RateGesendet;
    public DateTime Zuletzt;
    internal long altE, altG;
    internal Dictionary<string, Ziel> ziele = new Dictionary<string, Ziel>(StringComparer.OrdinalIgnoreCase);
}

// Liest die Netzwerk-Ereignisse des Windows-Kernels (ETW) mit: pro Paket Prozess, Größe und Gegenstelle.
// Es wird nur gezählt, nie in Inhalte geschaut. Gezählt wird nur, was den PC und das Heimnetz verlässt.
class Verkehrsmesser : IDisposable
{
    const string Sitzung = "Netzschalter-Verkehr";
    static readonly Guid KernelNetwork = new Guid("7DD42A49-5329-4832-8DFD-43D979153A88");
    static readonly Guid KernelProcess = new Guid("22FB2CD6-0E7B-422B-A0C7-2FAD1FD0E716");
    static readonly Guid DnsClient = new Guid("1C95126E-7EEA-49A9-A3FE-A378B03DDB4D");
    const ulong Ungueltig = ulong.MaxValue;

    readonly Dictionary<string, Verbrauch> werte = new Dictionary<string, Verbrauch>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, KeyValuePair<string, DateTime>> prozesse = new Dictionary<int, KeyValuePair<string, DateTime>>();
    // Welcher Prozess hat welchen Namen zu welcher Adresse aufgelöst? 0 = letzter bekannter Name, egal von wem.
    // Getrennt nach Prozess, weil sich bei großen Anbietern viele Server eine Adresse teilen.
    readonly Dictionary<int, Dictionary<string, string>> namen = new Dictionary<int, Dictionary<string, string>>();
    readonly Dienste dienste = new Dienste();
    readonly EreignisRueckruf rueckruf;   // Referenz halten, sonst räumt der Garbage Collector sie weg
    volatile HashSet<IPAddress> eigene;
    ulong sitzung, leser = Ungueltig;
    DateTime letzte = DateTime.UtcNow;

    public Verkehrsmesser()
    {
        rueckruf = Ereignis;
        EigeneAdressen();
        NetworkChange.NetworkAddressChanged += Netzwechsel;
        try { Starten(); }
        catch { Dispose(); throw; }
    }

    void Netzwechsel(object o, EventArgs e) { try { EigeneAdressen(); } catch (NetworkInformationException) { } }

    void EigeneAdressen()
    {
        eigene = new HashSet<IPAddress>(NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => new IPAddress(a.Address.GetAddressBytes())));
    }

    void Starten()
    {
        IntPtr p = Eigenschaften();
        try
        {
            ControlTrace(0, Sitzung, p, 1);   // Rest einer abgestürzten Sitzung beenden
            Marshal.FreeHGlobal(p);
            p = Eigenschaften();
            Pruefen(StartTrace(out sitzung, Sitzung, p));
        }
        finally { Marshal.FreeHGlobal(p); }
        // Programmstarts mitlesen: Ereignisse kommen gebündelt an, kurzlebige Programme sind dann schon wieder weg.
        Guid g = KernelProcess;
        Pruefen(EnableTraceEx2(sitzung, ref g, 1, 4, 0x10, 0, 0, IntPtr.Zero));
        g = DnsClient;
        Pruefen(EnableTraceEx2(sitzung, ref g, 1, 4, 0, 0, 0, IntPtr.Zero));
        g = KernelNetwork;
        Pruefen(EnableTraceEx2(sitzung, ref g, 1, 5, 0x30, 0, 0, IntPtr.Zero));   // 0x30 = IPv4 + IPv6

        // EVENT_TRACE_LOGFILEW (x64, 448 Bytes)
        IntPtr l = Leer(448), name = Marshal.StringToHGlobalUni(Sitzung);
        try
        {
            Marshal.WriteIntPtr(l, 8, name);
            Marshal.WriteInt32(l, 28, 0x100 | 0x10000000);   // Echtzeit, neues Ereignisformat
            Marshal.WriteIntPtr(l, 424, Marshal.GetFunctionPointerForDelegate(rueckruf));
            leser = OpenTrace(l);
            if (leser == Ungueltig) throw new System.ComponentModel.Win32Exception();
        }
        finally { Marshal.FreeHGlobal(l); Marshal.FreeHGlobal(name); }
        ulong meiner = leser;
        new Thread(() => ProcessTrace(new[] { meiner }, 1, IntPtr.Zero, IntPtr.Zero)) { IsBackground = true, Name = "Verkehr" }.Start();
    }

    static IntPtr Leer(int groesse)
    {
        IntPtr p = Marshal.AllocHGlobal(groesse);
        Marshal.Copy(new byte[groesse], 0, p, groesse);
        return p;
    }

    static IntPtr Eigenschaften()   // EVENT_TRACE_PROPERTIES (x64, 120 Bytes) + Platz für die Namen
    {
        const int groesse = 120 + 2048;
        IntPtr p = Leer(groesse);
        Marshal.WriteInt32(p, 0, groesse);
        Marshal.WriteInt32(p, 40, 1);          // Zeitstempel: QPC
        Marshal.WriteInt32(p, 44, 0x20000);    // WNODE_FLAG_TRACED_GUID
        Marshal.WriteInt32(p, 48, 64);         // KB je Puffer
        Marshal.WriteInt32(p, 64, 0x100);      // Echtzeit, keine Datei
        Marshal.WriteInt32(p, 68, 1);          // jede Sekunde ausliefern
        Marshal.WriteInt32(p, 116, 120);       // Position des Sitzungsnamens
        return p;
    }

    static void Pruefen(int fehler) { if (fehler != 0) throw new System.ComponentModel.Win32Exception(fehler); }

    void Ereignis(IntPtr e)
    {
        try
        {
            int id = (ushort)Marshal.ReadInt16(e, 40);
            int anbieter = Marshal.ReadInt32(e, 24);
            if (anbieter == 0x22FB2CD6) { if (id == 1) Programmstart(e); return; }
            if (anbieter == 0x1C95126E) { if (id == 3008) Namensaufloesung(e); return; }
            if (anbieter != 0x7DD42A49) return;
            bool v4 = id == 10 || id == 11 || id == 42 || id == 43, v6 = id == 26 || id == 27 || id == 58 || id == 59;
            if (!v4 && !v6) return;
            int laenge = (ushort)Marshal.ReadInt16(e, 86), n = v4 ? 4 : 16;
            if (laenge < 8 + 2 * n) return;
            IntPtr d = Marshal.ReadIntPtr(e, 96);
            int pid = Marshal.ReadInt32(d, 0);
            long bytes = (uint)Marshal.ReadInt32(d, 4);
            byte[] a = new byte[n], b = new byte[n];
            Marshal.Copy(d + 8, a, 0, n);
            Marshal.Copy(d + 8 + n, b, 0, n);
            IPAddress ziel = new IPAddress(a), quelle = new IPAddress(b);
            IPAddress fremd = eigene.Contains(ziel) ? quelle : ziel;
            if (eigene.Contains(fremd) || !Extern(fremd)) return;

            lock (werte)
            {
                string exe = ProzessPfad(pid);
                string dienst = exe.Equals(Dienste.Svchost, StringComparison.OrdinalIgnoreCase) ? dienste.Name(pid) : null;
                string schluessel = dienst == null ? exe : exe + "|" + dienst;
                Verbrauch v;
                if (!werte.TryGetValue(schluessel, out v))
                    werte[schluessel] = v = new Verbrauch { Exe = exe, Name = dienst ?? (File.Exists(exe) ? Firewall.Anzeigename(exe) : exe) };
                string ip = Adresse(fremd), server = ServerName(pid, ip);
                Ziel z;
                if (!v.ziele.TryGetValue(server ?? ip, out z))
                    v.ziele[server ?? ip] = z = new Ziel { Name = server ?? ip, NurAdresse = server == null };
                z.Adressen.Add(ip);
                if (id == 10 || id == 26 || id == 42 || id == 58) { v.Gesendet += bytes; z.Gesendet += bytes; }
                else { v.Empfangen += bytes; z.Empfangen += bytes; }
                z.Zuletzt = v.Zuletzt = DateTime.UtcNow;
            }
        }
        catch (Exception) { }   // Ausnahmen dürfen nicht in den Windows-Rückruf entweichen
    }

    static string Adresse(IPAddress ip)
    {
        byte[] b = ip.GetAddressBytes();
        bool verpackt = b.Length == 16 && b.Take(10).All(x => x == 0) && b[10] == 0xFF && b[11] == 0xFF;
        return (verpackt ? new IPAddress(b.Skip(12).ToArray()) : ip).ToString();
    }

    string ServerName(int pid, string ip)
    {
        Dictionary<string, string> d;
        string name;
        if (namen.TryGetValue(pid, out d) && d.TryGetValue(ip, out name)) return name;
        return namen.TryGetValue(0, out d) && d.TryGetValue(ip, out name) ? name : null;
    }

    // Ereignis 3008: Name (Text), Typ (4), Optionen (8), Status (4), Ergebnis (Text, z. B. "type: 5 cdn.example.net;1.2.3.4;")
    void Namensaufloesung(IntPtr e)
    {
        byte[] d = new byte[(ushort)Marshal.ReadInt16(e, 86)];
        Marshal.Copy(Marshal.ReadIntPtr(e, 96), d, 0, d.Length);
        int pos = 0;
        string name = Text(d, ref pos).TrimEnd('.');
        pos += 16;
        if (name == "" || pos >= d.Length) return;
        int pid = Marshal.ReadInt32(e, 12);
        foreach (string teil in Text(d, ref pos).Split(';'))
        {
            IPAddress ip;
            if (!IPAddress.TryParse(teil.Trim(), out ip)) continue;
            lock (werte)
                foreach (int p in new[] { pid, 0 })
                {
                    Dictionary<string, string> n;
                    if (!namen.TryGetValue(p, out n)) namen[p] = n = new Dictionary<string, string>();
                    if (n.Count > 20000) n.Clear();
                    n[Adresse(ip)] = name;
                }
        }
    }

    static string Text(byte[] d, ref int pos)
    {
        int start = pos;
        while (pos + 1 < d.Length && (d[pos] | d[pos + 1]) != 0) pos += 2;
        string s = Encoding.Unicode.GetString(d, start, pos - start);
        pos += 2;
        return s;
    }

    public List<Ziel> Ziele(Verbrauch v)
    {
        lock (werte)
            return v.ziele.Values.OrderByDescending(z => z.Empfangen + z.Gesendet)
                .Select(z => new Ziel { Name = z.Name, NurAdresse = z.NurAdresse, Adressen = new HashSet<string>(z.Adressen), Empfangen = z.Empfangen, Gesendet = z.Gesendet, Zuletzt = z.Zuletzt }).ToList();
    }

    // Der Aufbau des Startereignisses hängt von der Windows-Version ab. Fest ist nur: Prozessnummer zuerst,
    // und der Programmpfad steht als "\Device\HarddiskVolumeX\..." darin.
    void Programmstart(IntPtr e)
    {
        byte[] d = new byte[(ushort)Marshal.ReadInt16(e, 86)];
        if (d.Length < 8) return;
        Marshal.Copy(Marshal.ReadIntPtr(e, 96), d, 0, d.Length);
        byte[] marke = Encoding.Unicode.GetBytes(@"\Device\");
        for (int i = 4; i + marke.Length <= d.Length; i++)
        {
            int k = 0;
            while (k < marke.Length && d[i + k] == marke[k]) k++;
            if (k < marke.Length) continue;
            int ende = i;
            while (ende + 1 < d.Length && (d[ende] | d[ende + 1]) != 0) ende += 2;
            string pfad = MitLaufwerk(Encoding.Unicode.GetString(d, i, ende - i));
            int pid = BitConverter.ToInt32(d, 0);
            lock (werte)
            {
                namen.Remove(pid);   // neue Nummer, alte Namen gehören zu einem anderen Programm
                dienste.Vergessen(pid);
                if (pfad != null) prozesse[pid] = new KeyValuePair<string, DateTime>(pfad, DateTime.UtcNow);
            }
            return;
        }
    }

    static string MitLaufwerk(string geraetepfad)
    {
        foreach (string lw in Environment.GetLogicalDrives())
        {
            var sb = new StringBuilder(1024);
            if (QueryDosDevice(lw.Substring(0, 2), sb, sb.Capacity) == 0) continue;
            string geraet = sb.ToString() + "\\";
            if (geraetepfad.StartsWith(geraet, StringComparison.OrdinalIgnoreCase)) return lw + geraetepfad.Substring(geraet.Length);
        }
        return null;
    }

    bool Extern(IPAddress ip)
    {
        byte[] b = ip.GetAddressBytes();
        if (b.Length == 16 && b.Take(10).All(x => x == 0) && b[10] == 0xFF && b[11] == 0xFF) b = b.Skip(12).ToArray();
        if (b.Length == 4)
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224 || (b[0] == 172 && b[1] >= 16 && b[1] < 32)
                  || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254));
        if ((b[0] & 0xE0) != 0x20) return false;   // nur 2000::/3 ist öffentliches Internet
        // Gleiches /64-Netz wie eine eigene Adresse = Heimnetz
        return !eigene.Any(m => m.AddressFamily == AddressFamily.InterNetworkV6 && m.GetAddressBytes().Take(8).SequenceEqual(b.Take(8)));
    }

    string ProzessPfad(int pid)
    {
        if (pid == 4 || pid == 0) return "Windows (System)";
        KeyValuePair<string, DateTime> da;
        bool bekannt = prozesse.TryGetValue(pid, out da);
        if (bekannt && (DateTime.UtcNow - da.Value).TotalSeconds < 3) return da.Key;   // Nummern werden wiederverwendet
        string pfad = null;
        IntPtr h = OpenProcess(0x1000, false, pid);
        if (h != IntPtr.Zero)
        {
            var sb = new StringBuilder(2048);
            int n = sb.Capacity;
            if (QueryFullProcessImageName(h, 0, sb, ref n)) pfad = sb.ToString();
            CloseHandle(h);
        }
        if (pfad == null) pfad = bekannt ? da.Key : "Unbekannt (schon beendet)";
        prozesse[pid] = new KeyValuePair<string, DateTime>(pfad, DateTime.UtcNow);
        return pfad;
    }

    // Einmal pro Sekunde aufrufen: gerade aktive zuerst, danach nach Menge.
    public List<Verbrauch> Stand()
    {
        lock (werte)
        {
            DateTime jetzt = DateTime.UtcNow;
            double t = Math.Max(0.2, (jetzt - letzte).TotalSeconds);
            letzte = jetzt;
            foreach (var v in werte.Values)
            {
                v.RateEmpfangen = (long)((v.Empfangen - v.altE) / t);
                v.RateGesendet = (long)((v.Gesendet - v.altG) / t);
                v.altE = v.Empfangen;
                v.altG = v.Gesendet;
            }
            return werte.Values.OrderByDescending(v => (jetzt - v.Zuletzt).TotalSeconds < 10).ThenByDescending(v => v.Empfangen + v.Gesendet).ToList();
        }
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= Netzwechsel;
        if (sitzung != 0)
        {
            IntPtr p = Eigenschaften();
            ControlTrace(sitzung, null, p, 1);
            Marshal.FreeHGlobal(p);
            sitzung = 0;
        }
        if (leser != Ungueltig) { CloseTrace(leser); leser = Ungueltig; }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate void EreignisRueckruf(IntPtr ereignis);
    [DllImport("advapi32", CharSet = CharSet.Unicode, EntryPoint = "StartTraceW")] static extern int StartTrace(out ulong h, string name, IntPtr p);
    [DllImport("advapi32", CharSet = CharSet.Unicode, EntryPoint = "ControlTraceW")] static extern int ControlTrace(ulong h, string name, IntPtr p, uint code);
    [DllImport("advapi32")] static extern int EnableTraceEx2(ulong h, ref Guid anbieter, uint code, byte stufe, ulong irgend, ulong alle, uint warten, IntPtr par);
    [DllImport("advapi32", EntryPoint = "OpenTraceW", SetLastError = true)] static extern ulong OpenTrace(IntPtr logfile);
    [DllImport("advapi32")] static extern int ProcessTrace(ulong[] h, uint anzahl, IntPtr von, IntPtr bis);
    [DllImport("advapi32")] static extern int CloseTrace(ulong h);
    [DllImport("kernel32")] static extern IntPtr OpenProcess(uint rechte, bool erben, int pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode, EntryPoint = "QueryDosDeviceW")] static extern int QueryDosDevice(string name, StringBuilder ziel, int max);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")] static extern bool QueryFullProcessImageName(IntPtr h, int f, StringBuilder s, ref int n);
}

// Merkt sich Antworten und sucht im Hintergrund. Fragen liefert sofort, was bekannt ist ("" = läuft noch oder
// kein Eintrag); die Anzeige fragt jede Sekunde wieder.
class Nachschlager
{
    readonly Dictionary<string, string> bekannt = new Dictionary<string, string>();
    readonly Func<string, string> suchen;

    public Nachschlager(Func<string, string> suchen) { this.suchen = suchen; }

    public string Fragen(string was)
    {
        lock (bekannt)
        {
            string antwort;
            if (bekannt.TryGetValue(was, out antwort)) return antwort;
            bekannt[was] = "";
        }
        ThreadPool.QueueUserWorkItem(delegate
        {
            string gefunden = null;
            try { gefunden = suchen(was); } catch (Exception) { }
            if (gefunden != null) lock (bekannt) bekannt[was] = gefunden;
        });
        return "";
    }
}

static class Dns
{
    // Text- (16) und Rückwärtseinträge (12) über den in Windows eingestellten DNS-Server.
    public static List<string> Abfragen(string name, ushort typ)
    {
        var liste = new List<string>();
        IntPtr antwort;
        // 0x880: nur DNS, keine NetBIOS- oder Multicast-Anfragen
        if (DnsQuery(name, typ, 0x880, IntPtr.Zero, out antwort, IntPtr.Zero) != 0) return liste;
        try
        {
            for (IntPtr r = antwort; r != IntPtr.Zero; r = Marshal.ReadIntPtr(r))
            {
                if ((ushort)Marshal.ReadInt16(r, 16) != typ) continue;
                if (typ == 12) liste.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(r, 32)));
                else liste.Add(string.Concat(Enumerable.Range(0, Marshal.ReadInt32(r, 32)).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(r, 40 + 8 * i)))));
            }
        }
        finally { DnsRecordListFree(antwort, 1); }
        return liste;
    }

    // 1.2.3.4 -> "4.3.2.1", IPv6 entsprechend ziffernweise
    public static string Umgedreht(byte[] b)
    {
        return string.Join(".", b.Length == 4 ? b.Reverse().Select(x => x.ToString())
            : b.Reverse().Select(x => (x & 15).ToString("x") + "." + (x >> 4).ToString("x")));
    }

    [DllImport("dnsapi", CharSet = CharSet.Unicode, EntryPoint = "DnsQuery_W")] static extern int DnsQuery(string name, ushort typ, uint optionen, IntPtr extra, out IntPtr antwort, IntPtr r);
    [DllImport("dnsapi")] static extern void DnsRecordListFree(IntPtr p, int art);
}

// Welcher Name ist zu einer Adresse eingetragen? Oft nur der Betreiber des Rechenzentrums, nicht der Dienst selbst.
static class Rueckwaerts
{
    static readonly Nachschlager cache = new Nachschlager(Suchen);
    public static string Name(string ip) { return cache.Fragen(ip); }

    public static string Suchen(string ip)
    {
        byte[] b = IPAddress.Parse(ip).GetAddressBytes();
        return Dns.Abfragen(Dns.Umgedreht(b) + (b.Length == 4 ? ".in-addr.arpa" : ".ip6.arpa"), 12).FirstOrDefault();
    }

    // "ec2-1-2-3-4.us-west-2.compute.amazonaws.com" -> "compute.amazonaws.com": vorne steht meist nur die Adresse noch einmal.
    public static string Kurz(string name)
    {
        var teile = name.TrimEnd('.').Split('.').ToList();
        while (teile.Count > 2 && teile[0].Any(char.IsDigit)) teile.RemoveAt(0);
        return string.Join(".", teile);
    }
}

// Wem gehört das Netz? Fragt per DNS das öffentliche Verzeichnis von Team Cymru.
// Übermittelt wird nur das Netz, nicht die genaue Adresse: kleiner als /24 (IPv6: /48) wird im Internet nichts vergeben.
static class Firma
{
    static readonly Nachschlager netze = new Nachschlager(Suchen);

    public static string Name(string ip) { return netze.Fragen(Netz(ip)); }

    public static string Netz(string ip)
    {
        byte[] b = IPAddress.Parse(ip).GetAddressBytes();
        for (int i = b.Length == 4 ? 3 : 6; i < b.Length; i++) b[i] = 0;
        return new IPAddress(b).ToString();
    }

    public static string Suchen(string netz)
    {
        byte[] b = IPAddress.Parse(netz).GetAddressBytes();
        // Antwort: "13335 | 1.1.1.0/24 | AU | apnic | 2011-08-11", bei mehreren Treffern ist das kleinste Netz das genaueste
        string treffer = Dns.Abfragen(Dns.Umgedreht(b) + (b.Length == 4 ? ".origin" : ".origin6") + ".asn.cymru.com", 16)
            .Where(x => x.Split('|').Length > 1).OrderByDescending(x => { int n; return int.TryParse(x.Split('|')[1].Split('/').Last().Trim(), out n) ? n : 0; }).FirstOrDefault();
        if (treffer == null) return null;
        string nummer = treffer.Split('|')[0].Trim().Split(' ')[0];
        string eintrag = Dns.Abfragen("AS" + nummer + ".asn.cymru.com", 16).FirstOrDefault();
        return eintrag == null ? null : Lesbar(eintrag);
    }

    // "13335 | US | arin | 2010-07-14 | CLOUDFLARENET - Cloudflare, Inc., US" -> "Cloudflare, Inc. (US)"
    public static string Lesbar(string eintrag)
    {
        string[] teile = eintrag.Split(new[] { '|' }, 5);
        if (teile.Length < 5) return null;
        string s = teile[4].Trim(), land = "";
        int k = s.LastIndexOf(", ");
        if (k > 0 && s.Length - k == 4) { land = " (" + s.Substring(k + 2) + ")"; s = s.Substring(0, k); }
        int strich = s.IndexOf(" - ");
        if (strich >= 0) s = s.Substring(strich + 3);
        return s.Trim() + land;
    }
}

// Windows-Dienste laufen fast alle in einem Prozess namens svchost.exe. Hier steht, welcher Dienst in welchem steckt.
class Dienste
{
    public static readonly string Svchost = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "svchost.exe");
    readonly Dictionary<int, string> nachProzess = new Dictionary<int, string>();
    DateTime gelesen = DateTime.MinValue;

    // Name des Dienstes, bei mehreren im selben Prozess alle. null = Windows nennt keinen (z. B. schon beendet).
    public string Name(int pid)
    {
        string name;
        double alter = (DateTime.UtcNow - gelesen).TotalSeconds;
        bool da = nachProzess.TryGetValue(pid, out name);
        if (alter > (da ? 30 : 1))   // unbekannte Nummer: bald neu nachsehen, aber nicht bei jedem Paket
        {
            foreach (var g in Lesen().GroupBy(x => x.Key))
                nachProzess[g.Key] = string.Join(", ", g.Select(x => x.Value).Distinct().OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase));
            gelesen = DateTime.UtcNow;
            nachProzess.TryGetValue(pid, out name);
        }
        return name;
    }

    public void Vergessen(int pid) { nachProzess.Remove(pid); }

    public static List<KeyValuePair<int, string>> Lesen()
    {
        var liste = new List<KeyValuePair<int, string>>();
        IntPtr sc = OpenSCManager(null, null, 4);   // nur auflisten
        if (sc == IntPtr.Zero) return liste;
        IntPtr p = IntPtr.Zero;
        try
        {
            int noetig, anzahl, weiter = 0;
            EnumServicesStatusEx(sc, 0, 0x30, 1, IntPtr.Zero, 0, out noetig, out anzahl, ref weiter, null);   // laufende Win32-Dienste
            int groesse = noetig + 16384;   // Reserve, falls gerade einer dazukommt
            p = Marshal.AllocHGlobal(groesse);
            weiter = 0;
            if (!EnumServicesStatusEx(sc, 0, 0x30, 1, p, groesse, out noetig, out anzahl, ref weiter, null)) return liste;
            for (int i = 0; i < anzahl; i++)   // ENUM_SERVICE_STATUS_PROCESSW (x64): 56 Bytes
            {
                string kurz = Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, i * 56)), name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, i * 56 + 8));
                int strich = kurz.LastIndexOf('_');   // Dienste pro Benutzer tragen eine Zufallsendung wie "_1a2b3c"
                if (strich > 0 && name.EndsWith(kurz.Substring(strich)))
                {
                    // Den lesbaren Namen kennt nur die Vorlage des Dienstes, also der Eintrag ohne Endung.
                    name = name.Substring(0, name.Length - (kurz.Length - strich));
                    var sb = new StringBuilder(512);
                    int n = sb.Capacity;
                    if (GetServiceDisplayName(sc, kurz.Substring(0, strich), sb, ref n) && sb.Length > 0) name = sb.ToString();
                }
                liste.Add(new KeyValuePair<int, string>(Marshal.ReadInt32(p, i * 56 + 44), name));
            }
        }
        finally { if (p != IntPtr.Zero) Marshal.FreeHGlobal(p); CloseServiceHandle(sc); }
        return liste;
    }

    [DllImport("advapi32", CharSet = CharSet.Unicode, EntryPoint = "OpenSCManagerW")] static extern IntPtr OpenSCManager(string rechner, string db, uint rechte);
    [DllImport("advapi32", CharSet = CharSet.Unicode, EntryPoint = "GetServiceDisplayNameW")] static extern bool GetServiceDisplayName(IntPtr sc, string kurz, StringBuilder name, ref int laenge);
    [DllImport("advapi32")] static extern bool CloseServiceHandle(IntPtr h);
    [DllImport("advapi32", CharSet = CharSet.Unicode, EntryPoint = "EnumServicesStatusExW")] static extern bool EnumServicesStatusEx(IntPtr sc, int art, int typ, int zustand, IntPtr p, int groesse, out int noetig, out int anzahl, ref int weiter, string gruppe);
}

class VerkehrsFenster : Form
{
    readonly ListView tabelle = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, HeaderStyle = ColumnHeaderStyle.Nonclickable, BorderStyle = BorderStyle.None, ShowItemToolTips = true };
    readonly Label kopf = new Label { Dock = DockStyle.Top, ForeColor = Farben.Leise, Text = "Warte auf Internetverkehr …" };
    readonly Button knopf = new Button { Text = "Sperren", Dock = DockStyle.Right, Enabled = false };
    readonly System.Windows.Forms.Timer takt = new System.Windows.Forms.Timer { Interval = 1000 };
    readonly ListView zielTabelle = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HeaderStyle = ColumnHeaderStyle.Nonclickable, BorderStyle = BorderStyle.None, ShowItemToolTips = true };
    readonly Label zielKopf = new Label { Dock = DockStyle.Top, ForeColor = Farben.Leise, AutoEllipsis = true };
    readonly ContextMenuStrip menue = new ContextMenuStrip { ShowImageMargin = false };
    readonly Verkehrsmesser messer;
    readonly Func<string, Eintrag> eintrag;
    readonly Action<Software> umschalten;

    public VerkehrsFenster(Verkehrsmesser messer, Func<string, Eintrag> eintrag, Action<Software> umschalten, Font schrift, float s)
    {
        this.messer = messer;
        this.eintrag = eintrag;
        this.umschalten = umschalten;
        AutoScaleMode = AutoScaleMode.None;
        Font = schrift;
        Text = "Wer nutzt gerade das Internet?";
        BackColor = Farben.Karte;
        ClientSize = new Size((int)(760 * s), (int)(600 * s));
        MinimumSize = new Size((int)(660 * s), (int)(420 * s));
        StartPosition = FormStartPosition.CenterScreen;
        ShowIcon = false;
        Padding = new Padding((int)(12 * s));

        kopf.Height = (int)(26 * s);
        foreach (string t in new[] { "Programm", "Empfängt", "Sendet", "Gesamt", "Status" }) tabelle.Columns.Add(t);
        for (int i = 1; i <= 3; i++) { tabelle.Columns[i].TextAlign = HorizontalAlignment.Right; tabelle.Columns[i].Width = (int)(88 * s); }
        tabelle.Columns[4].Width = (int)(88 * s);
        tabelle.SmallImageList = new ImageList { ImageSize = new Size((int)(20 * s), (int)(20 * s)), ColorDepth = ColorDepth.Depth32Bit };
        foreach (string t in new[] { "Server", "Firma", "Empfangen", "Gesendet", "Zuletzt" }) zielTabelle.Columns.Add(t);
        zielTabelle.Columns[1].Width = (int)(190 * s);
        for (int i = 2; i <= 4; i++) { zielTabelle.Columns[i].TextAlign = HorizontalAlignment.Right; zielTabelle.Columns[i].Width = (int)(82 * s); }
        foreach (var l in new[] { tabelle, zielTabelle })
            typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(l, true, null);
        zielKopf.Height = (int)(26 * s);
        var ziele = new Panel { Dock = DockStyle.Bottom, Height = (int)(190 * s), Padding = new Padding(0, (int)(10 * s), 0, 0) };
        ziele.Controls.Add(zielTabelle);
        ziele.Controls.Add(zielKopf);
        var strich = new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = Color.FromArgb(218, 221, 227) };

        var unten = new Panel { Dock = DockStyle.Bottom, Height = (int)(44 * s), Padding = new Padding(0, (int)(10 * s), 0, 0) };
        knopf.Width = (int)(130 * s);
        unten.Controls.Add(new Label { Text = "Gezählt wird, seit Netzschalter läuft.", Dock = DockStyle.Fill, ForeColor = Farben.Leise, TextAlign = ContentAlignment.MiddleLeft });
        unten.Controls.Add(knopf);
        Controls.Add(tabelle);
        Controls.Add(kopf);
        Controls.Add(strich);
        Controls.Add(ziele);
        Controls.Add(unten);

        tabelle.Resize += delegate { Spalten(); };
        zielTabelle.Resize += delegate { Spalten(); };
        tabelle.SelectedIndexChanged += delegate { if (!baut) { KnopfZeigen(); ZieleZeigen(); } };
        knopf.Click += delegate { Umschalten(Gewaehlt()); };
        tabelle.ContextMenuStrip = menue;
        menue.Opening += (o, e) => { e.Cancel = !MenueFuellen(); };
        takt.Tick += delegate { Zeigen(true); };
        Load += delegate { Spalten(); takt.Start(); };
    }

    protected override void Dispose(bool d)
    {
        if (d) { takt.Dispose(); menue.Dispose(); }
        base.Dispose(d);
    }

    void Spalten()
    {
        foreach (var l in new[] { tabelle, zielTabelle })
            l.Columns[0].Width = Math.Max(120, l.ClientSize.Width - l.Columns.Cast<ColumnHeader>().Skip(1).Sum(c => c.Width) - 2);
    }

    bool baut;   // true, während die Liste neu aufgebaut wird

    void ZieleZeigen()
    {
        var v = Gewaehlt();
        var liste = v == null ? new List<Ziel>() : messer.Ziele(v);
        zielKopf.Text = v == null ? "Programm anklicken, um zu sehen, mit welchen Servern es spricht."
            : v.Name + " spricht mit " + liste.Count + (liste.Count == 1 ? " Server" : " Servern") + "  (Firma = wem das Netz gehört, oft nur der Vermieter des Servers)";
        zielTabelle.BeginUpdate();
        if (!liste.Select(z => z.Name).SequenceEqual(zielTabelle.Items.Cast<ListViewItem>().Select(i => (string)i.Tag)))
        {
            zielTabelle.Items.Clear();
            foreach (var z in liste)
            {
                var i = new ListViewItem(z.Name) { Tag = z.Name };
                for (int n = 0; n < 4; n++) i.SubItems.Add("");
                zielTabelle.Items.Add(i);
            }
        }
        for (int n = 0; n < liste.Count; n++)
        {
            var z = liste[n];
            var i = zielTabelle.Items[n];
            string rueck = z.NurAdresse ? Rueckwaerts.Name(z.Name) : "";
            string firma = string.Join(" / ", z.Adressen.Take(8).Select(Firma.Name).Where(x => x != "").Distinct());
            string[] t = { rueck == "" ? z.Name : z.Name + "  (" + Rueckwaerts.Kurz(rueck) + ")", firma, Menge(z.Empfangen), Menge(z.Gesendet), z.Zuletzt.ToLocalTime().ToString("HH:mm:ss") };
            for (int k = 0; k < t.Length; k++) if (i.SubItems[k].Text != t[k]) i.SubItems[k].Text = t[k];
            string tipp = string.Join("\n", z.Adressen.Take(8)) + (rueck == "" ? "" : "\n" + rueck) + (firma == "" ? "" : "\n" + firma);
            if (i.ToolTipText != tipp) i.ToolTipText = tipp;
        }
        zielTabelle.EndUpdate();
    }

    Verbrauch Gewaehlt() { return tabelle.SelectedItems.Count == 0 ? null : (Verbrauch)tabelle.SelectedItems[0].Tag; }

    // Teile von Windows selbst sind hier nicht sperrbar: ohne svchost gäbe es z. B. keine Namensauflösung mehr.
    static bool Sperrbar(Verbrauch v)
    {
        return File.Exists(v.Exe) && !v.Exe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", StringComparison.OrdinalIgnoreCase);
    }

    void Umschalten(Verbrauch v)
    {
        if (v == null) return;
        umschalten(new Software { Exe = v.Exe, Name = v.Name });
        Zeigen(false);
    }

    // Das Menü merkt sich sein Programm selbst, denn die Liste kann sich darunter umsortieren.
    bool MenueFuellen()
    {
        var v = Gewaehlt();
        if (v == null) return false;
        var e = eintrag(v.Exe);
        bool geht = e != null || Sperrbar(v);
        string text = !geht ? (v.Exe.StartsWith("Unbekannt") ? "Programm unbekannt – nicht sperrbar" : "Teil von Windows – nicht sperrbar")
            : e == null ? "Zum Blockieren hinzufügen" : e.Gesperrt ? "Wieder freigeben" : "Blockieren";
        menue.Items.Clear();
        menue.Items.Add(new ToolStripMenuItem(text, null, delegate { BeginInvoke((Action)(() => Umschalten(v))); }) { Enabled = geht });
        return true;
    }

    void KnopfZeigen()
    {
        var v = Gewaehlt();
        var e = v == null ? null : eintrag(v.Exe);
        knopf.Enabled = v != null && (e != null || Sperrbar(v));
        knopf.Text = e != null && e.Gesperrt ? "Freigeben" : "Sperren";
    }

    static string Menge(long b)
    {
        return b < 1000 ? b + " B" : b < 1000000 ? (b / 1000.0).ToString("0") + " KB" : b < 1000000000 ? (b / 1e6).ToString("0.0") + " MB" : (b / 1e9).ToString("0.00") + " GB";
    }
    static string Rate(long b) { return b == 0 ? "–" : Menge(b) + "/s"; }

    List<Verbrauch> stand = new List<Verbrauch>();

    public void Zeigen(bool neuMessen)
    {
        if (neuMessen) stand = messer.Stand();
        var wahl = Gewaehlt();
        tabelle.BeginUpdate();
        // Nur neu aufbauen, wenn sich die Reihenfolge ändert, sonst springt die Liste unter der Maus.
        if (!stand.SequenceEqual(tabelle.Items.Cast<ListViewItem>().Select(i => (Verbrauch)i.Tag)))
        {
            baut = true;
            tabelle.Items.Clear();
            foreach (var v in stand)
            {
                if (!tabelle.SmallImageList.Images.ContainsKey(v.Exe) && File.Exists(v.Exe))
                    try { using (var i = Icon.ExtractAssociatedIcon(v.Exe)) tabelle.SmallImageList.Images.Add(v.Exe, i.ToBitmap()); } catch { }
                var z = new ListViewItem(v.Name, v.Exe) { Tag = v, ToolTipText = v.Name + "\n" + v.Exe };
                for (int i = 0; i < 4; i++) z.SubItems.Add("");
                tabelle.Items.Add(z);
                if (v == wahl) z.Selected = z.Focused = true;
            }
            baut = false;
        }
        foreach (ListViewItem z in tabelle.Items)
        {
            var v = (Verbrauch)z.Tag;
            var e = eintrag(v.Exe);
            string[] t = { v.Name, Rate(v.RateEmpfangen), Rate(v.RateGesendet), Menge(v.Empfangen + v.Gesendet),
                e != null && e.Gesperrt ? "gesperrt" : Sperrbar(v) ? "erlaubt" : v.Exe.StartsWith("Unbekannt") ? "" : v.Exe.Equals(Dienste.Svchost, StringComparison.OrdinalIgnoreCase) ? "Dienst" : "Windows" };
            for (int i = 0; i < t.Length; i++) if (z.SubItems[i].Text != t[i]) z.SubItems[i].Text = t[i];
            Color f = e != null && e.Gesperrt ? Farben.Rot : v.RateEmpfangen + v.RateGesendet > 0 ? Farben.Text : Farben.Leise;
            if (z.ForeColor != f) z.ForeColor = f;
        }
        tabelle.EndUpdate();
        int aktiv = stand.Count(v => v.RateEmpfangen + v.RateGesendet > 0);
        if (stand.Count > 0)
            kopf.Text = "Gerade aktiv: " + aktiv + "     ↓ " + Rate(stand.Sum(v => v.RateEmpfangen)) + "     ↑ " + Rate(stand.Sum(v => v.RateGesendet));
        KnopfZeigen();
        ZieleZeigen();
    }
}
