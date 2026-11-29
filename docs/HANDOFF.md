# Production+ suite: handoff (Timer+ and the Companion module, in progress)

## How to pick this thread up in a terminal

The project folder (the working directory) is:

    C:\Users\liam\AppData\Local\Claude-Data\claude_pzs8sxrjxfjjc\scratch-workspaces\a41c98e8-5845-4f0f-884b-0e5abdd585a4\96c733bd-c9fa-4017-be67-fc50130705fd\scratch-2026-11-24-dd821f

**Resume this exact conversation** (full history, same session id). Run it from the project folder:

    cd "<project folder above>"
    claude --resume cee5d379-4450-42c6-bc51-bc695e397d6f

**Full transcript (JSONL)**, if you'd rather start a fresh session and point it at the history:

    C:\Users\liam\.claude\projects\C--Users-liam-AppData-Local-Claude-Data-claude-pzs8sxrjxfjjc-scratch-workspaces-a41c98e8-5845-4f0f-884b-0e5abdd585a4-96c733bd-c9fa-4017-be67-fc50130705fd-scratch-2026-11-24-dd821f\cee5d379-4450-42c6-bc51-bc695e397d6f.jsonl

The scratchpad with test scripts and output (it may be cleared on reboot):

    C:\Users\liam\AppData\Local\Temp\claude\96211cd9e28825b4\cee5d379-4450-42c6-bc51-bc695e397d6f\scratchpad

Fresh-session prompt: *"Read HANDOFF.md in this folder and continue the Timer+ / Production+ Companion module work."*

---

## The suite (already shipped)

- **Production+**, the launcher: `ProductionPlus/`. It shows app cards for PPT+, Placeholder+ and Prompt+. Timer+ still needs its card.
- **PPT+**: `PptNdi/`. Web remote on port 9090.
- **Placeholder+**: `CamPlus/`.
- **Prompt+**: `PromptPlus/`. Web remote on port 9091.
- **Installer**:
  - Projects: `Setup/` (WPF net472, suite mode), `Setup/publish_suite.ps1` and `Setup/build.ps1`.
  - Output: `D:\Showstream Dropbox\Info Show Stream\TOOLS\Production+ Setup.exe`. It is the only installer in TOOLS.
- **Stack**: .NET 10 WPF, x64. NDI is reached through P/Invoke. All apps are published self-contained into one folder.
- **Logos**: made with PIL scripts in the scratchpad (`logo_*.py`; Timer+ uses `logo_timer.py`).

## Current request (from the user)

> Add **Timer+**:
> - An NDI timer as its base, with a Companion module to control it, similar to the vMix timer. Use the timer page of their Companion config for inspiration.
> - Timers easy to program. They count down to 0; at 0 a **+** appears and it counts up.
> - Colours: green until 10 min, yellow until 5, red until 0; when over time, flash red/yellow.
> - Companion: a module plus a default page copying theirs, and a button for the main page that:
>   - shows the current time (including + time);
>   - flashes yellow/black when the timer isn't moving;
>   - flashes red/yellow when over time.
> - Other clock types (countdown to time, time of day, production clock, count up), all **off by default**.
> - NDI feeds **transparent**, with a toggle for an **outer glow / drop shadow**.
> - **As low bandwidth as possible** while staying smooth.
>
> Follow-up: make the Companion module a **generic Production+ module**, covering slide advance and future features.

### Their Companion timer page (read-only; Companion 4.1.3, `%APPDATA%\companion\v4.1\db.sqlite`, page 3)

- 8×4 grid:
  - Row 0: page up, Timer 1/5/10/15/30/60, **Start**.
  - Row 1: page number, +1…+60, **PAUSE**.
  - Row 2: page down, −1…−60, **STOP**.
  - Row 3: Timer 3, Back (to page 1), time readout, "Over by", Reset.
- Page 1, row 3 column 6: shows the vMix timer text; pressing it goes to page 3.
- The export format came from `GET http://127.0.0.1:8005/int/export/page/3?format=json` (version 9).
- **Never write to their Companion database or modules folder.** Ask before installing anything into their Companion.

## Done so far

### `TimerPlus/` (builds; tested over NDI)

- **`ClockEngine.cs`**: monotonic timing (Stopwatch).
  - Timer: set, start, pause, toggle, stop (back to the set time), reset, adjust.
  - Count up, countdown-to-time, time of day, and a production board (TIME, TIMER, ELAPSED).
  - Display rounding: counting down rounds up; from zero it shows `+00:00`.
  - Colour levels and the over-time flash every 0.5 s.
  - `NextBoundary()` gives the next half-second when the picture can change.
- **`ClockRenderer.cs`**:
  - Tabular digit cells, so digits never shift sideways.
  - Draws only the region around the text.
  - Its own fast box-blur shadow/glow (WPF's DropShadowEffect was 70–200 ms; this takes 7–30 ms).
  - Outputs straight-alpha BGRA, plus a half-size preview.
- **`OutputManager.cs`**:
  - Each clock that is switched on gets its own `NdiStillSender` (alpha). A clock that is off has no NDI source.
  - Renders ahead of each boundary and publishes exactly on it.
  - Sends only on change, plus a 2 s keep-alive, and nothing at all while no receiver is connected.
- **`Ndi/`**: `NdiLib` (with BGRA FourCC added), `NdiStillSender` (alpha flag and Tag), `Grab` (`--grab NAME out.png secs`; receives BGRA and reports alpha and frame gaps).
- **`Remote/RemoteServer.cs`** on port **9093**:
  - WebSocket: `ws://host:9093/ws`. Send `{"t":"timer","cmd":"start|pause|toggle|stop|reset|set|setstart|adjust","time":"5:00"|"seconds":n|"minutes":n}`. Also `countup` (start, pause, toggle, reset, stop), `totime` (`target`, `time`) and `clock` (`kind`, `on`: true, false or toggle).
  - HTTP: `/api/{target}/{cmd}?time=…` and `/api/state`.
  - The state message (`t:"timer"`) is pushed only when it changes.
- **`Remote/remote.html`**: a phone remote.
- **`MainWindow`**:
  - Big readout; Start/Pause/Stop/Reset; preset buttons (editable list); custom time with Set and Set & start; ±1–60 min.
  - NDI preview over a checkerboard.
  - Tabs: Clocks (one card per clock: on/off, NDI name, caption, options, preview), Look (font, size, position, format, edge off/shadow/glow, colour, amount), Colours (thresholds, colours, flash), Output & Companion (resolution, frame rate, port, URLs).
  - Space toggles the timer.
- **`App.xaml.cs`**: flags `--grab`, `--bench out.txt`, `--settings path`, `--background`, `--noactivate`.
- **Settings**: `%APPDATA%\TimerPlus\settings.json`. Default NDI names are `Timer+ Timer`, `Timer+ Countdown to time` and so on.
- **Accent**: orange `#FF8A1F`. Logo: `Assets/timerplus_*.png` and `.ico`.
- **Port 9093**: 9092 is Companion's own Ember+ port, so it was avoided.
- **Verified**:
  - 1920×1080 BGRA; frames 1000 ms ±4 apart.
  - About 1 frame/s, or 2/s while flashing over time.
  - Roughly 80% of pixels are clear (transparent).
  - The production board and the glow looked right.

### `ProdPlusCompanion/`: the generic Production+ Companion module (no npm; npm downloads were blocked)

- **`main.js`**: implements Companion's nodejs-ipc module protocol directly. It follows `@companion-module/base` 1.x, worked out from bundled modules: register, init, upgradedItems, setActionDefinitions and so on. Payloads are JSON (EJSON is compatible for plain objects).
  - Connects to Timer+ (9093), PPT+ (9090) and Prompt+ (9091) via `ws://host:port/ws?lite=1`, using Node 22's built-in WebSocket.
  - **21 actions**:
    - Timer+: set, set and start, start, pause, toggle, stop, reset, adjust, count up, countdown target, clock output on/off.
    - PPT+: slide, notes page, notes to top, auto-scroll, font size.
    - Prompt+: play, speed, section, page, top.
  - **8 feedbacks**, including `timer_main`. Running: green, yellow or red by level. Not moving: flashes yellow/black. Over time: flashes red/yellow (over time wins over paused). A 500 ms blink timer drives the flashing.
  - **19 variables**: `timer`, `timer_state`, `timer_duration`, `countup`, `tod`, `ppt_slide`, `prompt_speed` and more.
- **`presets.js`**: 48 presets.
- **`companion/manifest.json`**: id `showstream-productionplus`, node22, apiVersion 1.12.0, entrypoint `../main.js`.
- **`companion/HELP.md`** and **`package.json`**.
- **`tools/build_page.js`** generates **`Timer+ page.companionconfig`**: their page 3 rebuilt on the module. The connection label is `prodplus`; the variables are `$(prodplus:…)`.
- **Tested with a fake host** (`scratchpad/tp/harness.js`): registration, init, all timer actions, variables and the feedback flash sequence all work against a running Timer+.

### PPT+ and Prompt+ changes (not yet rebuilt into the installer)

- `RemoteServer.cs` in both apps: a `?lite=1` client is control-only. It gets no thumbnails, doesn't count toward `ThumbDemand`, and receives state at most 10×/s.

## Status (updated 2026-11-29, 1:40 PM): built and shipped

- **Module package**: `ProdPlusCompanion/tools/pack.py` writes `showstream-productionplus-1.0.0.tgz`, with `pkg/` as the first archive entry as Companion's importer requires.
- **Timer+ is in the suite**: launcher card, installer shortcut and process list, and `publish_suite.ps1`. The suite publish also writes `<install>\Companion\` (module `.tgz`, Timer+ page, README, help).
- **PPT+ and Prompt+** rebuilt with the `?lite=1` control-only mode. Tested on Prompt+: about 9 states/s, no thumbnails.
- **Installer**: tested with a silent install to `C:\pptest6`. Installed Timer+ sends over NDI (1 fps; 0.5 s flash while over time). Uninstall is clean.
- **TOOLS**: `Production+ Setup.exe` (212 MB, 1:39 PM) and a `Production+ Companion\` folder.
- **Not yet done**: importing the module and page into the user's real Companion (needs the user's OK). PPT+'s lite mode hasn't been tested live.

## Standing rules from this user

- Don't disturb live apps: vMix, PowerPoint, and their running Companion.
- Use test NDI names (e.g. `TPTEST …`) so nothing lands in vMix.
- Don't steal focus: launch with `--background` / `--noactivate`.
- Ask before deleting, before downloads, and before changing their Companion.
- Kill only your own test processes.
