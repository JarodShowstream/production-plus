# Interpret+ — plan and status

Zoom EN/FR interpretation that replaces Wordly. It runs on one dedicated interpreter PC per meeting, with up to 5 PCs in parallel.

## Status (2026-11-29)

- **Phase 1, started.**
  - The local translation pack builder is written: `InterpretPlus/engine/setup_pack.ps1` and `fetch_models.py`.
  - The first pack is building in `InterpretPlus/pack-build/`, which is git-ignored.
  - Licence check: see below.
  - The app itself isn't written yet.
- **Phase 2, researched.** Zoom's 2026 authorisation change affects the design; see below.
- **Nothing is pushed to GitHub** (on hold, as asked).

## Phase 1 design (no Zoom)

### Audio path

1. Floor input (a file or an input device) feeds two paths:
   - 48 kHz to passthrough;
   - 16 kHz mono to speech recognition.
2. VAD segments the speech, and language is detected per segment. Anything ambiguous counts as English.
3. Each channel mixes two things:
   - **EN channel:** floor passthrough gated on English, plus English text-to-speech of French segments.
   - **FR channel:** floor passthrough gated on French, plus French text-to-speech of English segments.
4. Gating defaults:
   - The floor is mostly English, so the EN gate is open by default and the FR gate closed.
   - When French is detected, the EN channel ducks, and the FR channel passes the segment from its start, about 1 s behind.
5. No loops: only the floor input is ever transcribed. The EN and FR outputs are never fed back.

### Outputs and monitoring

- **Channel outputs:** EN and FR each go to their own WASAPI output device.
- **Solo bus:**
  - Floor, EN and FR solo buttons, each with a meter.
  - Goes to any headphone device.
  - Optional L/R split.

### Transcript

- Original and translation side by side.
- A glossary for names and terms, applied as replacements after recognition and translation, and as recognition hints.
- Export to TXT and SRT.

### Engines (Cloud / Local switch per machine)

- **Cloud: Azure AI Speech.**
  - `TranslationRecognizer` with continuous language ID (en-CA/en-US, fr-CA/fr-FR) and translation targets fr and en.
  - Neural text-to-speech voices.
  - Running cost estimate: speech translation about $2.50 per audio hour, neural text-to-speech about $16 per 1M characters. Check current Azure pricing for the region.
- **Local: a Python worker from the pack** (JSON over stdio):
  - faster-whisper large-v3-turbo (CUDA, int8_float16; fits 6 GB);
  - Marian opus-mt en-fr and fr-en (CTranslate2 int8, on the CPU);
  - Piper voices.
  - Target delay is 3–5 s.

### Local pack

- Separate pack releases (GitHub release tag `pack-vN`), not app releases.
- A manifest of files with SHA-256 checksums, so updates download only the files that changed.
- Pause and resume use HTTP ranges.
- Downloads go into a staging folder and are swapped in atomically, so a failed download never replaces a working pack.
- The pack lives in `%LOCALAPPDATA%\InterpretPlus\pack`, so it survives app updates.
- The app shows the pack version and has a Remove button.

## Licences (commercial use)

| Component | Licence | Commercial use |
|---|---|---|
| Whisper large-v3-turbo (OpenAI) | MIT | Yes |
| faster-whisper, CTranslate2 | MIT | Yes |
| Helsinki-NLP opus-mt-en-fr / fr-en | Listed as Apache-2.0 on the model pages; the OPUS-MT family also uses CC-BY-4.0 | Yes, with attribution. Confirm the README before shipping. |
| Piper fr_FR-siwis (SIWIS database) | CC-BY-4.0 | Yes, with attribution |
| Piper en_US-ryan | **Not yet verified.** Many English Piper voices use non-commercial or "research only" datasets. | Must check the MODEL_CARD; swap the voice if it isn't commercial-friendly |
| piper-tts code | The current `piper1-gpl` is GPL-3.0; the older rhasspy/piper is MIT | Fine as a separate process in the pack; don't link it into the app |
| Azure Speech | Paid service | Yes |

## Phase 2: what Zoom requires (researched)

**On Behalf Of (OBF) tokens.** Since Feb/Mar 2026, a Meeting SDK app that joins a meeting hosted on an external account must use an OBF token. A plain SDK signature is no longer enough.
- The token comes from a Zoom user who has authorised the app with OAuth.
- The SDK session only lasts while that authorising user is in the meeting.

So "guest bots with no Zoom account" can't join other accounts' meetings any more. Each meeting needs a Zoom user who:
- has authorised the Interpret+ Marketplace app; and
- stays in the meeting, for example you or the operator, signed in to Zoom.

**Raw audio.** Raw audio needs the host to allow local recording for the bot. Alternatively, the host installs an OAuth app with the `meeting_token:read:local_recording` scope, so the app can fetch a token that grants it automatically.

**Interpretation channels.** The Meeting SDK has interpretation controls: the host assigns interpreters, and an assigned interpreter selects their output language. This still needs checking against the current SDK version.

**Phase 3 fallback** (capture a local Zoom client's audio on the same PC) is likely to matter if raw audio permission is awkward to get per meeting.

### What's needed from you for Phase 2

1. A Zoom Marketplace app (General app, user-managed) with **Meeting SDK enabled**: its Client ID and Client Secret, and its OAuth redirect URL.
2. The Zoom account that will authorise the app and be present in each meeting.
   - Is that you, an operator account, or the client's host? This decides the OBF flow.
3. Whether hosts can allow local recording for the bots, or whether we plan on the Phase 3 fallback.
4. A test meeting, hosted on a **different** account from the one that authorised the app, to prove the external-account path.
5. Azure: a Speech resource key and region (any time, for Cloud mode).
