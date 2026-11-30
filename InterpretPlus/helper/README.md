# Interpret+ sign-in helper (AWS Lambda)

Holds the Zoom Client Secret (and later the Azure Speech key) so Interpret+ never stores them.
Interpret+ signs in with Zoom, and the helper only answers Zoom accounts listed in `ALLOWED_EMAILS`.

## Deploy (AWS console, ~5 minutes)

1. AWS console → **Lambda** → **Create function** → *Author from scratch*
   - Name: `interpretplus-helper`
   - Runtime: **Node.js 22.x**, Architecture: x86_64 or arm64
   - Create function
2. **Code** tab → *Upload from* → **.zip file** → `interpretplus-helper.zip` → Save
   (or paste `index.mjs` into the editor and click **Deploy**)
3. **Configuration → General configuration → Edit** → Timeout **15 sec** → Save
4. **Configuration → Environment variables → Edit** → add:
   | Key | Value |
   |---|---|
   | `ZOOM_CLIENT_ID` | from the Zoom Marketplace app |
   | `ZOOM_CLIENT_SECRET` | from the Zoom Marketplace app |
   | `ALLOWED_EMAILS` | e.g. `you@company.com,operator@company.com` |
   | `AZURE_SPEECH_KEY` | later, for Cloud mode |
   | `AZURE_SPEECH_REGION` | later, e.g. `canadacentral` |
5. **Configuration → Function URL → Create function URL** → Auth type **NONE** → Save
   (the function checks Zoom sign-in itself)
6. Open `<function URL>/health` in a browser: it should show `"zoom":true`.
7. Put the function URL into Interpret+ (Settings → Sign-in helper).

Cost: well within the Lambda free tier (1M requests/month); a show uses a handful of requests.

## Zoom app settings
- Redirect URL for OAuth / allow list: `http://localhost:9094/zoom/callback`
- Scopes: `user:read:user`, `user:read:token` (for the On Behalf Of token)

## Or: WordPress plugin instead of Lambda

`wordpress/interpretplus-helper/` does the same job on a WordPress site (same routes and replies).
1. WP admin → Plugins → Add New → Upload Plugin → `interpretplus-helper-wp.zip` → Install → Activate
2. Settings → **Interpret+ Helper** → enter Zoom Client ID, Secret, allowed emails (Azure later) → Save
3. Click **check it** — it should show `"zoom":true`
4. Copy the address shown at the top (`https://yoursite/wp-json/interpretplus/v1`) into Interpret+
The site must use https, and security plugins must not block `/wp-json/`.

The WordPress plugin also has (the Lambda version doesn't, it has no storage):
- **Sign-in log** on its settings page: which Zoom account used Interpret+ and when.
- **Cloud limit per month** (hours, default 20): stops handing out Azure passes past it.
- **Show presets**: glossary, lookahead and meeting per client, shared by every laptop.
