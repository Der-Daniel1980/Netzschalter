using System.Reflection;

[assembly: AssemblyVersion(Fassung.Nummer)]

// Einzige Stelle für die Versionsnummer. EXE-Eigenschaften, Anzeige, Updater und release.ps1 lesen alle hiervon.
static class Fassung { public const string Nummer = "1.6.0"; }
