## Showstream Production+

Controls the Production+ apps running on a show PC:

* **Timer+**: set, start, pause, stop and reset the timer; add or remove time; count up; countdown to a time of day; switch the clock NDI outputs on and off.
* **PPT+**: next and previous slide, notes paging and auto-scroll, notes text size.
* **Prompt+**: play and pause, speed, sections, back to the top.

**Setup:** enter the IP of the Production+ PC (127.0.0.1 if Companion runs on the same PC), and turn off any apps you don't use. Default ports: Timer+ 9093, PPT+ 9090, Prompt+ 9091. PPT+ and Prompt+ have to have their remote switched on.

**Timer display button:** use the *Timer display* preset, or set the button text to `$(prodplus:timer)` and add the *Main timer button* feedback.
* Running: green, then yellow, then red as time runs out.
* Paused or stopped: flashes yellow and black.
* Over time: flashes red and yellow.

**Variables:** `timer`, `timer_state`, `timer_seconds`, `timer_duration`, `countup`, `totime`, `tod`, `ppt_slide`, `ppt_count`, `prompt_speed` and more. All are prefixed with the connection label, for example `$(prodplus:timer)`.

**Time formats in actions:** `5` = 5 minutes, `2:30`, `1:00:00`, `90s`. Use a leading `-` to remove time.
