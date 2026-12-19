# Sidebar

A SteamOS-style quick access sidebar for Windows that works over any game, from any launcher.
Press **Ctrl + Alt + P** or **View + Y** on the controller and the panel slides in from the right.

Every part runs as Sidebar's own instance in the background: no tray icons, no taskbar buttons, no windows.
Desktop versions of RTSS, LT MangoHud Windows, WinGlass or Virtual Surround Host are never changed.

## What it does

| Panel | How | Notes |
| --- | --- | --- |
| Overlay | Two engines with the MangoHud look, switched on the Overlay page. **LT MangoHud:** own instance of [LT MangoHud Windows](https://github.com/lumen-tools/LT-MangoHud-Windows): levels 1–4, size like Linux (24 px) or the same on every screen, in games or always, 1% low (and starting it over), smooth with frame generation. **RTSS:** the [MangoHud RTSS overlays](https://github.com/lumen-tools/MangoHud-RTSS-Overlays) drawn by Sidebar's RTSS: levels 1–3, 1% low, size like Linux or for the screen's height; Sidebar sets RTSS up as in that repo (benchmark mode, percentile buffer ring, percentile calculation linear, frame time at frame presentation, Overlay editor plugin) in its own copy, never in the desktop RTSS, and the setup installs the Unispace font. Another level, size or 1% low restarts Sidebar's RTSS (its Overlay editor loads a layout only when it starts); turning the overlay on or off is live | `engines/overlay/ltmh-embedded.patch`; the RTSS overlays come from a fixed commit of their repository |
| FPS limit | Own copy of RTSS, made from the RTSS installed on this PC, with its own profiles. RTSS keeps its install path, its Vulkan layer and its start with Windows in system-wide places; Sidebar saves the desktop RTSS's entries before its copy starts, switches the desktop RTSS's Vulkan layer off and puts everything back when its copy ends. Slider from 10 fps up to the monitor's refresh rate, in steps of 1, or typed in. Sidebar's RTSS starts with Sidebar, so games are caught from their start; a new limit applies at once | RTSS is never shipped with Sidebar |
| Shader | Own instance of [WinGlass](https://github.com/lumen-tools/WinGlass) with all its presets (folder browser). As in [Decky Glass](https://github.com/lumen-tools/Decky-Glass): pixel size (slider), bilinear filtering and every parameter of the preset as a slider, changed live. *Applies to*: only the game, or global (the whole screen, Windows included, as WinGlass on the desktop); the Sidebar panel never goes through the shader | built with `engines/shader/winglass-embedded.patch` |
| Surround · headphones | Binaural rooms (from [Decky Headphone Surround](https://github.com/lumen-tools/Decky-Headphone-Surround)), HeSuVi presets found on the PC and your own imported ones; the headphones (the device the mix plays on) are chosen in Sidebar, as in Virtual Surround Host | games play into VB-Audio HiFi-Cable (the Windows output) |
| Surround · speakers | 5.1 or 7.1 straight to an ASIO device, channel order per game | replaces the VB-Audio ASIO Bridge |
| Sound | Channel meter (L, R, C, Lfe, Lss, Rss, Lrs, Rrs) and Side/Rear swap with a routing note, as in Decky Headphone Surround and Live Meter | sample rate, bit depth and buffer size of the chain are chosen on the Sound page (as in Virtual Surround Host): Hi-Fi Cable Input gets them, the headphones follow; the page shows the numbers Hi-Fi Cable runs at in Windows. Sidebar checks the chain once a second while the panel is open: if Hi-Fi Cable Input and the headphones differ, or a chosen format is not possible, the Sound page says so, lists the formats all of them can take and offers to set the chain again. The surround itself is Sidebar's own convolution engine (HeSuVi impulse responses), no Equalizer APO or other plugin. Sidebar takes the sound from Hi-Fi Cable Input by WASAPI loopback, as Virtual Surround Host does: Hi-Fi Cable Output (recording) is not used and can stay turned off |
| Frame Gen | One Lossless Scaling switch: every setting can be made first, Frame Gen and scaling start when it is on. Every setting of Lossless Scaling: Fixed (×2 to ×20), Fractional or Adaptive (target FPS), flow scale, performance | Sidebar's own LSFG 3.1 engine on DirectX 11, reading the shaders from `Lossless.dll` in your Steam copy of Lossless Scaling. Lossless Scaling itself does not run. |
| Scaling | LS1 (from your Lossless Scaling), AMD FSR 1, NVIDIA NIS, Snapdragon GSR, bicubic, sharp bilinear, bilinear, integer, nearest neighbor; sharpness; mode Auto (fullscreen or aspect ratio) or Custom (factor, resize before scaling). Like Lossless Scaling, only the game content is scaled, without title bar and borders | the open scalers ship with Sidebar (`engines/scaling`, compiled by the build) |
| Capture, cursor, rendering | Capture API WGC or DXGI, queue target; clip, adjust speed, hide and scale the cursor; pointers are put back as soon as the engine ends, however it ends; crop input; sync mode Off, Default, V-Sync, ½, ⅓; max frame latency 1–10; G-Sync, HDR, draw FPS; preferred GPU, output display; multi display mode | a click-through window above the game, below the overlay |

The shader and Lossless Scaling are used one at a time: each captures the game and shows it in a window of its own. The one that is already on stays on; the other cannot be turned on until it is off.

Settings can be global or per game (*Per-game profile* switch at the top of the panel).

## Install

1. Run `Sidebar-Setup-<version>.exe` (from a release).
2. The setup page opens. It shows what Sidebar found and links to the official downloads for what is missing:
   - **RTSS** (for the FPS limit), from Guru3D.
   - **VB-Audio HiFi-Cable** (for surround), from vb-audio.com. Windows asks once to install the driver.
   - **Lossless Scaling**, through Steam (needed for Frame Gen; nothing from it is included in Sidebar).
3. Sidebar starts with Windows (a scheduled task with administrator rights, no UAC prompt, no tray icon).

Requirements: Windows 10 (2004) or 11, 64-bit. .NET and the Microsoft Edge WebView2 Runtime are included.

### Missing programs

After Sidebar is installed, setup lists what is still missing (RTSS, VB-Audio HiFi-Cable, Lossless Scaling) and can open their download pages (Steam's install dialog for Lossless Scaling); OK goes on either way. Sidebar works without them: a plugin that needs a missing program stays greyed out on the overview, with a note, and its switch cannot be turned on until the program is there. Sidebar's setup page (Settings › Components and setup) shows them with their buttons and ticks them off as soon as they are installed.

### Without internet

Sidebar's own engines (overlay, shaders, scalers, surround) are inside the setup. The other programs can come along
too: put their installers in a folder named **`Programs`** next to the setup. The setup then installs whatever is not
on the PC yet from there, without downloading anything.

```
Sidebar-Setup-1.0.x.exe
Programs\
    [Guru3D]-RTSSSetup737Build28314.zip         RivaTuner Statistics Server (or RTSSSetup737.exe, any RTSSSetup*.exe / *RTSSSetup*.zip)
    HiFiCableAsioBridgeSetup_v1007.zip           VB-Audio HiFi-Cable & ASIO Bridge (the ZIP as downloaded)
    PawnIO_setup.exe                             PawnIO driver, optional: CPU temperature in the overlay
```

| Program | Where to get it | How the setup installs it |
|---|---|---|
| RTSS | guru3d.com, RTSS download | silently (`/S`) |
| HiFi-Cable | vb-audio.com/Cable, "HiFi-Cable & ASIO Bridge" | VB-Audio's own setup window opens (it installs a driver; restart afterwards) |
| PawnIO (optional) | github.com/namazso/PawnIO.Setup, Releases, `PawnIO_setup.exe` | silently (`-install -silent`); stays installed when Sidebar is uninstalled (other programs use it) |
| Lossless Scaling | Steam | not possible offline from a file: install it in Steam beforehand (Steam can then start offline) |

Newer versions work too; only the beginning of the names matters (`RTSSSetup`, `HiFiCableAsioBridgeSetup`, `PawnIO_setup`).
Without PawnIO the LT MangoHud overlay shows everything except the CPU temperature (and, on some CPUs, the CPU power);
its modules for Intel and AMD come with Sidebar. Some strict anti-cheat systems may react to kernel drivers.
Subfolders are searched as well. The Microsoft Edge WebView2 Runtime (for the panel) is inside the setup itself and is
installed only where it is missing (Windows 11 has it).

## Desktop versions

Sidebar runs its own copies of RTSS, LT MangoHud, WinGlass and its own frame generation and surround. As long as Sidebar runs, it closes the desktop versions of these programs, like [AppCloser](https://github.com/lumen-tools/AppCloser) (asked to close first, ended after 3 seconds). Programs are found by process name, wherever they are installed:

| Sidebar's part | Closed on the desktop |
|---|---|
| FPS limit | `RTSS.exe` |
| Overlay | `LTMangoHudWindows.exe` |
| Frame Gen and scaling | `LosslessScaling.exe` |
| Shader | `WinGlass.exe` |
| Surround | `VBCABLE_AsioBridge.exe`, `VirtualSurroundHost.exe`, `Live.Meter.exe` |

To use a desktop version, quit Sidebar first (Settings → Quit Sidebar).

## Xbox mode (full screen experience)

- **Opening the panel:** **View + Y**, the same as everywhere else. Sidebar leaves the Xbox button alone: Windows already
  uses it for Game Bar and Xbox mode.
- **Start with Windows:** Sidebar starts through a scheduled task at sign-in, not through the startup apps list, which
  Xbox mode holds back until the desktop.
- **Windows:** the panel, the overlay, the shader and the frame generation window are tool windows above the game, not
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
- **Headphone correction**: AutoEq profiles (github.com/jaakkopasanen/AutoEq), searched in the database on the Sound page or imported as ParametricEQ.txt; run as RBJ biquads after the surround.
- **Auto-reconnect** (on by default): a device that stops is opened again after a moment; one that is missing is opened when it comes back.

## Uninstall

Windows Settings › Apps › Sidebar. Everything Sidebar created is removed: its engines, the RTSS copy, profiles, logs, registry keys and the autostart task, and the default audio device is given back. Setup then asks, one by one and with *No* preselected, whether HiFi-Cable and Lossless Scaling should be removed too, since other programs may use them.

## Known limits

- Exclusive fullscreen games can minimise when the panel opens. Borderless fullscreen works.
- The game still receives controller input while the panel is open.
- RTSS has no option to run without a tray icon; Sidebar removes the icon after RTSS starts (logged as best effort).
- Version 1 has not been tested on every combination of hardware. `%LocalAppData%\Sidebar\log.txt` says what each engine did.

## Build

GitHub Actions builds everything on every push: the overlay engine (MinGW on Ubuntu), the shader engine (MSVC), the app (.NET 8, self-contained) and the setup (Inno Setup). The engines are built from fixed commits of their repositories with the patches in `engines/`. A tag `v*` creates a **draft** release.

## Licences

Sidebar's own code: see `LICENSE` (to be chosen). Bundled: LT MangoHud Windows (MIT, built from source), WinGlass (GPL-3.0, built from source), room presets from the ASH IR Dataset (CC BY-NC-SA 4.0) and SADIE II (Apache 2.0, see LICENSE-SADIE.txt), licence texts next to the files.

## License

Sidebar is licensed under the GNU General Public License v3.0 (see `LICENSE`).

The frame generation engine is a DirectX 11 port of the LSFG 3.1 pipeline from
[MAKO Renderer](https://github.com/eugeniosegala/MAKO) (GPL-3.0), which builds on
[lsfg-vk](https://github.com/PancakeTAS/lsfg-vk) version 2 (GPL-3.0).
Lossless Scaling and its shaders (LSFG and LS1) belong to THS; Sidebar does not include them.
Scaling also uses [AMD FidelityFX Super Resolution 1](https://github.com/GPUOpen-Effects/FidelityFX-FSR) (MIT),
[NVIDIA Image Scaling](https://github.com/NVIDIAGameWorks/NVIDIAImageScaling) (MIT) and
[Snapdragon Game Super Resolution](https://github.com/SnapdragonStudios/snapdragon-gsr) (BSD-3-Clause); their licenses are in
`src/Sidebar/engines/scaling/third_party`.
You need your own copy of Lossless Scaling from Steam.
