# Production+

Showstream's live production suite for Windows. NDI tools for PowerPoint, camera placeholders,
prompting and timers, with one launcher, one installer and a Bitfocus Companion module.

| App | Folder | What it does |
|---|---|---|
| **Production+** | `ProductionPlus/` | Launcher: open or switch to each app; checks for the NDI runtime |
| **PPT+** | `PptNdi/` | PowerPoint presenter view over NDI: slide (with audio), next slide, notes, mirrored teleprompter. Web remote on port 9090; Whisper voice follow |
| **Placeholder+** | `CamPlus/` | CAM 1–12 placeholder feeds plus bars and tone, at almost no bandwidth |
| **Prompt+** | `PromptPlus/` | Script prompter: edit, import and save scripts; Prompter and DSM NDI feeds; prompt mode; Whisper voice follow. Web remote on port 9091 |
| **Timer+** | `TimerPlus/` | Transparent NDI timers and clocks: a vMix-style countdown into +over time, plus countdown-to-time, time of day, count up and a production clock. Control API and web remote on port 9093 |
| **Companion module** | `ProdPlusCompanion/` | `showstream-productionplus` for Companion 4.x: controls Timer+, PPT+ and Prompt+. Self-contained, no npm. Includes the Timer+ page |
| **Installer** | `Setup/` | One installer for the whole suite, sharing a single .NET runtime |

## Install

Download **Production-Plus-Setup.exe** from the [latest release](https://github.com/JarodShowstream/production-plus/releases/latest) and run it.
It installs the whole suite with the Whisper voice model included. If they're missing, it also installs the
**NDI Runtime** and the **Microsoft Visual C++ runtime**, downloaded from the publishers' sites and signature-checked,
with one admin prompt.

## Build

Requirements: Windows, .NET 10 SDK, Python 3 (for packing the Companion module), Node 22 (for building the Timer+ page), and the NDI runtime to run the apps.

```powershell
# optional: the Whisper model for voice follow (~148 MB, not in the repo)
.\tools\get-whisper-model.ps1

# the full suite installer → dist_prod\Production+ Setup.exe
.\Setup\build.ps1 -Product ProductionPlus
```

Single-app installers: `-Product PPTPlus | PlaceholderPlus | PromptPlus`.

Releases: push a tag such as `v1.0.1`. GitHub Actions (`.github/workflows/release.yml`) builds the installer and attaches it to the release.

## Companion

The suite installs `<install folder>\Companion\` with the module package and the Timer+ page. Timer+ can install
both into the Companion on the same PC: open **Output & Companion**, then **Add to Companion on this PC**.

## Notes

- `docs/HANDOFF.md` records the design decisions, test commands and the house rules for working on this
  without disturbing a live show.
- Hidden test flags (all apps): `--background`, `--noactivate`. Timer+ also has `--grab NAME out.png secs`,
  `--bench out.txt` and `--companion-test out.txt`.
