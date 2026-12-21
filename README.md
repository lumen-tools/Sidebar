# Sidebar

A SteamOS-style quick access sidebar for Windows that works over any game, from any launcher.
Press **Ctrl + Alt + P** or **View + Y** on the controller and the panel slides in from the right.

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

## What it does

| Panel | How | Notes |
| --- | --- | --- |
| Overlay | Two engines with the MangoHud look, switched on the Overlay page. **LT MangoHud:** own instance of [LT MangoHud Windows](https://github.com/lumen-tools/LT-MangoHud-Windows): levels 1–4, size like Linux (24 px) or the same on every screen, in games or always, 1% low (and starting it over), smooth with frame generation. **RTSS:** the [MangoHud RTSS overlays](https://github.com/lumen-tools/MangoHud-RTSS-Overlays) drawn by Sidebar's RTSS: levels 1–3, 1% low, size like Linux or for the screen's height; Sidebar sets RTSS up as in that repo (benchmark mode, percentile buffer ring, percentile calculation linear, frame time at frame presentation, frame limiter in front edge sync mode, passive waiting off, Overlay editor plugin) in its own copy, never in the desktop RTSS, and the setup installs the Unispace font. Another level, size or 1% low restarts Sidebar's RTSS (its Overlay editor loads a layout only when it starts); turning the overlay on or off is live | `engines/overlay/ltmh-embedded.patch`; the RTSS overlays come from a fixed commit of their repository |
| FPS limit | Own copy of RTSS, made from the RTSS installed on this PC, with its own profiles and settings: none of the desktop RTSS's profiles or settings files come along. Everything is RTSS's default except what the MangoHud RTSS overlays need and, as on SteamOS, the limiter in front edge sync mode with passive waiting off. RTSS keeps its install path, its Vulkan layer and its start with Windows in system-wide places; Sidebar saves the desktop RTSS's entries before its copy starts, switches the desktop RTSS's Vulkan layer off and puts everything back when its copy ends. Slider from 10 fps up to the monitor's refresh rate, in steps of 1, or typed in. Sidebar's RTSS starts with Sidebar, so games are caught from their start; a new limit applies at once | RTSS is never shipped with Sidebar |
| Shader | Own instance of [WinGlass](https://github.com/lumen-tools/WinGlass) with all its presets (folder browser). As in [Decky Glass](https://github.com/lumen-tools/Decky-Glass): pixel size (slider), bilinear filtering and every parameter of the preset as a slider, changed live. *Applies to*: only the game, or global (the whole screen, Windows included, as WinGlass on the desktop); the Sidebar panel never goes through the shader | built with `engines/shader/winglass-embedded.patch` |
| Surround · headphones | Binaural rooms (from [Decky Headphone Surround](https://github.com/lumen-tools/Decky-Headphone-Surround)), HeSuVi presets found on the PC and your own imported ones; the headphones (the device the mix plays on) are chosen in Sidebar, as in Virtual Surround Host | games play into VB-Audio HiFi-Cable (the Windows output) |
| Surround · speakers | 5.1 or 7.1 straight to an ASIO device, side/rear swap per game | replaces the VB-Audio ASIO Bridge |
| Sound | Channel meter (L, R, C, Lfe, Lss, Rss, Lrs, Rrs) and Side/Rear swap with a routing note, as in Decky Headphone Surround and Live Meter | sample rate, bit depth and buffer size of the chain are chosen on the Sound page (as in Virtual Surround Host): Hi-Fi Cable Input gets them, the headphones follow; the page shows the numbers Hi-Fi Cable runs at in Windows. Sidebar checks the chain once a second while the panel is open: if Hi-Fi Cable Input and the headphones differ, or a chosen format is not possible, the Sound page says so, lists the formats all of them can take and offers to set the chain again. The surround itself is Sidebar's own convolution engine (HeSuVi impulse responses), no Equalizer APO or other plugin. Sidebar takes the sound from Hi-Fi Cable Input by WASAPI loopback, as Virtual Surround Host does: Hi-Fi Cable Output (recording) is not used and can stay turned off |
| Frame Gen | One Lossless Scaling switch: every setting can be made first, Frame Gen and scaling start when it is on. Fixed (×2 to ×20), Fractional or Adaptive (target FPS), flow scale, performance. Frame generation is LSFG 3 | the real Lossless Scaling, driven by Sidebar (see *Lossless Scaling* below). Fractional has no counterpart in Lossless Scaling: with Sidebar's FPS limit on it becomes Adaptive with the limit × the factor as target (40 fps × 2.5 = 100 fps), otherwise the nearest whole multiplier |
| Scaling | LS1, AMD FSR, NVIDIA NIS, Snapdragon GSR, bicubic CAS, sharp bilinear, integer, nearest neighbor; sharpness; mode Auto (fullscreen or aspect ratio) or Custom (factor, resize before scaling) | Lossless Scaling's own scalers |
| Capture, cursor, rendering | Capture API WGC or DXGI, queue target; clip, adjust speed, hide and scale the cursor; crop input; sync mode Off, Default, V-Sync, ½, ⅓; max frame latency 1–10; G-Sync, HDR, draw FPS; preferred GPU (Auto, dedicated or integrated, the same on every PC); multi display mode | Lossless Scaling's own options. Where nothing is set yet, they start at Lossless Scaling's defaults |

The shader and Lossless Scaling are used one at a time: each captures the game and shows it in a window of its own. The one that is already on stays on; the other cannot be turned on until it is off.

Settings can be global or per game (*Per-game profile* switch at the top of the panel).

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
  its own size); closing the panel starts it again, and it scales the game a few seconds later. If it does not start
  scaling by itself, Sidebar presses its scale hotkey once (whatever hotkey is set in Lossless Scaling); if the game
  still cannot be scaled, the Lossless Scaling page says *Could not scale. Try to change settings*.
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
- The controller is hidden when Sidebar starts, so start Sidebar before the game (it starts with Windows): a game that
  has already opened the controller keeps it.
- When Sidebar ends, HidHide's settings are exactly as before (after a crash, on the next start). The virtual
  controller is unplugged before the PC sleeps (ViGEmBus can crash Windows when it sleeps with one plugged in).
- If Handheld Companion runs, Sidebar leaves the controller to it.
- Without the two drivers, Sidebar works as before: the game also receives the controller input while the panel is out.

## Install

Run `Sidebar-Setup-<version>.exe` (from a release). Sidebar starts with Windows (a scheduled task with administrator rights, no UAC prompt, no tray icon). Requirements: Windows 10 (2004) or 11, 64-bit.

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
| VB-Audio HiFi-Cable | Sound (surround) | ❌ install yourself | [vb-audio.com/Cable](https://vb-audio.com/Cable/), "HiFi-Cable & ASIO Bridge" | `HiFiCableAsioBridgeSetup_v1007.zip` (VB-Audio's own setup window opens; restart afterwards) |
| An ASIO driver (your sound card's or interface's own, or e.g. [ASIO4ALL](https://asio4all.org/), FlexASIO) | Sound on speakers (real 5.1 / 7.1 through ASIO); not needed for headphones | ❌ install yourself | your sound card's or interface's maker | the driver's own setup, run it yourself (not installed from `Programs`) |
| Lossless Scaling | Frame Gen and scaling | ❌ buy and install yourself, start it once | Steam | not possible from a file: install it in Steam beforehand |
| HWiNFO (optional) | Battery in the RTSS overlay; LT MangoHud shows the battery without it. Sidebar runs its own unseen copy of your installed HWiNFO while the RTSS overlay is on (own settings, shared memory on). **The free version's shared memory stops after a while, so the battery stops updating; for a battery that always runs, activate an HWiNFO Pro license** (Sidebar's copy uses the license of your installation and does not get around the limit) | ❌ optional | [hwinfo.com](https://www.hwinfo.com/) | its own setup, run it yourself |
| PawnIO (optional) | CPU temperature in the LT MangoHud overlay only (not needed for RTSS) | ❌ optional | [PawnIO.Setup releases](https://github.com/namazso/PawnIO.Setup/releases) | `PawnIO_setup.exe` (installed silently, stays installed) |

Newer versions work too: only the beginning of the file names matters (`RTSSSetup`, `HiFiCableAsioBridgeSetup`, `PawnIO_setup`), and subfolders of `Programs` are searched as well.

The installer asks nothing about them. After installing, Sidebar opens on its setup page: what you already have and what is still missing, with download buttons. You can close the panel as usual (hotkey, B or a click elsewhere): the page comes again each time you open the panel until you press **Done**. Sidebar works without them: a plugin that needs a missing program is greyed out on the overview, with a note, until it is installed. **Check installed programs** (below Settings on the start page) shows everything with its buttons and ticks a program off as soon as it is there.

## Shader presentation

The Shader page has WinGlass's presentation options (its *Advanced* and *FPS* menus): **FPS** (100 % VSync or 1/2 … 1/20), **Use Flip Mode**, **Allow Tearing**, **Max Capture Rate** and **Use HDR** (turns Flip Mode on), with WinGlass's defaults (100 %, all off). They are per game like everything else; changing one restarts the shader.

## Shader save states

As in Decky Glass: **Shader › Save states** stores the preset, pixel size, bilinear filtering and every parameter under a name (e.g. `retro-crisis-ps2-dirty-1.5x`), loads it again with one press and deletes it after a second press. A per-game profile remembers the save state it loaded.

**Backup:** each save state is a file in `Documents\Sidebar\Save States` (*Open the save states folder* on the same page opens it). Copy the folder somewhere safe. **On a new PC with Sidebar**, put the folder back into `Documents\Sidebar\` – the save states appear on the page right away; presets that are part of Sidebar work on any PC.

## Above full screen games

Sidebar's panel uses Windows' **UIAccess** band, the layer of the on-screen keyboard. Windows grants it only to signed programs in Program Files, started through the shell. Every Sidebar build makes its own certificate, signs its programs with it and deletes the private key; the setup adds that certificate to the trusted certificates (replacing an earlier version's) and the uninstall removes it. `SidebarStart.exe` is Sidebar without UIAccess: the scheduled task, the setup and the Start menu start it, and it starts `Sidebar.exe` through the shell - or runs Sidebar itself, below full screen games, if Windows refuses. The log says which (`started (uiAccess: above full screen games)`).

Overlay windows (LT MangoHud) cannot show above games that hand their picture straight to the screen while they are in front, such as RDR2 even in borderless: there the panel shows because opening it takes the focus. The RTSS overlay is drawn inside the game and shows either way, so it is the default.

## Desktop versions

Sidebar runs its own copies of RTSS, LT MangoHud, WinGlass and HWiNFO and its own surround. As long as Sidebar runs, it closes the desktop versions of these programs, like [AppCloser](https://github.com/lumen-tools/AppCloser) (asked to close first, ended after 3 seconds). Programs are found by process name, wherever they are installed:

| Sidebar's part | Closed on the desktop |
|---|---|
| FPS limit | `RTSS.exe` |
| Overlay | `LTMangoHudWindows.exe`; `HWiNFO64.exe` while Sidebar's own HWiNFO runs (RTSS overlay on) |
| Shader | `WinGlass.exe` |
| Surround | `VBCABLE_AsioBridge.exe`, `VirtualSurroundHost.exe` (Live Meter only measures and may keep running) |

To use a desktop version, quit Sidebar first (Settings → Quit Sidebar). Lossless Scaling is not closed: Sidebar uses your own one (see *Lossless Scaling*); after Sidebar ends you can open it as usual.

## Xbox mode (full screen experience)

- **Opening the panel:** **View + Y**, the same as everywhere else. Sidebar leaves the Xbox button alone: Windows already
  uses it for Game Bar and Xbox mode.
- **Start with Windows:** Sidebar starts through a scheduled task at sign-in, not through the startup apps list, which
  Xbox mode holds back until the desktop.
- **Windows:** the panel, the overlay, the shader and Lossless Scaling's picture are tool windows above the game, not
  app windows, so Xbox mode's one-window rule does not apply to them. The controller and the mouse work even when Windows
  keeps the keyboard focus on the game.

## Controls

| | Controller | Keyboard |
| --- | --- | --- |
| Open / close | View + Y | Ctrl + Alt + P |
| Move | D-pad or left stick | Arrow keys |
| Change a value | Left / right | Left / right |
| Open a plugin, toggle, press | A | Enter |
| Back / close | B | Esc |
| Previous / next plugin | LB / RB | Page Up / Page Down |

The panel opens on an overview of its five plugins, as in Decky: Overlay, FPS limit, Lossless Scaling, Shader and Sound. The overview shows what each one is doing; a plugin is opened with A or a click and switched on or off on its own page (Sound's switch is Surround: sound itself is always there). The per-game profile at the top applies to all five.

The panel can also be opened from the Start menu: **Open Sidebar** (it can be pinned to Start or the taskbar).

## Surround

- **Windows output**: surround on makes *Hi-Fi Cable Input* the Windows output, surround off the headphones chosen for surround: switching surround is a direct A/B comparison. If the output is changed in Windows while that does not fit, the overview and the Sound page show a warning with a button that switches it back.
- **On**: Sidebar makes *Hi-Fi Cable Input* the Windows output, sets it to 7.1 (headphones, 7.1 speakers) or 5.1 (5.1 speakers) and takes its sound by loopback. A running game may need a restart to pick up a new layout; the panel says so.
- **Headphones**: chosen on the Sound page (by default a device Windows knows as headphones).
- **Speakers**: the chosen ASIO driver. Channel routing (Windows order FL FR FC LFE BL BR SL SR → ASIO outputs) is in `%LocalAppData%\Sidebar\surround.json`; the 7.1 default is 1 2 3 4 7 8 5 6.
- **Off**: Windows plays to the headphones chosen for surround, so switching surround on and off is a direct A/B comparison.
- **The chain** works like Virtual Surround Host's "VSH Direct": Hi-Fi Cable Input is recorded by WASAPI loopback, with a silent stream played into it so it keeps delivering audio between songs; the headphones play through a drift-corrected buffer (PI control on the fill level, at most ±0.2 % speed change, more reserve after a dropout, cubic interpolation).
- **Volume keys control headphones** (on by default): the volume of Hi-Fi Cable Input is copied to the headphones ten times a second; headphones without a volume control get it as a gain in Sidebar. Switching on starts from the headphones' volume, so nothing gets louder.
- **Headphone correction**: AutoEq profiles (github.com/jaakkopasanen/AutoEq), searched in the database on the Sound page or imported as ParametricEQ.txt; run as RBJ biquads after the surround. Three slots (as in Virtual Surround Host): each keeps its own profile, switch between them on the Sound page.
- **Auto-reconnect** (on by default): a device that stops is opened again after a moment; one that is missing is opened when it comes back.

## Uninstall

Windows Settings › Apps › Sidebar. The uninstaller asks whether to delete your settings with a checkbox that starts unticked: left as it is, your settings stay for a reinstall or a new version. Everything else Sidebar created is removed: its engines, the RTSS copy, logs, registry keys and the autostart task, its entries in HidHide, and the default audio device is given back. HidHide and ViGEmBus are uninstalled if Sidebar's setup installed them. At the end it lists the programs Sidebar used that are still installed (RTSS, HiFi-Cable, Lossless Scaling, HWiNFO, PawnIO, ASIO drivers, HidHide and ViGEmBus if they were there before); they are your own installations and stay, so you can remove them in Windows Settings › Apps if nothing else needs them.

## Known limits

- Exclusive fullscreen games can minimise when the panel opens. Borderless fullscreen works.
- Without HidHide and ViGEmBus, the game still receives controller input while the panel is open (see *Controller*).
- HidHide's setup puts a shortcut to its configuration app on the desktop; delete it if you do not need it.
- Lossless Scaling is off while the panel is out and needs a few seconds to scale again after it closes.
- RTSS has no option to run without a tray icon; Sidebar removes the icon after RTSS starts (logged as best effort).
- Version 1 has not been tested on every combination of hardware. `%LocalAppData%\Sidebar\log.txt` says what each engine did.

## Build

GitHub Actions builds everything on every push: the overlay engine (MinGW on Ubuntu), the shader engine (MSVC), the app (.NET 8, self-contained) and the setup (Inno Setup). The engines are built from fixed commits of their repositories with the patches in `engines/`. A tag `v*` creates a **draft** release.

## Licences

Sidebar's own code: see `LICENSE` (to be chosen). Bundled: LT MangoHud Windows (MIT, built from source), WinGlass (GPL-3.0, built from source), room presets from the ASH IR Dataset (CC BY-NC-SA 4.0) and SADIE II (Apache 2.0, see LICENSE-SADIE.txt), licence texts next to the files.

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
