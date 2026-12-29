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

## Whose frames the overlay shows while a shader is on

- **The game's, not WinGlass's.** With *Show generated frames* on, the RTSS overlay takes frame rate and graph from Sidebar's LT MangoHud (`rtss_frame_feed`), which counts the game, or Lossless Scaling while it scales. `winglass.exe` is in `kOwnHelpers` (`engines/overlay/ltmh-embedded.patch`) and is never counted: it must stay there. LT MangoHud as the overlay engine counts the same way.
- With it off, RTSS's own count is shown. The owner compared both with PCSX2 and a shader (December 2026): frame rate and graph are exactly the same, and both follow the FPS limit.
- With PCSX2 the RTSS overlay lies unshaded above the shader (seen by the owner).
- The log tells whose frames are counted: `RTSS overlay shows the frames of ...`.

## The on-screen keyboard and uiAccess

- Sidebar has uiAccess: its topmost windows, and dialogs owned by them, lie above **everything**, also above Windows' on-screen keyboard. Never show a dialog of Windows from Sidebar.exe itself: `FileDialogs` lets `SidebarStart.exe` (no uiAccess) show it.
- The panel ends above the keyboard while it is out (`PanelWindow.MakeRoomForKeyboard`, `TouchKeyboard`).
