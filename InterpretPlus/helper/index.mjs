// Interpret+ sign-in helper: an AWS Lambda function (Node.js 22, no dependencies) with a Function URL.
// It holds the Zoom Client Secret and the Azure Speech key, so Interpret+ never has to.
//
// Environment variables (set in the Lambda console):
//   ZOOM_CLIENT_ID, ZOOM_CLIENT_SECRET   from the Zoom Marketplace app
//   ALLOWED_EMAILS                        comma-separated Zoom account emails allowed to use Interpret+
//   AZURE_SPEECH_KEY, AZURE_SPEECH_REGION optional, for Cloud mode
//   REDIRECT_URI                          optional, default http://localhost:9094/zoom/callback
//
// Routes (POST, JSON):
//   /zoom/token    {code}                      → {access_token, refresh_token, expires_in, email}
//   /zoom/refresh  {refresh_token}             → same
//   /zoom/join     {meeting_number} + Bearer   → {signature, obf_token, sdk_key}
//   /azure/token   Bearer                       → {token, region, expires_in}
//   /health                                     → {ok, zoom, azure}
//   /zoom/login?state=… (GET)                   → redirect to Zoom's sign-in page
// "Bearer" = the caller's Zoom access token; the helper checks it belongs to an ALLOWED_EMAILS account.

import crypto from "node:crypto";

const env = process.env;
const REDIRECT = env.REDIRECT_URI || "http://localhost:9094/zoom/callback";
const allowed = () => (env.ALLOWED_EMAILS || "").toLowerCase().split(",").map(s => s.trim()).filter(Boolean);
const who = new Map(); // access token → {email, until}

const json = (status, body) => ({ statusCode: status, headers: { "content-type": "application/json", "cache-control": "no-store" }, body: JSON.stringify(body) });
const basic = () => "Basic " + Buffer.from(`${env.ZOOM_CLIENT_ID}:${env.ZOOM_CLIENT_SECRET}`).toString("base64");

async function zoomOAuth(params) {
  const r = await fetch("https://zoom.us/oauth/token?" + new URLSearchParams(params), { method: "POST", headers: { Authorization: basic() } });
  const j = await r.json();
  if (!r.ok) throw Object.assign(new Error(j.reason || j.error || "Zoom sign-in failed"), { status: 400 });
  return j;
}

async function emailOf(accessToken) {
  const c = who.get(accessToken);
  if (c && c.until > Date.now()) return c.email;
  const r = await fetch("https://api.zoom.us/v2/users/me", { headers: { Authorization: "Bearer " + accessToken } });
  if (!r.ok) throw Object.assign(new Error("Zoom sign-in expired"), { status: 401 });
  const email = ((await r.json()).email || "").toLowerCase();
  who.set(accessToken, { email, until: Date.now() + 5 * 60 * 1000 });
  return email;
}

async function requireAllowed(event) {
  const h = event.headers?.authorization || event.headers?.Authorization || "";
  const token = h.startsWith("Bearer ") ? h.slice(7) : "";
  if (!token) throw Object.assign(new Error("Sign in with Zoom first"), { status: 401 });
  const email = await emailOf(token);
  if (!allowed().includes(email)) throw Object.assign(new Error(`${email} isn't allowed to use Interpret+`), { status: 403 });
  return { token, email };
}

const b64url = b => Buffer.from(b).toString("base64").replace(/=+$/, "").replace(/\+/g, "-").replace(/\//g, "_");
function sdkSignature(meetingNumber) {
  const iat = Math.floor(Date.now() / 1000) - 30, exp = iat + 2 * 3600;
  const header = b64url(JSON.stringify({ alg: "HS256", typ: "JWT" }));
  const payload = b64url(JSON.stringify({ appKey: env.ZOOM_CLIENT_ID, sdkKey: env.ZOOM_CLIENT_ID, mn: String(meetingNumber), role: 0, iat, exp, tokenExp: exp }));
  const sig = b64url(crypto.createHmac("sha256", env.ZOOM_CLIENT_SECRET).update(`${header}.${payload}`).digest());
  return `${header}.${payload}.${sig}`;
}

export const handler = async (event) => {
  try {
    const method = event.requestContext?.http?.method || "GET";
    const path = event.rawPath || "/";
    if (path === "/health") return json(200, { ok: true, zoom: !!(env.ZOOM_CLIENT_ID && env.ZOOM_CLIENT_SECRET), azure: !!(env.AZURE_SPEECH_KEY && env.AZURE_SPEECH_REGION), allowed: allowed().length });
    if (path === "/zoom/login") {
      const state = String(event.queryStringParameters?.state || "").replace(/[^A-Za-z0-9_-]/g, "").slice(0, 64);
      const url = "https://zoom.us/oauth/authorize?" + new URLSearchParams({ response_type: "code", client_id: env.ZOOM_CLIENT_ID, redirect_uri: REDIRECT, state });
      return { statusCode: 302, headers: { Location: url, "cache-control": "no-store" }, body: "" };
    }
    if (method !== "POST") return json(405, { error: "POST only" });
    const body = event.body ? JSON.parse(event.isBase64Encoded ? Buffer.from(event.body, "base64").toString() : event.body) : {};

    if (path === "/zoom/token" || path === "/zoom/refresh") {
      const t = path === "/zoom/token"
        ? await zoomOAuth({ grant_type: "authorization_code", code: body.code, redirect_uri: body.redirect_uri || REDIRECT })
        : await zoomOAuth({ grant_type: "refresh_token", refresh_token: body.refresh_token });
      const email = await emailOf(t.access_token);
      if (!allowed().includes(email)) return json(403, { error: `${email} isn't allowed to use Interpret+. Ask the owner to add it.` });
      return json(200, { access_token: t.access_token, refresh_token: t.refresh_token, expires_in: t.expires_in, email });
    }

    if (path === "/zoom/join") {
      const { token } = await requireAllowed(event);
      const mn = String(body.meeting_number || "").replace(/\D/g, "");
      if (!mn) return json(400, { error: "meeting_number missing" });
      // On Behalf Of token: lets the bots join meetings hosted on other accounts while this user is present
      const r = await fetch(`https://api.zoom.us/v2/users/me/token?type=onbehalf&meeting_id=${mn}`, { headers: { Authorization: "Bearer " + token } });
      const j = await r.json().catch(() => ({}));
      return json(200, { sdk_key: env.ZOOM_CLIENT_ID, signature: sdkSignature(mn), obf_token: r.ok ? j.token : null, obf_error: r.ok ? null : (j.message || `HTTP ${r.status}`) });
    }

    if (path === "/azure/token") {
      await requireAllowed(event);
      if (!env.AZURE_SPEECH_KEY || !env.AZURE_SPEECH_REGION) return json(404, { error: "Azure isn't set up in the helper yet" });
      const r = await fetch(`https://${env.AZURE_SPEECH_REGION}.api.cognitive.microsoft.com/sts/v1.0/issueToken`, { method: "POST", headers: { "Ocp-Apim-Subscription-Key": env.AZURE_SPEECH_KEY } });
      if (!r.ok) return json(502, { error: `Azure refused the key (HTTP ${r.status})` });
      return json(200, { token: await r.text(), region: env.AZURE_SPEECH_REGION, expires_in: 540 });
    }
    return json(404, { error: "Unknown route" });
  } catch (e) {
    return json(e.status || 500, { error: e.message || String(e) });
  }
};
