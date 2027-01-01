// Sidebar UI. Renders the pages, handles mouse, keyboard and controller navigation,
// and talks to the app through window.chrome.webview messages.
"use strict";

const host = window.chrome && window.chrome.webview ? window.chrome.webview : null;
const send = (msg) => { if (host) host.postMessage(msg); else console.log("send", msg); };

// Xbox mode: Windows gives the controller to this page, not to the app, while the panel is in front. The page only passes
// on what is pressed (in XInput's bits, left stick as D-pad); the app does the rest, as with every other controller input.
const PAD_BITS = { 0: 0x1000, 1: 0x2000, 2: 0x4000, 3: 0x8000, 4: 0x100, 5: 0x200, 8: 0x20, 9: 0x10, 10: 0x40, 11: 0x80, 12: 1, 13: 2, 14: 4, 15: 8 };
let padTimer = 0, padLast = 0, padSent = 0, sticksLast = "";
function readPad() {
  let bits = 0, only = 0;
  const sticks = [0, 0, 0, 0, 0, 0]; // both sticks and the triggers, for Desktop Mode
  for (const pad of navigator.getGamepads()) {
    if (!pad || pad.mapping !== "standard" || /vendor: 054c/i.test(pad.id)) continue; // PlayStation controllers are read by the app
    for (const i in PAD_BITS) if (pad.buttons[i] && pad.buttons[i].pressed) { bits |= PAD_BITS[i]; only |= PAD_BITS[i]; }
    for (let i = 0; i < 6; i++) {
      const v = i < 4 ? pad.axes[i] || 0 : (pad.buttons[i + 2] || {}).value || 0;
      if (Math.abs(v) > Math.abs(sticks[i])) sticks[i] = Math.round(v * 1000) / 1000;
    }
    const [x, y] = pad.axes;
    if (y < -0.5) bits |= 1; else if (y > 0.5) bits |= 2;
    if (x < -0.5) bits |= 4; else if (x > 0.5) bits |= 8;
  }
  const now = performance.now();
  const at = sticks.join();
  if (bits === padLast && at === sticksLast && !(bits && now - padSent > 100)) return;
  padLast = bits; sticksLast = at; padSent = now;
  send({ type: "pad", buttons: bits, only, sticks });
}
function watchPad(on) {
  clearInterval(padTimer);
  padTimer = on && navigator.getGamepads ? setInterval(readPad, 16) : 0;
  padLast = 0; sticksLast = "";
}

let state = {
  game: null,
  perGame: false,
  settings: { lsEnabled: false, fgFraction: "2.5", fgQueue: "0", cursorClip: true, cursorSpeed: false, cursorHide: false, cursorScale: false,
    cropLeft: "0", cropTop: "0", cropRight: "0", cropBottom: "0", scaleMode: "auto", scaleStart: "auto", scaleFactor: "1.5", scaleResize: false,
    fgHdr: false, fgGsync: true, fgDrawFps: true, fgGpu: "", fgDisplay: "", fgMultiDisplay: false, overlay: "0", overlaySize: "linux", overlayMode: "games", overlayOnePct: false, overlayLiveMeter: false, overlayLiveMeterSize: "2", overlayGeneratedFrames: true, overlayEngine: "rtss", fpsLimitOn: false, fpsLimit: "0", tdpOn: false, tdpWatts: "0", frameGen: "off", fgTarget: "0", flowScale: "100", fgPerformance: false,
    fgCapture: "wgc", fgSync: "default", fgLatency: "3", scaling: "none", scaleSharpness: "5", scaleFit: "fit", ls1Performance: false, swapSideRear: false, surroundMap: "", surroundMap51: "", surroundMapStereo: "", surround: false, surroundMode: "headphones", surroundDevice: "", surroundAsio: "", surroundLayout: "7.1", shader: false, shaderScope: "game", shaderPreset: "crt/newpixie-crt", shaderSource: "manual", shaderPixelSize: "3", shaderBilinear: true, shaderFlipMode: false, shaderTearing: false, shaderMaxCaptureRate: false, shaderHdr: false, shaderFps: "1", shaderParams: {}, shaderDisplay: "", shaderCrop: "0 0 0 0", shaderCursor: false, shaderDpi: false, shaderMode: "", shaderFlipH: false, shaderFlipV: false, shaderVertical: false, shaderScale: "", shaderAspect: "1", shaderKeepAwake: false, shaderKeyActive: 0, speakerOrder: "standard", surroundRoom: "Studio Small - WDR Control Room 1", surroundGain: "0" },
  hotkey: "Insert",
  hotkeyNote: "",
  padShortcut: "View + Y",
  xboxTwice: false,
  padNote: "",
  look: "vapor",
  status: {},
  autostart: false,
  version: "",
  refreshRate: 60,
};
let meter = { names: [], levels: [] };
const METER_FLOOR_DB = -60;
const METER_RELEASE = 0.8; // per update (20 per second): Live Meter's 0.93 per frame at 60 frames per second
let page = "home";
let resetArmed = false; // "Reset all settings" asks for a second press
let focusIndex = 0; // the selected row; BACK_ARROW: the arrow at the top left
const BACK_ARROW = -1;

// The six plugins, as in Decky: each has a switch on the overview and a page of its own (LB / RB go through them).
const PLUGINS = ["overlay", "fps", "tdp", "lossless", "shader", "sound", "desktop"];
// The Shader plugin's submenus, divided as WinGlass's menu, and where "Back" goes from each.
const SUBMENUS = { shaderProcessing: "shader", shaderAdvanced: "shaderProcessing", shaderInput: "shader", shaderCrop: "shaderInput",
  shaderOutput: "shader", shaderLibrary: "shader", shaderBrowse: "shaderLibrary", shaderParameters: "shaderLibrary", shaderRecent: "shaderProcessing", shaderRecentImports: "shaderLibrary" };
const ALL_PAGES = ["home", ...PLUGINS, ...Object.keys(SUBMENUS), "overlayHidden", "autoeq", "channels", "settings", "setup"];
let shaderProfiles = { recent: [], error: "" }; // WinGlass's profiles (.sgp): the files used last
let shaderFavorites = [];     // WinGlass's "Personal Favorites"
let shaderQuery = "";         // search in the shader library
let snapshotNote = "";
let eqQuery = "";            // AutoEq search text
let eqResults = [];          // [{ name, source, path }]
let eqStatus = "";           // what the search or download says
let shaderList = [];
let shaderImports = [];          // the user's own shaders ("Imported/" + full path), the newest first
let shaderImport = { busy: false, error: "" };
let browsePath = null; // folder segments shown on the shader page
let components = [];
let switchingUntil = 0;  // right after switching surround Sidebar changes the Windows output itself: no warning meanwhile
let chainProblem = null; // the chain's formats differ (from the app, once a second while the panel is open)
let roomNote = ""; // result of the last HeSuVi import, shown under the import row
let output = { device: "", problem: null, fix: null, switching: false }; // the output check (as in Virtual Surround Host)
let shaderParams = { preset: null, items: [] }; // parameters of the current preset, from the app
let componentsTimer = null;

// Each row: kind "seg" (choose one), "switch" (on/off) or "action" (a button).
let cameFrom = {}; // the row a submenu was opened from: "Back" returns to it
function openSubmenu(p) { cameFrom[page] = focusIndex; openPage(p); }
function backTo(p) {
  openPage(p);
  focusIndex = Math.min(cameFrom[p] || 0, Math.max(0, current.length - 1));
  paintFocus();
}

function openPage(p) {
  if (locked(p)) p = "home";
  endPctCapture();
  closePicker();
  if (p === "shader" || p === "shaderParameters") send({ type: "shaderParams" });
  if (p === "shaderOutput") snapshotNote = "";
  if (p === "shaderProcessing" || p === "shaderRecent") { shaderProfiles.error = ""; send({ type: "shaderProfiles" }); }
  page = p;
  focusIndex = 0;
  render();
}

// The Sound page's mode: Normal (Windows plays as usual; through an ASIO output: "passthrough"), Virtual Surround
// (binaural), Real Surround (every channel to its own speaker: an ASIO interface, or a Windows device, then
// surroundAsio is "none").
function soundMode(s) {
  return !s.surround || s.surroundMode === "passthrough" ? "normal" : s.surroundMode === "headphones" ? "virtual" : "real";
}
function realOnWindows(s) { return s.surroundAsio === "none" && !!s.surroundDevice && !s.surroundDevice.startsWith("asio:"); }
// The output in use: an ASIO driver ("asio:Name") or a Windows device id.
function soundOutput(s) {
  if (soundMode(s) === "real" && realOnWindows(s)) return s.surroundDevice;
  if (soundMode(s) === "real") return "asio:" + (s.surroundAsio || state.asioDriver || (state.asioDrivers || [])[0] || "");
  return s.surroundDevice || "";
}
const MODE_NAMES = { normal: "Stereo", virtual: "Virtual Surround", real: "Real Surround" };

// The Output's name: the ASIO driver for Real Surround, else the Windows device.
function outputName(s) {
  if (soundOutput(s).startsWith("asio:")) return soundOutput(s).slice(5);
  const id = s.surroundDevice || (soundMode(s) === "virtual" ? state.headphonesDevice : null);
  const d = (state.headphoneDevices || []).find((x) => x.id === id);
  return d ? d.name : soundMode(s) === "normal" ? output.device : "";
}

function surroundSub(s) {
  const mode = soundMode(s);
  const name = outputName(s);
  return MODE_NAMES[mode] + (mode === "real" ? " " + (s.surroundMode === "speakers51" ? "5.1" : "7.1") : "") + (name ? " \u00b7 " + name : "");
}

function switchingNow() { return Date.now() < switchingUntil || output.switching; }

// The overlay has no switch: it is on with a level from 1 or with Live Meter.
function overlaySub(s) {
  const level = s.overlayEngine === "rtss" && s.overlay === "4" ? "3" : s.overlay;
  if (level === "0" && !s.overlayLiveMeter) return "Off";
  return (s.overlayEngine === "rtss" ? "RTSS \u00b7 " : "") +
    (level === "0" ? "Live Meter" : `Level ${level} \u00b7 ${OVERLAY_LEVEL_NOTES[level] || ""}${s.overlayLiveMeter ? " \u00b7 Live Meter" : ""}`);
}

// Why a plugin cannot do anything on this PC ("" if it can): then it is greyed out, says so and does not open. One that is
// still switched on opens, to switch it off.
function locked(p) {
  const s = state.settings;
  if (p === "overlay") return missing("rtss") && missing("overlay") ? NEEDS.rtss : "";
  if (p === "fps") return missing("rtss") && !s.fpsLimitOn ? NEEDS.rtss : "";
  if (p === "tdp") return !state.tdp ? "Asking the device \u2026" : !state.tdp.ok ? state.tdp.reason : "";
  if (p === "lossless") return missing("lossless") && !s.lsEnabled ? NEEDS.lossless : "";
  if (p === "shader") return missing("shader") && !s.shader ? "WinGlass is missing \u00b7 run Sidebar's setup again" : "";
  return ""; // Sound (choosing the output works without any other program) and Desktop Mode
}

function plugin(p, label, sub) {
  const reason = locked(p);
  return { kind: "plugin", page: p, label, sub: reason || sub, disabled: !!reason };
}

function tdpWatts(s) {
  const t = state.tdp || {};
  return Math.min(t.max || 30, Math.max(t.min || 5, parseInt(s.tdpWatts, 10) || t.own || 15));
}

function homeRows() {
  const s = state.settings;
  const ls = lsSwitchRow(s);
  return [
    { kind: "switch", id: "perGame", label: "Per-game profile",
      sub: state.game ? "Settings for this game only; the sound output stays the same everywhere" : "Open the panel over a game to use this",
      value: state.perGame, disabled: !state.game, set: (v) => send({ type: "perGame", value: v }) },
    { heading: "Plugins" },
    plugin("overlay", "Overlay", s.overlayEngine === "rtss" && missing("rtss") ? "RTSS is not installed \u00b7 choose the LT MangoHud engine" : overlaySub(s)),
    plugin("fps", "FPS limit", missing("rtss") ? NEEDS.rtss : (state.status || {}).fpsLimit || (s.fpsLimitOn ? `${fpsLimit(s)} fps` : "Off")),
    plugin("tdp", "TDP", (state.status || {}).tdp ? "\u26a0 " + state.status.tdp : s.tdpOn ? `${tdpWatts(s)} W` : "Off"),
    plugin("lossless", "Lossless Scaling", s.lsEnabled ? ls.sub : "Off"),
    plugin("shader", "Shader", s.shader ? shaderSub(s) : "Off"),
    plugin("sound", "Sound", missing("hificable") ? "Stereo only \u00b7 " + NEEDS.hificable : switchingNow() ? "Switching\u2026"
        : output.problem ? "\u26a0 " + (s.surround ? "Wrong Windows output" : "No sound: Windows plays to Hi-Fi Cable")
        : s.surround && (state.status || {}).surround ? "\u26a0 " + state.status.surround : surroundSub(s)),
    plugin("desktop", "Desktop Mode", (state.cursor || {}).on ? "The controller is the mouse" : "Off"),
    { heading: "Sidebar" },
    { kind: "action", id: "openSettings", label: "Settings \u203a", run: () => openPage("settings") },
    { kind: "action", id: "openSetupHome", label: "Check installed programs \u203a",
      run: () => { page = "setup"; focusIndex = 0; send({ type: "components" }); render(); } },
  ];
}

function soundRows() {
  const s = state.settings;
  const off = !s.surround;
  const mode = soundMode(s);
  const set = (key, value) => { state.settings[key] = value; send({ type: "set", key, value }); };
  const switching = () => { switchingUntil = Date.now() + 3000; setTimeout(render, 3100); };
  const name = outputName(s);
  const problem = (state.status || {}).surround; // e.g. the chosen output is not connected
  // Every output remembers the mode it was last used with: choosing it brings that mode back.
  const modes = state.outputModes || (state.outputModes = {});
  const remember = (output, m) => { if (!output || modes[output] === m) return; modes[output] = m; send({ type: "outputMode", output, mode: m }); };
  const deviceId = () => s.surroundDevice || (mode === "virtual" ? state.headphonesDevice
    : ((state.headphoneDevices || []).find((d) => d.name === output.device) || {}).id || state.headphonesDevice) || ((state.headphoneDevices || [])[0] || {}).id;
  const asioName = () => (s.surroundAsio !== "none" && s.surroundAsio) || state.asioDriver || (state.asioDrivers || [])[0];
  // Several settings in one message: Sidebar switches once, straight to the new output and mode.
  const setMany = (values) => {
    if (!Object.keys(values).length) return;
    Object.assign(state.settings, values);
    send({ type: "setMany", values });
  };
  // The settings a mode needs (nothing if it runs already).
  const modeValues = (v) => v === soundMode(s) ? {}
    : v === "normal" ? { surround: false }
    : { surroundMode: v === "virtual" ? "headphones" : s.surroundLayout === "5.1" ? "speakers51" : "speakers71", surround: true };
  const toMode = (v) => { if (v === soundMode(s)) return; switching(); setMany(modeValues(v)); };
  // The settings for a Windows device in a mode.
  const windowsModeValues = (m) => m === "normal" ? { surround: false }
    : m === "virtual" ? { surround: true, surroundMode: "headphones" }
    : { surround: true, surroundAsio: "none", surroundMode: m === "5.1" ? "speakers51" : "speakers71" };
  // The settings for an ASIO output in a mode ("normal", "virtual", "5.1", "7.1").
  const asioModeValues = (m) => m === "normal" ? { surround: true, surroundMode: "passthrough" }
    : m === "virtual" ? { surround: true, surroundMode: "headphones" }
    : { surround: true, surroundMode: m === "5.1" ? "speakers51" : "speakers71" };
  return [
    // Output: one list with the Windows devices (Normal, Virtual Surround) and the ASIO drivers (Real Surround).
    ...((() => {
      const devices = state.headphoneDevices || [];
      const asio = state.asioDrivers || [];
      if (!devices.length && !asio.length)
        return [{ kind: "info", label: "Output", sub: state.headphoneDevices == null ? "Looking for devices\u2026" : "No playback device found besides Hi-Fi Cable" }];
      const windowsValue = s.surroundDevice || (mode === "virtual" ? state.headphonesDevice
        : ((devices.find((d) => d.name === output.device) || {}).id || state.headphonesDevice)) || (devices[0] || {}).id;
      return [{ kind: "cycle", stack: true, id: "soundOutput", label: "Output",
        value: soundOutput(s).startsWith("asio:") ? soundOutput(s) : windowsValue,
        options: [...devices.map((d) => [d.id, d.name]), ...asio.map((a) => ["asio:" + a, a + " (ASIO)" + ((state.asioStopped || []).includes(a) ? " (STOPPED)" : "")])],
        set: (v) => {
          switching();
          if (v.startsWith("asio:"))
          {
            // An ASIO interface in its own mode (Normal if it never had one): Normal and Virtual Surround go to its
            // outputs 1 and 2 (stereo speakers or headphones), Real Surround to all of them.
            setMany({ surroundDevice: v, surroundAsio: v.slice(5), ...asioModeValues(modes[v] || "normal") });
          }
          else
          {
            // A Windows device: its own mode (Normal if it never had one).
            const next = modes[v] || "normal";
            setMany({ surroundDevice: v, ...windowsModeValues(next) });
          }
          render();
        } }];
    })()),
    { kind: "seg", id: "soundMode", label: "Mode", value: mode, disabled: missing("hificable") && off,
      options: [["normal", "Stereo"], ["virtual", "Virtual Surround"], ["real", "Real Surround"]],
      set: (v) => {
        if (v === mode) return;
        const out = soundOutput(s);
        if (out.startsWith("asio:"))
        {
          // The ASIO interface stays the output; only the mode changes.
          remember(out, v === "real" ? (s.surroundLayout === "5.1" ? "5.1" : "7.1") : v);
          switching();
          setMany({ surroundDevice: out, surroundAsio: out.slice(5), ...asioModeValues(v === "real" ? (s.surroundLayout === "5.1" ? "5.1" : "7.1") : v) });
        }
        else
        {
          // A Windows device stays the output, in every mode.
          const id = deviceId();
          const next = v === "real" ? (s.surroundLayout === "5.1" ? "5.1" : "7.1") : v;
          remember(id, next);
          if (v !== "real") toMode(v);
          else { switching(); setMany({ surroundDevice: id, ...windowsModeValues(next) }); }
        }
        render();
      } },
    ...(missing("hificable") ? [{ kind: "note", tone: "warn", text: NEEDS.hificable }] : []),
    // While Sidebar changes the Windows output itself: "Switching ...", never a warning.
    ...(switchingNow()
      ? [{ kind: "note", tone: "quiet", text: "Switching\u2026" }]
      : output.problem
      ? [{ kind: "action", id: "fixOutput", warn: true, label: (output.fix || "Fix") + " \u203a", sub: "\u26a0 " + output.problem,
          run: () => send({ type: "fixOutput" }) }]
      : !off && problem
      ? [{ kind: "note", tone: "warn", text: problem }]
      : mode === "normal" && s.surroundMode === "passthrough" && s.surround
      ? [{ kind: "note", tone: "info", text: `Windows shows Hi-Fi Cable Input as its output: Sidebar plays the sound unchanged in stereo through ${name || "the ASIO driver"} (outputs 1 and 2).` }]
      : mode === "virtual"
      ? [{ kind: "note", tone: "info", text: `Windows shows Hi-Fi Cable Input as its output: Sidebar takes the sound from there and plays it with surround on ${name || "the headphones"}.` }]
      : mode === "real"
      ? [{ kind: "note", tone: "info", text: `Windows shows Hi-Fi Cable Input as its output: Sidebar plays the sound as ${s.surroundMode === "speakers51" ? "5.1" : "7.1"} through ${name || "the ASIO driver"}.` }]
      : []),
    { kind: "meter" },
    { kind: "info", label: "Windows output", sub: output.device || "\u2026" },
    ...(mode === "virtual" && (state.rooms || []).length
      ? [{ kind: "cycle", id: "surroundRoom", label: "Room", value: s.surroundRoom, options: state.rooms.map((r) => [r.id, r.name]) }]
      : []),
    ...(mode === "virtual"
      ? [{ kind: "slider", id: "surroundGain", label: "Gain", sub: "Use this if the sound is distorted", min: -48, max: 0, step: 1,
          value: parseInt(s.surroundGain || "0", 10), toValue: String, format: (n) => n <= -48 ? "Mute" : n + " dB",
          live: (n) => send({ type: "gainLive", value: n }) }]
      : []),
    ...(mode === "real"
      ? [{ kind: "seg", id: "surroundMode", label: "Format", sub: "Sets Hi-Fi Cable in Windows to match", value: s.surroundMode,
          options: [["speakers51", "5.1"], ["speakers71", "7.1"]],
          set: (v) => {
            if (v === s.surroundMode) return;
            switching(); set("surroundMode", v);
            remember(soundOutput(s), v === "speakers51" ? "5.1" : "7.1");
            render();
          } }]
      : []),
    // 5.1 has one pair of surround channels: nothing to swap.
    ...(mode === "virtual" || (mode === "real" && s.surroundMode === "speakers71")
      // As in Virtual Surround Host: two buttons, each sets its routing (a second press changes nothing).
      ? [{ kind: "seg", id: "sideRear", label: "Side/Rear", sub: "Swap is for games that mix up the surround pairs",
          value: routingName(s), options: [["standard", "Standard"], ["swapped", "Swap"]],
          set: (v) => { if (v !== routingName(s)) setRouting(v === "swapped" ? SWAPPED_MAP : STANDARD_MAP); } }]
      : []),
    // Always there when the sound runs through Sidebar (Normal on a Windows device does not); every format has its own routing.
    ...(s.surround ? [{ kind: "action", id: "openChannels", label: "Channels \u203a", sub: ROUTING_TEXT[routingName(s)], run: () => openPage("channels") }] : []),
    // As in Virtual Surround Host: volume keys, headphone correction (AutoEq), auto-reconnect.
    { heading: "Output" },
    ...outputRows(off),
    // The chain's format (as in Virtual Surround Host): Hi-Fi Cable, Sidebar's surround and the headphones run with it.
    { heading: "Format of the chain" },
    ...formatRows(off),
    // Own HeSuVi presets (.wav, 7 or 14 channels): copied into Sidebar, listed as "Own · name". Importing works in every
    // mode and without an output: it only copies the files and chooses the room for Virtual Surround.
    { kind: "action", id: "importRooms", label: "Import HeSuVi preset \u203a",
      sub: roomNote || "A .wav from HeSuVi\u2019s hrir folder or any HeSuVi preset",
      run: () => { roomNote = ""; send({ type: "importRooms" }); } },
    ...(s.surroundMode === "headphones" && (s.surroundRoom || "").startsWith("own:")
      ? [{ kind: "action", id: "removeRoom", label: "Remove this preset", danger: true, disabled: off,
          run: () => send({ type: "removeRoom", value: s.surroundRoom }) }]
      : []),
  ];
}

// ---------- channel routing (7.1), as in Virtual Surround Host ----------
// For L, R, C, LFE, side L/R, rear L/R: the channel of Hi-Fi Cable (Windows' order: L R C LFE, rear pair, side pair).
// One routing: standard and swapped are the swap switch, everything else is custom.
const STANDARD_MAP = [0, 1, 2, 3, 6, 7, 4, 5], SWAPPED_MAP = [0, 1, 2, 3, 4, 5, 6, 7];
const SPEAKERS = ["Left", "Right", "Center", "Subwoofer (LFE)", "Side left", "Side right", "Rear left", "Rear right"];
const ROUTING_TEXT = { standard: "Standard channel routing", swapped: "Side/Rear swapped", custom: "Custom channel routing" };

// The setting of the current format, its speakers and its standard.
function mapFormat(s) {
  return s.surroundMode === "passthrough" ? { key: "surroundMapStereo", standard: [0, 1], name: "Stereo" }
    : s.surroundMode === "speakers51" ? { key: "surroundMap51", standard: [0, 1, 2, 3, 4, 5], name: "5.1" }
    : { key: "surroundMap", standard: STANDARD_MAP, name: "7.1" };
}
function routingOf(s) {
  const f = mapFormat(s);
  const m = (s[f.key] || "").split(",").map(Number);
  return m.length === f.standard.length ? m : f.key === "surroundMap" && s.swapSideRear ? SWAPPED_MAP : f.standard;
}
function routingName(s) {
  const f = mapFormat(s);
  return s[f.key] ? "custom" : f.key === "surroundMap" && s.swapSideRear ? "swapped" : "standard";
}
function setRouting(map) {
  const f = mapFormat(state.settings);
  if (f.key !== "surroundMap") {
    const own = map.join(",");
    const one = { [f.key]: own === f.standard.join(",") ? "" : own };
    Object.assign(state.settings, one);
    send({ type: "setMany", values: one });
    render();
    return;
  }
  const text = map.join(",");
  const swapped = text === SWAPPED_MAP.join(",");
  const values = { surroundMap: swapped || text === STANDARD_MAP.join(",") ? "" : text, swapSideRear: swapped };
  Object.assign(state.settings, values);
  send({ type: "setMany", values });
  render();
}
// The numbers follow the speakers (5/6 side, 7/8 rear), so the standard reads 1 to 8. Windows itself sends the rear pair
// first; that order only exists in the stored values.
function channelRows() {
  const s = state.settings;
  const map = routingOf(s);
  const { standard, name: format } = mapFormat(s);
  const speakers = SPEAKERS.slice(0, standard.length);
  return [
    { kind: "note", tone: "info", text: "The channel (1 to " + standard.length + ") that each speaker plays. Standard is right for almost everything." },
    { kind: "info", label: "Routing for " + format, sub: ROUTING_TEXT[routingName(s)] },
    ...speakers.map((name, i) => ({ kind: "cycle", id: "channel" + i, label: name, value: String(map[i]),
      options: [["-1", "Off"], ...standard.map((channel, n) => [String(channel), String(n + 1)])],
      set: (v) => { const m = [...map]; m[i] = Number(v); setRouting(m); } })),
    { kind: "action", id: "channelsStandard", label: "Standard", run: () => setRouting(standard) },
    ...(standard.length === 8 ? [{ kind: "action", id: "channelsSwap", label: "Side/Rear swapped", run: () => setRouting(SWAPPED_MAP) }] : []),
  ];
}

function outputRows(off) {
  const s = state.settings;
  const o = state.surroundOptions || { volumeKeys: true, autoReconnect: true, eq: false, eqName: null };
  const opt = (name, value) => { state.surroundOptions = { ...o, [name === "eq" ? "eq" : name]: value }; send({ type: "surroundOption", name, value }); render(); };
  return [
    ...(s.surroundMode === "headphones" ? [
      { kind: "switch", id: "volumeKeys", label: "Volume keys control headphones", disabled: off, value: o.volumeKeys !== false,
        sub: "The volume of Hi-Fi Cable goes to the headphones", set: (v) => opt("volumeKeys", v) },
      { kind: "switch", id: "eqOn", label: "Headphone correction", disabled: off || !o.eqName, value: !!o.eq && !!o.eqName,
        sub: (o.eqName ? "AutoEq \u00b7 " + o.eqName : "No profile chosen yet") + (outputName(state.settings) ? " \u00b7 for " + outputName(state.settings) : ""),
        set: (v) => opt("eq", v) },
      eqSlotRow(o, off),
      { kind: "action", id: "eqChoose", label: "Choose headphone correction \u203a", disabled: off,
        sub: "For the slot chosen above", run: () => openPage("autoeq") },
    ] : soundMode(s) === "real" && realOnWindows(s) ? [
      { kind: "switch", id: "volumeKeys", label: "Volume keys control the speakers", disabled: off, value: o.volumeKeys !== false,
        sub: "The volume of Hi-Fi Cable goes to the speakers", set: (v) => opt("volumeKeys", v) },
    ] : []),
    { kind: "switch", id: "autoReconnect", label: "Auto-reconnect", disabled: off, value: o.autoReconnect !== false,
      sub: "Opens the devices again when one stops or comes back", set: (v) => opt("autoReconnect", v) },
  ];
}

// Three memory slots for headphone corrections, as in Virtual Surround Host.
function eqSlotRow(o, off) {
  const names = Array.isArray(o.eqSlots) ? o.eqSlots : [o.eqName || null, null, null];
  const slot = Number.isInteger(o.eqSlot) ? o.eqSlot : 0;
  return { kind: "seg", id: "eqSlot", label: "Slot", disabled: !!off, value: String(slot),
    options: [["0", "1"], ["1", "2"], ["2", "3"]],
    sub: names[slot] ? names[slot] : "Empty",
    set: (v) => {
      const n = Number(v);
      state.surroundOptions = { ...o, eqSlot: n, eqName: names[n] || null, eq: !!names[n] };
      send({ type: "eqSlot", slot: n });
      render();
    } };
}

// AutoEq (github.com/jaakkopasanen/AutoEq): search the database or import a ParametricEQ.txt, as in Virtual Surround Host.
function autoEqRows() {
  const o = state.surroundOptions || {};
  return [
    { heading: "Headphone correction (AutoEq)" },
    eqSlotRow(o, false),
    { kind: "search", id: "eqSearch", label: "Search headphones", placeholder: "e.g. Bose QC Earbuds",
      // An emptied search field clears the results of the last search.
      onInput: (q) => { eqQuery = q; if (!q.trim() && (eqResults.length || eqStatus)) { eqResults = []; eqStatus = ""; render(); focusSearch(); } },
      run: (q) => { eqQuery = q; if (!q.trim()) { eqResults = []; eqStatus = ""; render(); focusSearch(); return; }
        eqStatus = "Searching\u2026"; eqResults = []; send({ type: "eqSearch", query: q }); render(); } },
    ...(eqStatus ? [{ kind: "note", text: eqStatus }] : []),
    ...eqResults.map((r, i) => ({ kind: "action", id: "eq-" + i, label: r.name, sub: r.source,
      run: () => { eqStatus = "Downloading " + r.name + "\u2026"; send({ type: "eqUse", path: r.path, name: r.name + " (" + r.source + ")" }); render(); } })),
    { heading: "From a file" },
    { kind: "action", id: "eqImport", label: "Import ParametricEQ.txt \u203a", sub: "From autoeq.app or the AutoEq results",
      run: () => send({ type: "eqImport" }) },
    { kind: "note", text: "The correction runs after the surround, before the limiter. Don't combine it with a correction in the room preset." },
  ];
}

function formatRows(off) {
  const f = state.surroundFormat || { rate: 0, bits: 0, buffer: 512, windowsRate: 0, windowsBits: 0 };
  // Shown is the number Hi-Fi Cable runs at in Windows (or the one chosen here); choosing one sets the whole chain.
  const rate = f.rate || f.windowsRate || 48000;
  const bits = f.bits || f.windowsBits || 24;
  const rates = [44100, 48000, 96000, 192000];
  const depths = [16, 24, 32];
  if (!rates.includes(rate)) rates.push(rate);
  if (!depths.includes(bits)) depths.push(bits);
  const set = (k, v) => {
    state.surroundFormat = { ...f, rate, bits, [k]: v };
    send({ type: "surroundFormat", rate: state.surroundFormat.rate, bits: state.surroundFormat.bits, buffer: state.surroundFormat.buffer });
    render();
  };
  return [
    ...(chainProblem && !off
      ? [{ kind: "action", id: "fixChain", warn: true, label: "Make the chain the same \u203a", sub: "\u26a0 " + chainProblem,
          run: () => { send({ type: "fixChain" }); } }]
      : []),
    { kind: "cycle", id: "surroundRate", label: "Sample rate", disabled: off, value: rate,
      options: rates.sort((a, b) => a - b).map((r) => [r, (r / 1000).toFixed(1).replace(/\.0$/, "") + " kHz"]),
      set: (v) => set("rate", v) },
    { kind: "cycle", id: "surroundBits", label: "Bit depth", disabled: off, value: bits,
      options: depths.sort((a, b) => a - b).map((b) => [b, b + " bit"]),
      set: (v) => set("bits", v) },
    { kind: "cycle", id: "surroundBuffer", label: "Buffer size", disabled: off, value: f.buffer,
      options: [[64, "64"], [128, "128"], [256, "256"], [512, "512"], [1024, "1024"]],
      sub: "Samples \u00b7 larger if it crackles",
      set: (v) => set("buffer", v) },
  ];
}

function fpsRows() {
  const s = state.settings;
  return [
    { kind: "switch", id: "fpsLimitOn", label: "FPS limit", value: !!s.fpsLimitOn, disabled: missing("rtss") && !s.fpsLimitOn,
      sub: missing("rtss") ? NEEDS.rtss : (state.status || {}).fpsLimit || "RTSS \u00b7 Sidebar's own copy" },
    { kind: "slider", id: "fpsLimit", label: "Limit", editable: true, zeroIsValue: true, unit: "fps",
      min: 10, max: hz(), step: 1, value: Math.min(hz(), fpsLimit(s)), toValue: (n) => (n >= hz() ? "0" : String(n)), format: (n) => `${n} fps` },
    { kind: "note", text: "Caps the game's real frame rate. With Lossless Scaling, frame generation multiplies the frames that are left." },
  ];
}

function tdpRows() {
  const s = state.settings;
  const t = state.tdp || {};
  const note = (state.status || {}).tdp;
  return [
    { kind: "switch", id: "tdpOn", label: "TDP limit", value: !!s.tdpOn, sub: s.tdpOn ? "" : "Off \u00b7 the device's own setting" },
    { kind: "slider", id: "tdpWatts", label: "Limit", min: t.min || 5, max: t.max || 30, step: 1, value: tdpWatts(s), toValue: String, format: (n) => `${n} W` },
    ...(note ? [{ kind: "note", tone: "warn", text: note }] : []),
    ...(t.max && parseInt(s.tdpWatts, 10) > t.max ? [{ kind: "note", text: `The device takes at most ${t.max} W at the moment, as handhelds do on battery. Your ${parseInt(s.tdpWatts, 10)} W are back as soon as it takes them again.` }] : []),
    { kind: "note", text: "The most the chip may draw; the screen and the rest of the device come on top. Switched off, and when Sidebar ends, the device's own setting is back." },
  ];
}

// Desktop Mode: the controller as a mouse.
function desktopRows() {
  const c = state.cursor || {};
  return [
    { kind: "switch", id: "desktopMode", label: "Desktop Mode", value: !!c.on, sub: c.on ? "" : c.note || "Off",
      set: (v) => { state.cursor = { ...c, on: v }; send({ type: "cursor", value: v }); render(); } },
    { kind: "info", label: "Right stick", sub: "Mouse" },
    { kind: "info", label: "Left stick", sub: "Mouse wheel" },
    { kind: "info", label: "Right trigger", sub: "Left click" },
    { kind: "info", label: "Left trigger", sub: "Right click" },
    { kind: "note", text: "The controller is the mouse until this is switched off." },
  ];
}

function settingsRows() {
  return [
    { heading: "General" },
    { kind: "switch", id: "autostart", label: "Start with Windows", sub: "Runs in the background, no tray icon",
      value: !!state.autostart, set: (v) => send({ type: "autostart", value: v }) },
    { kind: "seg", id: "look", label: "Look", value: state.look, options: [["vapor", "Vapor"], ["box", "Box"], ["cube", "Cube"]],
      sub: { box: "Green", cube: "Violet" }[state.look] || "Blue",
      set: (v) => { state.look = v; send({ type: "look", value: v }); render(); } },
    { heading: "Open the panel" },
    { kind: "shortcut", id: "panelKeys", label: "Keyboard", button: state.hotkeyNote === "asking" ? "Press the keys\u2026" : "Change shortcut",
      sub: { asking: "One key, or up to three together \u00b7 Esc: cancel", no: "\u26a0 Needed for writing or by games, choose others" }[state.hotkeyNote] || state.hotkey,
      run: () => send({ type: "panelKeys", value: state.hotkeyNote !== "asking" }) },
    { kind: "shortcut", id: "padKeys", label: "Controller", button: state.padNote === "asking" ? "Press the buttons\u2026" : "Change shortcut",
      sub: { asking: "Two to four together \u00b7 B alone: cancel", no: "\u26a0 Two to four buttons together" }[state.padNote] || state.padShortcut || "No shortcut",
      run: () => send({ type: "padKeys", value: state.padNote !== "asking" }),
      remove: state.padShortcut && state.padNote !== "asking" ? () => send({ type: "padRemove" }) : null },
    { kind: "switch", id: "xboxTwice", label: "Xbox button twice", sub: "Opens and closes the panel \u00b7 once: Game Bar",
      value: !!state.xboxTwice, set: (v) => send({ type: "xboxTwice", value: v }) },
    { heading: "About" },
    { kind: "info", label: "Sidebar", sub: state.version ? "Version " + state.version : "" },
    { kind: "note", text: "Frame Gen uses LSFG 3.1 or LSFG 4.0 from your Lossless Scaling (Steam)." },
    { kind: "action", id: "resetAll", danger: true,
      label: resetArmed ? "Press again to reset everything" : "Reset all settings",
      sub: resetArmed ? "Deletes every per-game profile too" : "All plugins, every per-game profile and the sound settings back to defaults",
      run: () => {
        if (!resetArmed) { resetArmed = true; render(); setTimeout(() => { if (resetArmed) { resetArmed = false; render(); } }, 5000); return; }
        resetArmed = false;
        send({ type: "resetAll" });
        render();
      } },
    { kind: "action", id: "quit", label: "Quit Sidebar", danger: true, run: () => send({ type: "quit" }) },
  ];
}

function setupRows() {
  const rows = [
    { heading: "Setup" },

    { kind: "note", text: "Sidebar brings its own engines. RTSS, HWiNFO, PawnIO, HiFi-Cable and Lossless Scaling come from their official sites: install what is missing with its button, this page waits and ticks it off as soon as it is there. Sidebar uses its own copies, so your desktop versions stay as they are." },
  ];
  if (components.length === 0) {
    // The programs are still being checked: no "Done" yet, so it cannot be pressed too early.
    rows.push({ kind: "note", text: "Checking which programs are installed\u2026" });
    return rows;
  }
  // First what comes with Sidebar, then what you install yourself.
  const INCLUDED = ["overlay", "tdp", "desktop", "shader", "surround-engine", "controller"];
  const included = components.filter((c) => INCLUDED.includes(c.id));
  const own = components.filter((c) => !INCLUDED.includes(c.id));
  const ordered = [];
  if (included.length) ordered.push({ heading: "Included with Sidebar" }, ...included);
  if (own.length) ordered.push({ heading: "Install yourself" }, ...own);
  for (const c of ordered) {
    if (c.heading) { rows.push(c); continue; }
    if (c.action) {
      rows.push({ kind: "action", id: "get-" + c.id, label: c.actionLabel + " \u00b7 " + c.name, sub: c.purpose, run: () => send({ type: "openComponent", id: c.id }) });
    } else {
      rows.push({ kind: "info", label: c.name, sub: (c.found ? "\u2713 " : "\u2717 ") + c.detail + " \u00b7 " + c.purpose });
    }
  }
  const lacking = components.some((c) => !c.found && ["rtss", "hwinfo", "pawnio", "hificable", "lossless"].includes(c.id));
  rows.push({ kind: "action", id: "done", label: lacking ? "Continue without them" : "Done",
    sub: lacking ? "Plugins that need a missing program stay greyed out, with a note, until it is installed" : "",
    run: () => { send({ type: "setupDone" }); openPage("home"); } });
  return rows;
}

function presetLabel(id) {
  if (!id) return "";
  const i = id.lastIndexOf("/");
  return id.slice(0, i).split("/").join(" \u203a ") + " \u203a " + presetName(id);
}

/// A preset's name without its folders; an imported one is a file on this PC.
function presetName(id) { return id.slice(id.lastIndexOf("/") + 1).split("\\").pop(); }

function importRow() {
  return { kind: "action", id: "importShader", label: shaderImport.busy ? "Importing\u2026" : "Import custom\u2026", disabled: shaderImport.busy,
    sub: shaderImport.busy ? "WinGlass compiles it; a large preset takes a moment" : "Your own .slangp or .slang file, as in WinGlass",
    run: () => { shaderImport = { busy: false, error: "" }; send({ type: "shaderImport" }); } };
}

function recentImports() {
  const s = state.settings;
  return shaderImports.map((id) => ({ kind: "action", id: "p-" + id, label: (id === s.shaderPreset ? "\u2713 " : "") + presetName(id), sub: id.slice(id.indexOf("/") + 1),
      // Imported again, as WinGlass's "Recent imports": one whose file is gone is reported and leaves the list.
      run: () => {
        shaderImport = { busy: true, error: "" };
        send({ type: "shaderImport", id });
        openPage("shaderLibrary");
      } }));
}

/// The folder "Imported" in the browser.
function importedRows() {
  const s = state.settings;
  const rows = [
    { heading: "All \u203a Imported" },
    { kind: "action", id: "up", label: "\u2039 Back", run: () => { browsePath.pop(); focusIndex = 0; render(); } },
    importRow(),
  ];
  if (shaderImport.error) rows.push({ kind: "note", text: shaderImport.error });
  rows.push(...recentImports());
  if (!shaderImports.length) rows.push({ kind: "note", text: "Nothing imported yet." });
  return rows;
}

function openShaderBrowser() {
  const id = state.settings.shaderPreset || "";
  browsePath = id.includes("/") ? id.slice(0, id.lastIndexOf("/")).split("/") : [];
  openSubmenu("shaderBrowse");
}

// A folder browser over all WinGlass presets ("category/sub/name"): folders first, then the presets here.
/// WinGlass's "Recent profiles".
function shaderRecentRows() {
  return [
    { heading: "Processing \u203a Recent profiles" },
    ...profileProblem(),
    ...shaderProfiles.recent.map((file) => ({ kind: "action", id: "recent-" + file, label: file.split("\\").pop().replace(/\.sgp$/i, ""), sub: file,
      run: () => send({ type: "shaderProfileLoad", id: file }) })),
    ...(shaderProfiles.recent.length ? [] : [{ kind: "note", text: "None yet." }]),
  ];
}
function profileProblem() { return shaderProfiles.error ? [{ kind: "note", tone: "warn", text: shaderProfiles.error }] : []; }

// WinGlass's own list, by name ("Community Favorites" in its library).
const COMMUNITY_FAVORITES = ["bayer_4x4", "crt-geom", "crt-guest-advanced-ntsc", "crt-mattias", "crt-royale", "ega", "fxaa", "gb-pocket", "gtu-v050",
  "image-adjustment", "kawase_glow", "MegaBezel_STD", "MMJ_Cel_Shader", "newpixie-crt", "ntsc-vcr", "pal-r57shell", "scalefx", "scanline", "supereagle",
  "technicolor", "uborder-bezel-reflections", "vhs"];

function choosePreset(id) {
  state.settings.shaderPreset = id;
  send({ type: "set", key: "shaderPreset", value: id });
  if (page === "shaderBrowse") backTo("shaderLibrary");
  send({ type: "shaderParams" }); // the sliders of this preset
  render();
}
function presetRow(id, full) {
  return { kind: "action", id: "p-" + id, label: (id === state.settings.shaderPreset ? "\u2713 " : "") + presetName(id),
    sub: full ? id.slice(0, id.lastIndexOf("/")) : "", run: () => choosePreset(id) };
}
function favoriteRows(name) {
  const ids = name === "Personal Favorites" ? shaderFavorites
    : COMMUNITY_FAVORITES.map((n) => shaderList.find((id) => presetName(id) === n)).filter(Boolean);
  return [{ heading: "All \u203a " + name },
    { kind: "action", id: "up", label: "\u2039 Back", run: () => { browsePath.pop(); focusIndex = 0; render(); } },
    ...ids.map((id) => presetRow(id, true)),
    ...(ids.length ? [] : [{ kind: "note", text: "None yet." }])];
}

function shaderBrowseRows() {
  if (browsePath === null) browsePath = [];
  if (browsePath[0] === "Imported") return importedRows();
  if (browsePath[0] === "Personal Favorites" || browsePath[0] === "Community Favorites") return favoriteRows(browsePath[0]);
  const s = state.settings;
  const here = browsePath.join("/");
  const rows = [
    { heading: browsePath.length ? "All \u203a " + browsePath.join(" \u203a ") : "All shaders \u00b7 " + shaderList.length },
  ];
  if (browsePath.length) rows.push({ kind: "action", id: "up", label: "\u2039 Back", run: () => { browsePath.pop(); focusIndex = 0; render(); } });

  if (!browsePath.length) {
    rows.push({ kind: "search", id: "shaderSearch", label: "Search", value: shaderQuery, placeholder: "e.g. crt-geom", onInput: (v) => { shaderQuery = v; }, run: () => { render(); focusSearch(); } });
    rows.push({ kind: "action", id: "runShaderSearch", label: "Search", run: () => render() });
    const words = shaderQuery.toLowerCase().split(/\s+/).filter(Boolean);
    if (words.length) {
      const hits = [...shaderImports, ...shaderList].filter((id) => words.every((w) => id.toLowerCase().includes(w)));
      rows.push({ heading: `Results (${hits.length})` }, ...hits.slice(0, 200).map((id) => presetRow(id, true)),
        { kind: "action", id: "clearShaderSearch", label: "Clear the search", run: () => { shaderQuery = ""; focusIndex = 0; render(); } });
      return rows;
    }
    if (shaderList.includes(s.shaderPreset))
      rows.push({ kind: "action", id: "favorite", label: shaderFavorites.includes(s.shaderPreset) ? "Remove Favorite" : "Add Favorite", sub: presetLabel(s.shaderPreset),
        run: () => send({ type: "shaderFavorite", id: s.shaderPreset, on: !shaderFavorites.includes(s.shaderPreset) }) });
    for (const name of ["Personal Favorites", "Community Favorites"])
      rows.push({ kind: "action", id: "f-" + name, label: name + "  \u203a", run: () => { browsePath.push(name); focusIndex = 0; render(); } });
    rows.push({ kind: "action", id: "f-Imported", label: "Imported  \u203a", sub: shaderImports.length ? shaderImports.length + (shaderImports.length === 1 ? " shader" : " shaders") : "Your own .slangp and .slang files",
      run: () => { browsePath.push("Imported"); focusIndex = 0; render(); } });
  }
  const folders = new Map();
  const presets = [];
  for (const id of shaderList) {
    const cut = id.lastIndexOf("/");
    const cat = id.slice(0, cut);
    if (cat === here) presets.push(id);
    else if (here === "" || cat.startsWith(here + "/")) {
      const rest = here === "" ? cat : cat.slice(here.length + 1);
      const next = rest.split("/")[0];
      folders.set(next, (folders.get(next) || 0) + 1);
    }
  }
  for (const [name, count] of folders)
    rows.push({ kind: "action", id: "f-" + name, label: name + "  \u203a", sub: count + (count === 1 ? " shader" : " shaders"),
      run: () => { browsePath.push(name); focusIndex = 0; render(); } });
  for (const id of presets) {
    const chosen = id === s.shaderPreset;
    rows.push({ kind: "action", id: "p-" + id, label: (chosen ? "\u2713 " : "") + id.slice(id.lastIndexOf("/") + 1),
      run: () => {
        state.settings.shaderPreset = id;
        send({ type: "set", key: "shaderPreset", value: id });
        send({ type: "shaderParams" });
        backTo("shaderLibrary");
      } });
  }
  return rows;
}

// Resets one plugin only (its settings in the global profile and in every per-game profile); asks for a second press.
let resetPluginArmed = null;
function resetRows(plugin, name) {
  const armed = resetPluginArmed === plugin;
  return [
    { heading: "Reset" },
    { kind: "action", id: "reset-" + plugin, danger: true,
      label: armed ? "Press again to reset " + name : "Reset " + name,
      sub: armed ? "Also in every per-game profile" : name + " settings back to defaults; the other plugins stay as they are",
      run: () => {
        if (!armed) {
          resetPluginArmed = plugin; render();
          setTimeout(() => { if (resetPluginArmed === plugin) { resetPluginArmed = null; render(); } }, 5000);
          return;
        }
        resetPluginArmed = null;
        send({ type: "resetPlugin", value: plugin });
        render();
      } },
  ];
}

function rowsFor(p) {
  switch (p) {
    case "home": return homeRows();
    case "overlay": return [...overlayRows(), ...resetRows("overlay", "Overlay")];
    case "fps": return [...fpsRows(), ...resetRows("fps", "FPS limit")];
    case "tdp": return [...tdpRows(), ...resetRows("tdp", "TDP")];
    case "lossless": return [...losslessRows(), ...resetRows("lossless", "Lossless Scaling")];
    case "shader": return [...shaderRows(), ...resetRows("shader", "Shader")];
    case "shaderProcessing": return shaderProcessingRows();
    case "shaderAdvanced": return shaderAdvancedRows();
    case "shaderInput": return shaderInputRows(state.settings);
    case "shaderCrop": return [{ heading: "Input \u203a Crop" }, ...shaderCropRows(state.settings)];
    case "shaderOutput": return shaderOutputRows(state.settings);
    case "shaderLibrary": return shaderLibraryRows();
    case "shaderParameters": return shaderParameterRows();
    case "shaderBrowse": return shaderBrowseRows();
    case "shaderRecent": return shaderRecentRows();
    case "shaderRecentImports": return shaderRecentImportRows();
    case "overlayHidden": return overlayHiddenRows();
    case "sound": return [...soundRows(), ...resetRows("sound", "Sound")];
    case "desktop": return desktopRows();
    case "autoeq": return autoEqRows();
    case "channels": return channelRows();
    case "setup": return setupRows();
    default: return settingsRows();
  }
}

// ---------- Overlay (LT MangoHud) ----------

const OVERLAY_LEVELS = [["0", "0"], ["1", "1"], ["2", "2"], ["3", "3"], ["4", "4"]];
const OVERLAY_LEVEL_NOTES = { off: "Hidden", "0": "Live Meter only", "1": "Frame rate", "2": "Horizontal bar", "3": "Extended", "4": "Detailed" };

function hiddenList() { return Array.isArray(state.overlayHidden) ? state.overlayHidden : []; }

function setHidden(exe, hidden) {
  const list = hiddenList().filter((e) => e.toLowerCase() !== exe.toLowerCase());
  if (hidden) list.push(exe);
  state.overlayHidden = list.sort((a, b) => a.localeCompare(b));
  send({ type: "overlayHide", exe, hidden });
  render();
}

// The programs the overlay is hidden in; A or a click shows it there again.
function overlayHiddenRows() {
  const rows = [{ heading: "Overlay hidden in" },
    { kind: "action", id: "overlayHidePick2", label: "Add a program\u2026", sub: "Choose its .exe", run: () => send({ type: "overlayHidePick" }) }];
  if (!hiddenList().length) rows.push({ kind: "note", text: "No programs yet." });
  for (const exe of hiddenList())
    rows.push({ kind: "remove", id: "unhide-" + exe, label: exe, run: () => setHidden(exe, false) });
  return rows;
}

// "Reset 1% low" and its own shortcut (none until the user sets one).
let capturingPct = false;

function resetPctRows() {
  const rows = [{ kind: "action", id: "resetPct", label: "Reset 1% low",
    sub: "Closes Sidebar and resets 5 seconds later. With Lossless Scaling, 5 seconds after it scales",
    run: () => send({ type: "overlayResetPct" }) }];
  if (state.resetPctShortcut && !capturingPct)
    rows.push({ kind: "remove", id: "resetPctRemove", label: "Shortcut: " + state.resetPctShortcut,
      run: () => send({ type: "resetPctShortcut", modifiers: 0, key: 0 }) });
  rows.push({ kind: "action", id: "resetPctKey",
    label: capturingPct ? "Press the keys\u2026" : state.resetPctShortcut ? "Change shortcut" : "Set a shortcut",
    sub: capturingPct ? "With Ctrl, Alt, Shift or Win, or an F key alone \u00b7 Esc: cancel"
      : state.resetPctTaken ? "\u26a0 Another program uses this shortcut. Choose another one"
      : state.resetPctShortcut ? "" : "No shortcut",
    run: () => { capturingPct = true; send({ type: "resetPctCapture" }); render(); } });
  return rows;
}

function endPctCapture() {
  if (!capturingPct) return;
  capturingPct = false;
  send({ type: "resetPctCancel" });
  render();
}

// While "Press the keys..." is shown, the next key with a modifier (or an F key) becomes the shortcut.
function capturePct(e) {
  e.preventDefault();
  e.stopPropagation();
  if (e.key === "Escape") { endPctCapture(); return; }
  const vk = e.keyCode; // Windows' own key codes
  if (!vk || vk >= 229 || [16, 17, 18, 91, 92, 93].includes(vk)) return; // wait for the main key
  const modifiers = (e.altKey ? 1 : 0) | (e.ctrlKey ? 2 : 0) | (e.shiftKey ? 4 : 0) | (e.metaKey ? 8 : 0);
  if (!modifiers && !(vk >= 112 && vk <= 135)) return; // a plain key would get in the way while playing
  capturingPct = false;
  send({ type: "resetPctShortcut", modifiers, key: vk });
  render();
}

function overlayRows() {
  const s = state.settings;
  // Two engines with the same MangoHud look: LT MangoHud Windows (a window above the game, levels 1-4, also on the
  // desktop) or RTSS with the MangoHud RTSS overlays (drawn inside the game, levels 1-3, only in games).
  const rtss = s.overlayEngine === "rtss";
  const levels = rtss ? OVERLAY_LEVELS.slice(0, 4) : OVERLAY_LEVELS;
  const level = rtss && s.overlay === "4" ? "3" : s.overlay;
  return [
    ...(rtss && missing("rtss") ? [{ kind: "note", tone: "warn", text: "Needs RTSS, or choose the LT MangoHud engine" }]
      : rtss && /^(Restart the game to see|RTSS overlay:)/.test((state.status || {}).fpsLimit || "") ? [{ kind: "note", tone: "warn", text: state.status.fpsLimit }] : []),
    { kind: "seg", id: "overlayEngine", label: "Engine", value: rtss ? "rtss" : "ltmh",
      options: [["rtss", "RTSS"], ["ltmh", "LT MangoHud"]],
      sub: rtss ? "Drawn by RTSS inside the game" : "Drawn above the game, also on the desktop" },
    { kind: "seg", id: "overlay", label: "Level", value: level, options: levels,
      sub: (level === "0" && !s.overlayLiveMeter ? "Off" : OVERLAY_LEVEL_NOTES[level] || "") + (rtss && s.overlay === "4" ? " \u00b7 level 4 is LT MangoHud only" : "") },
    // With RTSS drawn inside the game, with LT MangoHud the real Live Meter (Sidebar's own copy).
    { kind: "switch", id: "overlayLiveMeter", label: "Live Meter", value: !!s.overlayLiveMeter,
      sub: rtss ? "The sound level of 8 channels, top right" : "The sound level of every channel, top right" },
    ...(s.overlayLiveMeter ? [{ kind: "seg", id: "overlayLiveMeterSize", label: "Live Meter size", value: s.overlayLiveMeterSize || "2",
      options: [["1", "1"], ["2", "2"], ["3", "3"]], sub: { 1: "Small", 3: "Large" }[s.overlayLiveMeterSize] || "Medium" }] : []),
    { kind: "seg", id: "overlaySize", label: "Size", value: s.overlaySize || "linux",
      options: [["linux", "Like Linux"], ["screen", "Same size"]],
      sub: (s.overlaySize || "linux") === "linux" ? "24 px, as on Linux" : "Same share of every screen" },
    ...(rtss ? [] : [{ kind: "seg", id: "overlayMode", label: "Show", value: s.overlayMode || "games",
      options: [["games", "In games"], ["always", "Always"]] }]),
    // Programs the overlay never shows in (both engines): ones that are no games. In a game: per-game profile, level 0.
    { heading: "Exceptions" },
    { kind: "action", id: "overlayHidePick", label: "Hide in a program\u2026", sub: "Choose its .exe",
      run: () => send({ type: "overlayHidePick" }) },
    // The list is on its own page: each program with a red X to remove it.
    { kind: "action", id: "overlayHiddenList", label: "Hidden programs \u203a",
      sub: hiddenList().length ? hiddenList().length + (hiddenList().length === 1 ? " program" : " programs") : "None yet",
      run: () => openPage("overlayHidden") },
    { heading: "Frame times" },
    { kind: "switch", id: "overlayOnePct", label: "1% low", value: !!s.overlayOnePct, sub: rtss ? "Levels 2 and 3" : "Levels 2\u20134" },
    ...(s.overlayOnePct ? resetPctRows() : []),
    ...(rtss ? [
      { heading: "Frame Gen" },
      { kind: "switch", id: "overlayGeneratedFrames", label: "Show generated frames", value: !!s.overlayGeneratedFrames,
        sub: "Counts the frames shown on screen: for Lossless Scaling, NVIDIA Smooth Motion and AMD AFMF" }] : []),
  ];
}

// ---------- Shader settings (as in Decky Glass: source resolution, pixel size, filter, parameters) ----------


function decimals(step) {
  const t = String(step);
  return t.includes("e-") ? parseInt(t.split("e-")[1], 10) : t.includes(".") ? Math.min(4, t.split(".")[1].length) : 0;
}

// Four numbers in one setting: left top right bottom.
function sideRows(s, key, names, max) {
  return names.map(([label, i]) => ({ kind: "slider", id: `${key}:${i}`, label, min: 0, max, step: 1, editable: true, unit: "px", zeroIsValue: true,
    value: parseInt((s[key] || "0 0 0 0").split(" ")[i], 10) || 0, format: (n) => `${n} px`, delay: 120,
    commit: (n) => {
      const v = (state.settings[key] || "0 0 0 0").split(" ");
      v[i] = String(n);
      state.settings[key] = v.join(" ");
      send({ type: "set", key, value: v.join(" ") });
    } }));
}
function shaderCropRows(s) { return sideRows(s, "shaderCrop", [["Top", 1], ["Right", 2], ["Bottom", 3], ["Left", 0]], 2000); }

// WinGlass's Input menu.
function shaderInputRows(s) {
  const scope = s.shaderScope || "game";
  const displays = state.displays || [];
  const rows = [
    { heading: "Input" },
    { kind: "seg", id: "shaderScope", label: "Input", value: scope, sub: scope === "global" ? "The whole screen, Windows too \u00b7 never Sidebar" : "Only the game window",
      options: [["game", "Game"], ["global", "Desktop"]] },
  ];
  if (scope === "global" && displays.length > 1)
    rows.push({ kind: "cycle", stack: true, id: "shaderDisplay", label: "Desktop", value: s.shaderDisplay || "", options: [["", "Primary screen"], ...displays.map((d) => [d.id, d.name])] });
  rows.push(
    pixelSizeRow(s),
    { kind: "switch", id: "shaderDpi", label: "Adjust for DPI Scale", value: !!s.shaderDpi, sub: "Multiplies the pixel size by Windows' scaling" },
  );
  if (scope === "game") {
    const [left, top, right, bottom] = (s.shaderCrop || "0 0 0 0").split(" ");
    rows.push({ kind: "plugin", page: "shaderCrop", label: "Crop", sub: +left || +top || +right || +bottom ? `${top} top \u00b7 ${right} right \u00b7 ${bottom} bottom \u00b7 ${left} left` : "Off" });
  }
  rows.push({ kind: "switch", id: "shaderCursor", label: "Capture Cursor", value: !!s.shaderCursor, sub: "The pointer goes through the shader too" });
  return rows;
}

const ASPECTS = [["1", "None"], ["1.2", "x1.2 (DOS, NTSC)"], ["0.94", "x0.94 (PAL)"], ["0.8", "x0.8 (NES)"], ["0.86", "x0.86 (SNES)"], ["0.5", "x0.5 (double wide)"],
  ["2.0", "x2.0 (double tall)"], ["custom", "Custom"], ["0", "Stretch"]];
let customAspect = false;

// WinGlass's Output menu.
function shaderOutputRows(s) {
  const desktop = (s.shaderScope || "game") === "global";
  const mode = s.shaderMode || (desktop ? "glass" : "clone");
  const aspect = s.shaderAspect || "1";
  const custom = customAspect || !ASPECTS.some(([v]) => v === aspect);
  const scale = aspect === "0" ? "Free" : desktop ? (!s.shaderScale || s.shaderScale === "Free" ? "100" : s.shaderScale) : s.shaderScale || "Free";
  return [
    { heading: "Output" },
    ...(desktop ? [] : [{ kind: "seg", id: "shaderMode", label: "Mode", value: mode, options: [["glass", "Glass"], ["clone", "Clone"]],
      sub: mode === "glass" ? "Stays where the game window is" : "Fills the screen with the game window" }]),
    { kind: "switch", id: "shaderFlipH", label: "Flip Horizontal", value: !!s.shaderFlipH },
    { kind: "switch", id: "shaderFlipV", label: "Flip Vertical", value: !!s.shaderFlipV },
    { kind: "cycle", id: "shaderScale", label: "Scale", value: scale,
      options: [...(desktop ? [] : [["Free", "Free"]]), ...(desktop && scale === "Free" ? [["Free", "Free"]] : []),
        ...["25", "50", "75", "100", "150", "200", "250", "300", "350", "400", "500", "600", "700", "800", "900", "1000"].map((n) => [n, n + "%"])],
      sub: scale === "Free" ? "Fills the screen" : "",
      set: (v) => { if (v !== "Free" && aspect === "0") state.settings.shaderAspect = "1"; setSetting("shaderScale", v); } },
    { kind: "cycle", id: "shaderAspect", label: "Aspect Ratio Correction", value: custom ? "custom" : aspect, options: ASPECTS,
      set: (v) => {
        customAspect = v === "custom";
        if (customAspect) { render(); return; }
        if (v === "0") state.settings.shaderScale = "Free";
        setSetting("shaderAspect", v);
      } },
    ...(custom ? [{ kind: "slider", id: "shaderAspectCustom", label: "Pixel Height", min: 0.1, max: 4, step: 0.01, value: parseFloat(aspect) || 1, format: (n) => n.toFixed(2), delay: 120,
      commit: (n) => { state.settings.shaderAspect = String(Math.round(n * 100) / 100); send({ type: "set", key: "shaderAspect", value: state.settings.shaderAspect }); } }] : []),
    { kind: "seg", id: "shaderVertical", label: "Orientation", value: s.shaderVertical ? "v" : "h", options: [["h", "Horizontal"], ["v", "Vertical"]], set: (v) => setSetting("shaderVertical", v === "v") },
    { kind: "action", id: "snapshot", label: "Take Snapshot\u2026", sub: snapshotNote, disabled: !s.shader, run: () => send({ type: "shaderSnapshot" }) },
  ];
}

let capturingShaderKey = "";
function keyText(v) {
  if (!v) return "None";
  const mods = v >> 8, vk = v & 255;
  const name = vk >= 112 && vk <= 135 ? "F" + (vk - 111) : (vk >= 48 && vk <= 57) || (vk >= 65 && vk <= 90) ? String.fromCharCode(vk)
    : { 8: "Backspace", 9: "Tab", 13: "Enter", 19: "Pause", 32: "Space", 33: "Page Up", 34: "Page Down", 35: "End", 36: "Home", 37: "Left", 38: "Up", 39: "Right", 40: "Down", 44: "Print", 45: "Insert", 46: "Delete" }[vk] || "Key " + vk;
  return [mods & 2 && "Ctrl", mods & 1 && "Alt", mods & 4 && "Shift", mods & 8 && "Win", name].filter(Boolean).join(" + ");
}
// WinGlass's global hotkey "Shader Active": the picture with and without the shader. The others belong to its window.
function shaderHotkeyRows(s) {
  const waiting = !!capturingShaderKey, key = s.shaderKeyActive;
  return [
    { kind: "action", id: "keyActive", label: "Global Hotkeys \u203a Shader Active\u2026", sub: waiting ? "Press the keys\u2026 with Ctrl, Alt, Shift or Win, or an F key alone \u00b7 Esc: cancel" : "Shows the game with and without the shader" + (key ? "" : " \u00b7 no shortcut"),
      run: () => { capturingShaderKey = "shaderKeyActive"; render(); } },
    ...(key && !waiting ? [{ kind: "remove", id: "noKeyActive", label: "Shortcut: " + keyText(key), run: () => setSetting("shaderKeyActive", 0) }] : []),
  ];
}
function captureShaderKey(e) {
  e.preventDefault();
  e.stopPropagation();
  const id = capturingShaderKey, vk = e.keyCode;
  if (e.key === "Escape") { capturingShaderKey = ""; render(); return; }
  if (!vk || vk >= 229 || [16, 17, 18, 91, 92, 93].includes(vk)) return; // wait for the main key
  const mods = (e.altKey ? 1 : 0) | (e.ctrlKey ? 2 : 0) | (e.shiftKey ? 4 : 0) | (e.metaKey ? 8 : 0);
  if (!mods && !(vk >= 112 && vk <= 135)) return;
  capturingShaderKey = "";
  setSetting(id, mods * 256 + vk);
}

function pixelSizeRow(s) {
  return { kind: "slider", id: "shaderPixelSize", label: "Pixel Size", sub: "1 = the input's own resolution", min: 1, max: 20, step: 0.01, padStep: 0.25,
      value: parseFloat(s.shaderPixelSize) || 1, toValue: (n) => String(Math.round(n * 100) / 100), format: (n) => "\u00d7" + n.toFixed(2).replace(/\.?0+$/, "") };
}
function parametersRow(s) {
  const changed = new Set(Object.keys(s.shaderParams || {}).map((k) => k.replace(/^#\d+-/, ""))).size;
  return { kind: "plugin", page: "shaderParameters", label: "Parameters\u2026", sub: changed ? `${changed} changed` : "The preset's own values" };
}

/// The Shader plugin's first page: the switch, then WinGlass's menu bar as submenus, in its order.
function shaderRows() {
  const s = state.settings;
  const scope = s.shaderScope || "game";
  const aspect = (ASPECTS.find(([v]) => v === (s.shaderAspect || "1")) || [0, "x" + s.shaderAspect])[1];
  const output = [s.shaderFlipH && "Flip horizontal", s.shaderFlipV && "Flip vertical", s.shaderVertical && "Vertical",
    s.shaderScale && s.shaderScale !== "Free" && "Scale " + s.shaderScale + "%", aspect !== "None" && "Aspect ratio " + aspect].filter(Boolean).join(" \u00b7 ");
  return [
    { kind: "switch", id: "shader", label: "Shader", value: !!s.shader, sub: !s.shader && s.lsEnabled ? "Turn off Lossless Scaling first" : "WinGlass \u00b7 Sidebar's own copy" },
    { kind: "plugin", page: "shaderProcessing", label: "Processing", sub: "Profiles, bilinear filter, FPS, hotkey, advanced" },
    { kind: "plugin", page: "shaderInput", label: "Input", sub: `${scope === "global" ? "Desktop" : "Game"} \u00b7 pixel size \u00d7${s.shaderPixelSize || 1}` },
    { kind: "plugin", page: "shaderOutput", label: "Output", sub: output || "Flip, scale, aspect ratio, orientation, snapshot" },
    { kind: "plugin", page: "shaderLibrary", label: "Shader", sub: presetLabel(s.shaderPreset) },
  ];
}

/// WinGlass's Processing menu.
function shaderProcessingRows() {
  const s = state.settings;
  const advanced = [s.shaderHdr && "HDR", (s.shaderFlipMode || s.shaderHdr) && "Flip Mode", s.shaderTearing && "Tearing", s.shaderMaxCaptureRate && "Max Capture Rate"].filter(Boolean).join(" \u00b7 ");
  return [
    { heading: "Processing" },
    ...shaderHotkeyRows(s),
    { kind: "switch", id: "shaderKeepAwake", label: "Keep PC Awake", value: !!s.shaderKeepAwake },
    { kind: "switch", id: "shaderBilinear", label: "Bilinear Filter", value: s.shaderBilinear, disabled: (parseFloat(s.shaderPixelSize) || 1) <= 1 && !s.shaderDpi,
      sub: "Averages each source pixel when scaling down (removes the mosaic)" },
    { kind: "cycle", id: "shaderFps", label: "FPS", value: s.shaderFps || "1",
      options: [["1", "100% (VSync)"], ...["2", "3", "4", "5", "6", "7", "8", "9", "10", "12", "14", "16", "18", "20"].map((n) => [n, "1 / " + n])],
      sub: "How often the shader draws, as a share of the refresh rate" },
    { kind: "plugin", page: "shaderAdvanced", label: "Advanced", sub: advanced || "Flip Mode, tearing, capture rate, HDR" },
    { kind: "action", id: "loadProfile", label: "Load profile\u2026", run: () => send({ type: "shaderProfileLoad" }) },
    { kind: "action", id: "saveProfileAs", label: "Save profile as\u2026", run: () => send({ type: "shaderProfileSaveAs" }) },
    ...profileProblem(),
    { kind: "plugin", page: "shaderRecent", label: "Recent profiles", sub: "" },
  ];
}

function shaderAdvancedRows() {
  const s = state.settings;
  return [
    { heading: "Processing \u203a Advanced" },
    { kind: "switch", id: "shaderFlipMode", label: "Use Flip Mode", value: !!s.shaderFlipMode || !!s.shaderHdr, disabled: !!s.shaderHdr,
      sub: s.shaderHdr ? "On with HDR" : "Faster, lower latency presentation" },
    { kind: "switch", id: "shaderTearing", label: "Allow Tearing", value: !!s.shaderTearing,
      sub: "For variable refresh rate (G-Sync / FreeSync)" },
    { kind: "switch", id: "shaderMaxCaptureRate", label: "Max Capture Rate", value: !!s.shaderMaxCaptureRate,
      sub: "Captures the game as often as it draws" },
    { kind: "switch", id: "shaderHdr", label: "Use HDR", value: !!s.shaderHdr, sub: "Turns Flip Mode on" },
    { kind: "note", text: "Not part of WinGlass's profiles: loading one leaves these as they are. Changing one starts the shader again." },
  ];
}

/// WinGlass's Shader menu.
function shaderLibraryRows() {
  const s = state.settings;
  return [
    { heading: "Shader" },
    { kind: "plugin", label: "Choose from Library\u2026", sub: presetLabel(s.shaderPreset), run: () => openShaderBrowser() },
    { kind: "action", id: "nextShader", label: "Next", disabled: !shaderList.length,
      run: () => choosePreset(shaderList[(shaderList.indexOf(s.shaderPreset) + 1) % shaderList.length]) },
    { kind: "action", id: "randomShader", label: "Random", disabled: !shaderList.length, run: () => choosePreset(shaderList[Math.floor(Math.random() * shaderList.length)]) },
    importRow(),
    ...(shaderImport.error ? [{ kind: "note", text: shaderImport.error }] : []),
    { kind: "plugin", page: "shaderRecentImports", label: "Recent imports", sub: "" },
    parametersRow(s),
  ];
}

/// WinGlass's "Recent imports".
function shaderRecentImportRows() {
  return [{ heading: "Shader \u203a Recent imports" }, ...recentImports(), ...(shaderImports.length ? [] : [{ kind: "note", text: "None yet." }])];
}

function shaderParameterRows() {
  const s = state.settings;
  const params = shaderParams.preset === s.shaderPreset ? shaderParams.items : [];
  const rows = [
    { heading: params.length ? `Shader \u203a Parameters (${params.length})` : "Shader \u203a Parameters" },
  ];
  if (shaderParams.preset !== s.shaderPreset) rows.push({ kind: "note", text: "Loading parameters\u2026" });
  else if (shaderParams.error) rows.push({ kind: "note", text: "This shader cannot be used. " + shaderParams.error });
  else if (!params.length) rows.push({ kind: "note", text: "This preset has no parameters." });
  for (const p of params) {
    const d = decimals(p.step);
    const all = s.shaderParams || {};
    // A loaded profile can have a value for one pass only ("#2-NAME"); moving the slider sets all passes.
    const own = all[p.name] !== undefined ? p.name : (p.passes || []).map((n) => `#${n}-${p.name}`).find((k) => all[k] !== undefined);
    const changed = own !== undefined;
    rows.push({ kind: "slider", stack: true, id: "param:" + p.name, label: p.desc + (changed ? "  \u2022" : ""),
      min: p.min, max: p.max, step: p.step, padStep: Math.max(p.step, (p.max - p.min) / 100),
      value: changed ? all[own] : p.def, format: (n) => n.toFixed(d),
      commit: (n) => {
        state.settings.shaderParams = { ...(state.settings.shaderParams || {}) };
        for (const n of p.passes || []) delete state.settings.shaderParams[`#${n}-${p.name}`];
        if (Math.abs(n - p.def) < 1e-9) delete state.settings.shaderParams[p.name]; else state.settings.shaderParams[p.name] = n;
        send({ type: "set", key: "shaderParam", value: { name: p.name, value: n } });
      }, delay: 120 });
  }
  if (params.length)
    rows.push({ kind: "action", id: "resetParams", label: "Reset parameters", run: () => {
      state.settings.shaderParams = {};
      send({ type: "set", key: "shaderParamsReset", value: true });
      render();
    } });
  return rows;
}

// ---------- Frame Gen & scaling (Sidebar's Lossless Scaling engine) ----------

const FRAME_GEN_OPTIONS = [["off", "Off"], ["x2", "\u00d72"], ["x3", "\u00d73"], ["x4", "\u00d74"], ["adaptive", "Auto"]];
let lastFixed = 2; // the multiplier "Fixed" returns to

/// The quick page's Frame Gen buttons, plus the current mode when it is set on the Frame Gen page (×5 … ×20, fractional).
function quickFrameGenOptions(s) {
  const fg = s.frameGen || "off";
  if (FRAME_GEN_OPTIONS.some(([v]) => v === fg)) return FRAME_GEN_OPTIONS;
  const label = fg === "fractional" ? `\u00d7${parseFloat(s.fgFraction || "2.5").toFixed(1)}` : `\u00d7${fg.slice(1)}`;
  return [...FRAME_GEN_OPTIONS.slice(0, 4), [fg, label], FRAME_GEN_OPTIONS[4]];
}

/// Sets one value and tells the app (for rows whose id is not the setting itself).
function setSetting(key, value) {
  state.settings[key] = value;
  send({ type: "set", key, value });
  render();
}
const SCALING_OPTIONS = [["none", "Off"], ["ls1", "LS1"], ["fsr", "AMD FSR"], ["nis", "NVIDIA NIS"], ["sgsr", "Snapdragon GSR"],
  ["bicubic", "Bicubic"], ["sharpbilinear", "Sharp bilinear"], ["bilinear", "Bilinear"], ["integer", "Integer"], ["nearest", "Nearest neighbor"]];

// The FPS limit; "0": at its maximum, the monitor's refresh rate.
function fpsLimit(s) { return parseInt(s.fpsLimit, 10) || hz(); }
function hz() { return Math.max(30, state.refreshRate || 60); }

// The shader and Frame Gen / scaling each show the game in a window of their own: only one at a time.
function shaderSub(s) {
  if (!s.shader && s.lsEnabled) return "Turn off Lossless Scaling first";
  const id = s.shaderPreset || "";
  return id.slice(id.lastIndexOf("/") + 1) + (s.shaderScope === "global" ? " \u00b7 Global" : "");
}

function lsfgName(s) { return "LSFG " + (s.fgModel === "4.0" ? "4.0" : "3.1"); }

function frameGenSub(s) {
  return (state.status || {}).frameGen || frameGenInfo(s);
}

function frameGenInfo(s) {
  if (s.frameGen === "adaptive") return `${lsfgName(s)} \u00b7 adaptive \u00b7 ${s.fgTarget === "0" ? hz() : s.fgTarget} fps`;
  if (s.frameGen === "fractional") return `${lsfgName(s)} \u00b7 fractional \u00d7${parseFloat(s.fgFraction || "2.5").toFixed(1)}`;
  return lsfgName(s) + (/^x\d+$/.test(s.frameGen || "") ? ` \u00b7 \u00d7${s.frameGen.slice(1)}` : "") + (s.fgPerformance && s.fgModel !== "4.0" ? " \u00b7 performance" : "");
}

/// The Lossless Scaling switch: everything below can be set first; Frame Gen and scaling start when it is on.
/// A program Sidebar needs and that is not installed (RTSS, HiFi-Cable, Lossless Scaling): its plugin is shown greyed
/// out with a note, and its switch cannot be turned on until it is there.
function missing(id) {
  const c = components.find((x) => x.id === id);
  return !!c && !c.found;
}
const NEEDS = {
  rtss: "RTSS is not installed \u00b7 see Check installed programs",
  hificable: "VB-Audio HiFi-Cable is not installed \u00b7 see Check installed programs",
  lossless: "Lossless Scaling is not installed \u00b7 see Check installed programs",
};

// Lossless Scaling could not scale this game: the question stays until it scales it or is switched off.
function scalingOff(s) { return !!(state.scalingOff && s.lsEnabled && s.scaleStart !== "manual"); }

function lsSwitchRow(s) {
  const parts = [];
  // What is set, always: frame generation (type and mode), then scaling (type and mode).
  if (s.frameGen && s.frameGen !== "off") parts.push(frameGenInfo(s));
  else parts.push("Frame Gen off");
  if (s.scaling !== "none") parts.push((SCALING_OPTIONS.find(([v]) => v === s.scaling) || [, s.scaling])[1]
    + ((s.scaleMode || "auto") === "custom" ? ` \u00d7${(parseFloat(s.scaleFactor) || 1.5).toFixed(2)}` : ""));
  else parts.push("Scaling off");
  const what = parts.join(" \u00b7 ");
  return { kind: "switch", id: "lsEnabled", label: "Lossless Scaling", value: !!s.lsEnabled,
    sub: !s.lsEnabled && s.shader ? "Turn off the shader first" : scalingOff(s) ? "\u26a0 Couldn't scale this game" : (s.scaleStart === "manual" && (state.status || {}).scalingFailed ? "\u26a0 " + state.status.scalingFailed : (state.status || {}).frameGen || what) };
}


function losslessRows() {
  const s = state.settings;
  const fg = s.frameGen || "off";
  const fgMode = fg === "off" ? "off" : fg === "fractional" ? "fractional" : fg === "adaptive" ? "adaptive" : "fixed";
  const fixedN = fgMode === "fixed" ? parseInt(fg.slice(1), 10) || 2 : lastFixed;
  const fgOn = fgMode !== "off";
  const scaled = s.scaling !== "none";
  const sharpened = ["ls1", "fsr", "nis"].includes(s.scaling);
  const custom = (s.scaleMode || "auto") === "custom";
  const manual = s.scaleStart === "manual";
  const gpus = state.gpus || [];
  const displays = state.displays || [];
  const crop = (id, label) => ({ kind: "slider", id, label, min: 0, max: 1000, step: 1, editable: true, unit: "px", zeroIsValue: true,
    value: parseInt(s[id], 10) || 0, toValue: String, format: (n) => `${n} px` });
  return [
    lsSwitchRow(s),
    ...(scalingOff(s)
      ? [{ kind: "note", tone: "warn", text: "Couldn't scale. Are you sure this game is not in exclusive fullscreen? Set it to Borderless." },
         { kind: "action", id: "lsAgain", label: "Yes, activate Lossless Scaling again", sub: "Closes the panel and tries once more",
           run: () => send({ type: "lsAgain" }) }]
      : []),
    { kind: "seg", id: "scaleStart", label: "Scaling mode", value: manual ? "manual" : "auto",
      sub: manual ? "Scales only when you press Scale" : "Scales by itself when the panel closes",
      options: [["auto", "Auto"], ["manual", "Manual"]] },
    ...(manual
      ? [{ kind: "action", id: "lsScale", label: "Scale", disabled: !s.lsEnabled,
          sub: !s.lsEnabled ? "Turn on Lossless Scaling first" : "Closes the panel, counts down and scales the window in front",
          run: () => send({ type: "lsScale" }) }]
      : []),
    { heading: "Frame generation" },
    { kind: "seg", id: "fgModel", label: "Type", value: s.fgModel === "4.0" ? "4.0" : "3.1",
      sub: s.fgModel === "4.0" ? "Cleaner picture, lower latency; \u00d72 needs more GPU. Lossless Scaling 3.3 or newer" : "Lighter on the GPU at \u00d72",
      options: [["3.1", "LSFG 3.1"], ["4.0", "LSFG 4.0"]] },
    { kind: "seg", id: "fgMode", label: "Mode", value: fgMode, disabled: missing("lossless") && fgMode === "off",
      sub: missing("lossless") ? NEEDS.lossless : frameGenSub(s),
      options: [["off", "Off"], ["fixed", "Fixed"], ["fractional", "Fractional"], ["adaptive", "Adaptive"]],
      set: (v) => setSetting("frameGen", v === "off" ? "off" : v === "fixed" ? `x${fixedN}` : v) },
    ...(fgMode === "fixed"
      ? [{ kind: "slider", id: "fgMultiplier", label: "Multiplier", min: 2, max: 20, step: 1, value: fixedN,
          format: (n) => `\u00d7${n}`, commit: (n) => { lastFixed = n; setSetting("frameGen", `x${n}`); } }]
      : []),
    ...(fgMode === "fractional"
      ? [{ kind: "slider", id: "fgFraction", label: "Multiplier", min: 1.1, max: 10, step: 0.1,
          value: parseFloat(s.fgFraction) || 2.5, toValue: (n) => n.toFixed(1), format: (n) => `\u00d7${n.toFixed(1)}` }]
      : []),
    ...(fgMode === "adaptive"
      ? [{ kind: "slider", id: "fgTarget", label: "Target FPS", sub: s.fgTarget === "0" ? "Your monitor's refresh rate" : "Frames added as needed",
          min: 30, max: hz(), step: 1, value: s.fgTarget === "0" ? hz() : Math.min(hz(), parseInt(s.fgTarget, 10)),
          toValue: (n) => (n >= hz() ? "0" : String(n)), format: (n) => `${n} fps` }]
      : []),
    { kind: "slider", id: "flowScale", label: "Flow scale", sub: "Lower for 4K or weaker GPUs",
      min: 25, max: 100, step: 5, value: parseInt(s.flowScale, 10) || 100, toValue: String, format: (n) => `${n}%` },
    // LSFG 4.0 has no lighter variant; the choice for 3.1 is kept.
    ...(s.fgModel === "4.0" ? [] : [{ kind: "switch", id: "fgPerformance", label: "Performance", value: s.fgPerformance,
      sub: "Lighter on the GPU, slightly less precise" }]),

    { heading: "Scaling" },
    { kind: "cycle", id: "scaling", label: "Type", value: s.scaling, options: SCALING_OPTIONS,
      sub: s.scaling === "ls1" ? "From your Lossless Scaling" : "" },
    ...(sharpened
      ? [{ kind: "slider", id: "scaleSharpness", label: "Sharpness", min: 0, max: 10, step: 1,
          value: parseInt(s.scaleSharpness, 10), toValue: String, format: (n) => String(n) }]
      : []),
    ...(s.scaling === "ls1"
      ? [{ kind: "switch", id: "ls1Performance", label: "Performance", value: s.ls1Performance, sub: "Lighter LS1 model" }]
      : []),
    { kind: "seg", id: "scaleMode", label: "Mode", value: s.scaleMode || "auto",
      options: [["auto", "Auto"], ["custom", "Custom"]],
      sub: custom ? "Scales by the factor" : "Fills the screen from the game window" },
    ...(custom
      ? [{ kind: "slider", id: "scaleFactor", label: "Factor", min: 1, max: 10, step: 0.05,
          value: parseFloat(s.scaleFactor) || 1.5, toValue: (n) => String(Math.round(n * 100) / 100), format: (n) => `\u00d7${n.toFixed(2)}` },
         { kind: "switch", id: "scaleResize", label: "Resize before scaling", value: s.scaleResize,
          sub: scaled ? "Makes the game window smaller by the factor first"
            : "Type Off: fills the screen without upscaling" }]
      : [{ kind: "seg", id: "scaleFit", label: "Fit", value: s.scaleFit,
          options: [["stretch", "Fullscreen"], ["fit", "Aspect ratio"]] }]),

    { heading: "Rendering" },
    { kind: "cycle", id: "fgSync", label: "Sync mode", value: s.fgSync || "default",
      options: [["off", "Off (allow tearing)"], ["default", "Default"], ["vsync", "V-Sync"], ["vsync2", "V-Sync \u00bd"], ["vsync3", "V-Sync \u2153"]],
      sub: { off: "Lowest latency, may tear", default: "No tearing, no V-Sync", vsync: "Full refresh rate",
             vsync2: "Half the refresh rate", vsync3: "A third of the refresh rate" }[s.fgSync || "default"] },
    { kind: "slider", id: "fgLatency", label: "Max frame latency", min: 1, max: 10, step: 1,
      value: parseInt(s.fgLatency, 10) || 3, toValue: String, format: (n) => String(n), sub: "3 suits most games, 10 for two GPUs" },
    { kind: "switch", id: "fgGsync", label: "G-Sync support", value: s.fgGsync, sub: "For G-Sync / FreeSync monitors" },
    { kind: "switch", id: "fgHdr", label: "HDR support", value: s.fgHdr, sub: "For HDR games and screens (uses more VRAM)" },
    { kind: "switch", id: "fgDrawFps", label: "Draw FPS", value: s.fgDrawFps, sub: "Real and shown frame rate, top left" },

    { heading: "Capture" },
    { kind: "seg", id: "fgCapture", label: "Capture API", value: s.fgCapture, options: [["wgc", "WGC"], ["dxgi", "DXGI"]],
      sub: s.fgCapture === "dxgi" ? "Desktop Duplication of the game's monitor" : "Windows Graphics Capture of the game window" },
    { kind: "seg", id: "fgQueue", label: "Queue target", value: s.fgQueue || "0", options: [["0", "0"], ["1", "1"], ["2", "2"]],
      sub: { "0": "Lowest latency, may stutter", "1": "Balanced", "2": "For unsteady capture" }[s.fgQueue || "0"] },

    { heading: "Cursor" },
    { kind: "switch", id: "cursorClip", label: "Clip cursor", value: s.cursorClip, sub: "Keeps the pointer inside the game" },
    { kind: "switch", id: "cursorSpeed", label: "Adjust cursor speed", value: s.cursorSpeed, sub: "Slower pointer by the scale factor" },
    { kind: "switch", id: "cursorHide", label: "Hide cursor", value: s.cursorHide },
    { kind: "switch", id: "cursorScale", label: "Scale cursor", value: s.cursorScale, sub: "The pointer is scaled with the picture" },

    { heading: "Crop input" },
    crop("cropLeft", "Left"), crop("cropTop", "Top"), crop("cropRight", "Right"), crop("cropBottom", "Bottom"),

    { heading: "GPU & display" },
    // The GPUs with their names from Windows; saved is the role (an old Sidebar saved the name).
    { kind: "cycle", stack: true, id: "fgGpu", label: "Preferred GPU",
      value: gpus.some((g) => g.value === s.fgGpu) ? s.fgGpu : ((gpus.find((g) => g.name === s.fgGpu) || {}).value || ""),
      options: [["", "Auto"], ...gpus.map((g) => [g.value, g.label])], sub: "The GPU that runs frame generation and scaling" },
    { kind: "cycle", stack: true, id: "fgDisplay", label: "Output display", value: s.fgDisplay || "",
      options: [["", "Game's monitor"], ...displays.map((d) => [d.id, d.name])] },

    { heading: "Behaviour" },
    { kind: "switch", id: "fgMultiDisplay", label: "Multi display mode", value: s.fgMultiDisplay,
      sub: "Keeps showing while another window is in front" },
    { kind: "note", text: "Frame Gen uses LSFG from your own Lossless Scaling (Steam); it does not run itself. " +
      "The FPS limit (RTSS) caps the game's real frames, frame generation multiplies them." },
  ];
}

// ---------- rendering ----------

function el(tag, cls, text) {
  const e = document.createElement(tag);
  if (cls) e.className = cls;
  if (text !== undefined) e.textContent = text; // always textContent: game names come from other programs
  return e;
}

function paintHints() {
  const back = document.getElementById("hintBack");
  if (back) back.textContent = page === "home" ? "B  Close" : "B  Back";
  // The back arrow at the top left, on every page: one step back, on the overview it closes the panel (as B).
  const arrow = document.getElementById("backArrow");
  if (arrow) { arrow.setAttribute("aria-label", page === "home" ? "Close" : "Back"); arrow.title = page === "home" ? "Close" : "Back"; }
  const pager = document.getElementById("hintPager");
  if (pager) pager.hidden = !PLUGINS.includes(page);
}

// While a slider is dragged with the mouse the page is not redrawn: a redraw replaces the slider under the pointer and
// the drag stops ("stuck" sliders). The redraw waits until the button is released.
let sliderDrag = false;
let renderPending = false;
function endSliderDrag() {
  if (!sliderDrag) return;
  sliderDrag = false;
  if (renderPending) { renderPending = false; render(); }
}
window.addEventListener("pointerup", endSliderDrag, true);
window.addEventListener("pointercancel", endSliderDrag, true);
window.addEventListener("blur", endSliderDrag);

function render() {
  document.documentElement.dataset.look = state.look;
  if (sliderDrag) { renderPending = true; return; }
  paintHints();
  document.getElementById("gameName").textContent = state.game ? state.game.name : "Desktop";
  document.getElementById("gameSub").textContent = state.game
    ? (state.perGame ? "Per-game profile" : "Global profile") + " \u00b7 " + state.game.exe
    : "No game detected";

  for (const p of ALL_PAGES) document.getElementById("page-" + p).hidden = p !== page;
  clearInterval(componentsTimer);
  if (page === "setup") componentsTimer = setInterval(() => send({ type: "components" }), 3000);

  const container = document.getElementById("page-" + page);
  container.replaceChildren();
  const focusables = [];

  for (const row of rowsFor(page)) {
    if (row.heading) { container.append(el("div", "heading", row.heading)); continue; }
    if (row.kind === "note") { container.append(el("p", "note" + (row.tone ? " " + row.tone : ""), row.text)); continue; }
    if (row.kind === "meter") { container.append(meterView()); continue; }

    const r = el("div", "row" + (row.disabled ? " disabled" : "") + (row.stack ? " stack" : ""));
    const left = el("div");
    left.append(el("div", "row-label", row.label));
    if (row.sub) left.append(el("div", "row-sub", row.sub));
    r.append(left);

    if (row.kind === "search") {
      const input = el("input", "slider-number search-input");
      input.type = "search";
      input.value = row.value !== undefined ? row.value : eqQuery;
      input.placeholder = row.placeholder || "";
      input.addEventListener("input", () => { if (row.onInput) row.onInput(input.value); else eqQuery = input.value; });
      input.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); row.run(input.value); } });
      r.classList.add("stack");
      r.append(input);
      row.input = input;
    } else if (row.kind === "seg") {
      const seg = el("div", "seg");
      for (const [value, label] of row.options) {
        const b = el("button", value === row.value ? "on" : "", label);
        b.type = "button";
        b.setAttribute("aria-pressed", value === row.value ? "true" : "false");
        b.addEventListener("click", () => setValue(row, value));
        seg.append(b);
      }
      r.append(seg);
    } else if (row.kind === "slider") {
      const wrap = el("div", "slider");
      const input = el("input");
      input.type = "range";
      input.min = row.min; input.max = row.max; input.step = row.step; input.value = row.value;
      fillSlider(input);
      input.disabled = !!row.disabled;
      input.tabIndex = -1;
      input.addEventListener("pointerdown", () => { if (!input.disabled) sliderDrag = true; });
      let label;
      if (row.editable) {
        // A number field to type the value in (mouse and keyboard); empty or below the range means Off.
        label = el("input", "slider-number");
        label.type = "text";
        label.inputMode = "numeric";
        label.maxLength = 4;
        // FPS limit: empty (or 0) is Off; other fields (crop) take 0 as a value.
        const offAtMin = !row.zeroIsValue;
        label.value = offAtMin && row.value <= row.min ? "" : String(row.value);
        label.placeholder = offAtMin ? "Off" : String(row.min);
        label.setAttribute("aria-label", row.label);
        const commitTyped = () => {
          const n = parseInt(label.value, 10);
          const v = !offAtMin ? (Number.isFinite(n) ? Math.min(row.max, Math.max(row.min, n)) : row.min)
            : !Number.isFinite(n) || n <= 0 ? row.min : Math.min(row.max, Math.max(row.min + 1, n)); // empty or 0 = Off
          slide(row, v, input, null);
          label.value = offAtMin && v <= row.min ? "" : String(v);
        };
        label.addEventListener("change", commitTyped);
        label.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); commitTyped(); label.blur(); } });
        label.addEventListener("click", (e) => e.stopPropagation());
        input.addEventListener("input", () => { label.value = offAtMin && +input.value <= row.min ? "" : input.value; slide(row, +input.value, input, null); });
        wrap.append(input, label);
        if (row.unit) wrap.append(el("span", "slider-unit", row.unit));
      } else {
        label = el("span", "slider-value", row.format(row.value));
        input.addEventListener("input", () => { label.textContent = row.format(+input.value); slide(row, +input.value, input, label); });
        wrap.append(input, label);
      }
      row.input = input; row.valueLabel = label;
      r.append(wrap);
    } else if (row.kind === "cycle") {
      // Mouse: arrows step back and forward, the value opens the list of all options. Controller: left / right, A opens the list.
      const current = row.options.find(([v]) => v === row.value) || row.options[0];
      const group = el("div", "cycle-group");
      const prev = el("button", "cycle-arrow", "\u2039");
      const value = el("button", "cycle", current ? current[1] : "");
      const next = el("button", "cycle-arrow", "\u203a");
      for (const [b, dir] of [[prev, -1], [next, +1]]) {
        b.type = "button";
        b.tabIndex = -1;
        b.addEventListener("click", (e) => { e.stopPropagation(); cycle(row, dir); });
      }
      value.type = "button";
      value.tabIndex = -1;
      value.addEventListener("click", (e) => { e.stopPropagation(); openPicker(row); });
      prev.setAttribute("aria-label", "Previous");
      next.setAttribute("aria-label", "Next");
      group.append(prev, value, next);
      r.append(group);
    } else if (row.kind === "plugin") {
      // A plugin, as in Decky: the row opens its page; it is switched on and off there.
      r.classList.add("plugin");
      if (!row.disabled) r.append(el("span", "chevron", "\u203a"));
      r.addEventListener("click", () => activate(row));
    } else if (row.kind === "remove") {
      // An entry with a red X on the right that removes it.
      const x = el("button", "remove-x", "\u2715");
      x.type = "button";
      x.tabIndex = -1;
      x.setAttribute("aria-label", "Remove " + row.label);
      x.addEventListener("click", (e) => { e.stopPropagation(); activate(row); });
      r.append(x);
    } else if (row.kind === "shortcut") {
      // What it is on the left, "Change shortcut" beside it; one that may be missing has a red X as well (left / right on the controller).
      const group = el("div", "shortcut");
      const change = el("button", "action", row.button);
      change.type = "button";
      change.tabIndex = -1;
      change.addEventListener("click", (e) => { e.stopPropagation(); row.run(); });
      group.append(change);
      if (row.remove) {
        const x = el("button", "remove-x" + (removePicked === row.id ? " picked" : ""), "\u2715");
        x.type = "button";
        x.tabIndex = -1;
        x.setAttribute("aria-label", "Remove the shortcut");
        x.addEventListener("click", (e) => { e.stopPropagation(); row.remove(); });
        group.append(x);
      } else group.append(el("div", "no-remove")); // its place stays, so the buttons are in line
      r.append(group);
    } else if (row.kind === "switch") {
      const sw = el("button", "switch" + (row.value ? " on" : ""));
      sw.type = "button";
      sw.setAttribute("role", "switch");
      sw.setAttribute("aria-checked", row.value ? "true" : "false");
      sw.setAttribute("aria-label", row.label);
      sw.disabled = !!row.disabled;
      sw.addEventListener("click", () => activate(row));
      r.append(sw);
    } else if (row.kind === "action") {
      const b = el("button", "action" + (row.danger ? " danger" : "") + (row.warn ? " warn" : ""), row.label);
      b.type = "button";
      b.addEventListener("click", () => activate(row));
      if (row.sub) { const wrap = el("div"); wrap.append(b, el("div", "row-sub", row.sub)); r.replaceChildren(wrap); }
      else r.replaceChildren(b);
    }

    if (row.kind !== "info") {
      r.addEventListener("mousemove", (e) => {
        if (!mouseMoved(e) || focusIndex === focusables.indexOf(row)) return;
        focusIndex = focusables.indexOf(row);
        paintFocus();
      });
      row.element = r;
      focusables.push(row);
    }
    container.append(r);
  }

  current = focusables;
  focusIndex = Math.min(focusIndex, Math.max(0, focusables.length - 1));
  paintFocus();
  syncPicker();
}

// Whether the mouse itself was moved. A page that slides or scrolls under a resting pointer sends mouse events too: the
// panel opened with the selection on whatever row came to lie under it.
// While the panel slides under a resting pointer that cannot be seen here (at 175 % the positions are rounded and jump by one):
// until the app has seen the mouse itself move, no mouse event counts and nothing lights up under the pointer.
let mouseAt = null, mouseUsed = false;
function useMouse(on) { mouseUsed = on; mouseAt = pointerAt = null; document.documentElement.classList.toggle("mouse-rests", !on); }
function mouseMoved(e) {
  if (!mouseUsed) return false;
  const from = mouseAt;
  mouseAt = { x: e.screenX, y: e.screenY };
  return !!from && Math.abs(from.x - e.screenX) + Math.abs(from.y - e.screenY) > 0;
}

// The pointer is seen only while the mouse is used: not when the panel opens over it, and not with controller or keys.
let pointerAt = null;
const showPointer = (on) => { document.documentElement.classList.toggle("no-pointer", !on); if (!on) pointerAt = null; };
document.addEventListener("mousemove", (e) => {
  if (!mouseUsed) return;
  if (pointerAt && (pointerAt.x !== e.screenX || pointerAt.y !== e.screenY)) showPointer(true);
  pointerAt = { x: e.screenX, y: e.screenY };
}, true);
document.addEventListener("keydown", () => showPointer(false), true);

// The panel opens where it was closed in a plugin (page, selection and scroll height), as long as nothing changed around
// it: with another game, back on the desktop or after a restart it starts with the overview from the top.
const PLUGIN_PAGES = [...PLUGINS, ...Object.keys(SUBMENUS), "overlayHidden", "autoeq", "channels"];
let closedAt = null;
function rememberPlace() {
  closedAt = PLUGIN_PAGES.includes(page) ? { page, focusIndex, top: document.getElementById("page-" + page).scrollTop } : null;
}
function reopen() {
  const at = closedAt && closedAt.page === page ? closedAt : null;
  openPage(at ? page : "home");
  if (at) { focusIndex = Math.min(at.focusIndex, Math.max(0, current.length - 1)); paintFocus(); }
  document.getElementById("page-" + page).scrollTo({ top: at ? at.top : 0, behavior: "instant" });
  mouseAt = null; // where the pointer rests now does not count
}

let current = [];
let setupShownOnce = false;

function paintFocus() {
  current.forEach((row, i) => row.element.classList.toggle("focus", i === focusIndex));
  document.getElementById("backArrow")?.classList.toggle("focus", focusIndex === BACK_ARROW);
  if (focusIndex === BACK_ARROW) { document.getElementById("page-" + page).scrollTo({ top: 0 }); return; }
  const f = current[focusIndex];
  // Keep the focused row comfortably inside the page, with a little of the next row in view.
  if (f) f.element.scrollIntoView({ block: "nearest", behavior: "smooth" });
}

// ---------- actions ----------

// After a redraw the search field is a new element: give it the keyboard back.
function focusSearch() {
  const input = document.querySelector("#page-" + page + " input.search-input");
  if (input) { input.focus(); const n = input.value.length; try { input.setSelectionRange(n, n); } catch { } }
}

function setValue(row, value) {
  if (row.disabled) return;
  if (row.set) { row.set(value); return; }
  // What is already running wins: the second one stays off until the first is turned off.
  if (row.id === "shader" && value && state.settings.lsEnabled) { render(); return; }
  if (row.id === "surround" || row.id === "surroundRoom") { switchingUntil = Date.now() + 3000; setTimeout(render, 3100); }
  if (row.id === "lsEnabled" && value && state.settings.shader) { render(); return; }
  state.settings[row.id] = value; // optimistic, the app answers with the stored state
  send({ type: "set", key: row.id, value });
  render();
}

// ---------- option list (like a drop-down) ----------
// A click on a value (or A on its row) opens a list of all options: up / down move, A or a click chooses, B closes.

let picker = null; // { id, label, options: [[value, label]], index }

function openPicker(row) {
  if (!row || row.disabled || !row.options || !row.options.length) return;
  const index = Math.max(0, row.options.findIndex(([v]) => v === row.value));
  picker = { id: row.id, label: row.label, options: row.options, index };
  paintPicker();
}

// The open list follows its row: a device plugged in now appears at once, one unplugged goes. The marked entry stays marked.
function syncPicker() {
  if (!picker) return;
  const row = current.find((r) => r.id === picker.id);
  if (!row || row.disabled || !row.options || !row.options.length) { closePicker(); return; }
  if (JSON.stringify(row.options) === JSON.stringify(picker.options)) return;
  const marked = (picker.options[picker.index] || [])[0];
  const at = row.options.findIndex(([v]) => v === marked);
  const top = document.querySelector("#picker .picker-list")?.scrollTop || 0;
  picker = { ...picker, options: row.options, index: at >= 0 ? at : Math.min(picker.index, row.options.length - 1) };
  paintPicker();
  const list = document.querySelector("#picker .picker-list");
  if (list) { list.scrollTop = top; list.children[picker.index]?.scrollIntoView({ block: "nearest" }); }
}

function closePicker() {
  picker = null;
  document.getElementById("picker")?.remove();
}

function choosePicker(i) {
  if (!picker) return;
  const value = picker.options[i][0];
  const id = picker.id;
  closePicker();
  const row = current.find((r) => r.id === id);
  if (row && row.value !== value) setValue(row, value);
}

function paintPicker() {
  document.getElementById("picker")?.remove();
  if (!picker) return;
  const shade = el("div", "picker-shade");
  shade.id = "picker";
  shade.addEventListener("click", closePicker);
  const box = el("div", "picker");
  box.addEventListener("click", (e) => e.stopPropagation());
  box.append(el("div", "picker-title", picker.label));
  const list = el("div", "picker-list");
  picker.options.forEach(([, label], i) => {
    const item = el("button", "picker-item" + (i === picker.index ? " focus" : ""), label);
    item.type = "button";
    item.addEventListener("mousemove", (e) => { if (!mouseMoved(e) || picker.index === i) return; picker.index = i; list.querySelectorAll(".picker-item").forEach((b, j) => b.classList.toggle("focus", j === i)); });
    item.addEventListener("click", () => choosePicker(i));
    list.append(item);
  });
  box.append(list);
  shade.append(box);
  document.querySelector(".panel").append(shade);
  list.children[picker.index]?.scrollIntoView({ block: "center" });
}

function pickerNav(key) {
  if (key === "up" || key === "down") {
    picker.index = Math.min(picker.options.length - 1, Math.max(0, picker.index + (key === "up" ? -1 : 1)));
    const items = document.querySelectorAll("#picker .picker-item");
    items.forEach((b, j) => b.classList.toggle("focus", j === picker.index));
    items[picker.index]?.scrollIntoView({ block: "nearest" });
  } else if (key === "a") choosePicker(picker.index);
  else if (key === "b") closePicker();
}

function activate(row) {
  if (!row || row.disabled) return;
  if (row.kind === "switch") setValue(row, !row.value);
  else if (row.kind === "cycle") openPicker(row);
  else if (row.kind === "action" || row.kind === "remove") row.run();
  else if (row.kind === "shortcut") { const x = row.remove && removePicked === row.id; removePicked = ""; if (x) row.remove(); else row.run(); }
  else if (row.kind === "plugin") { if (row.run) row.run(); else openSubmenu(row.page); }
  else if (row.kind === "search" && row.input) { row.input.focus(); if (row.input.value) row.run(row.input.value); }
}

function cycle(row, dir) {
  const n = row.options.length;
  if (!n) return;
  const i = Math.max(0, row.options.findIndex(([v]) => v === row.value));
  setValue(row, row.options[(i + dir + n) % n][0]);
}

// Sliders change at once on screen and tell the app when the value rests (no engine restart per step).
const slideTimers = {};
// The part of the track up to the handle has the look's colour.
function fillSlider(input) { input.style.setProperty("--p", ((input.value - input.min) / (input.max - input.min || 1)) * 100 + "%"); }
function slide(row, n, input, label) {
  if (row.disabled) return;
  n = Math.min(row.max, Math.max(row.min, n));
  row.value = n;
  if (input) { input.value = n; fillSlider(input); }
  if (label) { if (label.tagName === "INPUT") label.value = !row.zeroIsValue && n <= row.min ? "" : String(n); else label.textContent = row.format(n); }
  if (row.live) row.live(n); // heard while it moves, saved once it rests
  clearTimeout(slideTimers[row.id]);
  slideTimers[row.id] = setTimeout(() => {
    if (row.commit) { row.commit(n); return; }
    const value = row.toValue(n);
    if (state.settings[row.id] === value) return;
    state.settings[row.id] = value;
    send({ type: "set", key: row.id, value });
  }, row.delay || 350);
}

let removePicked = ""; // the shortcut row whose red X is chosen with the controller
function step(row, dir) {
  if (row && row.kind === "shortcut") { removePicked = dir > 0 && row.remove ? row.id : ""; render(); return; }
  if (row && row.kind === "slider") {
    const stepSize = row.padStep || row.step;
    const n = Math.round((row.value + dir * stepSize - row.min) / row.step) * row.step + row.min;
    slide(row, parseFloat(n.toFixed(6)), row.input, row.valueLabel);
    return;
  }
  if (row && row.kind === "cycle") { cycle(row, dir); return; }
  if (!row || row.kind !== "seg" || row.disabled) return;
  const i = row.options.findIndex(([v]) => v === row.value);
  const next = row.options[Math.min(row.options.length - 1, Math.max(0, i + dir))];
  if (next[0] !== row.value) setValue(row, next[0]);
}

function switchPage(dir) {
  const i = PLUGINS.indexOf(page);
  if (i < 0) return; // LB / RB go through the plugins' pages
  let next = i;
  do next = (next + dir + PLUGINS.length) % PLUGINS.length; while (next !== i && locked(PLUGINS[next]));
  if (next !== i) openPage(PLUGINS[next]);
}

function dropRemove() { if (removePicked) { removePicked = ""; render(); } }

let shownAt = -1000; // a press from just before the panel came must not choose anything in it
function nav(key) {
  if (key === "a" && performance.now() - shownAt < 400) return;
  if (state.padNote === "asking") { if (key === "b") send({ type: "padKeys", value: false }); return; }
  if (state.hotkeyNote === "asking") { if (key === "b") send({ type: "panelKeys", value: false }); return; }
  if (capturingPct) { if (key === "b") endPctCapture(); return; }
  if (capturingShaderKey) { if (key === "b") { capturingShaderKey = ""; render(); } return; }
  if (picker) { pickerNav(key); return; }
  const row = current[focusIndex];
  switch (key) {
    case "up": dropRemove(); focusIndex = Math.max(BACK_ARROW, focusIndex - 1); paintFocus(); break;
    case "down": dropRemove(); focusIndex = Math.min(current.length - 1, focusIndex + 1); paintFocus(); break;
    case "left": step(row, -1); break;
    case "right": step(row, +1); break;
    case "a": if (focusIndex === BACK_ARROW) nav("b"); else activate(row); break;
    case "b":
      if (page === "shaderBrowse" && browsePath && browsePath.length) { browsePath.pop(); focusIndex = 0; render(); }
      else if (SUBMENUS[page]) backTo(SUBMENUS[page]);
      else if (page === "setup" && state.showSetup) send({ type: "close" }); // first setup: B closes the panel, the page comes again until "Done"
      else if (page === "setup") openPage("home");
      else if (page === "autoeq" || page === "channels") openPage("sound");
      else if (page === "overlayHidden") openPage("overlay");
      else if (page !== "home") openPage("home");
      else send({ type: "close" });
      break;
    case "lb": switchPage(-1); break;
    case "rb": switchPage(+1); break;
  }
}

// ---------- input ----------

document.addEventListener("keydown", (e) => {
  if (capturingPct) { capturePct(e); return; }
  if (capturingShaderKey) { captureShaderKey(e); return; }
  if (e.target && e.target.classList && e.target.classList.contains("slider-number")) {
    if (e.key === "Escape") e.target.blur();
    return; // typing a number: arrows and digits belong to the field
  }
  const map = { ArrowUp: "up", ArrowDown: "down", ArrowLeft: "left", ArrowRight: "right", Enter: "a", " ": "a", Escape: "b", PageUp: "lb", PageDown: "rb" };
  const key = map[e.key];
  if (!key) return;
  e.preventDefault();
  nav(key);
});

document.getElementById("hintBack")?.addEventListener("click", () => nav("b"));
document.getElementById("backArrow")?.addEventListener("click", () => nav("b"));
document.getElementById("hintPrev")?.addEventListener("click", () => nav("lb"));
document.getElementById("hintNext")?.addEventListener("click", () => nav("rb"));


// "b" on the setup page goes back to settings instead of closing


if (host) {
  host.addEventListener("message", (e) => {
    const msg = e.data;
    if (!msg || typeof msg !== "object") return;
    if (msg.type === "state") {
      const gameBefore = state.game ? state.game.exe : "";
      state = { ...state, ...msg, settings: { ...state.settings, ...(msg.settings || {}) } };
      if (gameBefore !== (state.game ? state.game.exe : "") && PLUGIN_PAGES.includes(page)) openPage("home"); // another game, or the desktop
      else render();
      if (msg.showSetup && page !== "setup" && !setupShownOnce) { setupShownOnce = true; page = "setup"; focusIndex = 0; send({ type: "components" }); render(); }
    } else if (msg.type === "pad") {
      watchPad(!!msg.on);
    } else if (msg.type === "shaders") {
      shaderList = Array.isArray(msg.items) ? msg.items : [];
      shaderImports = Array.isArray(msg.imports) ? msg.imports : [];
      shaderFavorites = Array.isArray(msg.favorites) ? msg.favorites : [];
      if (page.startsWith("shader")) render();
    } else if (msg.type === "shaderSnapshot") {
      snapshotNote = msg.note || "";
      if (page.startsWith("shader")) render();
    } else if (msg.type === "shaderParams") {
      shaderParams = { preset: msg.preset, items: Array.isArray(msg.items) ? msg.items : [], error: msg.error || "" };
      if (page.startsWith("shader")) render();
    } else if (msg.type === "shaderImport") {
      shaderImport = { busy: !!msg.busy, error: msg.error || "" };
      if (page.startsWith("shader")) render();
    } else if (msg.type === "shaderProfiles") {
      shaderProfiles = { recent: msg.recent || [], error: msg.error || "" };
      if (page.startsWith("shader")) render();
    } else if (msg.type === "components") {
      const before = JSON.stringify(components);
      components = Array.isArray(msg.items) ? msg.items : [];
      if (JSON.stringify(components) !== before) render();
    } else if (msg.type === "eqResults") {
      eqResults = Array.isArray(msg.items) ? msg.items : [];
      eqStatus = msg.error || (eqResults.length ? `${eqResults.length} headphones` : "Nothing found");
      if (page === "autoeq") render();
    } else if (msg.type === "eqDone") {
      eqStatus = msg.ok ? "Using " + msg.name : (msg.error || "This profile could not be used");
      if (msg.ok) {
        const o = state.surroundOptions || {};
        const slots = Array.isArray(o.eqSlots) ? [...o.eqSlots] : [null, null, null];
        slots[Number.isInteger(o.eqSlot) ? o.eqSlot : 0] = msg.name;
        state.surroundOptions = { ...o, eq: true, eqName: msg.name, eqSlots: slots };
        // Done: the search and its results are not kept.
        eqQuery = ""; eqResults = []; eqStatus = "";
        page = "sound"; focusIndex = 0;
      }
      render();
    } else if (msg.type === "chainCheck") {
      chainProblem = msg.problem || null;
      if (page === "sound") render();
    } else if (msg.type === "roomsImported") {
      const skipped = msg.skipped || [];
      roomNote = (msg.added ? `Imported ${msg.added} preset${msg.added === 1 ? "" : "s"}` : "Nothing imported") +
        (skipped.length ? ` \u00b7 not a HeSuVi preset: ${skipped.join(", ")}` : "");
      render();
    } else if (msg.type === "outputCheck") {
      output = { device: msg.device || output.device || "", problem: msg.problem || null, fix: msg.fix || null, switching: !!msg.switching };
      if (!output.problem && !output.switching) switchingUntil = 0; // switched
      if (page === "sound" || page === "home") render();
    } else if (msg.type === "meter") {
      updateMeter(msg);
    } else if (msg.type === "mouse") {
      useMouse(true);
    } else if (msg.type === "hidden") {
      useMouse(false);
      rememberPlace();
      if (capturingPct || capturingShaderKey) { capturingPct = false; capturingShaderKey = ""; render(); }
    } else if (msg.type === "nav") {
      showPointer(false);
      const pageAt = Date.now();
      nav(msg.key);
      requestAnimationFrame(() => requestAnimationFrame(() => send({ type: "mess", key: msg.key, at: msg.at, ui: msg.ui, page: pageAt, drawn: Date.now() })));
    } else if (msg.type === "shown") {
      shownAt = performance.now();
      useMouse(false);
      showPointer(false);
      if (state.showSetup) { page = "setup"; focusIndex = 0; send({ type: "components" }); render(); }
      else { send({ type: "components" }); reopen(); }
      // Tell the app once the new content is on screen: then it slides the panel in.
      requestAnimationFrame(() => requestAnimationFrame(() => send({ type: "painted" })));
    }
  });
}

render();
send({ type: "ready" });

// ---------- Channel meter (as in Decky Headphone Surround and Live Meter) ----------
// The channels as they arrive from the game, before Sidebar's routing: L, R, C, Lfe, Lss, Rss, Lrs, Rrs
// (Ls, Rs for 5.1). Blue from -60 dB to 0 dB, with a calm release.

function meterIntensity(level) {
  if (!level || level <= 0) return 0;
  const db = 20 * Math.log10(level);
  return Math.min(1, Math.max(0, (db - METER_FLOOR_DB) / -METER_FLOOR_DB));
}

const METER_SLOTS = ["L", "R", "C", "Lfe", "Lss", "Rss", "Lrs", "Rrs"];
const METER_ALIAS = { Ls: "Lss", Rs: "Rss" }; // 5.1's surround pair sits on the side slots

function meterView() {
  const box = el("div", "meter");
  box.id = "meter";
  const cells = el("div", "meter-cells");
  box.append(cells, el("div", "meter-line"));
  paintMeter(box);
  return box;
}

function paintMeter(box) {
  box = box || document.getElementById("meter");
  if (!box) return;
  const cells = box.querySelector(".meter-cells");
  // Level meters as in Live Meter and Virtual Surround Host: always the same eight bars of the same size (-60 to 0 dB,
  // the channel's name below); channels the source does not have stay dark.
  if (cells.children.length !== METER_SLOTS.length) {
    cells.replaceChildren(...METER_SLOTS.map((n) => {
      const cell = el("div", "meter-cell");
      const bar = el("div", "meter-bar");
      bar.append(el("div", "meter-fill"));
      cell.append(bar, el("div", "meter-name", n));
      return cell;
    }));
    cells.style.gridTemplateColumns = `repeat(${METER_SLOTS.length}, 1fr)`;
  }
  METER_SLOTS.forEach((slot, i) => {
    const at = meter.names.findIndex((n) => (METER_ALIAS[n] || n) === slot);
    const intensity = at >= 0 ? meterIntensity(meter.levels[at]) : 0;
    const cell = cells.children[i];
    cell.classList.toggle("lit", intensity > 0);
    cell.classList.toggle("unused", at < 0);
    // Up at once, only the way down is smoothed: a short peak is over before a smooth rise gets there.
    const fill = cell.querySelector(".meter-fill"), height = intensity * 100;
    fill.style.transition = height > (parseFloat(fill.style.height) || 0) ? "none" : "";
    fill.style.height = height.toFixed(1) + "%";
  });
  const s = state.settings;
  const line = box.querySelector(".meter-line");
  const fromSurround = meter.source === "surround";
  line.textContent = !meter.names.length ? "Waiting for audio\u2026"
    : !fromSurround ? "Measured at the Windows output"
    : meter.names.length >= 8 ? ROUTING_TEXT[routingName(s)]
    : meter.names.length === 6 ? "5.1" : "";
  line.classList.toggle("swapped", fromSurround && meter.names.length >= 8 && routingName(s) !== "standard");
}

function updateMeter(msg) {
  const names = Array.isArray(msg.names) ? msg.names : [];
  const levels = Array.isArray(msg.levels) ? msg.levels : [];
  const same = names.join() === meter.names.join();
  meter = {
    source: msg.source || "",
    names,
    levels: levels.map((l, i) => Math.max(l, same ? (meter.levels[i] || 0) * METER_RELEASE : 0)),
  };
  paintMeter();
}

// The setup page waits for what is being installed (HiFi-Cable's setup, Lossless Scaling in Steam): it asks again every
// 3 seconds while it is open, so a missing program turns into a tick as soon as it is there.
setInterval(() => { if (page === "setup") send({ type: "components" }); }, 3000);
