/* ==================== OFFICIAL CS2 PANORAMA SVG ICONS (100% offline) ==================== */
/* Uses CSS mask-image so every Valve CS2 vector inherits currentColor cleanly. */
const CS2_EQUIP_ICONS = new Set([
  "ak47", "m4a1", "m4a1_silencer", "awp", "ssg08", "famas", "galilar", "aug", "sg556", "g3sg1", "scar20",
  "deagle", "glock", "usp_silencer", "hkp2000", "p250", "fiveseven", "tec9", "cz75a", "elite", "revolver",
  "mp9", "mac10", "mp7", "mp5sd", "ump45", "p90", "bizon",
  "mag7", "nova", "xm1014", "sawedoff", "negev", "m249",
  "hegrenade", "flashbang", "smokegrenade", "molotov", "incgrenade", "decoy", "inferno",
  "knife", "taser", "c4", "defuser", "armor", "armor_helmet", "flashbang_assist",
]);

const CS2_WEAPON_ALIASES = {
  ak: "ak47",
  m4a4: "m4a1",
  m4a1s: "m4a1_silencer",
  m4a1silencer: "m4a1_silencer",
  scout: "ssg08",
  galil: "galilar",
  sg553: "sg556",
  usp: "usp_silencer",
  usps: "usp_silencer",
  p2000: "hkp2000",
  deag: "deagle",
  r8: "revolver",
  duals: "elite",
  dualberettas: "elite",
  berettas: "elite",
  fiveseven57: "fiveseven",
  cz: "cz75a",
  cz75: "cz75a",
  mp5: "mp5sd",
  ump: "ump45",
  ppbizon: "bizon",
  xm: "xm1014",
  mag: "mag7",
  zeus: "taser",
  he: "hegrenade",
  flash: "flashbang",
  smoke: "smokegrenade",
  molly: "molotov",
  fire: "inferno",
  bomb: "c4",
  kit: "defuser",
};

const CS2_TAG_SVG = {
  wall: `<svg class="cs-ico cs-ico-tag" viewBox="0 0 14 14" aria-hidden="true"><path d="M5.5 1.5h3v11h-3v-11z" fill="currentColor" opacity="0.45"/><path d="M1 7h12M10 4.8L13 7l-3 2.2" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" stroke-linejoin="round"/></svg>`,
  noscope: `<svg class="cs-ico cs-ico-tag" viewBox="0 0 14 14" aria-hidden="true"><circle cx="7" cy="7" r="4.5" fill="none" stroke="currentColor" stroke-width="1.3" opacity="0.65"/><path d="M2 12L12 2" stroke="currentColor" stroke-width="1.5" stroke-linecap="round"/></svg>`,
  air: `<svg class="cs-ico cs-ico-tag" viewBox="0 0 14 14" aria-hidden="true"><path d="M7 2l4.2 5H8.5v5h-3V7H2.8L7 2z" fill="currentColor"/></svg>`,
  movement: `<svg class="cs-ico" viewBox="0 0 14 14" aria-hidden="true"><path d="M1.5 7h11M4.2 4.3L1.5 7l2.7 2.7M9.8 4.3L12.5 7 9.8 9.7" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" stroke-linejoin="round"/></svg>`,
  spray: `<svg class="cs-ico" viewBox="0 0 14 14" aria-hidden="true"><circle cx="7" cy="11.2" r="1.2" fill="currentColor"/><circle cx="6.8" cy="8.2" r="1.2" fill="currentColor"/><circle cx="5.2" cy="5.4" r="1.2" fill="currentColor"/><circle cx="8.6" cy="4.8" r="1.2" fill="currentColor"/><circle cx="10.8" cy="3.1" r="1.1" fill="currentColor"/></svg>`,
  opening: `<svg class="cs-ico" viewBox="0 0 14 14" aria-hidden="true"><path d="M8.2 1.2L2.8 7.8h3.7L5.8 12.8l5.4-6.6H7.5l.7-5z" fill="currentColor"/></svg>`,
};

function csMaskSpan(file, cls = "cs-mask") {
  const url = `icons/cs2/${file}.svg`;
  return `<span class="${cls}" style="-webkit-mask-image:url('${url}');mask-image:url('${url}')" aria-hidden="true"></span>`;
}

function csWeaponIcon(name) {
  const raw = String(name || "").toLowerCase().trim().replace(/^weapon_/, "");
  const clean = raw.replace(/[^a-z0-9_]/g, "");
  const compact = clean.replace(/_/g, "");
  if (CS2_EQUIP_ICONS.has(clean)) {
    const isSq = clean === "hegrenade" || clean === "flashbang" || clean === "smokegrenade" || clean === "molotov" || clean === "incgrenade" || clean === "decoy" || clean === "inferno" || clean === "c4" || clean === "defuser" || clean === "armor" || clean === "armor_helmet" || clean === "flashbang_assist";
    return csMaskSpan(clean, isSq ? "cs-mask cs-mask-sq" : "cs-mask cs-mask-w");
  }
  const alias = CS2_WEAPON_ALIASES[compact] || CS2_WEAPON_ALIASES[clean];
  if (alias) {
    const isSq = alias === "hegrenade" || alias === "flashbang" || alias === "smokegrenade" || alias === "molotov" || alias === "incgrenade" || alias === "decoy" || alias === "inferno" || alias === "c4" || alias === "defuser" || alias === "armor" || alias === "armor_helmet";
    return csMaskSpan(alias, isSq ? "cs-mask cs-mask-sq" : "cs-mask cs-mask-w");
  }
  if (clean.includes("knife") || clean.includes("bayonet") || clean.includes("karambit")) return csMaskSpan("knife", "cs-mask cs-mask-w");
  if (clean.includes("flash")) return csMaskSpan("flashbang", "cs-mask cs-mask-sq");
  if (clean.includes("smoke")) return csMaskSpan("smokegrenade", "cs-mask cs-mask-sq");
  if (clean.includes("molotov") || clean.includes("incgrenade") || clean.includes("inferno")) return csMaskSpan("molotov", "cs-mask cs-mask-sq");
  if (clean.includes("hegrenade")) return csMaskSpan("hegrenade", "cs-mask cs-mask-sq");
  if (clean.includes("m4a1s") || clean.includes("m4a1_silencer")) return csMaskSpan("m4a1_silencer", "cs-mask cs-mask-w");
  if (clean.includes("m4a4") || clean.includes("m4a1")) return csMaskSpan("m4a1", "cs-mask cs-mask-w");
  if (clean.includes("usp")) return csMaskSpan("usp_silencer", "cs-mask cs-mask-w");
  if (clean.includes("ak")) return csMaskSpan("ak47", "cs-mask cs-mask-w");
  if (clean.includes("awp")) return csMaskSpan("awp", "cs-mask cs-mask-w");
  if (clean.includes("scout") || clean.includes("ssg08")) return csMaskSpan("ssg08", "cs-mask cs-mask-w");
  if (clean.includes("deagle") || clean.includes("desert")) return csMaskSpan("deagle", "cs-mask cs-mask-w");
  if (clean.includes("glock")) return csMaskSpan("glock", "cs-mask cs-mask-w");
  return "";
}

function csTagIcon(tag) {
  const t = String(tag || "").toUpperCase();
  if (t.includes("HS") || t.includes("HEAD")) return csMaskSpan("kill_headshot", "cs-mask cs-mask-tag");
  if (t.includes("CLUTCH")) return csMaskSpan("shield", "cs-mask cs-mask-tag");
  if (t.includes("SMOKE")) return csMaskSpan("map_smoke", "cs-mask cs-mask-tag");
  if (t.includes("BLIND") || t.includes("FLASH")) return csMaskSpan("flashbang_assist", "cs-mask cs-mask-tag");
  if (t.includes("WALL")) return CS2_TAG_SVG.wall;
  if (t.includes("NOSCOPE")) return CS2_TAG_SVG.noscope;
  if (t.includes("AIR")) return CS2_TAG_SVG.air;
  return "";
}

const CS2_WEAPON_NAMES = {
  ak47: "AK-47",
  m4a1: "M4A4",
  m4a1_silencer: "M4A1-S",
  m4a1_silencer_off: "M4A1-S",
  awp: "AWP",
  ssg08: "SSG 08",
  scout: "SSG 08",
  famas: "FAMAS",
  galilar: "Galil AR",
  aug: "AUG",
  sg556: "SG 553",
  g3sg1: "G3SG1",
  scar20: "SCAR-20",
  deagle: "Desert Eagle",
  glock: "Glock-18",
  usp_silencer: "USP-S",
  usp_silencer_off: "USP-S",
  hkp2000: "P2000",
  p2000: "P2000",
  p250: "P250",
  fiveseven: "Five-SeveN",
  tec9: "Tec-9",
  cz75a: "CZ75-Auto",
  elite: "Dual Berettas",
  revolver: "R8 Revolver",
  mp9: "MP9",
  mac10: "MAC-10",
  mp7: "MP7",
  mp5sd: "MP5-SD",
  ump45: "UMP-45",
  p90: "P90",
  bizon: "PP-Bizon",
  mag7: "MAG-7",
  nova: "Nova",
  xm1014: "XM1014",
  sawedoff: "Sawed-Off",
  m249: "M249",
  negev: "Negev",
  taser: "Zeus x27",
  zeus: "Zeus x27",
  hegrenade: "HE Grenade",
  flashbang: "Flashbang",
  smokegrenade: "Smoke Grenade",
  molotov: "Molotov",
  incgrenade: "Incendiary",
  inferno: "Fire",
  decoy: "Decoy",
  c4: "C4",
  planted_c4: "C4",
  knife: "Knife",
};

function csWeaponName(name) {
  const raw = String(name || "").trim();
  const key = raw.toLowerCase().replace(/^weapon_/, "");
  if (CS2_WEAPON_NAMES[key]) return CS2_WEAPON_NAMES[key];
  const compact = key.replace(/[^a-z0-9]/g, "");
  if (CS2_WEAPON_NAMES[compact]) return CS2_WEAPON_NAMES[compact];
  const alias = CS2_WEAPON_ALIASES[compact] || CS2_WEAPON_ALIASES[key];
  if (alias && CS2_WEAPON_NAMES[alias]) return CS2_WEAPON_NAMES[alias];
  if (key.includes("knife") || key.includes("bayonet") || key.includes("karambit")) return "Knife";
  return raw;
}

function csPillarIcon(id) {
  const k = String(id || "").toLowerCase();
  if (k === "aim") return csMaskSpan("crosshair", "cs-mask cs-mask-sq");
  if (k === "utility") return csMaskSpan("hegrenade", "cs-mask cs-mask-sq");
  if (k === "teamplay") return csMaskSpan("shield", "cs-mask cs-mask-sq");
  return CS2_TAG_SVG[k] || "";
}
