# Übergabe Sidebar: Xbox-Series-Controller mit Dongle, Stand 30.12.2026

Du arbeitest direkt auf dem Gaming-Laptop des Besitzers. Dort steckt ein Xbox Wireless Adapter (Dongle), daran ein Xbox-Series-Controller. Installiert ist Sidebar 2.5.1. Auf einem anderen Gerät arbeitet parallel ein zweiter Claude am eingebauten Controller, ein Cloud-Chat baut und testet auf GitHub.

## Wie er es will
Er programmiert nicht. Deutsch, kurz, einfach. Fehler an der Wurzel beheben, keine Filter. Nichts verschweigen, Vermutungen als solche nennen. "Stop" heißt sofort anhalten. Keine PIN oder Passwörter erfragen oder eingeben.

## Der Fehler
In der Aufgabenansicht (auch Start und Windows-eigene Apps) macht ein Druck am Controller manchmal mehrere Schritte.

Gemessene Ursache bei Controllern vom Typ Xbox 360: Sidebar versteckt den echten Controller mit HidHide und gibt Programmen einen virtuellen (ViGEmBus). HidHide verweigert nur neues Öffnen. `dwm.exe` hatte den echten schon beim Verbinden geöffnet und behält ihn, also kommt jeder Druck zweimal. Lösung in 2.5.2: nach dem Verstecken den USB-Anschluss einmal neu verbinden (CyclePort), siehe `src/Sidebar/PadLink.cs` im Branch `v2.5.2-controller` von https://github.com/lumen-tools/Sidebar (öffentlich, auch `CLAUDE.md` lesen).

Controller am Dongle sind davon ausgenommen (`PadLink.Port`), weil sie keinen eigenen USB-Anschluss haben. Dort arbeitet nur ein Zeitfilter (`PadKeys.cs`). **Gesucht ist die Lösung an der Wurzel für sie.** Ob dort dieselbe Ursache vorliegt, ist noch nicht gemessen.

## Auftrag
Schreib alles laufend in `ergebnis-laptop.txt` im Downloads-Ordner.

**Solange er da ist (höchstens 3 Minuten):**
1. Administratorrechte prüfen.
2. Er schaltet den Controller ein. Prüfen, ob du ihn siehst. Dann darf er gehen. Der Controller schaltet sich nach einiger Zeit selbst ab, also zuerst alles messen, was ihn eingeschaltet braucht.

**Danach allein, ohne Fragen:**
3. Gerätebaum vom Dongle bis zum Controller aufschreiben (`Get-PnpDevice`, `Get-PnpDeviceProperty`: Treiber, Eltern, Kinder, Instanz-IDs).
4. Welche Programme haben den echten Controller geöffnet, während Sidebar ihn versteckt? Vor allem `dwm.exe`. Sidebars Code dafür: `Handles` im Branch.
5. Log von Sidebar ansehen (`%LOCALAPPDATA%\Sidebar\log.txt`, nur lesen): Reihenfolge von Verstecken und Verbinden.
6. Im Quelltext und bei anderen Projekten nachsehen (Handheld Companion, HidHide, DS4Windows): Wie bringen sie Windows dazu, einen Controller am Dongle loszulassen?
7. Einen Vorschlag aufschreiben: Ursache, gemessen oder vermutet, Lösung, welche Dateien, wie man es prüft, was es kaputt machen könnte. Den Code als Patch-Datei in Downloads.

**Erst wenn er wieder da ist:** alles, was den Controller oder den Dongle kurz trennt. Kommt er nicht von selbst zurück, muss jemand ihn einschalten.

## Nicht tun
- Nie Geräte deaktivieren (`CM_Disable_DevNode`, `Disable-PnpDevice`): Damit war ein echter Controller schon einmal für alle Programme weg.
- Nichts installieren, keine Entwicklerprogramme, keine Dienste, Autostarts, geplanten Aufgaben, Registry-Einträge oder Windows-Einstellungen. Nur PowerShell. Es ist sein privater Spiele-Laptop.
- Sidebar nicht ersetzen oder deinstallieren, nicht neu starten, nichts veröffentlichen.
- Eigene Dateien nur in Downloads. Am Ende aufschreiben, welche du angelegt hast.
