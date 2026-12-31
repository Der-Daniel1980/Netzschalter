# Netzschalter

Kleine Windows-App, die Programme per Klick in der Windows-Firewall sperrt oder freigibt.

- **Sperren und Freigeben:** ein Schalter pro Programm, auf Wunsch samt aller Programmdateien im selben Ordner.
- **Suchfenster:** installierte Software durchsuchen und hinzufügen.
- **Wer nutzt gerade das Internet?** Live-Anzeige pro Programm und Windows-Dienst mit Servern und Mengen. Inhalte werden nicht mitgelesen.

Eine EXE, keine Installation. Benötigt Windows 10 oder 11 (64 Bit) und fragt beim Start nach Administratorrechten, weil nur damit Firewall-Regeln geändert werden können.

## Welche Daten gehen nach außen?

- **Suche nach Updates:** eine Anfrage an GitHub mit Programmname und Version, sonst nichts. Abschaltbar in den Einstellungen.
- **Firma und Name zu einer Adresse:** nur wenn du im Verkehrsfenster ein Programm anklickst. Über deinen DNS-Server wird dann der eingetragene Name jeder Adresse ohne bekannten Namen abgefragt und bei Team Cymru, wem das Netz gehört. An Team Cymru geht nur das Netz (`13.219.156.0`), nicht die genaue Adresse.

## Aktualisierung

Kurz nach dem Start und danach einmal täglich sucht Netzschalter nach einer neuen Version, lädt sie und prüft sie. Eingespielt wird erst beim Beenden oder über „Jetzt aktualisieren“.

- Quelle sind nur die Releases dieses Repos, über HTTPS und mit SHA-256-Prüfung gegen `SHA256SUMS`.
- Vor dem Einspielen muss die neue EXE einen Selbsttest bestehen. Startet sie danach trotzdem nicht, kommt die alte Version zurück, und die fehlerhafte wird nicht noch einmal versucht.
- Alles Nötige liegt im Ordner `Netzschalter-Update` neben der EXE, auch die vorige Version (`alt.exe`). Der Ordner darf gelöscht werden, wenn Netzschalter geschlossen ist.
- Ist der Ordner schreibgeschützt oder das Laufwerk nicht mit NTFS formatiert, weist Netzschalter in den Einstellungen nur auf die neue Version hin.

## Bauen

Es reicht Windows, der nötige Compiler ist enthalten:

    build.cmd

## Testen

Prüft den Updater gegen einen lokalen Testserver (braucht Node.js, dauert etwa eine Minute, keine Administratorrechte):

    node tests/updater-test.js

## Neue Version veröffentlichen

1. Nummer in `Version.cs` erhöhen, das ist die einzige Stelle.
2. `node tests/updater-test.js`
3. `powershell -ExecutionPolicy Bypass -File release.ps1` erzeugt `release\Netzschalter.exe` und `release\SHA256SUMS`.
4. Änderungen committen, Tag `vX.Y.Z` setzen, beides hochladen.
5. Release mit genau diesen beiden Dateien anlegen:

       gh release create vX.Y.Z release/Netzschalter.exe release/SHA256SUMS --verify-tag --title vX.Y.Z

Dateinamen und Tag-Format müssen so bleiben, sonst finden ältere Versionen das Update nicht. Ebenso der Aufruf `Netzschalter.exe --selbsttest` mit dem Rückgabewert 77 und die Dateien `probe.txt` und `alt.exe` im Update-Ordner, denn darüber verständigen sich alte und neue Version.
