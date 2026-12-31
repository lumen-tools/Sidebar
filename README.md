# Sidebar

A SteamOS-style quick access menu for Windows that works over any game, from any launcher.
Press **Insert** or **View + Y** on the controller and the panel slides in from the right.

<p align="center">
  <img src="docs/images/screenshot.png" width="1000" alt="Sidebar: overview, Overlay, Lossless Scaling and Sound pages">
  <br>
  <sub>Overview, Overlay, Lossless Scaling and Sound, with example values.</sub>
</p>

Think of it as the Steam Deck's **Quick Access Menu** and **Decky Loader** in one, with the plugins already installed:

- **What SteamOS has built in**, from the Performance tab of the Quick Access Menu: the performance overlay with its
  levels (MangoHud), a frame rate limit and per-game profiles.
- **What Decky plugins add on top**: Lossless Scaling frame generation (as Decky LSFG-VK), virtual surround for
  headphones (as Decky Headphone Surround) and shaders over the game.
- **All with the controller**, over borderless and most fullscreen games, without opening five programs first.

What Windows and the Game Bar already do well (volume, brightness, the output device, the refresh rate) stays there:
Sidebar only adds what they are missing.

> Sidebar is an independent project. It is not affiliated with, endorsed by or connected to Valve (Steam, Steam Deck,
> SteamOS), Decky Loader or any of its plugins, Lossless Scaling, RivaTuner Statistics Server, MangoHud, HWiNFO,
> VB-Audio (Hi-Fi Cable), Nefarius (HidHide, ViGEmBus), Handheld Companion, Microsoft (Windows, Xbox, Game Bar) or any
> other project or company named here. They are mentioned only to describe what Sidebar works with or is modelled on;
> all names and trademarks belong to their owners.

Every part runs as Sidebar's own instance in the background: no tray icons, no taskbar buttons, no windows.
Desktop versions of RTSS, LT MangoHud Windows, WinGlass, HWiNFO or Virtual Surround Host are never changed, and none of
their settings are used. Lossless Scaling is the one exception: Sidebar drives your own Lossless Scaling with a profile
of its own, which it removes again when it ends (see *Lossless Scaling* below).

## Remaining battery time in the overlay: a rarity on Windows

**See how long your battery will last while you play, as real hours and minutes: `2:30`, not a decimal number such as `2.5 h`.**
SteamOS has this built in. On Windows there is hardly any known way to get it as an overlay in games, and it usually means setting up several programs by hand.
Sidebar shows it with both overlay engines, on laptops and handhelds running on battery: **LT MangoHud** (levels 2 and 4) needs no other program, **RTSS** (level 2) needs [HWiNFO](https://www.hwinfo.com/). The time is calculated as MangoHud does it on SteamOS, from the remaining capacity and the average power draw of the last 12.5 seconds, so it follows what the game really uses.

## Quick start

1. Run `Sidebar-Setup-<version>.exe` from a release and restart once if the setup asks (controller drivers).
2. Sidebar opens on its setup page: install what you want to use from there. **RTSS** for the frame rate limit,
   **HWiNFO** for the battery in the RTSS overlay, **PawnIO** for the CPU temperature in LT MangoHud,
   **VB-Audio HiFi-Cable** for surround (restart afterwards), **Lossless Scaling** (Steam, start it once) for frame
   generation. Press **Done**.
3. Start a game and press **Insert** or **View + Y**. The panel shows seven plugins; open one with **A** or a
   click.
4. Want settings for this game only? Turn on **Per-game profile** at the top of the panel.
5. Surround: open **Sound**, pick the **Output** (headphones, speakers or an ASIO interface), then the **Mode**
   (*Stereo*, *Virtual Surround*, *Real Surround*). Sidebar sets up Hi-Fi Cable and the Windows output itself.

Something not working? `%LocalAppData%\Sidebar\log.txt` says what each part did.

## What it does

| Panel | How | Notes |
| --- | --- | --- |
| Overlay | Two engines with the MangoHud look, switched on the Overlay page. **LT MangoHud:** own instance of [LT MangoHud Windows](https://github.com/lumen-tools/LT-MangoHud-Windows): levels 1–4, size like Linux (24 px) or the same on every screen, in games or always, 1% low; it always counts generated frames and stays smooth with frame generation. **RTSS:** the [MangoHud RTSS overlays](https://github.com/lumen-tools/MangoHud-RTSS-Overlays) drawn by Sidebar's RTSS: levels 1–3, 1% low, size like Linux or for the screen's height; Sidebar sets RTSS up as in that repo (benchmark mode, percentile buffer ring, percentile calculation linear, frame time at frame presentation, frame limiter in front edge sync mode, passive waiting off, Overlay editor plugin) in its own copy, never in the desktop RTSS, and the setup installs the Unispace font. Another level, size or 1% low, and turning the overlay on or off, is live, also while a game runs (a small plugin, `engines/rtss-layout`, in Sidebar's copy of RTSS passes the new layout to RTSS's Overlay editor; if that fails, Sidebar's RTSS restarts with it once no game runs). **Live Meter** (both engines, off by default): the sound level of the channels at the top right. With LT MangoHud it is the real [Live Meter](https://github.com/lumen-tools/Live-Meter), in a copy of Sidebar's own that shows whenever the overlay does. With RTSS, Sidebar measures the sound and writes eight labelled channels into its own slot of RTSS's overlay. The switch is live. Its size is Live Meter's own: 1 small, 2 medium (default), 3 large. It has the same share of every screen and is larger on handhelds, so it can be read; Windows' scaling does not change it. **Reset 1% low** (both engines, shown while the 1% low is on) closes the panel and starts the 1% low over 5 seconds later, with Lossless Scaling 5 seconds after it scales; a shortcut for it can be set and removed. There is no on/off switch: **level 0** (both engines) hides the overlay itself, so nothing or only Live Meter shows | `engines/overlay/ltmh-embedded.patch`, `engines/live-meter/live-meter-embedded.patch`; the RTSS overlays come from a fixed commit of their repository |
| FPS limit | Own copy of RTSS, made from the RTSS installed on this PC, with its own profiles and settings: none of the desktop RTSS's profiles or settings files come along. Everything is RTSS's default except what the MangoHud RTSS overlays need and, as on SteamOS, the limiter in front edge sync mode with passive waiting off. RTSS keeps its install path, its Vulkan layer and its start with Windows in system-wide places; Sidebar saves the desktop RTSS's entries before its copy starts, switches the desktop RTSS's Vulkan layer off and puts everything back when its copy ends. Slider from 10 fps up to the monitor's refresh rate, in steps of 1, or typed in; it starts at the refresh rate, as on SteamOS. Sidebar's RTSS starts with Sidebar, so games are caught from their start; a new limit applies at once | RTSS is never shipped with Sidebar |
| TDP | The most the chip may draw, in watts, per game. **Lenovo handhelds only** (Legion Go), through the interface their firmware offers Windows: no driver. The device tells Sidebar which limits it takes. On battery it can take less than plugged in: a higher limit is then lowered, and is back when you plug in. Off by default; the device's own setting comes back when it is switched off, when the game ends and when Sidebar ends. Legion Space can keep running: if it changes the limit, Sidebar sets it again; if you choose another power mode on the device, Sidebar leaves it alone. See [TDP and the fan curve](#tdp-and-the-fan-curve) |
| Desktop Mode | The controller as a mouse: right stick mouse, left stick wheel, right trigger left click, left trigger right click (see *Desktop Mode* below) | made by Sidebar itself |
| Shader | Own instance of [WinGlass](https://github.com/lumen-tools/WinGlass) with all its presets (folder browser), and your own: *Import a shader* takes a `.slangp` or `.slang` file as WinGlass does (the file stays where it is; a RetroArch pack has to be in RetroArch's shader folder). As in [Decky Glass](https://github.com/lumen-tools/Decky-Glass): pixel size (slider), bilinear filtering and every parameter of the preset as a slider, changed live. *Applies to*: only the game, or global (the whole screen, Windows included, as WinGlass on the desktop); the Sidebar panel never goes through the shader | built with `engines/shader/winglass-embedded.patch` |
| Virtual Surround | Binaural rooms (from [Decky Headphone Surround](https://github.com/lumen-tools/Decky-Headphone-Surround)), HeSuVi presets found on the PC and your own imported ones, on any output: headphones in Windows or outputs 1/2 of an ASIO interface | games play into VB-Audio HiFi-Cable (the Windows output) |
| Real Surround | 5.1 or 7.1 straight to an ASIO interface, side/rear swap per game | replaces the VB-Audio ASIO Bridge |
| Sound | Channel meter (L, R, C, Lfe, Lss, Rss, Lrs, Rrs) and Side/Rear swap with a routing note, as in Decky Headphone Surround and Live Meter | sample rate, bit depth and buffer size of the chain are chosen on the Sound page (as in Virtual Surround Host): Hi-Fi Cable Input gets them, the headphones follow; the page shows the numbers Hi-Fi Cable runs at in Windows. Sidebar checks the chain once a second while the panel is open: if Hi-Fi Cable Input and the headphones differ, or a chosen format is not possible, the Sound page says so, lists the formats all of them can take and offers to set the chain again. The surround itself is Sidebar's own convolution engine (HeSuVi impulse responses), no Equalizer APO or other plugin. Sidebar takes the sound from Hi-Fi Cable Input by WASAPI loopback, as Virtual Surround Host does: Hi-Fi Cable Output (recording) is not used and can stay turned off |
| Frame Gen | One Lossless Scaling switch: every setting can be made first, Frame Gen and scaling start when it is on. Fixed (×2 to ×20), Fractional or Adaptive (target FPS), flow scale, performance. Frame generation is LSFG 3.1 or LSFG 4.0 (*Type*; 4.0 needs Lossless Scaling 3.3 or newer, else 3.1 is used and the page says so; *Performance* exists for 3.1 only) | the real Lossless Scaling, driven by Sidebar (see *Lossless Scaling* below). Fractional has no counterpart in Lossless Scaling: with Sidebar's FPS limit on it becomes Adaptive with the limit × the factor as target (40 fps × 2.5 = 100 fps), otherwise the nearest whole multiplier |
| Scaling | LS1, AMD FSR, NVIDIA NIS, Snapdragon GSR, bicubic CAS, sharp bilinear, integer, nearest neighbor; sharpness; mode Auto (fullscreen or aspect ratio) or Custom (factor, resize before scaling) | Lossless Scaling's own scalers |
| Capture, cursor, rendering | Capture API WGC or DXGI, queue target; clip, adjust speed, hide and scale the cursor; crop input; sync mode Off, Default, V-Sync, ½, ⅓; max frame latency 1–10; G-Sync, HDR, draw FPS; preferred GPU (Auto, or one of the PC's GPUs by name); multi display mode | Lossless Scaling's own options. Where nothing is set yet, they start at Lossless Scaling's defaults |

The shader and Lossless Scaling are used one at a time: each captures the game and shows it in a window of its own. The one that is already on stays on; the other cannot be turned on until it is off.

Settings can be global or per game (*Per-game profile* switch at the top of the panel). The sound output and its mode are always global.

## Lossless Scaling

Sidebar does not generate frames itself: it drives your own Lossless Scaling (from Steam), so the picture, the frame
pacing and the FPS counter are exactly Lossless Scaling's.

- **A profile of its own:** Sidebar adds one profile called "Sidebar" to Lossless Scaling and only ever changes that one.
  It is built from Lossless Scaling's defaults, never from one of your profiles, and Sidebar sets everything it controls.
  It is tied to the game in front and scales it automatically. Your own profiles are not touched, and the "Sidebar"
  profile is removed when Sidebar ends, so Lossless Scaling without Sidebar is exactly as before. Before Sidebar writes
  to Lossless Scaling's settings the first time, it keeps a copy of them in `%LocalAppData%\Sidebar`.
- **Started from its exe, never through Steam.** Lossless Scaling reads its settings only when it starts, so every
  change closes and starts it again with the new settings.
- **Out of sight:** while Sidebar runs, Lossless Scaling's own windows and its tray icon are hidden; only the scaled
  picture and its FPS counter are shown.
- **Off while the panel is out:** opening the panel closes Lossless Scaling (no Frame Gen, no scaling, the game window has
  its own size); closing the panel starts it again, and it scales the game a few seconds later.
- **Scaling mode Auto (the default) or Manual:** Auto scales the game whenever the panel closes; the points below are about
  Auto. Manual works like Lossless Scaling's own Scale button: nothing happens when the panel closes. Press *Scale* on the
  Lossless Scaling page: the panel closes, the countdown runs over whatever is in front, and at the end the window in front
  is scaled, a game or not. Until then you can switch to another window. It tries once; opening the panel ends it.
- **Only over the game:** Lossless Scaling is started once the game is really in front. On the desktop, or while the game
  is minimized, Sidebar waits; leaving the game during the countdown cancels it, and it counts again when you come back.
- **One try:** if Lossless Scaling cannot scale a game (mostly because it runs in exclusive fullscreen), Sidebar brings the game back if it
  was minimised and switches Lossless Scaling off for this game, also for its next starts. The Lossless Scaling page then asks whether the
  game is not in exclusive fullscreen; *Yes, activate Lossless Scaling again* tries once more, as often as you like. The question
  stays until the game is scaled or you switch Lossless Scaling off. The same if the
  game is changed to exclusive fullscreen while it is scaled, or scaling stops by itself.
- **Its countdown in the game:** before it scales, Lossless Scaling counts from 5 to 0. Sidebar shows that number small and
  white in a dark square at the top centre of the game. When it is gone, Lossless Scaling has tried; if the picture does not change then, it
  did not work.
- **Generated frames in the RTSS overlay:** RTSS counts the frames the game draws. With *Show generated
  frames* on the Overlay page (on by default), FPS, frame times and 1% low come from the frames Windows reports as shown on screen
  (counted by Sidebar's LT MangoHud, which runs unseen for it): Lossless Scaling's while it scales, otherwise the game's.
  NVIDIA Smooth Motion and AMD AFMF are counted if the graphics driver reports their frames. LT MangoHud needs no switch.
- **With a shader** (drawn by WinGlass, a program of its own), keep *Show generated frames* on (default): the frame rate and the
  frame-time graph are then counted at the game (or at Lossless Scaling while it scales), never at WinGlass. LT MangoHud counts the
  same way.
- **Lossless Scaling's own settings** outside the profiles (hotkey, theme, language) stay yours: it is the same program.
- **Never started yet:** a freshly installed Lossless Scaling has no settings until it has run once. Sidebar then shows
  *Start Lossless Scaling once*; start it once yourself (through Steam), then switch it on in Sidebar again.

## Controller

While the panel is out, the game gets no controller input, the way Handheld Companion does it: Sidebar hides your real
controller from every program but itself ([HidHide](https://github.com/nefarius/HidHide)) and passes it on to the
games through a virtual Xbox controller ([ViGEmBus](https://github.com/nefarius/ViGEmBus)). While the panel is out, the
virtual controller reports nothing pressed and the game keeps running. Rumble from the game reaches your controller.

- The setup installs HidHide and ViGEmBus (official, signed releases) where they are missing and asks for one restart.
  The uninstall removes them again only if Sidebar's setup installed them.
- **In every launcher and game,** with a handheld's built-in controller or one you plug in. In Xbox mode Windows gives an Xbox controller's
  input only to one program anyway: there it is not hidden, and Sidebar takes the input while the panel is out. The makers' own software (Legion Space, Armoury Crate) may keep running; the built-in controller is never switched off.
- **Controllers:** Xbox controllers and all that present themselves as one, and PlayStation 4 and 5 controllers by cable or Bluetooth.
  Games see an Xbox controller: Xbox button names, no adaptive triggers, touchpad, gyro or vibration in the triggers.
- **Whatever started first:** a launcher that already has the real controller (Steam, for example) is parted from it when Sidebar hides it,
  and uses the virtual one like all others, so nothing counts twice. Controllers are remembered and hidden before they connect.
- **Let Sidebar start with Windows:** a game that was started before Sidebar keeps the real controller, and may react to it while the panel is out. Start the game again then.
- **Choose the mode first, then start the game:** a change between the desktop and Xbox mode during a game changes the controller the game has, too.
- **A controller that is switched on during a game** works after about three seconds, if the game takes one that late (some do not on any Windows PC: start
  the game again then). If it has never been connected to this PC before, the game may react to it while the panel is out: switch it off and on once.
- **Windows itself** (task view, Start, its apps, the Game Bar) keeps the real controller and never gets the virtual one, so every press counts once there.
- **A game is never touched** (anti-cheat). One that was started in Xbox mode and goes on when you change to the desktop keeps the real
  controller: there the panel takes the focus, and exclusive fullscreen is minimised while it is out. Started anew, it behaves like the others.
- **The controller always comes back:** when Sidebar ends, also after a crash, and when it is uninstalled. After a crash a note says so with a sound and
  starts Sidebar again if you want; Windows' notifications (beside the clock) keep it, too. The virtual controller is
  unplugged before the PC sleeps (ViGEmBus can crash Windows when it sleeps with one plugged in).
- If Handheld Companion runs, Sidebar leaves the controller to it.
- Without the two drivers, Sidebar works as before: the game also receives the controller input while the panel is out.

### Desktop Mode

A plugin that makes the controller a mouse (off by default), for the desktop and for launchers, also in Xbox mode: **right stick**
mouse, **left stick** wheel, **right trigger** left click, **left trigger** right click. While the panel is open, the controller still controls the panel. It stays on
until it is switched off, or a game comes to the front: in games it goes off by itself. If a launcher is taken for a game, switch it on a second time: it stays on there. Windows' prompt for administrator rights (the
dark screen) takes no input from any program.

**Handhelds: leave the built-in controller in gamepad mode, and switch only in Sidebar.** The makers' software has a mouse mode of its own
(*Desktop Mode* in Armoury Crate and MSI Center M, for example). In it the device sends mouse and keys instead of a controller, so Sidebar
may not get the controller. Set it to *Gamepad* for good, not *Desktop* and not *Auto*, which changes by itself. For the mouse, use Sidebar's
Desktop Mode. The makers' software may keep running.

Use either Desktop Mode or the Game Bar's gamepad cursor, not both: together, both move the pointer.

### TDP and the fan curve

On Lenovo handhelds, one custom profile in Legion Space is enough: set it up once with **a fan curve that suits different
TDPs**, from quiet at low watts to enough cooling at the highest you use. You do not need a profile for each TDP. Sidebar
only changes the watts, per game if you like, and never touches the fan curve: it follows the temperature, so the fan
speeds up by itself when more watts make the chip warmer.

The TDP plugin works on Lenovo handhelds only for now. Other makers may follow in the future.

### Low frame rates with Windows on a SteamOS handheld

A handheld sold with SteamOS can have very little memory reserved for graphics (512 MB on a Legion Go S). SteamOS shares
memory out by itself and does well with that, many Windows games do not. To check: Task Manager › Performance › GPU ›
*Dedicated GPU memory*. To change it, set *UMA Frame Buffer Size* in the BIOS (Legion Go S: device off, hold Volume Up and
press Power, then BIOS Setup › More Settings › Configuration › Display Settings), for example to 8 GB with 32 GB of RAM or
4 GB with 16 GB. Before going back to SteamOS, set it back to 512 MB. This has nothing to do with Sidebar, but it can make a
large difference.

### If the controller or the cursor does not respond (handhelds)

- **The built-in controller does nothing after a restart (Lenovo Legion Go):** open Lenovo's quick menu once and close it
  again. This is a known problem of Lenovo's software and happens without Sidebar too.
- **The Game Bar's gamepad cursor cannot be switched on:** use Sidebar's Desktop Mode (above).
- **Xbox mode: the Game Bar closes by itself after a moment:** Desktop Mode was switched on in a game. With some games Windows then closes it. Switch Desktop Mode off there; it is meant for the desktop and launchers.
- **The controller moves the mouse pointer instead of Steam:** Desktop Mode is on. Switch it off in Sidebar.
- **The built-in controller does not control Sidebar:** the maker's software has it in its mouse mode or on *Auto*. Set it to *Gamepad* there (see *Desktop Mode* above).

## Install

**Type:** Windows **installer**. There is no portable version, and none for Mac or Linux.

1. Download `Sidebar-Setup-<version>.exe` from [Releases](../../releases/latest).
2. Run it. Windows asks for administrator rights. If SmartScreen warns (the program is not commercially signed): *More info → Run anyway*.
3. Restart once if the setup asks for it (controller drivers).
4. Sidebar opens on its setup page: install the programs you want to use from there (see the table below), then press **Done**.

**Update:** run the new setup, over the old version. Your settings are kept. **Uninstall:** see [Uninstall](#uninstall).

**Why there is only an installer:** Windows lets the panel show above full screen games only if Sidebar is signed and installed in Program Files (see [Above full screen games](#above-full-screen-games)).

- **Advantages:** the panel opens above borderless and most full screen games; the setup also installs the controller drivers; everything is removed in Windows Settings › Apps.
- **Disadvantages:** needs administrator rights; adds the certificate of this build to Windows' trusted certificates (uninstalling removes it); a large download; cannot be run from a USB stick.

Sidebar starts with Windows (a scheduled task with administrator rights, no UAC prompt, no tray icon). Requirements: Windows 10 (2004) or 11, 64-bit.

### What comes with the setup, and what you install yourself

| Program | Needed for | With the setup? | Where to get it | Offline: file in `Programs\` next to the setup |
|---|---|---|---|---|
| LT MangoHud (Sidebar's own copy) | Overlay (LT MangoHud engine) | ✅ included | – | – |
| WinGlass (Sidebar's own copy, with all its shaders) | Shader | ✅ included | – | – |
| HidHide and ViGEmBus | Controller: the game gets no input while the panel is out | ✅ installed by the setup where missing (restart once) | – | – |
| MangoHud RTSS overlays and their font | Overlay (RTSS engine) | ✅ included | – | – |
| Surround engine and rooms (HeSuVi) | Sound | ✅ included | – | – |
| .NET, Microsoft Edge WebView2 Runtime | the panel | ✅ included | – | – |
| RivaTuner Statistics Server (RTSS) | FPS limit, RTSS overlay | ❌ install yourself | [guru3d.com](https://www.guru3d.com/download/rtss-rivatuner-statistics-server-download/) | `[Guru3D]-RTSSSetup737Build28314.zip` or `RTSSSetup737.exe` (installed silently) |
| HWiNFO | Battery (percent, and the remaining time while on battery) in the RTSS overlay; LT MangoHud shows the battery without it. Sidebar runs its own unseen copy of your installed HWiNFO while the RTSS overlay is on (own settings, shared memory on; your sensor settings, which HWiNFO keeps in the registry, are put aside while it runs and put back afterwards, so nothing set in your HWiNFO changes the overlay and the other way round). **The free version's shared memory stops after a while, so the battery stops updating; for a battery that always runs, activate an HWiNFO Pro license** (Sidebar's copy uses the license of your installation and does not get around the limit) | ❌ install yourself | [hwinfo.com](https://www.hwinfo.com/download/) | its own setup, run it yourself |
| VB-Audio HiFi-Cable | Sound (surround) | ❌ install yourself | [vb-audio.com/Cable](https://vb-audio.com/Cable/#DownloadASIOBridge), "HiFi-Cable & ASIO Bridge" | `HiFiCableAsioBridgeSetup_v1007.zip` (VB-Audio's own setup window opens; restart afterwards) |
| An ASIO driver (your sound card's or interface's own, or e.g. [ASIO4ALL](https://asio4all.org/), FlexASIO) | Sound on speakers (real 5.1 / 7.1 through ASIO); not needed for headphones | ❌ install yourself | your sound card's or interface's maker | the driver's own setup, run it yourself (not installed from `Programs`) |
| Lossless Scaling | Frame Gen and scaling | ❌ buy and install yourself, start it once | Steam | not possible from a file: install it in Steam beforehand |
| PawnIO | CPU temperature in the LT MangoHud overlay only (not needed for RTSS) | ❌ install yourself | [PawnIO.Setup releases](https://github.com/namazso/PawnIO.Setup/releases) | `PawnIO_setup.exe` (installed silently, stays installed) |

Newer versions work too: only the beginning of the file names matters (`RTSSSetup`, `HiFiCableAsioBridgeSetup`, `PawnIO_setup`), and subfolders of `Programs` are searched as well.

The installer asks nothing about them. After installing, Sidebar opens on its setup page: what you already have and what is still missing, with download buttons. You can close the panel as usual (hotkey, B or a click elsewhere): the page comes again each time you open the panel until you press **Done**. Sidebar works without them: a plugin that needs a missing program is greyed out on the overview, with a note, until it is installed. **Check installed programs** (below Settings on the start page) shows everything with its buttons and ticks a program off as soon as it is there.

## Shader settings

The Shader page is divided into submenus like WinGlass's menu, with the same names. All of them are saved in the global or the per-game profile, like everything else in Sidebar:

- **Input:** the game (default) or the desktop (any screen); Pixel Size, Adjust for DPI Scale, Crop, Capture Cursor.
- **Processing:** Bilinear Filter, FPS, Keep PC Awake, the global hotkey *Shader Active*; under *Advanced* Use Flip Mode, Allow Tearing, Max Capture Rate and Use HDR.
- **Output:** Mode (Glass, Clone), Flip, Scale, Aspect Ratio Correction, Orientation, Take Snapshot.
- **Shader:** the library with search, Personal and Community Favorites, Next, Random, Import custom, Recent imports, all parameters.

Not there, because they belong to a desktop program or do not work over a game: other windows, capture devices and picture files as input, Lock Current Area, Retain, Solid, the other hotkeys, Fullscreen (always on), Toggle Menu, Remember Position, Remember FPS and the default profile (Sidebar remembers every setting anyway). What a profile says about Lock Current Area, Retain and Solid stays in it when it is loaded and saved again.

## Shader profiles

**Shader › Processing** has WinGlass's *Load profile…*, *Save profile as…* and *Recent profiles*, with the same files (`.sgp`), in both directions: a profile saved in WinGlass loads in Sidebar, one saved in Sidebar loads in WinGlass. The files can be in any folder; they are deleted in Explorer. The list of recent profiles is Sidebar's own.

They hold what WinGlass saves in them; *Advanced*, Keep PC Awake and the hotkey are not part of them and stay as they are. A loaded profile goes into the settings in use: the game's own with *Per-game profile* on, otherwise the global ones. A profile with an imported shader needs that shader file in the same place.

The save states of earlier versions are not WinGlass profiles and cannot be loaded any more; the files stay in `Documents\Sidebar\Save States`.

## Above full screen games

Sidebar's panel uses Windows' **UIAccess** band, the layer of the on-screen keyboard. Windows grants it only to signed programs in Program Files, started through the shell. Every Sidebar build makes its own certificate, signs its programs with it and deletes the private key; the setup adds that certificate to the trusted certificates (replacing an earlier version's) and the uninstall removes it. `SidebarStart.exe` is Sidebar without UIAccess: the scheduled task, the setup and the Start menu start it, and it starts `Sidebar.exe` through the shell - or runs Sidebar itself, below full screen games, if Windows refuses. The log says which (`started (uiAccess: above full screen games)`).

Overlay windows (LT MangoHud) cannot show above games that hand their picture straight to the screen while they are in front, such as RDR2 even in borderless: there the panel shows because opening it takes the focus. The RTSS overlay is drawn inside the game and shows either way, so it is the default.

## Desktop versions

Sidebar runs its own copies of RTSS, LT MangoHud, WinGlass and HWiNFO and its own surround. As long as Sidebar runs, it closes the desktop versions of these programs, like [AppCloser](https://github.com/lumen-tools/AppCloser) (asked to close first, ended after 3 seconds). Programs are found by process name, wherever they are installed:

| Sidebar's part | Closed on the desktop |
|---|---|
| FPS limit | `RTSS.exe` |
| Overlay | `LTMangoHudWindows.exe`; Live Meter (`Live.Meter.exe`, `Live Meter.exe`, `LiveMeterUIAccess.exe`); `HWiNFO64.exe` |
| Shader | `WinGlass.exe` |
| Surround | `VBCABLE_AsioBridge.exe`, `VirtualSurroundHost.exe`, `Skylight Horizon 360.exe` |

To use a desktop version, quit Sidebar first (Settings → Quit Sidebar). Lossless Scaling is not closed: Sidebar uses your own one (see *Lossless Scaling*); after Sidebar ends you can open it as usual.

## Xbox mode (full screen experience)

- **Opening the panel:** **View + Y** (or the shortcut you chose), the same as everywhere else. Pressing the Xbox button
  twice can open it, too (*Settings* → *Xbox button twice*, off by default). Pressed once, it opens the Game Bar as always.
  If View + Y does not work in Xbox mode because the controller was switched on during a game on the desktop, switch it off
  and on once without a game.
- **Start with Windows:** Sidebar starts through a scheduled task at sign-in, not through the startup apps list, which
  Xbox mode holds back until the desktop.
- **Windows:** the panel, the overlay, the shader and Lossless Scaling's picture are tool windows above the game, not
  app windows, so Xbox mode's one-window rule does not apply to them. The controller and the mouse work even when Windows
  keeps the keyboard focus on the game.

## Controls

| | Controller | Keyboard |
| --- | --- | --- |
| Open / close | View + Y | Insert |
| Move | D-pad or left stick | Arrow keys |
| Change a value | Left / right | Left / right |
| Open a plugin, toggle, press | A | Enter |
| Back / close | B | Esc |
| Previous / next plugin | LB / RB | Page Up / Page Down |

*Change shortcut* under *Settings* sets other keys, or two to four other controller buttons pressed together. The controller's
shortcut can also be removed (the red X), if another program or an emulator needs those buttons. The button that completes the
shortcut does not reach the game.

The panel opens on an overview of its seven plugins, as in Decky: Overlay, FPS limit, TDP, Lossless Scaling, Shader, Sound and Desktop Mode. A plugin that cannot do anything on this PC is greyed out and says why. The overview shows what each one is doing; a plugin is opened with A or a click and switched on or off on its own page (Sound's switch is Surround: sound itself is always there). The per-game profile at the top applies to all except Desktop Mode.

The panel can also be opened from the Start menu: **Open Sidebar** (it can be pinned to Start or the taskbar).

### Three looks

**Vapor** (blue, the default), **Box** (green) and **Cube** (violet), chosen under *Settings*. They change the colours only:
every page, size and position is the same.

<p align="center">
  <img src="docs/images/looks.png" width="750" alt="The overview in the three looks Vapor, Box and Cube">
</p>

## Surround

The Sound page works in two steps: first the **Output**, then the **Mode**.

**Output** lists every playback device Windows knows (headphones, speakers, monitors, HDMI) and every ASIO driver,
marked *(ASIO)*. An ASIO driver that is not running, because its interface is not connected or another program uses
it, is also marked *(STOPPED)*; Sidebar checks this while the panel is open. Hi-Fi Cable itself is not listed: it is
only the device the games play into.

**Mode**

| Mode | On a Windows device | On an ASIO interface |
|---|---|---|
| **Stereo** | Windows plays to the device itself; Sidebar does nothing to the sound | Hi-Fi Cable runs as stereo (games and Windows mix down themselves) and Sidebar plays it unchanged on outputs 1 and 2: stereo speakers or headphones on the interface |
| **Virtual Surround** | 7.1 mixed down to binaural stereo for headphones, in the room you choose | the same, on outputs 1 and 2 |
| **Real Surround** | 5.1 or 7.1, every channel on its own speaker. Sidebar sets the device up for it; if Windows cannot, everything is mixed into left and right | 5.1 or 7.1, every channel on its own output of the interface |

- **Every output remembers its own mode.** All outputs start in *Stereo*; a mode is stored only when you change it on the
  Sound page. Choosing an output later brings its mode back. Output and mode are the same in every game, because they
  depend on what is connected; room and Swap Side/Rear can be set per game.
- **Windows output:** for *Virtual Surround*, *Real Surround* and *Stereo* on an ASIO interface, Sidebar makes
  *Hi-Fi Cable Input* the Windows output and sets its speaker layout (stereo, 5.1 or 7.1). For *Stereo* on a Windows
  device, that device becomes the Windows output. You do not need to set anything in the Windows sound settings.
  While Sidebar switches, the Sound page shows *Switching…*; if the Windows output is wrong afterwards, it shows a
  warning with a button that sets it again.
- **Changing the output in Windows** (sound settings, Game Bar, the taskbar) is followed: Sidebar switches to that
  device in the mode it remembers for it. Choosing Hi-Fi Cable by hand in Windows while in *Stereo* is switched back,
  because nothing would be heard.
- **An output that is not connected** (headphones unplugged, a USB interface off) is replaced by the device Windows
  plays to, in that device's mode, without a warning. A device counts as gone after a short wait: one second
  normally, three while Sidebar is switching or shortly after the PC started or woke up (an ASIO interface: three, then
  ten), because devices are briefly away then without being unplugged.
- **A running game may need a restart** after the speaker layout changed (it opened Hi-Fi Cable with the old one).
  The Sound page says so until that game has closed.
- **Swap Side/Rear** (Virtual Surround and 7.1): for games that send the side and rear surrounds the other way round.
  Live Meter (switch on the Overlay page) shows the routing below its bars.
- **Real Surround channel order:** Windows order FL FR FC LFE BL BR SL SR → ASIO outputs, set in
  `%LocalAppData%\Sidebar\surround.json`; the 7.1 default is 1 2 3 4 7 8 5 6.

**Volume**

- **Volume keys control headphones** (on by default; the switch is on the Sound page in Virtual Surround): the volume of Hi-Fi Cable
  Input (keys, slider, volume pop-up) is copied to the headphones ten times a second. When it starts, Hi-Fi Cable takes
  the headphones' current volume, so nothing gets louder. Headphones without a volume control of their own get it as a
  gain in Sidebar.
- **On an ASIO interface** there is no Windows volume: Hi-Fi Cable's volume becomes Sidebar's own gain. It starts at
  30 % at most until you set it.
- **Every mode has its own volume on every output,** kept as soon as you set it: *Stereo*, *Virtual Surround* and
  *Real Surround*.
- The interface's own volume knob works as always, on top.

**Headphone correction** (Virtual Surround): AutoEq profiles, searched in the AutoEq database
([github.com/jaakkopasanen/AutoEq](https://github.com/jaakkopasanen/AutoEq), online) or imported as an EqualizerAPO *ParametricEq* file
from [autoeq.app](https://autoeq.app). Applied after the surround. Each output keeps its own correction; several
outputs can use the same one. Three slots, as in Virtual Surround Host.

**Format of the chain:** sample rate, bit depth and buffer size. Hi-Fi Cable Input gets them, the headphones are set
to the same format (so no resampling happens on the way), and the Sound page shows what Hi-Fi Cable runs at in Windows.
Larger buffers if it crackles.

**How the chain works** (as Virtual Surround Host's *VSH Direct*): Sidebar records Hi-Fi Cable Input by WASAPI
loopback, with a silent stream played into it so it keeps delivering audio between sounds. *Hi-Fi Cable Output*
(the recording side) is not used and can stay turned off. The output plays through a drift-corrected buffer (PI control
on the fill level, at most ±0.2 % speed change, cubic interpolation), because Hi-Fi Cable and the output run on their
own clocks; without this there would be a click every few minutes. The surround itself is Sidebar's own convolution
engine with HeSuVi impulse responses: no Equalizer APO, no VST plugin.

**Auto-reconnect** (on by default): if Windows closes the Hi-Fi Cable stream (it does so a while after a speaker
layout change), Sidebar opens just that stream again at once, and the output keeps playing. A device that stops is
opened again after a moment; one that is missing is opened when it comes back.

**Good to know**

- **Do not add a second surround.** If Equalizer APO with HeSuVi (or a Windows spatial sound such as Dolby Atmos for
  Headphones or Windows Sonic) runs on your headphones, the sound gets surround twice. Turn those off for the devices
  Sidebar plays to.
- **Virtual Surround Host, Skylight Horizon 360 and the VB-Audio ASIO Bridge** are closed while Sidebar runs (see *Desktop versions*): they
  would take the same sound from Hi-Fi Cable and play it a second time.
- **The ASIO interface must be free.** Another program holding the ASIO driver (a DAW, the ASIO Bridge) blocks it; the
  interface then counts as not connected.
- **Channels (7.1):** *Channels* on the Sound page sets which channel of Hi-Fi Cable each speaker plays, on headphones and
  speakers. *Swap Side/Rear* changes the same routing: side and rear trade places in it.
- **Same sample rate for Real Surround:** the ASIO interface runs at Hi-Fi Cable's rate. If it refuses that rate, the
  Sound page says so; set both to the same rate (e.g. 48 kHz).

| Message on the Sound page | What to do |
|---|---|
| *Wrong Windows output* | Press **Use Hi-Fi Cable Input**, or choose the output on the Sound page again. |
| *… is not connected: playing on …* | Nothing: Sidebar plays on the other device until you choose again. |
| *Restart the game so it uses the new speaker layout* | Restart the game. |
| *Set Hi-Fi Cable Input to … in the Windows sound settings* | Windows refused the speaker layout: set it there by hand (*Configure*). |
| *… cannot take …* / *Hi-Fi Cable Input does not take …* | Choose another sample rate or bit depth under *Format of the chain*. |
| *… is not connected, or another program is using it* | Connect the interface, or close the program that holds its ASIO driver. Only shown if there is no other output to play on. |
| *ASIO device refused … kHz* | Set the interface and Hi-Fi Cable to the same sample rate. |
| *No ASIO driver found* | Install your interface's ASIO driver. |
| *Audio device stopped* | Turn on *Auto-reconnect*, or choose the output again. |

## Uninstall

Windows Settings › Apps › Sidebar. The uninstaller asks whether to delete your settings with a checkbox that starts unticked: left as it is, your settings stay for a reinstall or a new version. Everything else Sidebar created is removed: its engines, the RTSS copy, logs, registry keys and the autostart task, its entries in HidHide, and the default audio device is given back. HidHide and ViGEmBus are uninstalled if Sidebar's setup installed them. At the end it lists the programs Sidebar used that are still installed (RTSS, HiFi-Cable, Lossless Scaling, HWiNFO, PawnIO, ASIO drivers, HidHide and ViGEmBus if they were there before); they are your own installations and stay, so you can remove them in Windows Settings › Apps if nothing else needs them.

## Known limits

- **Fullscreen games:** the panel opens over them without taking the focus, so they do not minimise. Mouse and keyboard go to
  the panel alone; a click beside it closes it. That includes most games that call it exclusive: Windows runs them borderless
  (its fullscreen optimizations). A game that really owns the screen would hide the panel: Sidebar asks it to minimise, opens
  when it has (after 4 seconds in any case) and brings it back when the panel closes. If you have gone to another program
  meanwhile, it stays minimised.
- **A game that was started before Sidebar, or in Xbox mode before a change to the desktop** (see *Controller*): the panel takes the focus
  there. A borderless game stays in view, one in exclusive fullscreen is minimised while the panel is out and comes back after it.
  Some games are silent or pause as long as they do not have the focus.
- **Touch in exclusive fullscreen:** there the panel is used with mouse, keyboard or controller; touches go to the game.
- **Other controllers** (Nintendo Switch, old ones without Xbox mode) are not hidden and do not move the panel; games still see them.
- **Lossless Scaling in exclusive fullscreen:** it is made for windowed and borderless games. The one try there can minimise the game for a
  moment (see *Lossless Scaling*).
- Without HidHide and ViGEmBus, the game still receives controller input while the panel is open (see *Controller*).
- HidHide's setup puts a shortcut to its configuration app on the desktop; delete it if you do not need it.
- Lossless Scaling is off while the panel is out and needs a few seconds to scale again after it closes.
- RTSS has no option to run without a tray icon; Sidebar removes the icon after RTSS starts (logged as best effort).
- Version 1 has not been tested on every combination of hardware. `%LocalAppData%\Sidebar\log.txt` says what each engine did.

## Build

GitHub Actions builds everything on every push: the overlay engine (MinGW on Ubuntu), the shader engine (MSVC), the app (.NET 8, self-contained) and the setup (Inno Setup). The engines are built from fixed commits of their repositories with the patches in `engines/`. A release is built by starting the workflow by hand with a version (`draft = vX.Y.Z`): it creates a **draft** release with the notes from `release-notes/vX.Y.Z.md`, replaces older drafts of the same version and refuses a version that is already published.

## Licences

Sidebar's own code: GPL-3.0 (see `LICENSE`). Bundled: LT MangoHud Windows (MIT, built from source), Live Meter (MIT, built from source), WinGlass (GPL-3.0, built from source), room presets from the ASH IR Dataset (CC BY-NC-SA 4.0) and SADIE II (Apache 2.0, see LICENSE-SADIE.txt), licence texts next to the files.

## License

Sidebar is licensed under the GNU General Public License v3.0 (see `LICENSE`).

The repository still contains Sidebar's earlier frame generation engine (not used since 1.5.0, when Sidebar
started driving Lossless Scaling itself), a DirectX 11 port of the LSFG 3.1 pipeline from
[MAKO Renderer](https://github.com/eugeniosegala/MAKO) (GPL-3.0), which builds on
[lsfg-vk](https://github.com/PancakeTAS/lsfg-vk) version 2 (GPL-3.0).
Lossless Scaling and its shaders (LSFG and LS1) belong to THS; Sidebar does not include them.
Scaling also uses [AMD FidelityFX Super Resolution 1](https://github.com/GPUOpen-Effects/FidelityFX-FSR) (MIT),
[NVIDIA Image Scaling](https://github.com/NVIDIAGameWorks/NVIDIAImageScaling) (MIT) and
[Snapdragon Game Super Resolution](https://github.com/SnapdragonStudios/snapdragon-gsr) (BSD-3-Clause); their licenses are in
`src/Sidebar/engines/scaling/third_party`.
You need your own copy of Lossless Scaling from Steam.
