'use strict'
// Button presets for the Production+ module (drag them onto any page in Companion).
// Exported as (colours, connection label) -> array, so variables point at this connection.

module.exports = function presets(C, label) {
	const L = label || 'prodplus'
	const v = (name) => `$(${L}:${name})`
	const list = []
	let n = 0
	const btn = (category, name, text, down, extra = {}) => {
		list.push({
			id: `p${n++}`,
			type: 'button',
			category,
			name,
			style: { text, size: extra.size || 'auto', color: extra.color ?? C.white, bgcolor: extra.bgcolor ?? C.black },
			steps: [{ down: down.map(([actionId, options]) => ({ actionId, options: options || {} })), up: [] }],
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
		['timer', 'Timer'],
		['totime', 'To time'],
		['tod', 'Time of day'],
		['countup', 'Count up'],
		['production', 'Prod clock'],
	]
	for (const [kind, name] of kinds)
		btn(clocks, `${name} output on/off`, `${name}\\nNDI`, [['clock_output', { kind, on: 'toggle' }]], { size: '14', feedbacks: [['clock_output', { kind }, { bgcolor: C.orange, color: C.black }]] })
	btn(clocks, 'Count up display', `Count up\\n${v('countup')}`, [['countup_control', { cmd: 'toggle' }]], { feedbacks: [['countup_running', {}, { bgcolor: C.green, color: C.white }]] })
	btn(clocks, 'Count up reset', 'Count up\\nReset', [['countup_control', { cmd: 'reset' }]])
	btn(clocks, 'Countdown to time display', `${v('totime_target')}\\n${v('totime')}`, [])
	btn(clocks, 'Time of day', v('tod'), [], { size: '14' })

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
	return list
}

function rgbNum(r, g, b) {
	return (r << 16) | (g << 8) | b
}
