using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sidebar;

/// <summary>Everything the panel can set. One instance is the global profile, others belong to single games.</summary>
public sealed class PanelSettings
{
    /// <summary>The overlay has no switch: it is on with a level from 1 or with Live Meter.</summary>
    [JsonIgnore] public bool OverlayOn => Overlay != "0" || OverlayLiveMeter;
    /// <summary>The switch it had up to 2.2.8, read from older profiles only.</summary>
    [JsonPropertyName("OverlayOn"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? OldOverlayOn { get; set; }
    public string Overlay { get; set; } = "0";          // level 0 (no overlay, or only Live Meter), 1, 2, 3, 4
    public string OverlaySize { get; set; } = "linux";  // linux (24 px, as MangoHud on Linux), screen (same size on every screen)
    public string OverlayMode { get; set; } = "games";  // games (only in games), always
    public bool OverlayOnePct { get; set; }             // show the 1% low (levels 2–4)
    public bool OverlayGeneratedFrames { get; set; } = true; // RTSS engine: frames measured on screen (Lossless Scaling, NVIDIA Smooth Motion, AMD AFMF)
    public bool OverlayLiveMeter { get; set; }          // Live Meter at the top right (LT MangoHud: the program itself; RTSS: drawn in the game)
    public string OverlayLiveMeterSize { get; set; } = "2"; // Live Meter's own sizes: 1 small, 2 medium, 3 large
    public bool OverlaySmoothLs { get; set; } = true;   // draw on the CPU while frames are generated (smoother)
    public string OverlayEngine { get; set; } = "rtss"; // ltmh (LT MangoHud Windows), rtss (RTSS with the MangoHud RTSS overlays)
    public bool FpsLimitOn { get; set; }                 // the FPS limit plugin's switch
    public string FpsLimit { get; set; } = "0";         // 10 up to the monitor's refresh rate; 0 (default): that refresh rate itself (kept while the limit is off)
    public bool TdpOn { get; set; }                     // the TDP plugin's switch (off: the device's own software decides)
    public string TdpWatts { get; set; } = "0";         // power limit in watts (0: what the device itself is set to)
    // Lossless Scaling engine (Frame Gen and scaling)
    public string FrameGen { get; set; } = "off";       // off, x2 … x20 (fixed), fractional, adaptive
    public string FgModel { get; set; } = "3.1";        // LSFG version: 3.1, 4.0 (Lossless Scaling 3.3 or newer)
    public string FgFraction { get; set; } = "2.5";     // fractional multiplier 1.1–10
    public string FgTarget { get; set; } = "0";         // adaptive target fps (0 = the monitor's refresh rate)
    public string FgQueue { get; set; } = "0";          // capture queue target 0–2 (Lossless Scaling's default: 0)
    public bool LsEnabled { get; set; }                         // the Lossless Scaling switch: Frame Gen and scaling run only while on
    public bool CursorClip { get; set; } = true;               // keep the pointer inside the game
    public bool CursorSpeed { get; set; }                      // slower pointer by the scale factor (off, as in Lossless Scaling)
    public bool CursorHide { get; set; }                       // hide the pointer (off, as in Lossless Scaling)
    public bool CursorScale { get; set; }                      // the pointer is part of the scaled picture (off, as in Lossless Scaling)
    public string CropLeft { get; set; } = "0";         // crop input, pixels from each edge
    public string CropTop { get; set; } = "0";
    public string CropRight { get; set; } = "0";
    public string CropBottom { get; set; } = "0";
    public string ScaleMode { get; set; } = "auto";     // auto, custom
    public string ScaleStart { get; set; } = "auto";    // auto: when the panel closes; manual: only with the Scale button
    public string ScaleFactor { get; set; } = "1.5";    // custom mode: 1.0–10.0
    public bool ScaleResize { get; set; }               // custom mode: resize the game window before scaling
    public bool FgHdr { get; set; }                     // HDR support
    public bool FgGsync { get; set; } = true;           // G-Sync / FreeSync support (on, as in Lossless Scaling)
    public bool FgDrawFps { get; set; } = true;         // frame-rate counter at the top right
    public string FgGpu { get; set; } = "";             // preferred GPU by name, "" = default
    public string FgDisplay { get; set; } = "";         // output display (\\.\DISPLAYn), "" = the game's monitor
    public bool FgMultiDisplay { get; set; }            // keep showing while another window is in front
    public string FlowScale { get; set; } = "100";      // 25–100 (% of the resolution used for motion)
    // wgc, dxgi. Lossless Scaling's default: WGC from Windows 11 24H2 (build 26100), DXGI before.
    public string FgCapture { get; set; } = Environment.OSVersion.Version.Build >= 26100 ? "wgc" : "dxgi";
    public string FgSync { get; set; } = "default";     // off (allow tearing), default, vsync, vsync2 (half), vsync3 (third)
    public string FgLatency { get; set; } = "3";        // max frame latency 1–10
    public string Scaling { get; set; } = "none";       // none, ls1, fsr, nis, sgsr, bicubic, sharpbilinear, bilinear, integer, nearest
    public string ScaleSharpness { get; set; } = "5";   // 0–10
    public string ScaleFit { get; set; } = "fit";       // auto mode: fit (aspect ratio), stretch (fullscreen)
    public bool Ls1Performance { get; set; }
    public bool SwapSideRear { get; set; }              // surround: side and rear channels trade places (7.1)
    // surround: custom channel routing (7.1), as in Virtual Surround Host: the cable channel (0-7, -1 = none) of L, R, C,
    // LFE, side L, side R, rear L, rear R. Empty: standard (0,1,2,3,6,7,4,5) or, with SwapSideRear, swapped (0 to 7).
    public string SurroundMap { get; set; } = "";
    public string SurroundMap51 { get; set; } = "";     // the same for 5.1 ("0,1,2,3,4,5")
    public string SurroundMapStereo { get; set; } = ""; // and for stereo through ASIO ("0,1")
    public bool FgPerformance { get; set; }             // LSFG performance mode (lighter on the GPU)
    public bool Surround { get; set; }
    public string SurroundMode { get; set; } = "headphones"; // headphones, speakers51, speakers71, passthrough (Normal through ASIO)
    public string SpeakerOrder { get; set; } = "standard";  // standard (1 2 3 4 7 8 5 6), straight (1 2 3 4 5 6 7 8)
    public string SurroundRoom { get; set; } = "Studio Small - WDR Control Room 1";
    public string SurroundGain { get; set; } = "0";    // Virtual Surround: dB before its limiter, -48 (silence) to 0
    // The Sound page's Output: the Windows device (Normal, Virtual Surround) and the ASIO driver (Real Surround).
    // Empty: the one Sidebar picks, as before (the device Windows had, the first ASIO driver).
    public string SurroundDevice { get; set; } = "";
    public string SurroundAsio { get; set; } = "";
    public string SurroundLayout { get; set; } = "7.1"; // Real Surround's last format, kept while the mode is another
    public bool Shader { get; set; }
    public string ShaderScope { get; set; } = "game";     // WinGlass's Input: game (the game's window), global (Desktop)
    public string ShaderDisplay { get; set; } = "";         // Desktop: the screen (\\.\DISPLAYn); empty: the primary one
    public string ShaderCrop { get; set; } = "0 0 0 0";     // Crop: left top right bottom, not for the desktop
    public string ShaderArea { get; set; } = "0 0 0 0";     // Lock Current Area: only kept for the profile, over the whole screen it has no use
    public bool ShaderCursor { get; set; }                  // Capture Cursor
    public bool ShaderDpi { get; set; }                     // Adjust for DPI Scale
    // WinGlass's Output menu.
    public string ShaderMode { get; set; } = "";            // glass, clone; empty: what WinGlass starts the input with
    public bool ShaderSolid { get; set; } = true;           // Window: Solid. Kept for the profile; over a game it is always click-through
    public bool ShaderFlipH { get; set; }
    public bool ShaderFlipV { get; set; }
    public bool ShaderVertical { get; set; }                // Orientation
    public string ShaderScale { get; set; } = "";           // Free or percent; empty: Free, on the desktop 100
    public bool ShaderRetain { get; set; }                  // Scale > Retain, from the profile
    public string ShaderAspect { get; set; } = "1";         // Aspect Ratio Correction (pixel height); 0: Stretch
    public bool ShaderKeepAwake { get; set; }               // Keep PC Awake
    public int ShaderKeyActive { get; set; }                // Global Hotkeys > Shader Active: Windows' modifiers * 256 + key, 0: none
    public string ShaderPreset { get; set; } = "crt/newpixie-crt"; // category/name; this, the pixel size and the filter are WinGlass's defaults
    public string ShaderSource { get; set; } = "manual";   // native (pixel size 1), 240p, 480p, 144p, 160p, 192p, manual
    public string ShaderPixelSize { get; set; } = "3";     // manual pixel size 1–20
    public bool ShaderBilinear { get; set; } = true;       // average each source pixel when scaling down
    // WinGlass's presentation options (its "Advanced" and "FPS" menus), with WinGlass's defaults; changing one restarts
    // the shader.
    public bool ShaderFlipMode { get; set; }
    public bool ShaderTearing { get; set; }
    public bool ShaderMaxCaptureRate { get; set; }
    public bool ShaderHdr { get; set; }
    public string ShaderFps { get; set; } = "1";            // 1 = 100% (VSync), n = 1/n
    public Dictionary<string, double> ShaderParams { get; set; } = []; // changed parameters of the current preset; "#2-NAME": only in pass 2

    /// <summary>The FPS limit in frames per second; at its maximum (the default) the refresh rate of the window's monitor, as on SteamOS.</summary>
    public int FpsLimitFor(IntPtr window) =>
        int.TryParse(FpsLimit, out var fps) && fps > 0 ? fps : global::Sidebar.FrameGen.Presenter.RefreshRate(window);

    /// <summary>Live Meter's size as it counts them itself: 0 small, 1 medium, 2 large.</summary>
    [JsonIgnore] public int LiveMeterSize => OverlayLiveMeterSize switch { "1" => 0, "3" => 2, _ => 1 };

    public PanelSettings Clone()
    {
        var copy = (PanelSettings)MemberwiseClone();
        copy.ShaderParams = new Dictionary<string, double>(ShaderParams);
        return copy;
    }

    /// <summary>
    /// Sets one value by the key the UI uses. Returns false for unknown keys or values.
    /// The shader (WinGlass) and the Lossless Scaling engine (Frame Gen, scaling) each capture the game window and show
    /// it in a window of their own, so they cannot be stacked: turning one on turns the other off.
    /// </summary>
    public bool TrySet(string key, JsonElement value)
    {
        if (!TrySetValue(key, value)) return false;
        // What is already running wins: turning on the second one is refused (it stays off) until the first is off.
        if (key == "shader" && Shader && LsEnabled) Shader = false;
        if (key == "lsEnabled" && LsEnabled && Shader) LsEnabled = false;
        return true;
    }

    private bool TrySetValue(string key, JsonElement value)
    {
        switch (key)
        {
            case "overlay" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "0", "1", "2", "3", "4"):
                Overlay = value.GetString()!; return true;
            case "fpsLimitOn" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                FpsLimitOn = value.GetBoolean(); return true;
            case "tdpOn" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                TdpOn = value.GetBoolean(); return true;
            case "tdpWatts" when value.ValueKind == JsonValueKind.String && InRange(value.GetString(), 1, 100):
                TdpWatts = value.GetString()!; return true;
            case "overlayEngine" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "ltmh", "rtss"):
                OverlayEngine = value.GetString()!; return true;
            case "overlayMode" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "games", "always"):
                OverlayMode = value.GetString()!; return true;
            case "overlayOnePct" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                OverlayOnePct = value.GetBoolean(); return true;
            case "overlayGeneratedFrames" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                OverlayGeneratedFrames = value.GetBoolean(); return true;
            case "overlayLiveMeter" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                OverlayLiveMeter = value.GetBoolean(); return true;
            case "overlayLiveMeterSize" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "1", "2", "3"):
                OverlayLiveMeterSize = value.GetString()!; return true;
            case "overlaySmoothLs" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                OverlaySmoothLs = value.GetBoolean(); return true;
            case "overlaySize" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "linux", "screen"):
                OverlaySize = value.GetString()!; return true;
            case "fpsLimit" when value.ValueKind == JsonValueKind.String && (value.GetString() == "0" || InRange(value.GetString(), 10, 1000)):
                FpsLimit = value.GetString()!; return true;
            case "frameGen" when value.ValueKind == JsonValueKind.String &&
                (Allowed(value.GetString(), "off", "fractional", "adaptive") || (value.GetString()!.StartsWith('x') && InRange(value.GetString()![1..], 2, 20))):
                FrameGen = value.GetString()!; return true;
            case "lsEnabled" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                LsEnabled = value.GetBoolean(); return true;
            case "fgModel" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "3.1", "4.0"):
                FgModel = value.GetString()!; return true;
            case "fgFraction" when value.ValueKind == JsonValueKind.String && Decimal(value.GetString(), 1.1, 10):
                FgFraction = Norm(value.GetString()!); return true;
            case "fgQueue" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "0", "1", "2"):
                FgQueue = value.GetString()!; return true;
            case "cursorClip" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                CursorClip = value.GetBoolean(); return true;
            case "cursorSpeed" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                CursorSpeed = value.GetBoolean(); return true;
            case "cursorHide" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                CursorHide = value.GetBoolean(); return true;
            case "cursorScale" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                CursorScale = value.GetBoolean(); return true;
            case "cropLeft" when value.ValueKind == JsonValueKind.String && InRange(value.GetString(), 0, 4000):
                CropLeft = value.GetString()!; return true;
            case "cropTop" when value.ValueKind == JsonValueKind.String && InRange(value.GetString(), 0, 4000):
                CropTop = value.GetString()!; return true;
            case "cropRight" when value.ValueKind == JsonValueKind.String && InRange(value.GetString(), 0, 4000):
                CropRight = value.GetString()!; return true;
            case "cropBottom" when value.ValueKind == JsonValueKind.String && InRange(value.GetString(), 0, 4000):
                CropBottom = value.GetString()!; return true;
            case "scaleStart" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "auto", "manual"):
                ScaleStart = value.GetString()!; return true;
            case "scaleMode" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "auto", "custom"):
                ScaleMode = value.GetString()!; return true;
            case "scaleFactor" when value.ValueKind == JsonValueKind.String && Decimal(value.GetString(), 1, 10):
                ScaleFactor = Norm(value.GetString()!); return true;
            case "scaleResize" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ScaleResize = value.GetBoolean(); return true;
            case "fgHdr" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                FgHdr = value.GetBoolean(); return true;
            case "fgGsync" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                FgGsync = value.GetBoolean(); return true;
            case "fgDrawFps" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                FgDrawFps = value.GetBoolean(); return true;
            case "fgGpu" when value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 128:
                FgGpu = value.GetString()!; return true;
            case "fgDisplay" when value.ValueKind == JsonValueKind.String && (value.GetString() == "" || value.GetString()!.StartsWith(@"\\.\DISPLAY")):
                FgDisplay = value.GetString()!; return true;
            case "fgMultiDisplay" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                FgMultiDisplay = value.GetBoolean(); return true;
            case "fgTarget" when value.ValueKind == JsonValueKind.String && (value.GetString() == "0" || InRange(value.GetString(), 30, 1000)):
                FgTarget = value.GetString()!; return true;
            case "fgCapture" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "wgc", "dxgi"):
                FgCapture = value.GetString()!; return true;
            case "fgSync" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "off", "default", "vsync", "vsync2", "vsync3"):
                FgSync = value.GetString()!; return true;
            case "fgLatency" when value.ValueKind == JsonValueKind.String && InRange(value.GetString(), 1, 10):
                FgLatency = value.GetString()!; return true;
            case "scaling" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), global::Sidebar.FrameGen.Scaler.Methods):
                Scaling = value.GetString()!; return true;
            case "scaleSharpness" when value.ValueKind == JsonValueKind.String && InRange(value.GetString(), 0, 10):
                ScaleSharpness = value.GetString()!; return true;
            case "scaleFit" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "fit", "stretch"):
                ScaleFit = value.GetString()!; return true;
            case "ls1Performance" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                Ls1Performance = value.GetBoolean(); return true;
            case "swapSideRear" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                SwapSideRear = value.GetBoolean(); return true;
            case "surroundMap" when value.ValueKind == JsonValueKind.String && (value.GetString() == "" || SurroundEngine.ParseMap(value.GetString()) is not null):
                SurroundMap = value.GetString()!; return true;
            case "surroundMap51" when value.ValueKind == JsonValueKind.String && (value.GetString() == "" || SurroundEngine.ParseMap(value.GetString(), 6) is not null):
                SurroundMap51 = value.GetString()!; return true;
            case "surroundMapStereo" when value.ValueKind == JsonValueKind.String && (value.GetString() == "" || SurroundEngine.ParseMap(value.GetString(), 2) is not null):
                SurroundMapStereo = value.GetString()!; return true;
            case "fgPerformance" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                FgPerformance = value.GetBoolean(); return true;
            case "flowScale" when value.ValueKind == JsonValueKind.String && InRange(value.GetString(), 25, 100):
                FlowScale = value.GetString()!; return true;
            // passthrough: Normal through an ASIO output (Hi-Fi Cable in stereo, unchanged to the interface).
            case "surroundMode" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "headphones", "speakers51", "speakers71", "passthrough"):
                SurroundMode = value.GetString()!;
                if (SurroundMode.StartsWith("speakers")) SurroundLayout = SurroundMode == "speakers51" ? "5.1" : "7.1";
                return true;
            case "surroundDevice" when value.ValueKind == JsonValueKind.String && IsDeviceName(value.GetString()):
                SurroundDevice = value.GetString()!; return true;
            case "surroundAsio" when value.ValueKind == JsonValueKind.String && IsDeviceName(value.GetString()):
                SurroundAsio = value.GetString()!; return true;
            case "speakerOrder" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "standard", "straight"):
                SpeakerOrder = value.GetString()!; return true;
            case "surroundRoom" when value.ValueKind == JsonValueKind.String && IsRoomId(value.GetString()):
                SurroundRoom = value.GetString()!; return true;
            case "surroundGain" when value.ValueKind == JsonValueKind.String &&
                int.TryParse(value.GetString(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var gainDb) && gainDb is >= -48 and <= 0:
                SurroundGain = value.GetString()!; return true;
            case "shaderPreset" when value.ValueKind == JsonValueKind.String && IsPresetId(value.GetString()):
                // Parameters belong to one preset: another preset starts with its own defaults (as in Decky Glass).
                if (ShaderPreset != value.GetString()) ShaderParams = [];
                ShaderPreset = value.GetString()!; return true;
            case "shaderSource" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "native", "240p", "480p", "144p", "160p", "192p", "manual"):
                ShaderSource = value.GetString()!; return true;
            case "shaderPixelSize" when value.ValueKind == JsonValueKind.String &&
                double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var px) && px >= 1 && px <= 20:
                ShaderPixelSize = px.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture); return true;
            case "shaderScope" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "game", "global"):
                if (ShaderScope != value.GetString()) { ShaderScope = value.GetString()!; ShaderProfile.InputChanged(this); }
                return true;
            case "shaderDisplay" when value.ValueKind == JsonValueKind.String && IsDisplayName(value.GetString()):
                ShaderDisplay = value.GetString()!; return true;
            case "shaderCrop" when value.ValueKind == JsonValueKind.String && ShaderProfile.Rect(value.GetString()) is { } crop && crop.All(c => c is >= 0 and <= 10000):
                ShaderCrop = string.Join(' ', crop); return true;
            case "shaderCursor" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ShaderCursor = value.GetBoolean(); return true;
            case "shaderDpi" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ShaderDpi = value.GetBoolean(); return true;
            case "shaderMode" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), "glass", "clone"):
                ShaderMode = value.GetString()!; return true;
            case "shaderFlipH" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ShaderFlipH = value.GetBoolean(); return true;
            case "shaderFlipV" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ShaderFlipV = value.GetBoolean(); return true;
            case "shaderVertical" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ShaderVertical = value.GetBoolean(); return true;
            // As in WinGlass, a fixed scale and Stretch exclude each other: the one chosen last counts.
            case "shaderScale" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), ShaderProfile.Scales):
                ShaderScale = value.GetString()!;
                if (ShaderScale != "Free" && ShaderAspect == "0") ShaderAspect = "1";
                return true;
            case "shaderAspect" when value.ValueKind == JsonValueKind.String &&
                double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ar) && ar is >= 0 and <= 20:
                ShaderAspect = value.GetString() == "2.0" ? "2.0" : ShaderProfile.Num(ar);
                if (ShaderAspect == "0") ShaderScale = "Free";
                return true;
            case "shaderKeepAwake" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ShaderKeepAwake = value.GetBoolean(); return true;
            case "shaderKeyActive" when IsKey(value, out var hot):
                ShaderKeyActive = hot; return true;
            case "shaderBilinear" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ShaderBilinear = value.GetBoolean(); return true;
            case "shaderFlipMode" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ShaderFlipMode = value.GetBoolean(); return true;
            case "shaderTearing" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ShaderTearing = value.GetBoolean(); return true;
            case "shaderMaxCaptureRate" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ShaderMaxCaptureRate = value.GetBoolean(); return true;
            case "shaderHdr" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                ShaderHdr = value.GetBoolean(); return true;
            case "shaderFps" when value.ValueKind == JsonValueKind.String && Allowed(value.GetString(), ShaderProfile.Fps):
                ShaderFps = value.GetString()!; return true;
            case "shaderParam" when value.ValueKind == JsonValueKind.Object &&
                value.TryGetProperty("name", out var pn) && pn.ValueKind == JsonValueKind.String &&
                value.TryGetProperty("value", out var pv) && pv.ValueKind == JsonValueKind.Number:
            {
                var known = ShaderEngine.Parameters(ShaderPreset).FirstOrDefault(p => p.Name == pn.GetString());
                if (known is null) return false;
                var v = Math.Clamp(pv.GetDouble(), known.Min, known.Max);
                // One slider for all passes: a value of its own that a loaded profile gave one of them ends here.
                ShaderParams = ShaderParams.Where(x => !x.Key.StartsWith('#') || ShaderProfile.ParamName(x.Key) != known.Name).ToDictionary(x => x.Key, x => x.Value);
                if (Math.Abs(v - known.Default) < 1e-9) ShaderParams.Remove(known.Name); else ShaderParams[known.Name] = v;
                return true;
            }
            case "shaderParamsReset":
                ShaderParams = []; return true;
            case "surround" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                Surround = value.GetBoolean(); return true;
            case "shader" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                Shader = value.GetBoolean(); return true;
            default:
                return false;
        }
    }

    private static bool IsLine(string? v) => v is { Length: <= 512 } && !v.Any(char.IsControl);
    private static bool IsDisplayName(string? v) => v == "" || (IsLine(v) && v!.StartsWith(@"\\.\DISPLAY"));
    private static bool IsKey(JsonElement v, out int key) { key = 0; return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out key) && key is >= 0 and < 4096; }

    /// <summary>"category/name" of a WinGlass preset; the engine checks that it exists.</summary>
    private static bool IsPresetId(string? v) =>
        ShaderImports.IsId(v) || v is { Length: > 2 and < 300 } && v.Contains('/') && !v.Any(c => c is '"' or '\\' or '\r' or '\n' or '\0');

    private static bool IsRoomId(string? v)
    {
        if (string.IsNullOrWhiteSpace(v) || v.Length > 200) return false;
        var name = v.StartsWith("hesuvi:") ? v["hesuvi:".Length..] : v.StartsWith("own:") ? v["own:".Length..] : v;
        return name.Length > 0 && System.IO.Path.GetFileName(name) == name;
    }

    /// <summary>A Windows device id or an ASIO driver name (empty: Sidebar picks).</summary>
    private static bool IsDeviceName(string? v) => v is not null && v.Length <= 300 && !v.Any(char.IsControl);

    private static bool Allowed(string? v, params string[] options) => v is not null && options.Contains(v);

    private static bool Decimal(string? v, double min, double max) =>
        double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= min - 1e-9 && n <= max + 1e-9;

    private static string Norm(string v) =>
        double.Parse(v, System.Globalization.CultureInfo.InvariantCulture).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private static bool InRange(string? v, int min, int max) =>
        int.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= min && n <= max && n.ToString() == v;
}

public sealed class GameProfile
{
    public bool UsePerGame { get; set; }
    public PanelSettings Settings { get; set; } = new();
}

/// <summary>Stores the global profile and one profile per game executable in profiles.json.</summary>
public sealed class ProfileStore
{
    private sealed class FileModel
    {
        public int Version { get; set; } = 11;
        public PanelSettings Global { get; set; } = new();
        public Dictionary<string, GameProfile> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        // Programs the overlay never shows in (for every overlay engine), by file name.
        public List<string> OverlayHidden { get; set; } = new();
        // Games Lossless Scaling could not scale, by file name: off for them until the user switches it on again.
        public List<string> CouldNotScale { get; set; } = new();
        // Shortcut for "Reset 1% low", the same for every game: modifiers (MOD_...) and virtual key; key 0: none.
        public uint ResetPctModifiers { get; set; }
        public uint ResetPctKey { get; set; }
        // The keys that open the panel (virtual key codes, the last one is pressed while the others are held); null: the default.
        public uint[]? PanelKeys { get; set; }
        public int? PadButtons { get; set; } // the controller buttons that open it (PadChord); 0: none, null: the default
        public bool XboxTwiceOpens { get; set; } // the Xbox button pressed twice opens it, too: only if switched on
        public string Look { get; set; } = "vapor"; // the panel's colours, the same for every game
    }

    public int PadButtons
    {
        get => _model.PadButtons is { } chord && PadChord.Allowed(chord) ? chord : PadChord.Default;
        set { if (!PadChord.Allowed(value)) return; _model.PadButtons = value == PadChord.Default ? null : value; Save(); }
    }

    public bool XboxTwice { get => _model.XboxTwiceOpens; set { _model.XboxTwiceOpens = value; Save(); } }

    public uint[] PanelKeys
    {
        get => KeyChord.Allowed(_model.PanelKeys) ? _model.PanelKeys! : KeyChord.Default;
        set { if (!KeyChord.Allowed(value)) return; _model.PanelKeys = value.SequenceEqual(KeyChord.Default) ? null : value; Save(); }
    }

    /// <summary>The panel's colours: vapor (blue), box (green), cube (violet).</summary>
    public static readonly string[] Looks = ["vapor", "box", "cube"];
    public string Look
    {
        get => Looks.Contains(_model.Look) ? _model.Look : Looks[0];
        set { if (!Looks.Contains(value)) return; _model.Look = value; Save(); }
    }

    public (uint Modifiers, uint Key) ResetPctShortcut
    {
        get => (_model.ResetPctModifiers, _model.ResetPctKey);
        set { (_model.ResetPctModifiers, _model.ResetPctKey) = value; Save(); }
    }

    private readonly object _scalingGate = new();
    public bool ScalingIsOff(string? exe)
    {
        lock (_scalingGate) return exe is not null && (_model.CouldNotScale ??= new()).Contains(exe, StringComparer.OrdinalIgnoreCase);
    }
    public void SetScalingOff(string exe, bool off)
    {
        lock (_scalingGate)
        {
            if (ScalingIsOff(exe) == off) return;
            if (off) _model.CouldNotScale.Add(exe);
            else _model.CouldNotScale.RemoveAll(e => string.Equals(e, exe, StringComparison.OrdinalIgnoreCase));
        }
        Log.Info($"[lossless] {(off ? "off" : "on again")} for {exe}");
        Save();
    }

    public IReadOnlyList<string> OverlayHidden => _model.OverlayHidden ??= new();

    public void SetOverlayHidden(string exe, bool hidden)
    {
        var list = _model.OverlayHidden ??= new();
        list.RemoveAll(e => string.Equals(e, exe, StringComparison.OrdinalIgnoreCase));
        if (hidden) list.Add(exe);
        list.Sort(StringComparer.OrdinalIgnoreCase);
        Save();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly string _path = Path.Combine(AppPaths.DataDir, "profiles.json");
    private FileModel _model = new();

    public ProfileStore() => Load();

    public bool UsesPerGame(string? exe) =>
        exe is not null && _model.Games.TryGetValue(exe, out var g) && g.UsePerGame;

    /// <summary>The settings that apply to this game: its own profile if switched on, otherwise the global one.</summary>
    public PanelSettings Effective(string? exe) =>
        exe is not null && _model.Games.TryGetValue(exe, out var g) && g.UsePerGame ? g.Settings : _model.Global;

    public void SetPerGame(string exe, bool on)
    {
        if (!_model.Games.TryGetValue(exe, out var g))
        {
            // A new per-game profile starts as a copy of the global one, so nothing jumps when it is switched on.
            g = new GameProfile { Settings = _model.Global.Clone() };
            _model.Games[exe] = g;
        }
        g.UsePerGame = on;
        Save();
    }

    /// <summary>The sound output and its mode are the same everywhere: they depend on what is connected, not on the game.</summary>
    private static bool Shared(string key) => key is "surround" or "surroundMode" or "surroundDevice" or "surroundAsio";

    /// <summary>Gives every per-game profile the global sound output and mode (room and side/rear swap stay per game).</summary>
    private static void ShareOutput(FileModel model)
    {
        foreach (var settings in model.Games.Values.Select(g => g.Settings))
        {
            if (settings is null) continue;
            settings.Surround = model.Global.Surround;
            settings.SurroundMode = model.Global.SurroundMode;
            settings.SurroundDevice = model.Global.SurroundDevice;
            settings.SurroundAsio = model.Global.SurroundAsio;
            settings.SurroundLayout = model.Global.SurroundLayout;
        }
    }

    public bool TrySet(string? exe, string key, JsonElement value)
    {
        bool ok;
        if (Shared(key))
        {
            ok = _model.Global.TrySet(key, value);
            if (ok) ShareOutput(_model);
        }
        else ok = Effective(exe).TrySet(key, value);
        if (ok) Save();
        return ok;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var loaded = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(_path), JsonOptions);
            if (loaded is null) return;
            loaded.Games = new Dictionary<string, GameProfile>(loaded.Games, StringComparer.OrdinalIgnoreCase);
            ShareOutput(loaded);
            if (loaded.Version < 2)
            {
                // Version 2: Lossless Scaling's cursor options are on by default (clip, speed, hide, scale), so a click
                // on the scaled picture never lands on the small game window's border or on the desktop.
                foreach (var settings in new[] { loaded.Global }.Concat(loaded.Games.Values.Select(g => g.Settings)))
                    if (settings is not null)
                    {
                        settings.CursorClip = settings.CursorSpeed = settings.CursorHide = settings.CursorScale = true;
                    }
            }
            if (loaded.Version < 3)
            {
                // Version 3: the Lossless Scaling switch. Whoever had Frame Gen or scaling on keeps it on.
                foreach (var settings in new[] { loaded.Global }.Concat(loaded.Games.Values.Select(g => g.Settings)))
                    if (settings is not null) settings.LsEnabled = settings.FrameGen != "off" || settings.Scaling != "none";
            }
            if (loaded.Version < 4)
            {
                // Version 4: Overlay and FPS limit get switches of their own; their values stay while they are off.
                foreach (var settings in new[] { loaded.Global }.Concat(loaded.Games.Values.Select(g => g.Settings)))
                {
                    if (settings is null) continue;
                    settings.OldOverlayOn = settings.Overlay != "off";
                    if (settings.Overlay == "off") settings.Overlay = "1";
                    settings.FpsLimitOn = settings.FpsLimit != "off";
                    if (settings.FpsLimit == "off") settings.FpsLimit = "0";
                }
            }
            if (loaded.Version < 5)
            {
                // Version 5: "Hide cursor" is off by default: a hidden pointer that Windows did not give back was
                // gone until a restart, and the pointer drawn into the scaled picture is enough.
                foreach (var settings in new[] { loaded.Global }.Concat(loaded.Games.Values.Select(g => g.Settings)))
                    if (settings is not null) settings.CursorHide = false;
            }
            if (loaded.Version < 6)
            {
                // Version 6: "Hide cursor" is on again by default, as in Lossless Scaling (1.0.8 turned it off;
                // the real fix was giving the pointers back whenever the engine ends).
                foreach (var settings in new[] { loaded.Global }.Concat(loaded.Games.Values.Select(g => g.Settings)))
                    if (settings is not null) settings.CursorHide = true;
            }
            if (loaded.Version < 7)
            {
                // Version 7: no "Channel order" any more - the plain order 1 to 8 is the side/rear swap. Who had it
                // for 7.1 speakers gets the swap switched instead (same result).
                foreach (var settings in new[] { loaded.Global }.Concat(loaded.Games.Values.Select(g => g.Settings)))
                    if (settings is not null && settings.SpeakerOrder == "straight")
                    {
                        if (settings.SurroundMode == "speakers71") settings.SwapSideRear = !settings.SwapSideRear;
                        settings.SpeakerOrder = "standard";
                    }
            }
            if (loaded.Version < 8)
            {
                // Version 8: the Sound page has an Output per profile (Normal, Virtual Surround, Real Surround). Older
                // profiles had none, so surround goes off once everywhere (global and every per-game profile) and is
                // set again with the new Output; nothing else in the profiles changes.
                var on = 0;
                foreach (var settings in new[] { loaded.Global }.Concat(loaded.Games.Values.Select(g => g.Settings)))
                    if (settings is not null && settings.Surround) { settings.Surround = false; on++; }
                if (on > 0) Log.Info($"[profiles] surround turned off in {on} profile(s) for the new Output setting");
            }
            if (loaded.Version < 9)
            {
                // Version 9: the overlay has no switch any more. Where it was off it is at level 0 now, without Live Meter.
                foreach (var settings in new[] { loaded.Global }.Concat(loaded.Games.Values.Select(g => g.Settings)))
                {
                    if (settings is null) continue;
                    if (settings.OldOverlayOn != true) { settings.Overlay = "0"; settings.OverlayLiveMeter = false; }
                    settings.OldOverlayOn = null;
                }
            }
            if (loaded.Version < 10)
            {
                // Version 10: "Show generated frames" is on by default.
                foreach (var settings in new[] { loaded.Global }.Concat(loaded.Games.Values.Select(g => g.Settings)))
                    if (settings is not null) settings.OverlayGeneratedFrames = true;
            }
            if (loaded.Version < 11)
            {
                // Version 11: the shader's input is the game by default, no longer the desktop. Where a shader is on,
                // its input stays as it is.
                foreach (var settings in new[] { loaded.Global }.Concat(loaded.Games.Values.Select(g => g.Settings)))
                    if (settings is { Shader: false, ShaderScope: "global" }) { settings.ShaderScope = "game"; ShaderProfile.InputChanged(settings); }
                loaded.Version = 11;
                _model = loaded;
                Save();
                return;
            }
            _model = loaded;
        }
        catch (Exception ex)
        {
            // A broken file is kept aside instead of being overwritten silently.
            Log.Error("profiles.json could not be read, starting with defaults", ex);
            try { File.Copy(_path, _path + ".broken", overwrite: true); } catch { }
        }
    }

    /// <summary>"Reset all settings": the global settings back to their defaults and every per-game profile deleted.</summary>
    public void ResetAll()
    {
        var games = _model.Games.Count;
        _model = new FileModel();
        Save();
        Log.Info($"[profiles] all settings reset ({games} per-game profiles deleted)");
    }

    /// <summary>
    /// Resets one plugin: its settings go back to their defaults in the global profile and in every per-game profile;
    /// the other plugins' settings stay as they are.
    /// </summary>
    public void ResetPlugin(string plugin)
    {
        Func<string, bool>? belongs = plugin switch
        {
            "overlay" => n => n.StartsWith("Overlay"),
            "fps" => n => n.StartsWith("FpsLimit"),
            "tdp" => n => n.StartsWith("Tdp"),
            "lossless" => LosslessSetting,
            "shader" => n => n.StartsWith("Shader"),
            "sound" => n => n.StartsWith("Surround") || n is "SwapSideRear" or "SpeakerOrder",
            _ => null,
        };
        if (belongs is null) return;
        if (plugin == "overlay") _model.ResetPctModifiers = _model.ResetPctKey = 0;
        var defaults = new PanelSettings();
        var props = typeof(PanelSettings).GetProperties().Where(p => p.CanRead && p.CanWrite && belongs(p.Name)).ToList();
        var all = new[] { _model.Global }.Concat(_model.Games.Values.Select(g => g.Settings)).Where(x => x is not null);
        foreach (var settings in all)
            foreach (var prop in props)
            {
                var value = prop.GetValue(defaults);
                // Collections are copied, so profiles never share one.
                if (value is Dictionary<string, double> d) value = new Dictionary<string, double>(d);
                prop.SetValue(settings, value);
            }
        Save();
        Log.Info($"[profiles] {plugin} reset ({string.Join(", ", props.Select(p => p.Name))})");
    }

    private static bool LosslessSetting(string n) =>
        n is "FrameGen" or "LsEnabled" or "FlowScale" or "Scaling" or "Ls1Performance"
        || n.StartsWith("Fg") || n.StartsWith("Cursor") || n.StartsWith("Crop") || n.StartsWith("Scale");

    /// <summary>Loads a WinGlass profile into the current settings (the game's own if it has per-game settings). Returns what is wrong, or null.</summary>
    internal string? LoadShaderProfile(string? exe, string text, ShaderInputs inputs)
    {
        var problem = ShaderProfile.Read(Effective(exe), text, id => ShaderEngine.Presets.Any(p => p.Category + "/" + p.Name == id), ShaderEngine.Parameters, inputs);
        if (problem is null) Save();
        return problem;
    }

    private void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_model, JsonOptions));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error("profiles.json could not be saved", ex);
        }
    }
}
