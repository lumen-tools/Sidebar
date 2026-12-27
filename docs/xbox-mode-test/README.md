# Echten Xbox-Modus auf einem GitHub-Testrechner einschalten

Stand 27.12.2026, geprüft auf dem Runner `windows-11-arm` (Windows 11 Enterprise 26200.10251). Kein eigener PC nötig.
Damit lässt sich prüfen, was im Xbox-Modus (Full Screen Experience) wirklich passiert, statt zu raten.

## So geht es

1. **Runner `windows-11-arm`** nehmen. `windows-latest` ist Windows Server und hat weder Xbox-Modus noch Xbox-Treiber.
2. **Xbox-App installieren.** Ohne sie antwortet Windows mit `0x80070005` (Zugriff verweigert).
   `winget` ist erst nach dieser Zeile da:
   `Add-AppxPackage -RegisterByFamilyName -MainPackage Microsoft.DesktopAppInstaller_8wekyb3d8bbwe`
   Danach: `winget install --id 9MV0B5HZVK9Z --source msstore --accept-source-agreements --accept-package-agreements --disable-interactivity`
3. **Funktionen freischalten:** `RtlSetFeatureConfigurations` (ntdll, Typ 1) für 52580392, 50902630 und 59765208,
   `DeviceForm` = 46 unter `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OEM`,
   `GamingHomeApp` = `Microsoft.GamingApp_8wekyb3d8bbwe!Microsoft.Xbox.App` unter `HKCU\Software\Microsoft\Windows\CurrentVersion\GamingConfiguration`,
   dann `explorer.exe` neu starten.
4. **Einschalten:** `SetGamingFullScreenExperience` aus `api-ms-win-gaming-experience-l1-1-0.dll` in einem **eigenen Thread** aufrufen.
   Der Aufruf wartet auf einen Dialog der Game Bar.
5. **Den Dialog mit Enter bestätigen**, sobald `GameBar.exe` vorne ist.
6. **Prüfen:** `IsGamingFullScreenExperienceActive` muss 1 liefern. Nur dann ist es wirklich der Xbox-Modus.

Fertiger Code: `Fse.cs` (einschalten), `Gi.cs` (messen), `workflow.yml` (Ablauf). Die Dateien gehören zu einem Testprogramm,
das Sidebars Quellen mit einbindet (Branch `tmp-focus-test`, `src/PanelTest`).

## Fallen

- **Immer eine Kontrolle mitmessen.** `WWAHost.exe` (Einrichtungsfenster) und `SearchHost.exe` halten auf dem Runner den
  Controller fest. Dann liest jedes Programm 0, auch das ganz vorne, und jeder Schluss daraus ist falsch. Vor dem Umschalten
  beenden, im Xbox-Modus nicht mehr.
- Bilder als Artefakt lassen sich aus der Claude-Umgebung nicht unbedingt herunterladen. Ergebnisse als Text ausgeben.

## Gemessen: wer bekommt im Xbox-Modus den Controller im Hintergrund?

Nachgebildeter Xbox-360-Controller (ViGEmBus), ein anderes Programm vorne, 10 Mal A gedrückt:

| Weg | angekommen |
| --- | --- |
| XInput | 0 |
| Treiber direkt (XUSB) | 0 |
| Raw Input | 10 |
| HID-Gerät direkt | 10 |
| GameInput (v0, in Windows 11 eingebaut) | 10 |

**Nicht geprüft:** ein echter Xbox-One- oder Series-Controller (GIP, Kabel oder Wireless Adapter). Auf einem Laptop mit
Wireless Adapter kamen im Xbox-Modus auch Raw Input und das HID-Gerät auf 0. Ob GameInput dort liefert, muss ein echtes Gerät zeigen.

## Der Weg, der die Sperre überwindet: der Tastaturfokus

XInput und der Treiber liefern im Xbox-Modus nur dem Programm mit dem Tastaturfokus etwas. Ein winziges Kindfenster von Sidebar
im Fenster des vorderen Programms (`PadFocus.cs`) holt den Fokus, das andere Programm bleibt vorne: XInput 0 -> 10 von 10, auch
über der Xbox-App. Tippen geht weiter: Ein Tastatur-Hook gibt den Fokus zurück, bevor die Taste ankommt.
GameInput im Hintergrund brachte mit einem echten Series-Controller (Wireless Adapter) nichts.

Im Xbox-Modus auf dem Runner `SearchHost` und `StartMenuExperienceHost` **nicht** beenden: Danach kommt nirgends mehr etwas an.
Vorne `WWAHost.exe` (CoreWindow): kein Kindfenster möglich (Fehler 5).

## GIP-Controller nachbilden: geht nur halb

`Gip.cs` meldet über USB/IP (`usbip-win2`, signierter ARM64-Treiber) einen Controller `045E:0B12` an. Windows lädt seinen
Xbox-Treiber, liest die Beschreibung und schaltet ihn ein, verlangt dann aber die Echtheitsprüfung (Befehl `0x06`).
Die kann nur ein echter Controller mit Sicherheitschip bestehen. Ohne sie schaltet Windows das Gerät wieder ab, auch wenn
der Controller angibt, sie nicht zu unterstützen. Die Prüfung nicht fälschen; für GIP mit einem echten Gerät testen.

## Game Bar, Taskansicht und Xbox-Taste

`Guide.cs` drückt die Xbox-Taste an einem ViGEm-Controller und misst, was die Game Bar tut, auf dem Desktop und im Xbox-Modus,
auch mit dem echten Sidebar.

- Die Game Bar geht auf dem Runner auf und lässt sich mit dem virtuellen Controller bedienen. Die Taskansicht auch.
- `EnumWindows` zeigt ihr Fenster nicht, `GetForegroundWindow` ändert sich nicht. `FindWindowEx` findet es (GameBar.exe, nicht verdeckt).
- Zwei Controller, die dasselbe melden: Sie geht auf und nach 0,2 Sekunden wieder zu, das Steuerkreuz springt zwei Felder.
- Bilder: als JPEG in Base64 ins Log schreiben (`Pic`), Artefakte lassen sich in der Claude-Umgebung nicht herunterladen.
- Auf dem Runner geht immer wieder ein `wsl.exe`-Fenster auf: per „Image File Execution Options“ auf `systray.exe` umlenken.
