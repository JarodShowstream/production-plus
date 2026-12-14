# Remote+ 0.3.0: package for Production+

Open a webpage, enter the team PIN, tap a laptop, and you see its live screen
(any display, including the output monitor) and can take control. The tech on site
is never logged off. Viewers install nothing.

```
phone / laptop ──https──▶ shop PC: Caddy :443 ─▶ RemotePlusServer 127.0.0.1:8080 ◀──wss── RemotePlus.exe on TUF1…TUF15
   (browser)                (PIN, dashboard, relay; no transcoding)           (outbound only, started by Production+)
```

| Folder | What |
|---|---|
| `agent/` | Bundle-ready. Copy as-is to `%LOCALAPPDATA%\Programs\Production+\RemotePlus\` |
| `server/` | Shop PC server, `install-server.ps1` (Caddy steps below) |
| `source/` | Full source for both (Go, no third-party modules) and the test tools |
| `SHA256SUMS.txt` | Hashes of every .exe in this zip |

> **ffmpeg is NOT in `agent/ffmpeg/` yet.** My build machine can't reach GitHub, so you
> need to drop it in at packaging time; see "ffmpeg" below. The agent runs without it
> (machine shows on the dashboard) but can't stream until it's there.

No PIN, agent token or chat link is in this zip. The old 4-digit PIN was in a shared
chat link, so treat it as leaked and choose a new one (6+ digits are required now).

---

## 1. Agent (`agent/`)

```
RemotePlus.exe --server https://<server address> --token-file "<path>" --log "<path>"
```

| Flag | Default | |
|---|---|---|
| `--server` | required | `https://` or `wss://` server URL |
| `--token-file` | required | Text file with the agent token. Re-read on every reconnect, so rewriting it rotates the token without a restart |
| `--log` | `agent.log` next to the exe | Rotates at 5 MB (one `.1` kept) |
| `--version` | | Prints `0.3.0` and exits |
| `--status-port` | `47215` | Local status endpoint, `0` = off |
| `--encoder` | `auto` | Force e.g. `h264_qsv` to keep NVENC free for vMix (see 4.3) |
| `--capture` | `auto` | `ddagrab` (GPU) or `gdigrab` (GDI) |
| `--view-only` | off | Machine never accepts remote mouse/keyboard |
| `--name` | Windows PC name | Display name override |
| `--ffmpeg` | `ffmpeg\ffmpeg.exe` next to the exe | |

How it behaves, against your checklist:

* **Self-contained:** one static Go exe (Windows GUI subsystem, so no console window). No runtime needed.
* **Machine name:** the Windows PC name (`TUF3` shows as TUF3, link id `tuf3`).
* **Runs in the user's session** as a normal process. Not a service, no tasks, startup entries,
  firewall changes, installs or self-update. Only outbound HTTPS/WSS.
* **One copy:** a per-session named mutex. A second launch logs one line and exits with code 0.
* **Can be killed any time:** at startup it puts itself in a Windows job object with
  kill-on-close, so ending `RemotePlus.exe` also ends its ffmpeg. Held keys and buttons
  are released when a viewer disconnects. The Linux equivalent is tested (agent SIGKILL
  → ffmpeg gone); the Windows job object is not yet tested on hardware.
* **Retries quietly:** reconnects with backoff from 1 s up to 30 s, forever. A wrong or
  missing token is logged and retried, never fatal.
* **Show-safe:** viewers open in view-only (LIVE machines ask for confirmation before
  control). No privacy mode, no input blocking, no resolution or display changes.
  ffmpeg only runs while someone is watching, and stops 8 s after the last viewer leaves.
  Encoder probing (a few seconds of test encodes) happens on the first view, never at idle.
* **Status endpoint (bonus):** `GET http://127.0.0.1:47215/`
  ```json
  {"connected":true,"viewers":["Liam","Jarod"],"control":true,"controlBy":["Liam"],
   "streaming":true,"machine":"TUF3","version":"0.3.0"}
  ```
  It binds to 127.0.0.1 only and refuses any Host header other than 127.0.0.1/localhost,
  so web pages can't read it via DNS rebinding.

**⚠ Elevation:** the agent runs at the same level as the Production+ agent. If vMix
is started *as administrator*, Windows blocks clicks and keys from a non-elevated
process into vMix (UIPI), though the picture still works. Either keep vMix
non-elevated (its default) or have Production+ start `RemotePlus.exe` elevated.

### ffmpeg (to add at packaging time)

Use a **BtbN/FFmpeg-Builds `win64-lgpl`** static build (not `-gpl`, not `-shared`), e.g.
`ffmpeg-n8.1-latest-win64-lgpl-8.1.zip`. Put `bin\ffmpeg.exe` and `LICENSE.txt` in
`agent\ffmpeg\`. `tools\get-ffmpeg.ps1 (run by the Production+ build)` does this.
It refuses GPL builds and writes `RemotePlus\ffmpeg\BUILD.txt` with the exact version, source
URL, SHA-256 and which encoders the build has. Pin the build you test.

* The encoder settings work with LGPL: NVENC, QuickSync and AMF are in LGPL builds, and the
  software fallbacks are Windows' own Media Foundation encoder (`h264_mf`) and
  `libopenh264` if present. libx264 (GPL) is not needed.
* LGPL obligations: ship `LICENSE.txt`, and make the corresponding FFmpeg source
  available (a link to the same version's tarball on ffmpeg.org plus BtbN's build scripts
  is the usual way). Don't modify ffmpeg.exe.
* If you ever bundle `libopenh264`, Cisco's patent licence only covers Cisco's own binary
  of it. Simplest is to rely on NVENC/QSV/AMF/`h264_mf`.

## 2. Server (`server/`, shop PC)

Ports to forward from the shop router to the shop PC:

| Port | For |
|---|---|
| **TCP 443** | HTTPS for the webpage and WSS for viewers and agents (everything) |
| **TCP 80** | Let's Encrypt HTTP challenge and http→https redirect (Caddy) |

The server itself listens on `127.0.0.1:8080` (not forwarded, Caddy-only).

**Caddy steps**

1. DNS: an A record, e.g. `remote.showstream.ca` → shop public IP (dynamic IP: router DDNS + CNAME).
2. Forward 80 and 443 as above.
3. Download `caddy_windows_amd64.exe` from caddyserver.com.
4. In an elevated PowerShell in `server\`:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install-server.ps1 -Domain remote.showstream.ca -CaddyExe C:\Downloads\caddy_windows_amd64.exe
   ```
   It asks for the team PIN (hidden, 6-12 digits) and prints the **agent token** (put that
   in the laptops' token file). It installs to `C:\ShowStream\RemotePlusServer`, starts the
   server and Caddy at boot as SYSTEM, writes the Caddyfile
   (`remote.showstream.ca { reverse_proxy 127.0.0.1:8080 }`), and opens 80/443 in the
   Windows firewall. Caddy fetches and renews the certificate itself.
5. Set the PC to never sleep on AC.

**Change the PIN**
```powershell
C:\ShowStream\RemotePlusServer\RemotePlusServer.exe pin 123456 -config C:\ShowStream\RemotePlusServer\server.json
Restart-ScheduledTask "Remote+ Server"     # signs everyone out
```

**New agent token**
```powershell
C:\ShowStream\RemotePlusServer\RemotePlusServer.exe rotate-token -config C:\ShowStream\RemotePlusServer\server.json
Restart-ScheduledTask "Remote+ Server"
```
Laptops still on the old token are refused (401) and keep retrying quietly every ≤30 s.
They show as offline until Production+ writes the new token file, then reconnect on
their own within 30 s (no agent restart needed).

**Logs** (`C:\ShowStream\RemotePlusServer\`): `server.log`; `audit.log` (every sign-in with
the name typed, failed PIN, view, display switch, take/release control, agent
online/offline); `machines.json` (remembered machines). Agent: the `--log` path you pass.

**PIN security:** 6-12 digits, PBKDF2-hashed. 5 wrong tries per IP locks that IP for 15
min; 30 wrong in an hour pauses PIN sign-in for everyone for up to an hour (an attacker
can lock you out briefly, but can't guess). Phones stay signed in 30 days.

## 3. Short link per laptop

`https://<server>/m/TUF3` opens that laptop's viewer. If the browser isn't signed in it
asks for the PIN first, then lands on TUF3. Good for Sentry+'s "Screen" button.

## 4. Answers

**1. Language/framework.** Go 1.24, standard library only (no third-party modules; I wrote the
WebSocket layer). The web UI is plain HTML/CSS/JS with WebCodecs for H.264 decoding. The
agent drives ffmpeg as a child process for capture + encode, and uses Win32 (DXGI,
SendInput) through syscalls, no cgo.

**2. Real Windows laptop?** **No. It has never run on Windows**, so there's no agent.log to
send. What *is* tested, on Linux with a synthetic two-display "laptop" and a fake vMix
API: 35+ end-to-end checks (PIN sign-in and lockout, video relay that decodes cleanly,
display/quality switching, a second viewer joining mid-stream, input reaching the agent,
view-only enforcement, /m/ links, the status endpoint, single instance, child cleanup),
plus headless-Chrome tests of the dashboard and viewer at laptop and phone sizes.
Windows-only code (DXGI display list, ddagrab/gdigrab, SendInput, job object, named
mutex) compiles and passes `go vet` but is unverified. **Test on one TUF before you ship
it:** watch each display, click and type into vMix, kill the agent mid-stream and check
no ffmpeg.exe is left.

**3. Capture and encoding.**
* NVENC is first choice: ddagrab capture on the GPU → NVENC H.264. The fallback chain
  is NVENC → QuickSync → AMF → Media Foundation → openh264, with ddagrab → gdigrab
  for capture. It remembers what worked.
* **One encoder session per watched laptop, no matter how many people watch** (the server
  fans out one stream). Zero when nobody is watching. Plus a few one-off test encodes
  (about 1-3 s) the first time someone views after the agent starts.
* Fallback is automatic only when NVENC *fails to start* (e.g. the session limit is hit).
  It doesn't hand NVENC back mid-stream. If vMix leans on NVENC, start that laptop with
  `--encoder h264_qsv`: it uses the Intel iGPU's QuickSync instead, falling back only to
  software, never NVENC.

**4. Agent cost.**
* Idle (nobody watching), measured on the test build: ~0.1% of one core, ~9 MB RAM, about
  5 kb/s up (status every 2 s), no ffmpeg. On Windows it also runs `nvidia-smi` every
  30 s for GPU temperature.
* One person watching: the agent process itself was ~0.5% of a core and ~13 MB. The real
  cost is ffmpeg: on Windows, capture (ddagrab) + NVENC on the GPU, plus a CPU
  BGRA→NV12 downscale. My estimate is a few % of one core, **not measured on hardware**.
  Upload: Low 1.2, Med 2.5 (measured 2.57), High 6 Mb/s. Viewers can change it live.

**Server cost** (no transcoding, no GPU): idle ~0.1% of a core, ~9 MB RAM. Two people each
watching one laptop at Med: ~0.9% of a core, ~14 MB RAM, ~5 Mb/s in + ~5 Mb/s out on the
shop connection. Measured on a 2-core Linux box with the same code; Windows should be
the same order of magnitude.

**5. Link format.** `https://<server>/m/TUF3` (any case).

**6. Shipping inside Production+ / credit.** Yes. It was built for ShowStream and it's
your code. No credit needed, and no third-party code apart from the Go runtime (BSD
licence, in `agent/LICENSES/`) and the bundled ffmpeg (LGPL, see above).

**7. Signing / Defender.** Not signed. Best fix: sign `RemotePlus.exe` (and
`RemotePlusServer.exe`) with ShowStream's code-signing cert in the Production+ pipeline. If
you must use exclusions instead, the paths are:
* `%LOCALAPPDATA%\Programs\Production+\RemotePlus\RemotePlus.exe`
* `%LOCALAPPDATA%\Programs\Production+\RemotePlus\ffmpeg\ffmpeg.exe`
* on the shop PC, `C:\ShowStream\RemotePlusServer\RemotePlusServer.exe`

Prefer per-file exclusions over the whole folder.

## Known limits

No audio yet. Ctrl+Alt+Del and the UAC/lock screen can't be captured or controlled by any
remote tool from the user session, so keep show machines on auto-login. If the shop's
internet or power drops, nobody can connect.

## Rebuild

```
cd source
go test ./...
GOOS=windows GOARCH=amd64 CGO_ENABLED=0 go build -trimpath -ldflags "-s -w -H=windowsgui" -o RemotePlus.exe ./agent
GOOS=windows GOARCH=amd64 CGO_ENABLED=0 go build -trimpath -ldflags "-s -w" -o RemotePlusServer.exe ./server
```
End-to-end test: run a server and a test-build agent (`SSR_FAKE_HOSTNAME=TUF7`),
then `SSR_TEST_PIN=<pin> go run ./tools/e2e`.
