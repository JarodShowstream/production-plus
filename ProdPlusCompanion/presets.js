'use strict'
// Button presets for the Production+ module (drag them onto any page in Companion).
// Exported as (colours, connection label, custom timers) -> array, so variables point at this connection.

module.exports = function presets(C, label, custom = [], amaran = null) {
	const L = label || 'prodplus'
	const v = (name) => `$(${L}:${name})`
	const list = []
	let n = 0
	const acts = (list) => list.map(([actionId, options]) => ({ actionId, options: options || {} }))
	const btn = (category, name, text, down, extra = {}) => {
		list.push({
			id: `p${n++}`,
			type: 'button',
			category,
			name,
			style: { text, size: extra.size || 'auto', color: extra.color ?? C.white, bgcolor: extra.bgcolor ?? C.black },
			// extra.rotate = [left, right]: a Stream Deck+ dial (turning runs those actions, pressing runs down)
			...(extra.rotate ? { options: { rotaryActions: true } } : {}),
			steps: [{ down: acts(down), up: [], ...(extra.rotate ? { rotate_left: acts(extra.rotate[0]), rotate_right: acts(extra.rotate[1]) } : {}) }],
			feedbacks: (extra.feedbacks || []).map(([feedbackId, options, style]) => ({ feedbackId, options: options || {}, ...(style ? { style } : {}) })),
		})
	}
	const timer = 'Timer+'
	const clocks = 'Timer+ clocks'

	// ---- Timer+: the main button for any page
	btn(timer, 'Timer display (flashes when paused or over time)', v('timer'), [['timer_toggle']], { size: '24', feedbacks: [['timer_main', { levels: true }]] })
	btn(timer, 'Start', 'Start', [['timer_start']], { bgcolor: rgbNum(0, 102, 51) })
	btn(timer, 'Pause', 'PAUSE', [['timer_pause']], { bgcolor: C.yellow, color: C.black })
	btn(timer, 'Start / pause', 'Start /\\nPause', [['timer_toggle']], { feedbacks: [['timer_state', { state: 'running' }, { bgcolor: rgbNum(0, 102, 51), color: C.white }]] })
	btn(timer, 'Stop', 'STOP', [['timer_stop']], { bgcolor: C.brightRed })
	btn(timer, 'Reset', 'Reset', [['timer_reset']])
	btn(timer, 'Set-to display', `Set to\\n${v('timer_duration')}`, [])
	for (const m of [1, 3, 5, 10, 15, 30, 60]) btn(timer, `Set ${m} min`, `Timer ${m}`, [['timer_set', { time: String(m) }]])
	for (const m of [1, 5, 10, 15, 30, 60]) btn(timer, `Add ${m} min`, `+${m}`, [['timer_adjust', { time: String(m) }]])
	for (const m of [1, 5, 10, 15, 30, 60]) btn(timer, `Remove ${m} min`, `-${m}`, [['timer_adjust', { time: `-${m}` }]])

	// ---- other clocks (their NDI outputs are off until switched on)
	const kinds = [
		['timer', 'Speaker'],
		['tod', 'Time of day'],
		['production', 'Prod clock'],
	]
	for (const [kind, name] of kinds)
		btn(clocks, `${name} output on/off`, `${name}\\nNDI`, [['clock_output', { kind, on: 'toggle' }]], { size: '14', feedbacks: [['clock_output', { kind }, { bgcolor: C.orange, color: C.black }]] })
	btn(clocks, 'Count up display', `Count up\\n${v('countup')}`, [['countup_control', { cmd: 'toggle' }]], { feedbacks: [['countup_running', {}, { bgcolor: C.green, color: C.white }]] })
	btn(clocks, 'Count up reset', 'Count up\\nReset', [['countup_control', { cmd: 'reset' }]])
	btn(clocks, 'Countdown to time display', `${v('totime_target')}\\n${v('totime')}`, [])
	btn(clocks, 'Time of day', v('tod'), [], { size: '14' })

	// ---- the timers added in Timer+, one set of buttons each
	for (const { id, name, mode } of custom) {
		const cat = `Timer+ custom: ${name}`
		const look = [['custom_colour', { timer: id }]]
		const live = `${v(`custom_${id}_name`)}\\n${v(`custom_${id}`)}`
		if (mode === 'totime') {
			btn(cat, 'Display', live, [], { feedbacks: look })
			btn(cat, 'Count to 19:30', `${name}\\nto 19:30`, [['custom_target', { timer: id, time: '19:30' }]])
		} else {
			const run = (cmd) => [['custom_control', { timer: id, cmd }]]
			btn(cat, 'Display (press to start / pause)', live, run('toggle'), { feedbacks: look })
			btn(cat, 'Start', `${name}\\nStart`, run('start'), { bgcolor: rgbNum(0, 102, 51) })
			btn(cat, 'Pause', `${name}\\nPause`, run('pause'), { bgcolor: C.yellow, color: C.black })
			btn(cat, 'Stop', `${name}\\nStop`, run('stop'), { bgcolor: C.brightRed })
			btn(cat, 'Reset', `${name}\\nReset`, run('reset'))
			for (const m of mode === 'down' ? [1, 5, 10, 15, 30] : []) btn(cat, `Set ${m} min`, `${name}\\n${m}`, [['custom_set', { timer: id, time: String(m), start: false }]])
			for (const m of [1, 5, -1, -5]) btn(cat, `${m > 0 ? 'Add' : 'Remove'} ${Math.abs(m)} min`, `${name}\\n${m > 0 ? '+' : ''}${m}`, [['custom_adjust', { timer: id, time: String(m) }]])
		}
		btn(cat, 'NDI output on/off', `${name}\\nNDI`, [['clock_output', { kind: id, on: 'toggle' }]], { size: '14', feedbacks: [['clock_output', { kind: id }, { bgcolor: C.orange, color: C.black }]] })
	}

	// ---- PPT+
	const ppt = 'PPT+'
	btn(ppt, 'Next slide', 'Next\\nslide', [['ppt_slide', { dir: '1' }]], { bgcolor: C.pink })
	btn(ppt, 'Previous slide', 'Prev\\nslide', [['ppt_slide', { dir: '-1' }]])
	btn(ppt, 'Slide number', `Slide\\n${v('ppt_slide')}/${v('ppt_count')}`, [])
	btn(ppt, 'Notes page down', 'Notes\\npage ▼', [['ppt_notes_page', { dir: '1' }]])
	btn(ppt, 'Notes page up', 'Notes\\npage ▲', [['ppt_notes_page', { dir: '-1' }]])
	btn(ppt, 'Notes auto-scroll', 'Notes\\nauto', [['ppt_auto', { on: 'toggle' }]], { feedbacks: [['ppt_auto', {}, { bgcolor: C.pink, color: C.white }]] })

	// ---- Prompt+
	const pr = 'Prompt+'
	btn(pr, 'Play / pause', 'Prompt\\nplay', [['prompt_play', { on: 'toggle' }]], { feedbacks: [['prompt_playing', {}, { bgcolor: C.emerald, color: C.white }]] })
	btn(pr, 'Faster', 'Faster', [['prompt_speed', { step: 20, dir: '1' }]])
	btn(pr, 'Slower', 'Slower', [['prompt_speed', { step: 20, dir: '-1' }]])
	btn(pr, 'Speed', `Speed\\n${v('prompt_speed')}`, [])
	btn(pr, 'Next section', 'Next\\nsection', [['prompt_section', { dir: '1' }]])
	btn(pr, 'Previous section', 'Prev\\nsection', [['prompt_section', { dir: '-1' }]])
	btn(pr, 'Back to top', 'Top', [['prompt_top']])

	// ---- Amaran+: master, every preset, then each group and light (rebuilt when Amaran+'s lists change)
	if (amaran) {
		const am = 'Amaran+ master'
		const amber = rgbNum(255, 201, 77)
		for (const lvl of [100, 75, 50, 25, 0]) btn(am, `Master ${lvl}%`, `Master\n${lvl}%`, [['amaran_master', { value: String(lvl), fade: '1' }]])
		btn(am, 'Master +10', 'Master\n+10', [['amaran_nudge_master', { delta: '10' }]])
		btn(am, 'Master -10', 'Master\n-10', [['amaran_nudge_master', { delta: '-10' }]])
		btn(am, 'Fade in (3 s)', 'Fade\nin', [['amaran_master', { value: '100', fade: '3' }]])
		btn(am, 'Fade out (3 s)', 'Fade\nout', [['amaran_master', { value: '0', fade: '3' }]])
		btn(am, 'Blackout (toggle)', 'BLACK\nOUT', [['amaran_blackout', { on: 'toggle', fade: '' }]], { feedbacks: [['amaran_blackout', {}, { bgcolor: C.brightRed, color: C.white }]] })
		btn(am, 'Master dial (turn: ±5, press: blackout)', `Master\n${v('amaran_master')}%`, [['amaran_blackout', { on: 'toggle', fade: '' }]],
			{ rotate: [[['amaran_nudge_master', { delta: '-5' }]], [['amaran_nudge_master', { delta: '5' }]]], feedbacks: [['amaran_blackout', {}, { bgcolor: C.brightRed, color: C.white }]] })
		btn(am, 'Master level', `Master\n${v('amaran_master')}%`, [])
		for (const p of amaran.presets)
			btn('Amaran+ presets', p.name, p.name, [['amaran_recall', { preset: p.id, fade: '' }]], { feedbacks: [['amaran_preset', { preset: p.id }, { bgcolor: amber, color: C.black }]] })
		const units = [...amaran.groups.map((g) => ({ id: g.id, name: g.name, target: `group:${g.id}`, cat: `Amaran+ group: ${g.name}` })),
			...amaran.lights.filter((l) => l.enabled).map((l) => ({ id: l.id, name: l.name, target: `light:${l.id}`, cat: `Amaran+ light: ${l.name}`, daylight: l.cctMin === l.cctMax }))]
		for (const u of units) {
			const key = String(u.id).replace(/[^A-Za-z0-9_-]/g, '_')
			const live = `$(${L}:amaran_${key}_name)\n$(${L}:amaran_${key}_level)%`
			const on = [['amaran_on', { target: u.target }, { bgcolor: amber, color: C.black }]]
			btn(u.cat, 'Name and level (press: full)', live, [['amaran_level', { target: u.target, value: '100', fade: '1' }]], { feedbacks: on })
			btn(u.cat, 'Full', `${u.name}\nFull`, [['amaran_level', { target: u.target, value: '100', fade: '1' }]], { feedbacks: on })
			btn(u.cat, 'Off', `${u.name}\nOff`, [['amaran_level', { target: u.target, value: '0', fade: '1' }]])
			btn(u.cat, '+10', `${u.name}\n+10`, [['amaran_nudge_level', { target: u.target, delta: '10', fade: '' }]])
			btn(u.cat, '-10', `${u.name}\n-10`, [['amaran_nudge_level', { target: u.target, delta: '-10', fade: '' }]])
			if (!u.daylight) for (const k of [3200, 4300, 5600]) btn(u.cat, `${k}K`, `${u.name}\n${k}K`, [['amaran_cct', { target: u.target, value: String(k), fade: '1' }]])
			btn(u.cat, 'Level dial (turn: ±5, press: full)', live, [['amaran_level', { target: u.target, value: '100', fade: '1' }]],
				{ rotate: [[['amaran_nudge_level', { target: u.target, delta: '-5', fade: '' }]], [['amaran_nudge_level', { target: u.target, delta: '5', fade: '' }]]], feedbacks: on })
		}
	}

	// ---- Sentry+ recorder (status only: these buttons press nothing)
	const rec = 'Sentry+ recorder'
	btn(rec, 'Recording alarm (all vMix PCs)', `REC\\n${v('rec_status')}`, [], { size: '14', feedbacks: [['rec_alarm', { which: 'any' }]] })
	for (const i of [1, 2])
		btn(rec, `vMix PC ${i} recording`, `${v(`rec_${i}_name`)}\\n${v(`rec_${i}_state`)}`, [], { size: '14', feedbacks: [['rec_alarm', { which: String(i) }]] })
	btn(rec, 'Next start time', `Next REC\\n${v('rec_next')}`, [], { size: '14' })
	return list
}

function rgbNum(r, g, b) {
	return (r << 16) | (g << 8) | b
}
