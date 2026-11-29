Production+ for Bitfocus Companion
==================================

This module controls Timer+, PPT+ and Prompt+ from Companion. It has been
tested on Companion 4.1.

1. INSTALL THE MODULE
   In Companion, open Modules, click "Import module package", and choose
   showstream-productionplus-1.0.0.tgz from this folder.

2. ADD THE CONNECTION
   Open Connections, add "Showstream: Production+" and set its label to
   prodplus. The button texts use $(prodplus:...), so the label matters.
   - Host: 127.0.0.1 if Companion runs on this PC; otherwise use this PC's IP.
   - Ports: Timer+ 9093, PPT+ 9090, Prompt+ 9091. Untick any app you don't use.
   - PPT+ and Prompt+ have to have their web remote switched on.

3. IMPORT THE TIMER+ PAGE (optional)
   Open Import / Export, choose "Timer+ page.companionconfig", import it into
   an empty page, and map it to the prodplus connection.
   - Layout: Timer 1/3/5/10/15/30/60, +/- minutes, Start, Pause, Stop and
     Reset, the live timer, and a Back button to page 1.

4. THE TIMER BUTTON FOR YOUR MAIN PAGE
   In the Presets tab, open Production+ > Timer+ and drag "Timer display" onto
   any button.
   - Running: green, then yellow, then red as time runs out.
   - Paused or stopped: flashes yellow and black.
   - Over time: shows +00:00 and counts up, flashing red and yellow.

There's more in "Production+ module help.md" in this folder.
