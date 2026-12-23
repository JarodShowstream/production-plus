## Showstream Production+

Controls the Production+ apps running on a show PC:

* **Timer+**: set, start, pause, stop and reset the speaker timer; add or remove time; switch the clock NDI outputs on and off.
* **Timer+ custom timers**: every timer you add in Timer+ shows up here by name, with its own presets, actions, live colour and variables. Buttons keep working when you rename a timer. Removing a timer in Timer+ leaves its buttons doing nothing.
* **PPT+**: next and previous slide, notes paging and auto-scroll, notes text size.
* **Prompt+**: play and pause, speed, sections, back to the top.
* **Amaran+** (amaran lights): level and colour temperature for every light and group, the master and blackout, and presets that always blend. Its lights, groups and presets show up here by name, with buttons, dials, feedbacks and variables. Tick *Amaran+* in the settings.
* **Sentry+ recorder** (status only): whether each vMix PC is recording, a flashing alarm when it should be recording but isn't, and the next start time. Tick *Sentry+ recorder* in the settings; if the record schedule is in Sentry+ on another PC, enter that PC's IP.

**Setup:** enter the IP of the Production+ PC (127.0.0.1 if Companion runs on the same PC), and turn off any apps you don't use. Default ports: Timer+ 9093, PPT+ 9090, Prompt+ 9091, Amaran+ 9095. PPT+ and Prompt+ have to have their remote switched on.

**Timer display button:** use the *Timer display* preset, or set the button text to `$(prodplus:timer)` and add the *Main timer button* feedback.
* Running: green, then yellow, then red as time runs out.
* Paused or stopped: flashes yellow and black.
* Over time: flashes red and yellow.

**Variables:** `timer`, `timer_state`, `timer_seconds`, `timer_duration`, `countup`, `totime`, `tod`, `ppt_slide`, `ppt_count`, `prompt_speed` and more. All are prefixed with the connection label, for example `$(prodplus:timer)`.

**Recorder variables:** `rec_status` (off, offline, disarmed, armed, missing), `rec_next`, `rec_next_label`, and for the first four vMix PCs in Sentry+'s list `rec_1_name` and `rec_1_state` (REC, MC, REC+MC, off, NOT REC, no vMix). Feedbacks: *vMix is recording*, *Alarm* (flashes red and yellow) and *vMix can't be reached*.

**Amaran+:** fades are in seconds (blank = instant). *Recall preset* always blends: blank uses the preset's own blend time, then Amaran+'s default. The *dial* presets are for Stream Deck+ knobs (turn to change by 5, press for full or blackout). Variables: `amaran_master`, `amaran_blackout`, `amaran_preset` (the active preset), and a `_name`, `_level` and `_cct` for each light and group. Feedbacks: *Preset is active*, *Blackout is on*, *Light or group is on*. *Any command (JSON)* sends any Amaran+ command, for example `{"cmd":"renamePreset","id":"Stage","name":"Stage wash"}` or `{"cmd":"setLightEnabled","id":"ABCD-1234","on":false}`.

**Time formats in actions:** `5` = 5 minutes, `2:30`, `1:00:00`, `90s`. Use a leading `-` to remove time.
