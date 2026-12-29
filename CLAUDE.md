# Sidebar – Hinweise für KI-Assistenten

- **Den echten Xbox-Modus auf einem GitHub-Testrechner einschalten und darin testen:** siehe
  [`docs/xbox-mode-test/README.md`](docs/xbox-mode-test/README.md). Zuerst dort lesen, bevor am Controller im Xbox-Modus etwas geändert wird.
- Kein Windows in der Claude-Umgebung: Bauen und Testen läuft über GitHub Actions.

## The Game Bar (measured on the runner, December 2026)

- The Game Bar, the task view and every other surface of Windows take a virtual controller of ViGEmBus like a real one. **Never let them see the real one as well** (HidHide's list of programs): every press counts twice, and the Xbox button opens the Game Bar and closes it at once.
- `EnumWindows` and `GetForegroundWindow` do not tell of the open Game Bar. `FindWindowEx` does: a window of `GameBar.exe` that is not cloaked (`GameBarWatch.cs`).
- It opens and works on `windows-11-arm`. The way to test it is in `docs/xbox-mode-test`.

## A controller that connects while it is hidden (measured, December 2026)

- Windows opens a controller for its raw input once, when it connects. **Hidden by HidHide at that moment, it stays unheard**, also after it is shown again. Hidden only afterwards, it goes on. It is then missing in `GetRawInputDeviceList` (`RawPad.Knows`).
- An Xbox controller with the Xbox Wireless Adapter gives a program in the background nothing but raw input in Xbox mode. So View + Y was dead there after the controller had been switched off and on again on the desktop.
- **Never switch the device off and on for it** (`CM_Disable_DevNode`). It worked with a virtual controller, but on a real one a program still had it open: Windows refused (23, CR_REMOVE_VETOED) and the controller was gone for every program afterwards (Build 581). Listening anew, looking for hardware changes or waiting does not help either.
- What helps: show it while it is away, and hide it again the moment Windows knows it (`PadArrivals`, `ControllerBridge.Went`/`Came`; 1 to 16 ms after it comes). A program that tries every millisecond does get it in that time, so not while a game runs: there it stays hidden, and its shortcut is dead in Xbox mode until it is switched on once without a game. `docs/xbox-mode-test/Raw.cs` checks every order.

## Hidden programs and whose frames the overlay shows

- A hidden program is only that program, never those it starts or in its folder (both engines). LT MangoHud's own rule was wider: with EmulationStation hidden, PCSX2 had no overlay and was not counted either, so the RTSS overlay fell back to RTSS's own count, with *Show generated frames* on and off (December 2026). The overlay's log (`overlay\MangoHud\app.log`) tells it: `bypassed`.
- With *Show generated frames* on, the RTSS overlay takes frame rate and graph from Sidebar's LT MangoHud (`rtss_frame_feed`), which counts the game, or Lossless Scaling while it scales, never `winglass.exe` (`kOwnHelpers`). The log tells whose: `RTSS overlay shows the frames of ...`, and `counted for ...` in `app.log`.

## uiAccess and what lies above what (measured, December 2026)

- Sidebar has uiAccess: its topmost windows lie in band 2 (`GetWindowBand`), above **everything** of Windows: the on-screen keyboard (band 3), the task view, Start, the Game Bar.
- **Every program Sidebar starts inherits uiAccess**, also `SidebarStart.exe`, WinGlass and Lossless Scaling: with *Input: Game* the shader's picture hid the keyboard and the task view. So whatever is to lie above the game only is started with `CleanStart` (a copy of Sidebar's token with `TokenUIAccess` 0; an elevated administrator may do that).
- LT MangoHud and Live Meter keep it on purpose: they must lie above the shader.
- Never show a dialog of Windows from Sidebar.exe itself: `FileDialogs` lets `SidebarStart.exe` show it, by `CleanStart`.
- The panel ends above the keyboard while it is out (`PanelWindow.MakeRoomForKeyboard`, `TouchKeyboard`).
