/* The colours the app wears, remembered on this PC. Loaded in <head>, so the page never flashes in other ones.
   Library follows the open map and Green has its own palette (both in theme.css). Every other colourway is just a
   background and an accent: all other shades are worked out from those two, so any choice stays readable. */
const LOOKS = [
  { id: "library", name: "Library", text: "Follows the map you open", bg: "#33291F", accent: "#DFC08C" },
  { id: "green", name: "Green", text: "Steam as it was in 2003", bg: "#4C5844", accent: "#DCCB63", classic: true },
  { id: "steam", name: "Steam blue", text: "The colours of Steam today", bg: "#1B2838", accent: "#66C0F4" },
  { id: "slate", name: "Slate", text: "Blue-grey and sand", bg: "#2A343E", accent: "#D9C29B" },
  { id: "graphite", name: "Graphite", text: "Only greys", bg: "#2C2C2E", accent: "#D6D6DA" },
  { id: "forest", name: "Forest", text: "Dark green and lime", bg: "#22332A", accent: "#C3CF98" },
  { id: "teal", name: "Teal", text: "Sea green and yellow", bg: "#1D3738", accent: "#E2C878" },
  { id: "wine", name: "Wine", text: "Dark red and rose", bg: "#3A222C", accent: "#EBAFBC" },
  { id: "custom", name: "Your own", text: "Pick your colours below" },
];
const DEFAULT_CUSTOM = { bg: "#33291F", accent: "#DFC08C", classic: false };

/* ---------- Colour sums ---------- */
function hexToHsl(hex) {
  const [r, g, b] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255);
  const max = Math.max(r, g, b), min = Math.min(r, g, b), d = max - min, l = (max + min) / 2;
  if (!d) return { h: 0, s: 0, l };
  const h = max === r ? ((g - b) / d + 6) % 6 : max === g ? (b - r) / d + 2 : (r - g) / d + 4;
  return { h: h * 60, s: d / (1 - Math.abs(2 * l - 1)), l };
}
function hslToHex(h, s, l) {
  const a = s * Math.min(l, 1 - l);
  const part = (n) => { const k = (n + h / 30) % 12; return Math.round((l - a * Math.max(-1, Math.min(k - 3, 9 - k, 1))) * 255).toString(16).padStart(2, "0"); };
  return `#${part(0)}${part(8)}${part(4)}`.toUpperCase();
}
function luminance(hex) {
  const [r, g, b] = [1, 3, 5].map((i) => { const v = parseInt(hex.slice(i, i + 2), 16) / 255; return v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}
function contrast(a, b) {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}
/** The same hue, made lighter until it reads well on the given background. */
function readableOn(back, h, s, l, least) {
  let hex = hslToHex(h, s, l);
  while (contrast(hex, back) < least && l < 1) hex = hslToHex(h, s, l = Math.min(1, l + 0.01));
  return hex;
}

/** Every shade of theme.css from a background and an accent. Light backgrounds are darkened, because the app is dark. */
function buildPalette(bg, accent) {
  const b = hexToHsl(bg), a = hexToHsl(accent);
  const h = b.h, s = Math.min(b.s, 0.55), shade = (light) => hslToHex(h, s, light);
  let l = Math.max(0.07, Math.min(0.26, b.l));
  // Greens and yellows look brighter than other hues, so go by what white text needs on a button.
  while (contrast(shade(l + 0.135), "#F0F0F0") < 5 && l > 0.05) l -= 0.005;
  const hover = shade(l + 0.066), btn = shade(l + 0.135);
  const main = readableOn(hover, a.h, a.s, a.l, 4.5), m = hexToHsl(main);
  return {
    "--bg-page": shade(l), "--bg-top": shade(l * 0.78), "--bg-row": shade(l + 0.035), "--bg-hover": hover, "--bg-well": shade(l * 0.55),
    "--bg-track": shade(l * 0.78), "--bg-btn": btn, "--bg-btn-hover": shade(l + 0.185), "--bg-field": shade(l * 0.7), "--line": shade(l + 0.09),
    "--head": readableOn(btn, h, Math.min(s, 0.25), 0.96, 4.5), "--text": readableOn(hover, h, Math.min(s, 0.18), 0.88, 6), "--muted": readableOn(hover, h, Math.min(s, 0.24), 0.7, 4.5),
    "--accent": main, "--accent-hover": hslToHex(m.h, m.s, Math.min(1, m.l + 0.07)), "--on-accent": hslToHex(m.h, Math.min(m.s, 0.5), 0.08), "--link": main,
    "--edge-hi": shade(l + 0.24), "--edge-lo": shade(l * 0.5), "--pick": pick(m), "--star-hi": hslToHex(m.h, m.s, Math.min(1, m.l + 0.18)), "--star-lo": hslToHex(m.h, Math.min(m.s, 0.5), 0.4),
  };
}

/** A darker accent for the chosen row in the old Steam shapes, dark enough for white text. */
function pick(main) {
  let l = 0.29, hex;
  do hex = hslToHex(main.h, Math.min(main.s, 0.5), l); while (contrast(hex, "#FFFFFF") < 4.6 && (l -= 0.01) > 0);
  return hex;
}

/* ---------- Choosing ---------- */
function currentLook() {
  try { const id = localStorage.getItem("look"); return LOOKS.some((x) => x.id === id) ? id : "library"; } catch { return "library"; }
}
function customLook() {
  try {
    const saved = JSON.parse(localStorage.getItem("lookCustom") || "null"), ok = (c) => /^#[0-9a-f]{6}$/i.test(c || "");
    if (saved && ok(saved.bg) && ok(saved.accent)) return { bg: saved.bg, accent: saved.accent, classic: Boolean(saved.classic) };
  } catch { /* unreadable: start again from the standard colours */ }
  return null;
}
function lookOf(id) {
  return id === "custom" ? { ...LOOKS.find((x) => x.id === id), ...(customLook() || DEFAULT_CUSTOM) } : LOOKS.find((x) => x.id === id);
}

/** Puts a colourway on the page. data-look stands for the shapes: flat (library) or 2003 (green). */
function applyLook(id) {
  const root = document.documentElement, look = lookOf(id);
  root.dataset.look = look.classic ? "green" : id === "library" ? "library" : "plain";
  for (const name of Object.keys(buildPalette("#000000", "#FFFFFF"))) root.style.removeProperty(name);
  if (id !== "library" && id !== "green") for (const [name, value] of Object.entries(buildPalette(look.bg, look.accent))) root.style.setProperty(name, value);
}

function setLook(id) {
  // Your own colours start from the ones you were looking at.
  const from = lookOf(currentLook());
  if (id === "custom" && !customLook()) saveCustom({ bg: from.bg, accent: from.accent, classic: Boolean(from.classic) });
  try { localStorage.setItem("look", id); } catch { /* storage unavailable: lasts until the app closes */ }
  applyLook(id);
  drawLookChoice(id);
}
function saveCustom(custom) {
  try { localStorage.setItem("lookCustom", JSON.stringify(custom)); } catch { /* storage unavailable */ }
}

/** Colours for the open map (Library only). Maps without their own colours, and pages without a map, use the plain ones. */
function setLookMap(map) {
  document.documentElement.dataset.map = String(map || "").toLowerCase().replace(/^(de|cs)_/, "");
}

function drawLookChoice(id = currentLook()) {
  const box = document.getElementById("look-choice");
  if (!box) return;
  const tile = (x) => {
    const look = lookOf(x.id), top = x.id === "green" ? "#3E4637" : buildPalette(look.bg, look.accent)["--bg-top"];
    return `<button type="button" data-look-id="${x.id}" aria-pressed="${x.id === id}"><span class="look-pic" style="--a:${top};--b:${look.bg};--c:${look.accent}"></span><b>${x.name}</b><small>${x.text}</small></button>`;
  };
  const own = lookOf("custom");
  box.innerHTML = `<div class="look-grid" role="group" aria-label="Colours">${LOOKS.map(tile).join("")}</div>
    ${id === "custom" ? `<div class="look-own">
      <div class="set-row"><label for="look-bg">Background <small>Light colours are darkened, so text stays readable.</small></label><input type="color" id="look-bg" value="${own.bg}" /></div>
      <div class="set-row"><label for="look-accent">Buttons and highlights <small>Made lighter when it wouldn't stand out.</small></label><input type="color" id="look-accent" value="${own.accent}" /></div>
      <div class="set-row"><label for="look-classic">Old Steam shapes <small>Raised buttons, folder tabs and the Tahoma font.</small></label><input type="checkbox" id="look-classic" ${own.classic ? "checked" : ""} /></div>
    </div>` : ""}`;
}

function onCustomInput(e) {
  if (!["look-bg", "look-accent", "look-classic"].includes(e.target.id)) return;
  const at = (id) => document.getElementById(id);
  saveCustom({ bg: at("look-bg").value, accent: at("look-accent").value, classic: at("look-classic").checked });
  applyLook("custom");
  const own = lookOf("custom"), pic = document.querySelector('[data-look-id="custom"] .look-pic'); // redrawing would close the colour picker
  for (const [name, value] of [["--a", buildPalette(own.bg, own.accent)["--bg-top"]], ["--b", own.bg], ["--c", own.accent]]) pic.style.setProperty(name, value);
}

applyLook(currentLook());
document.addEventListener("DOMContentLoaded", () => drawLookChoice());
document.addEventListener("input", onCustomInput);
document.addEventListener("click", (e) => {
  const id = e.target.closest?.("[data-look-id]")?.dataset.lookId;
  if (!id) return;
  setLook(id);
  document.querySelector(`[data-look-id="${id}"]`)?.focus();
});
