# Sidebar

A Steam Deck–style quick access sidebar for Windows that works over any game, from any launcher.
Press **Ctrl + Alt + P** or **Xbox + Y** and the panel slides in from the right.


## Status

| Part | State |
| --- | --- |
| Panel window, slide-in over the game, Steam-style UI | done |
| Keyboard shortcut and Xbox + Y, controller navigation | done |
| Game detection and per-game profiles | done |
| Overlay (LT MangoHud engine) | not connected |
| FPS limit (own RTSS copy) | not connected |
| Frame Gen (lsfg engine, reads `Lossless.dll` from your Steam copy) | not connected |
| Surround (engine based on Virtual Surround Host) | not connected |
| Shader (WinGlass engine) | not connected |
| Installer and uninstaller | not started |

Every part runs as its own instance. Desktop versions of RTSS, Lossless Scaling, VSH or WinGlass are never changed.

## Try it

1. Download `Sidebar-win-x64.zip` from the latest build (Actions tab, or a draft release).
2. Unzip anywhere and start `Sidebar.exe`. Nothing appears: it runs in the background.
3. Start a game in borderless or windowed mode and press **Ctrl + Alt + P** or **Xbox + Y**.
4. Quit from the panel: Settings (gear icon) › Quit Sidebar. Starting `Sidebar.exe` again while it runs opens the panel.

Requirements: Windows 10 or 11 (64-bit), [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0), Microsoft Edge WebView2 Runtime (included in Windows 11).

### Controls

| | Controller | Keyboard |
| --- | --- | --- |
| Open / close | Xbox + Y | Ctrl + Alt + P |
| Move | D-pad or left stick | Arrow keys |
| Change a value | Left / right | Left / right |
| Toggle, press | A | Enter |
| Close | B | Esc |
| Switch page | LB / RB | Page Up / Page Down |

If the Xbox button also opens the Game Bar, turn off *Open Xbox Game Bar using this button on a controller* in Windows Settings › Gaming › Xbox Game Bar.

### Known limits of milestone 1

- Exclusive fullscreen games may minimise when the panel opens. Borderless fullscreen works.
- The game still receives controller input while the panel is open.
- The engines only log what they would do (`%LocalAppData%\Sidebar\log.txt`).

## Data

Everything lives in `%LocalAppData%\Sidebar`: `profiles.json` (global and per-game settings), `log.txt`, and the WebView2 cache. Deleting the folder resets the app.

## Build

```
dotnet publish src/Sidebar/Sidebar.csproj -c Release -r win-x64 --self-contained false
```

GitHub Actions builds every push on `windows-latest`. A tag `v*` creates a **draft** release.
