// Cloudflare Worker proxy for ICSGOPlayers_730/GetNextMatchSharingCode/v1
// Friends only need to provide their SteamID64, Match Auth Code, and known share code.
// Deploy: `npx wrangler deploy` after setting secret `STEAM_WEB_API_KEY`.
//
// Set secret once:
//   npx wrangler secret put STEAM_WEB_API_KEY

export default {
  async fetch(request, env) {
    if (request.method === "OPTIONS") {
      return new Response(null, {
        headers: {
          "Access-Control-Allow-Origin": "*",
          "Access-Control-Allow-Methods": "GET, OPTIONS",
          "Access-Control-Allow-Headers": "Content-Type",
        },
      });
    }

    if (request.method !== "GET") {
      return json({ error: "Method not allowed" }, 405);
    }

    const url = new URL(request.url);
    if (url.pathname !== "/v1/next-share-code") {
      return json({ error: "Not found" }, 404);
    }

    const steamid = (url.searchParams.get("steamid") || "").trim();
    const steamidkey = (url.searchParams.get("steamidkey") || "").trim();
    const knowncode = (url.searchParams.get("knowncode") || "").trim();

    if (!/^7656119\d{10}$/.test(steamid)) {
      return json({ error: "Invalid steamid" }, 400);
    }
    if (!steamidkey || steamidkey.length > 32) {
      return json({ error: "Invalid steamidkey" }, 400);
    }
    if (!/^CSGO(-[A-Za-z0-9]{5}){5}$/.test(knowncode)) {
      return json({ error: "Invalid knowncode" }, 400);
    }
    if (!env.STEAM_WEB_API_KEY) {
      return json({ error: "Server missing STEAM_WEB_API_KEY secret" }, 500);
    }

    const steamUrl = new URL("https://api.steampowered.com/ICSGOPlayers_730/GetNextMatchSharingCode/v1");
    steamUrl.searchParams.set("key", env.STEAM_WEB_API_KEY);
    steamUrl.searchParams.set("steamid", steamid);
    steamUrl.searchParams.set("steamidkey", steamidkey);
    steamUrl.searchParams.set("knowncode", knowncode);

    const upstream = await fetch(steamUrl.toString(), {
      headers: { Accept: "application/json" },
    });

    if (upstream.status === 202) {
      return json({ nextcode: null, end: true }, 200);
    }

    const text = await upstream.text();
    let payload;
    try {
      payload = JSON.parse(text);
    } catch {
      return json({ error: `Upstream returned HTTP ${upstream.status}` }, 502);
    }

    if (!upstream.ok) {
      return json({ error: `Steam API HTTP ${upstream.status}`, details: payload }, upstream.status);
    }

    const nextcode = payload?.result?.nextcode || null;
    return json({ nextcode, end: !nextcode || nextcode === "n/a" }, 200);
  },
};

function json(data, status = 200) {
  return new Response(JSON.stringify(data), {
    status,
    headers: {
      "Content-Type": "application/json",
      "Access-Control-Allow-Origin": "*",
      "Cache-Control": "no-store",
    },
  });
}
