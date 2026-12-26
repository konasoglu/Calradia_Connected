// Calradia Connected - Free Cloudflare Worker Master Server (v1.2.3)
// Stores active public community servers with automatic 120-second TTL expiry.
// Endpoints:
//   GET    /api/health
//   GET    /api/servers
//   POST   /api/servers/heartbeat
//   DELETE /api/servers/heartbeat?serverId=...&gamePort=...

const TTL_SECONDS = 120;
const MEMORY_FALLBACK = new Map();

function corsHeaders() {
  return {
    "Access-Control-Allow-Origin": "*",
    "Access-Control-Allow-Methods": "GET, POST, DELETE, OPTIONS",
    "Access-Control-Allow-Headers": "Content-Type, Authorization",
    "Content-Type": "application/json; charset=utf-8"
  };
}

function jsonResponse(obj, status = 200) {
  return new Response(JSON.stringify(obj), { status, headers: corsHeaders() });
}

function sanitizeString(val, maxLen, fallback = "") {
  if (typeof val !== "string") return fallback;
  return val.trim().slice(0, maxLen) || fallback;
}

function isPrivateIp(ip) {
  if (!ip) return true;
  const s = ip.trim().toLowerCase();
  if (s === "localhost" || s === "127.0.0.1" || s === "::1" || s === "0.0.0.0") return true;
  if (s.startsWith("10.") || s.startsWith("192.168.")) return true;
  const m = s.match(/^172\.(\d+)\./);
  if (m) {
    const second = parseInt(m[1], 10);
    if (second >= 16 && second <= 31) return true;
  }
  return false;
}

async function listServers(env) {
  const now = Date.now();
  const list = [];

  if (env && env.SERVERS_KV) {
    const keys = await env.SERVERS_KV.list({ prefix: "srv:" });
    for (const k of keys.keys) {
      const raw = await env.SERVERS_KV.get(k.name);
      if (!raw) continue;
      try {
        const parsed = JSON.parse(raw);
        if (parsed && parsed.host && parsed.gamePort) {
          list.push(parsed);
        }
      } catch {}
    }
  } else {
    for (const [key, item] of MEMORY_FALLBACK.entries()) {
      if (item.expiresAt <= now) {
        MEMORY_FALLBACK.delete(key);
      } else {
        list.push(item.data);
      }
    }
  }

  list.sort((a, b) => (b.currentPlayers || 0) - (a.currentPlayers || 0));
  return list;
}

export default {
  async fetch(request, env) {
    if (request.method === "OPTIONS") {
      return new Response(null, { status: 204, headers: corsHeaders() });
    }

    const url = new URL(request.url);
    const path = url.pathname.replace(/\/+$/, "") || "/";

    if (request.method === "GET" && (path === "/" || path === "/api/health")) {
      return jsonResponse({
        ok: true,
        service: "CalradiaConnected-MasterServer",
        version: "1.2.3",
        storage: env && env.SERVERS_KV ? "cloudflare-kv" : "memory"
      });
    }

    if (request.method === "GET" && path === "/api/servers") {
      const servers = await listServers(env);
      return jsonResponse({ count: servers.length, servers });
    }

    if (request.method === "POST" && path === "/api/servers/heartbeat") {
      try {
        const body = await request.json();
        const callerIp = request.headers.get("CF-Connecting-IP") || "";
        const rawHost = sanitizeString(body.host, 128, "");
        const resolvedHost = (!rawHost || isPrivateIp(rawHost)) && callerIp ? callerIp : rawHost;
        const gamePort = Math.max(1, Math.min(65535, parseInt(body.gamePort, 10) || 4200));
        const fastDlPort = Math.max(1, Math.min(65535, parseInt(body.fastDlPort, 10) || (gamePort + 1)));

        if (!resolvedHost) {
          return jsonResponse({ ok: false, error: "Could not resolve public server host IP." }, 400);
        }

        const serverId = sanitizeString(body.serverId, 96, `${resolvedHost}:${gamePort}`);
        const entry = {
          serverId,
          serverName: sanitizeString(body.serverName, 80, "Calradia Connected"),
          host: resolvedHost,
          gamePort,
          fastDlPort,
          currentPlayers: Math.max(0, Math.min(256, parseInt(body.currentPlayers, 10) || 0)),
          maxPlayers: Math.max(2, Math.min(256, parseInt(body.maxPlayers, 10) || 16)),
          hasPassword: Boolean(body.hasPassword),
          modVersion: sanitizeString(body.modVersion, 24, "1.2.3"),
          enableWarSails: Boolean(body.enableWarSails),
          activeModules: Array.isArray(body.activeModules)
            ? body.activeModules.filter(x => typeof x === "string").slice(0, 64).map(x => x.trim().slice(0, 64))
            : [],
          lastSeenUtc: new Date().toISOString()
        };

        const storageKey = `srv:${serverId}`;
        if (env && env.SERVERS_KV) {
          await env.SERVERS_KV.put(storageKey, JSON.stringify(entry), { expirationTtl: TTL_SECONDS });
        } else {
          MEMORY_FALLBACK.set(storageKey, { data: entry, expiresAt: Date.now() + TTL_SECONDS * 1000 });
        }

        return jsonResponse({ ok: true, server: entry });
      } catch (err) {
        return jsonResponse({ ok: false, error: "Invalid JSON heartbeat payload." }, 400);
      }
    }

    if (request.method === "DELETE" && path === "/api/servers/heartbeat") {
      const serverId = sanitizeString(url.searchParams.get("serverId"), 96, "");
      if (!serverId) {
        return jsonResponse({ ok: false, error: "serverId is required" }, 400);
      }
      const storageKey = `srv:${serverId}`;
      if (env && env.SERVERS_KV) {
        await env.SERVERS_KV.delete(storageKey);
      } else {
        MEMORY_FALLBACK.delete(storageKey);
      }
      return jsonResponse({ ok: true });
    }

    return jsonResponse({ ok: false, error: "Not Found" }, 404);
  }
};
