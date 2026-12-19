// Sidebar UI. Renders the pages, handles mouse, keyboard and controller navigation,
// and talks to the app through window.chrome.webview messages.
"use strict";

const host = window.chrome && window.chrome.webview ? window.chrome.webview : null;
const send = (msg) => { if (host) host.postMessage(msg); else console.log("send", msg); };

let state = {
  game: null,
  perGame: false,
  settings: { fgFraction: "2.5", fgQueue: "1", cursorClip: false, cursorSpeed: false, cursorHide: false, cursorScale: false,
    cropLeft: "0", cropTop: "0", cropRight: "0", cropBottom: "0", scaleMode: "auto", scaleFactor: "1.5", scaleResize: false,
    fgHdr: false, fgGsync: false, fgDrawFps: false, fgGpu: "", fgDisplay: "", fgMultiDisplay: false, overlay: "off", overlaySize: "linux", overlayMode: "games", overlayOnePct: false, overlaySmoothLs: true, fpsLimit: "off", frameGen: "off", fgTarget: "0", flowScale: "100", fgPerformance: false,
    fgCapture: "wgc", fgSync: "default", fgLatency: "3", scaling: "none", scaleSharpness: "5", scaleFit: "fit", ls1Performance: false, swapSideRear: false, surround: false, surroundMode: "headphones", shader: false, shaderPreset: "crt-vibe/notexture-any-game", shaderSource: "native", shaderPixelSize: "1", shaderBilinear: true, shaderParams: {}, speakerOrder: "standard", surroundRoom: "Studio Small - WDR Control Room 1" },
  hotkey: "Ctrl + Alt + P",
  status: {},
  autostart: false,
  version: "",
  refreshRate: 60,
};
let meter = { names: [], levels: [] };
const METER_FLOOR_DB = -60;
const METER_RELEASE = 0.8; // per update (20 per second): Live Meter's 0.93 per frame at 60 frames per second
let page = "quick";
let focusIndex = 0;

const pages = ["quick", "overlay", "lossless", "shader", "settings"];
let shaderList = [];
let browsePath = null; // folder segments shown on the shader page
let components = [];
let output = { device: "", problem: null, fix: null }; // the output check (as in Virtual Surround Host)
let shaderParams = { preset: null, items: [] }; // parameters of the current preset, from the app
let componentsTimer = null;

// Each row: kind "seg" (choose one), "switch" (on/off) or "action" (a button).
function quickRows() {
  const s = state.settings;
  return [
    { heading: "Game" },
    { kind: "switch", id: "perGame", label: "Per-game profile",
      sub: state.game ? "Settings apply to this game only" : "Open the panel over a game to use this",
      value: state.perGame, disabled: !state.game, set: (v) => send({ type: "perGame", value: v }) },
    { heading: "Performance" },
    { kind: "seg", id: "overlay", label: "Overlay", value: s.overlay,
      options: [["off", "Off"], ["1", "1"], ["2", "2"], ["3", "3"], ["4", "4"]] },
    { kind: "action", id: "openOverlay", label: "Overlay settings \u203a", run: () => { page = "overlay"; focusIndex = 0; render(); } },
    fpsLimitRow(s),
    { kind: "seg", id: "frameGen", label: "Frame Gen", value: s.frameGen, sub: frameGenSub(s),
      options: quickFrameGenOptions(s) },
    { kind: "cycle", id: "scaling", label: "Scaling", value: s.scaling, options: SCALING_OPTIONS,
      sub: s.scaling === "none" && s.shader ? "Turns off the shader" : "" },
    { kind: "action", id: "openLossless", label: "Frame Gen & scaling settings \u203a", run: () => { page = "lossless"; focusIndex = 0; render(); } },
    { heading: "Audio and video" },
    { kind: "switch", id: "surround", label: "Surround", value: s.surround,
      sub: (state.status || {}).surround || (s.surround && (state.status || {}).surroundDevice) ||
        ({ headphones: "Headphones \u00b7 virtual 7.1", speakers51: "Speakers \u00b7 5.1 via ASIO", speakers71: "Speakers \u00b7 7.1 via ASIO" }[s.surroundMode] || "") },
    { kind: "meter" },
    { kind: "info", label: "Windows output", sub: output.device || "\u2026" },
    ...(output.problem
      ? [{ kind: "action", id: "fixOutput", warn: true, label: (output.fix || "Fix") + " \u203a", sub: output.problem,
          run: () => send({ type: "fixOutput" }) }]
      : []),
    { kind: "seg", id: "surroundMode", label: "Output", value: s.surroundMode,
      options: [["headphones", "Headphones"], ["speakers51", "5.1"], ["speakers71", "7.1"]] },
    ...(s.surroundMode !== "speakers51"
      ? [{ kind: "switch", id: "swapSideRear", label: "Swap side and rear", value: s.swapSideRear,
          sub: s.swapSideRear ? "Side/Rear swapped · for games that mix up the surround pairs" : "Standard channel routing" }]
      : []),
    ...(s.surroundMode !== "headphones"
      ? [(state.asioDrivers || []).length
          ? { kind: "cycle", stack: true, id: "asioDriver", label: "ASIO driver", value: state.asioDriver || state.asioDrivers[0],
              options: state.asioDrivers.map((d) => [d, d]), sub: "Used for 5.1 and 7.1",
              set: (v) => { state.asioDriver = v; send({ type: "asioDriver", value: v }); } }
          : { kind: "info", label: "ASIO driver", sub: "No ASIO driver found" }]
      : []),
    ...(s.surroundMode === "speakers71"
      ? [{ kind: "cycle", id: "speakerOrder", label: "Channel order", value: s.speakerOrder,
          options: [["standard", "1 2 3 4 7 8 5 6"], ["straight", "1 2 3 4 5 6 7 8"]] }]
      : []),
    ...(s.surroundMode === "headphones" && (state.rooms || []).length
      ? [{ kind: "cycle", id: "surroundRoom", label: "Room", value: s.surroundRoom, options: state.rooms.map((r) => [r.id, r.name]) }]
      : []),
    { kind: "switch", id: "shader", label: "Shader", value: s.shader, sub: shaderSub(s) },
    { kind: "action", id: "browseShaders", label: "Choose shader \u203a", run: () => openShaderPage() },
    { kind: "action", id: "shaderSettings", label: "Shader settings \u203a", run: () => openShaderSettings() },
  ];
}

function settingsRows() {
  return [
    { heading: "General" },
    { kind: "switch", id: "autostart", label: "Start with Windows", sub: "Runs in the background, no tray icon",
      value: !!state.autostart, set: (v) => send({ type: "autostart", value: v }) },
    { heading: "Open the panel" },
    { kind: "info", label: "Keyboard", sub: state.hotkey },
    { kind: "cycle", id: "controllerShortcut", label: "Controller", value: state.controllerShortcut || "auto",
      options: [["auto", "Xbox + Y or View + Y"], ["guide", "Xbox + Y"], ["view", "View + Y"], ["lbrb", "LB + RB + Y"]],
      set: (v) => send({ type: "controllerShortcut", value: v }) },
    { kind: "note", text: "In Windows\u2019 Xbox mode the Xbox button belongs to Game Bar: open Sidebar with View + Y there. " +
      "On the desktop, if the Xbox button also opens Game Bar, turn off \u201cOpen Xbox Game Bar using this button on a controller\u201d in Settings \u203a Gaming \u203a Xbox Game Bar." },
    { kind: "action", id: "openSetup", label: "Components and setup", run: () => { page = "setup"; focusIndex = 0; render(); } },
    { heading: "About" },
    { kind: "info", label: "Sidebar", sub: state.version ? "Version " + state.version : "" },
    { kind: "note", text: "Frame Gen uses LSFG 3.1 from your Lossless Scaling (Steam). LSFG 4 follows." },
    { kind: "action", id: "quit", label: "Quit Sidebar", danger: true, run: () => send({ type: "quit" }) },
  ];
}

function setupRows() {
  const rows = [
    { heading: "Setup" },
    { kind: "note", text: "Sidebar brings its own engines. Two programs come from their official sites; Sidebar finds them by itself and uses its own copies, so your desktop versions stay as they are." },
  ];
  for (const c of components) {
    if (c.action) {
      rows.push({ kind: "action", id: "get-" + c.id, label: c.actionLabel + " \u00b7 " + c.name, sub: c.purpose, run: () => send({ type: "openComponent", id: c.id }) });
    } else {
      rows.push({ kind: "info", label: c.name, sub: (c.found ? "\u2713 " : "\u2717 ") + c.detail + " \u00b7 " + c.purpose });
    }
  }
  rows.push({ kind: "action", id: "done", label: "Done", run: () => { send({ type: "setupDone" }); page = "quick"; focusIndex = 0; render(); } });
  return rows;
}

function presetLabel(id) {
  if (!id) return "";
  const i = id.lastIndexOf("/");
  return id.slice(0, i).split("/").join(" \u203a ") + " \u203a " + id.slice(i + 1);
}

function openShaderPage() {
  const id = state.settings.shaderPreset || "";
  browsePath = id.includes("/") ? id.slice(0, id.lastIndexOf("/")).split("/") : [];
  page = "shader";
  focusIndex = 0;
  render();
}

// A folder browser over all WinGlass presets ("category/sub/name"): folders first, then the presets here.
function shaderRows() {
  if (browsePath === null) browsePath = [];
  const s = state.settings;
  const here = browsePath.join("/");
  const rows = [
    { kind: "switch", id: "shader", label: "Shader", value: s.shader, sub: shaderSub(s) },
    { kind: "action", id: "shaderSettings", label: "Shader settings \u203a", run: () => openShaderSettings() },
    { heading: browsePath.length ? "All \u203a " + browsePath.join(" \u203a ") : "All shaders \u00b7 " + shaderList.length },
  ];
  if (browsePath.length) rows.push({ kind: "action", id: "up", label: "\u2039 Back", run: () => { browsePath.pop(); focusIndex = 0; render(); } });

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
        if (!state.settings.shader) { state.settings.shader = true; send({ type: "set", key: "shader", value: true }); }
        render();
      } });
  }
  return rows;
}

function rowsFor(p) { return p === "quick" ? quickRows() : p === "overlay" ? overlayRows() : p === "lossless" ? losslessRows() : p === "shaderSettings" ? shaderSettingsRows() : p === "setup" ? setupRows() : p === "shader" ? shaderRows() : settingsRows(); }

// ---------- Overlay (LT MangoHud) ----------

const OVERLAY_LEVELS = [["off", "Off"], ["1", "1"], ["2", "2"], ["3", "3"], ["4", "4"]];
const OVERLAY_LEVEL_NOTES = { off: "Hidden", "1": "Frame rate", "2": "Horizontal bar", "3": "Extended", "4": "Detailed" };

function overlayRows() {
  const s = state.settings;
  const on = s.overlay !== "off";
  return [
    { heading: "LT MangoHud" },
    { kind: "seg", id: "overlay", label: "Level", value: s.overlay, options: OVERLAY_LEVELS, sub: OVERLAY_LEVEL_NOTES[s.overlay] || "" },
    { kind: "seg", id: "overlaySize", label: "Size", value: s.overlaySize || "linux", disabled: !on,
      options: [["linux", "Like Linux"], ["screen", "Same size"]],
      sub: (s.overlaySize || "linux") === "linux" ? "24 px, as on Linux" : "Same share of every screen" },
    { kind: "seg", id: "overlayMode", label: "Show", value: s.overlayMode || "games", disabled: !on,
      options: [["games", "In games"], ["always", "Always"]] },
    { heading: "Frame times" },
    { kind: "switch", id: "overlayOnePct", label: "1% low", value: !!s.overlayOnePct, disabled: !on, sub: "Levels 2\u20134" },
    { kind: "action", id: "resetPct", label: "Start 1% low over", disabled: !on || !s.overlayOnePct,
      run: () => send({ type: "overlayResetPct" }) },
    { heading: "Frame Gen" },
    { kind: "switch", id: "overlaySmoothLs", label: "Smooth with frame generation", value: s.overlaySmoothLs !== false, disabled: !on,
      sub: "Draws the overlay on the CPU while frames are generated, so it does not stutter" },
  ];
}

// ---------- Shader settings (as in Decky Glass: source resolution, pixel size, filter, parameters) ----------

const SOURCE_OPTIONS = [["native", "Native"], ["240p", "240p"], ["480p", "480i/p"], ["144p", "144p"], ["160p", "160p"], ["192p", "192p"], ["manual", "Manual"]];
const SOURCE_NOTES = { native: "Full resolution, pixel size 1 (CRT Vibe, FakeHDR \u2026)", "240p": "NES, SNES, Mega Drive, PS1, N64, Saturn, Arcade",
  "480p": "PS2, GameCube, Wii, Dreamcast", "144p": "Game Boy, Game Boy Color", "160p": "Game Boy Advance", "192p": "Nintendo DS", manual: "Pixel size set by hand" };

let shaderSettingsFrom = "quick";
function openShaderSettings() {
  if (page !== "shaderSettings") shaderSettingsFrom = page;
  page = "shaderSettings";
  focusIndex = 0;
  send({ type: "shaderParams" });
  render();
}

function decimals(step) {
  const t = String(step);
  return t.includes("e-") ? parseInt(t.split("e-")[1], 10) : t.includes(".") ? Math.min(4, t.split(".")[1].length) : 0;
}

function shaderSettingsRows() {
  const s = state.settings;
  const params = shaderParams.preset === s.shaderPreset ? shaderParams.items : [];
  const rows = [
    { heading: presetLabel(s.shaderPreset) },
    { kind: "cycle", id: "shaderSource", label: "Source resolution", value: s.shaderSource, options: SOURCE_OPTIONS,
      sub: SOURCE_NOTES[s.shaderSource] || "" },
    ...(s.shaderSource === "manual"
      ? [{ kind: "slider", id: "shaderPixelSize", label: "Pixel size", min: 1, max: 20, step: 0.25,
          value: parseFloat(s.shaderPixelSize) || 1, toValue: (n) => String(n), format: (n) => "\u00d7" + n.toFixed(2).replace(/\.?0+$/, "") }]
      : []),
    { kind: "switch", id: "shaderBilinear", label: "Bilinear filtering", value: s.shaderBilinear, disabled: s.shaderSource === "native",
      sub: "Averages each source pixel when scaling down (removes the mosaic)" },
    { heading: params.length ? `Parameters (${params.length})` : "Parameters" },
  ];
  if (shaderParams.preset !== s.shaderPreset) rows.push({ kind: "note", text: "Loading parameters\u2026" });
  else if (!params.length) rows.push({ kind: "note", text: "This preset has no parameters." });
  for (const p of params) {
    const d = decimals(p.step);
    const changed = Object.prototype.hasOwnProperty.call(s.shaderParams || {}, p.name);
    rows.push({ kind: "slider", stack: true, id: "param:" + p.name, label: p.desc + (changed ? "  \u2022" : ""),
      min: p.min, max: p.max, step: p.step, padStep: Math.max(p.step, (p.max - p.min) / 100),
      value: changed ? s.shaderParams[p.name] : p.def, format: (n) => n.toFixed(d),
      commit: (n) => {
        state.settings.shaderParams = { ...(state.settings.shaderParams || {}) };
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
  if (key === "frameGen" && value !== "off") state.settings.shader = false;
  send({ type: "set", key, value });
  render();
}
const SCALING_OPTIONS = [["none", "Off"], ["ls1", "LS1"], ["fsr", "AMD FSR"], ["nis", "NVIDIA NIS"], ["sgsr", "Snapdragon GSR"],
  ["bicubic", "Bicubic"], ["sharpbilinear", "Sharp bilinear"], ["bilinear", "Bilinear"], ["integer", "Integer"], ["nearest", "Nearest neighbor"]];

function hz() { return Math.max(30, state.refreshRate || 60); }

// The shader and Frame Gen / scaling each show the game in a window of their own: only one at a time.
function shaderSub(s) {
  if (!s.shader && (s.frameGen !== "off" || s.scaling !== "none")) return "Turns off Frame Gen and scaling";
  return presetLabel(s.shaderPreset);
}

function frameGenSub(s) {
  const status = (state.status || {}).frameGen;
  if (status) return status;
  if (s.frameGen === "off" && s.shader) return "Turns off the shader";
  if (s.frameGen === "adaptive") return `Adaptive \u00b7 ${s.fgTarget === "0" ? hz() : s.fgTarget} fps`;
  if (s.frameGen === "fractional") return `LSFG 3.1 \u00b7 fractional \u00d7${parseFloat(s.fgFraction || "2.5").toFixed(1)}`;
  return "LSFG 3.1" + (s.fgPerformance ? " \u00b7 performance" : "");
}

function fpsLimitRow(s) {
  // Off, then 10 fps up to the monitor's refresh rate in steps of 1.
  return { kind: "slider", id: "fpsLimit", label: "FPS limit", sub: (state.status || {}).fpsLimit || "", editable: true, unit: "fps",
    min: 9, max: hz(), step: 1, value: s.fpsLimit === "off" ? 9 : Math.min(hz(), parseInt(s.fpsLimit, 10) || 9),
    toValue: (n) => (n <= 9 ? "off" : String(n)), format: (n) => (n <= 9 ? "Off" : `${n} fps`) };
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
  const gpus = state.gpus || [];
  const displays = state.displays || [];
  const crop = (id, label) => ({ kind: "slider", id, label, min: 0, max: 1000, step: 1, editable: true, unit: "px", zeroIsValue: true,
    value: parseInt(s[id], 10) || 0, toValue: String, format: (n) => `${n} px` });
  return [
    { heading: "Frame generation" },
    { kind: "info", label: "Type", sub: "LSFG 3.1 \u00b7 from your Lossless Scaling" },
    { kind: "seg", id: "fgMode", label: "Mode", value: fgMode, sub: frameGenSub(s),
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
    { kind: "slider", id: "flowScale", label: "Flow scale", sub: "Lower for 4K or weaker GPUs", disabled: !fgOn,
      min: 25, max: 100, step: 5, value: parseInt(s.flowScale, 10) || 100, toValue: String, format: (n) => `${n}%` },
    { kind: "switch", id: "fgPerformance", label: "Performance", value: s.fgPerformance, disabled: !fgOn,
      sub: "Lighter on the GPU, slightly less precise" },

    { heading: "Scaling" },
    { kind: "cycle", id: "scaling", label: "Type", value: s.scaling, options: SCALING_OPTIONS,
      sub: s.scaling === "none" && s.shader ? "Turns off the shader" : s.scaling === "ls1" ? "From your Lossless Scaling" : "" },
    ...(sharpened
      ? [{ kind: "slider", id: "scaleSharpness", label: "Sharpness", min: 0, max: 10, step: 1,
          value: parseInt(s.scaleSharpness, 10), toValue: String, format: (n) => String(n) }]
      : []),
    ...(s.scaling === "ls1"
      ? [{ kind: "switch", id: "ls1Performance", label: "Performance", value: s.ls1Performance, sub: "Lighter LS1 model" }]
      : []),
    { kind: "seg", id: "scaleMode", label: "Mode", value: s.scaleMode || "auto", disabled: !scaled,
      options: [["auto", "Auto"], ["custom", "Custom"]],
      sub: custom ? "Scales by the factor" : "Fills the screen from the game window" },
    ...(custom
      ? [{ kind: "slider", id: "scaleFactor", label: "Factor", min: 1, max: 10, step: 0.05, disabled: !scaled,
          value: parseFloat(s.scaleFactor) || 1.5, toValue: (n) => String(Math.round(n * 100) / 100), format: (n) => `\u00d7${n.toFixed(2)}` },
         { kind: "switch", id: "scaleResize", label: "Resize before scaling", value: s.scaleResize, disabled: !scaled,
          sub: "Makes the game window smaller by the factor first (for borderless games)" }]
      : [{ kind: "seg", id: "scaleFit", label: "Fit", value: s.scaleFit, disabled: !scaled || s.scaling === "integer",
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
    { kind: "seg", id: "fgQueue", label: "Queue target", value: s.fgQueue || "1", options: [["0", "0"], ["1", "1"], ["2", "2"]],
      sub: { "0": "Lowest latency, may stutter", "1": "Balanced (recommended)", "2": "For unsteady capture" }[s.fgQueue || "1"] },

    { heading: "Cursor" },
    { kind: "switch", id: "cursorClip", label: "Clip cursor", value: s.cursorClip, sub: "Keeps the pointer inside the game" },
    { kind: "switch", id: "cursorSpeed", label: "Adjust cursor speed", value: s.cursorSpeed, sub: "Slower pointer by the scale factor" },
    { kind: "switch", id: "cursorHide", label: "Hide cursor", value: s.cursorHide },
    { kind: "switch", id: "cursorScale", label: "Scale cursor", value: s.cursorScale, sub: "The pointer is scaled with the picture" },

    { heading: "Crop input" },
    crop("cropLeft", "Left"), crop("cropTop", "Top"), crop("cropRight", "Right"), crop("cropBottom", "Bottom"),

    { heading: "GPU & display" },
    { kind: "cycle", stack: true, id: "fgGpu", label: "Preferred GPU", value: s.fgGpu || "",
      options: [["", "Auto"], ...gpus.map((g) => [g, g])], sub: "The GPU that runs frame generation and scaling" },
    { kind: "cycle", stack: true, id: "fgDisplay", label: "Output display", value: s.fgDisplay || "",
      options: [["", "Game's monitor"], ...displays.map((d) => [d.id, d.name])] },

    { heading: "Behaviour" },
    { kind: "switch", id: "fgMultiDisplay", label: "Multi display mode", value: s.fgMultiDisplay,
      sub: "Keeps showing while another window is in front" },
    { kind: "note", text: "Frame Gen uses LSFG 3.1 from your own Lossless Scaling (Steam); it does not run itself. " +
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
  if (back) back.textContent = page === "quick" ? "B  Close" : "B  Back";
}

function render() {
  paintHints();
  document.getElementById("gameName").textContent = state.game ? state.game.name : "Desktop";
  document.getElementById("gameSub").textContent = state.game
    ? (state.perGame ? "Per-game profile" : "Global profile") + " \u00b7 " + state.game.exe
    : "No game detected";

  for (const p of ["quick", "overlay", "lossless", "shader", "shaderSettings", "settings", "setup"]) document.getElementById("page-" + p).hidden = p !== page;
  for (const p of pages) document.querySelector(`.rail-btn[data-page="${p}"]`).classList.toggle("active", p === page || (p === "settings" && page === "setup") || (p === "shader" && page === "shaderSettings"));
  clearInterval(componentsTimer);
  if (page === "setup") componentsTimer = setInterval(() => send({ type: "components" }), 3000);

  const container = document.getElementById("page-" + page);
  container.replaceChildren();
  const focusables = [];

  for (const row of rowsFor(page)) {
    if (row.heading) { container.append(el("div", "heading", row.heading)); continue; }
    if (row.kind === "note") { container.append(el("p", "note", row.text)); continue; }
    if (row.kind === "meter") { container.append(meterView()); continue; }

    const r = el("div", "row" + (row.disabled ? " disabled" : "") + (row.stack ? " stack" : ""));
    const left = el("div");
    left.append(el("div", "row-label", row.label));
    if (row.sub) left.append(el("div", "row-sub", row.sub));
    r.append(left);

    if (row.kind === "seg") {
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
      input.disabled = !!row.disabled;
      input.tabIndex = -1;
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
      // Mouse: arrows step back and forward, the value itself steps forward. Controller: left / right, A.
      const current = row.options.find(([v]) => v === row.value) || row.options[0];
      const group = el("div", "cycle-group");
      const prev = el("button", "cycle-arrow", "\u2039");
      const value = el("button", "cycle", current ? current[1] : "");
      const next = el("button", "cycle-arrow", "\u203a");
      for (const [b, dir] of [[prev, -1], [value, +1], [next, +1]]) {
        b.type = "button";
        b.tabIndex = -1;
        b.addEventListener("click", (e) => { e.stopPropagation(); cycle(row, dir); });
      }
      prev.setAttribute("aria-label", "Previous");
      next.setAttribute("aria-label", "Next");
      group.append(prev, value, next);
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
      r.addEventListener("mouseenter", () => { focusIndex = focusables.indexOf(row); paintFocus(); });
      row.element = r;
      focusables.push(row);
    }
    container.append(r);
  }

  current = focusables;
  focusIndex = Math.min(focusIndex, Math.max(0, focusables.length - 1));
  paintFocus();
}

let current = [];
let setupShownOnce = false;

function paintFocus() {
  current.forEach((row, i) => row.element.classList.toggle("focus", i === focusIndex));
  const f = current[focusIndex];
  // Keep the focused row comfortably inside the page, with a little of the next row in view.
  if (f) f.element.scrollIntoView({ block: "nearest", behavior: "smooth" });
}

// ---------- actions ----------

function setValue(row, value) {
  if (row.disabled) return;
  if (row.set) { row.set(value); return; }
  state.settings[row.id] = value; // optimistic, the app answers with the stored state
  if (row.id === "shader" && value) { state.settings.frameGen = "off"; state.settings.scaling = "none"; }
  if ((row.id === "frameGen" && value !== "off") || (row.id === "scaling" && value !== "none")) state.settings.shader = false;
  send({ type: "set", key: row.id, value });
  render();
}

function activate(row) {
  if (!row || row.disabled) return;
  if (row.kind === "switch") setValue(row, !row.value);
  else if (row.kind === "cycle") cycle(row, +1);
  else if (row.kind === "action") row.run();
}

function cycle(row, dir) {
  const n = row.options.length;
  if (!n) return;
  const i = Math.max(0, row.options.findIndex(([v]) => v === row.value));
  setValue(row, row.options[(i + dir + n) % n][0]);
}

// Sliders change at once on screen and tell the app when the value rests (no engine restart per step).
const slideTimers = {};
function slide(row, n, input, label) {
  if (row.disabled) return;
  n = Math.min(row.max, Math.max(row.min, n));
  row.value = n;
  if (input) input.value = n;
  if (label) { if (label.tagName === "INPUT") label.value = !row.zeroIsValue && n <= row.min ? "" : String(n); else label.textContent = row.format(n); }
  clearTimeout(slideTimers[row.id]);
  slideTimers[row.id] = setTimeout(() => {
    if (row.commit) { row.commit(n); return; }
    const value = row.toValue(n);
    if (state.settings[row.id] === value) return;
    state.settings[row.id] = value;
    send({ type: "set", key: row.id, value });
  }, row.delay || 350);
}

function step(row, dir) {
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
  const i = pages.indexOf(page);
  page = pages[(i + dir + pages.length) % pages.length];
  focusIndex = 0;
  render();
}

function nav(key) {
  const row = current[focusIndex];
  switch (key) {
    case "up": focusIndex = Math.max(0, focusIndex - 1); paintFocus(); break;
    case "down": focusIndex = Math.min(current.length - 1, focusIndex + 1); paintFocus(); break;
    case "left": step(row, -1); break;
    case "right": step(row, +1); break;
    case "a": activate(row); break;
    case "b": if (page === "shaderSettings") { page = shaderSettingsFrom; focusIndex = 0; render(); } else if (page === "shader" && browsePath && browsePath.length) { browsePath.pop(); focusIndex = 0; render(); } else if (page === "setup") { page = "settings"; focusIndex = 0; render(); } else if (page !== "quick") { page = "quick"; focusIndex = 0; render(); } else send({ type: "close" }); break;
    case "lb": switchPage(-1); break;
    case "rb": switchPage(+1); break;
  }
}

// ---------- input ----------

document.addEventListener("keydown", (e) => {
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
document.getElementById("hintPrev")?.addEventListener("click", () => nav("lb"));
document.getElementById("hintNext")?.addEventListener("click", () => nav("rb"));

for (const b of document.querySelectorAll(".rail-btn")) {
  b.addEventListener("click", () => { if (b.dataset.page === "shader") openShaderPage(); else { page = b.dataset.page; focusIndex = 0; render(); } });
}
// "b" on the setup page goes back to settings instead of closing


if (host) {
  host.addEventListener("message", (e) => {
    const msg = e.data;
    if (!msg || typeof msg !== "object") return;
    if (msg.type === "state") {
      state = { ...state, ...msg, settings: { ...state.settings, ...(msg.settings || {}) } };
      render();
      if (msg.showSetup && page !== "setup" && !setupShownOnce) { setupShownOnce = true; page = "setup"; focusIndex = 0; send({ type: "components" }); render(); }
    } else if (msg.type === "shaders") {
      shaderList = Array.isArray(msg.items) ? msg.items : [];
      if (page === "shader") render();
    } else if (msg.type === "shaderParams") {
      shaderParams = { preset: msg.preset, items: Array.isArray(msg.items) ? msg.items : [] };
      if (page === "shaderSettings") render();
    } else if (msg.type === "components") {
      components = Array.isArray(msg.items) ? msg.items : [];
      if (page === "setup") render();
    } else if (msg.type === "outputCheck") {
      output = { device: msg.device || "", problem: msg.problem || null, fix: msg.fix || null };
      if (page === "quick") render();
    } else if (msg.type === "meter") {
      updateMeter(msg);
    } else if (msg.type === "nav") {
      nav(msg.key);
    } else if (msg.type === "shown") {
      if (state.showSetup) { page = "setup"; focusIndex = 0; send({ type: "components" }); render(); }
      else { page = "quick"; focusIndex = 0; render(); }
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
  if (cells.children.length !== meter.names.length) {
    cells.replaceChildren(...meter.names.map((n) => el("div", "meter-cell", n)));
    cells.style.gridTemplateColumns = `repeat(${Math.max(1, meter.names.length)}, 1fr)`;
  }
  meter.levels.forEach((level, i) => {
    const intensity = meterIntensity(level);
    const cell = cells.children[i];
    cell.classList.toggle("lit", intensity > 0);
    cell.style.backgroundColor = intensity > 0 ? `rgba(26, 159, 255, ${(0.25 + 0.75 * intensity).toFixed(2)})` : "";
  });
  const s = state.settings;
  const line = box.querySelector(".meter-line");
  const fromSurround = meter.source === "surround";
  line.textContent = !meter.names.length ? "Waiting for audio\u2026"
    : !fromSurround ? "Measured at the Windows output"
    : meter.names.length >= 8 ? (s.swapSideRear ? "Side/Rear swapped" : "Standard channel routing")
    : meter.names.length === 6 ? "5.1" : "";
  line.classList.toggle("swapped", fromSurround && meter.names.length >= 8 && !!s.swapSideRear);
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
