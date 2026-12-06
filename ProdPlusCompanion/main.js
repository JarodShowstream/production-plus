'use strict'
/*
 * Showstream Production+ — Bitfocus Companion module.
 * Controls the Production+ apps over their local WebSocket remotes:
 *   Timer+  (ws://host:9093/ws)   timers and clocks
 *   PPT+    (ws://host:9090/ws)   slides, notes, teleprompter
 *   Prompt+ (ws://host:9091/ws)   prompter
 *   Sentry+ recorder (http://host:9089/api/agent/recorder, polled)   is vMix recording (read-only)
 * New apps or features = a new entry in APPS plus its actions/variables below.
 *
 * Self-contained: implements Companion's module host protocol (nodejs-ipc, API 1.x) directly, so the
 * module needs no npm packages. Uses Node 22's built-in WebSocket client.
 */

const fs = require('fs')

// =====================================================================================================
// Companion host protocol (the part of @companion-module/base this module needs)
// =====================================================================================================
class Ipc {
	constructor(handlers) {
		this.handlers = handlers
		this.nextId = 1
		this.pending = new Map()
		process.on('message', (m) => this.receive(m))
	}
	send(name, payload) {
		process.send({ direction: 'call', name, payload: JSON.stringify(payload), callbackId: undefined })
	}
	call(name, payload, timeout = 5000) {
		const id = this.nextId++
		if (this.nextId > 0x10000000) this.nextId = 1
		return new Promise((resolve, reject) => {
			const timer = setTimeout(() => {
				this.pending.delete(id)
				reject(new Error('Call timed out: ' + name))
			}, timeout)
			this.pending.set(id, { resolve, reject, timer })
			process.send({ direction: 'call', name, payload: JSON.stringify(payload), callbackId: id })
		})
	}
	receive(m) {
		if (!m || typeof m !== 'object') return
		if (m.direction === 'call') {
			const h = this.handlers[m.name]
			const reply = (success, value) => {
				if (!m.callbackId) return
				process.send({ direction: 'response', callbackId: m.callbackId, success, payload: value === undefined ? undefined : JSON.stringify(value) })
			}
			if (!h) return reply(false, { message: `Unknown command "${m.name}"` })
			let arg
			try {
				arg = m.payload ? JSON.parse(m.payload) : undefined
			} catch (e) {
				return reply(false, { message: 'Bad payload' })
			}
			Promise.resolve()
				.then(() => h(arg))
				.then(
					(v) => reply(true, v),
					(e) => reply(false, { message: e && e.message ? e.message : String(e), stack: e && e.stack })
				)
		} else if (m.direction === 'response') {
			const p = this.pending.get(m.callbackId)
			if (!p) return
			this.pending.delete(m.callbackId)
			clearTimeout(p.timer)
			const v = m.payload ? JSON.parse(m.payload) : undefined
			if (m.success) p.resolve(v)
			else p.reject(new Error(v && v.message ? v.message : 'Call failed'))
		}
	}
}

// =====================================================================================================
// Colours (Companion uses 0xRRGGBB numbers)
// =====================================================================================================
const rgb = (r, g, b) => (r << 16) | (g << 8) | b
const C = {
	black: 0,
	white: rgb(255, 255, 255),
	grey: rgb(60, 60, 66),
	dim: rgb(140, 140, 150),
	green: rgb(0, 160, 40),
	yellow: rgb(255, 208, 0),
	red: rgb(224, 0, 0),
	brightRed: rgb(255, 0, 0),
	orange: rgb(255, 138, 31),
	pink: rgb(242, 48, 111),
	emerald: rgb(19, 181, 122),
}

// =====================================================================================================
// Apps
// =====================================================================================================
const APPS = {
	timer: { name: 'Timer+', portKey: 'timerPort', onKey: 'timerOn', defaultPort: 9093 },
	ppt: { name: 'PPT+', portKey: 'pptPort', onKey: 'pptOn', defaultPort: 9090 },
	prompt: { name: 'Prompt+', portKey: 'promptPort', onKey: 'promptOn', defaultPort: 9091 },
}

class AppLink {
	constructor(mod, key) {
		this.mod = mod
		this.key = key
		this.ws = null
		this.connected = false
		this.state = null
		this.retry = null
		this.closed = false
	}
	start(host, port) {
		this.stop()
		this.closed = false
		this.url = `ws://${host}:${port}/ws?lite=1`
		this.open()
	}
	open() {
		if (this.closed) return
		let ws
		try {
			ws = new WebSocket(this.url)
		} catch (e) {
			this.mod.log('error', `${APPS[this.key].name}: ${e.message}`)
			return this.schedule()
		}
		this.ws = ws
		ws.onopen = () => {
			this.connected = true
			this.mod.log('info', `${APPS[this.key].name} connected (${this.url.replace('?lite=1', '')})`)
			this.mod.linkChanged()
		}
		ws.onmessage = (ev) => {
			if (typeof ev.data !== 'string') return
			let m
			try {
				m = JSON.parse(ev.data)
			} catch {
				return
			}
			this.mod.onAppMessage(this.key, m)
		}
		ws.onclose = () => {
			const was = this.connected
			this.connected = false
			this.ws = null
			if (was) {
				this.mod.log('warn', `${APPS[this.key].name} disconnected`)
				this.mod.linkChanged()
			}
			this.schedule()
		}
		ws.onerror = () => {}
	}
	schedule() {
		if (this.closed || this.retry) return
		this.retry = setTimeout(() => {
			this.retry = null
			this.open()
		}, 2500)
	}
	send(obj) {
		if (this.ws && this.connected) {
			this.ws.send(JSON.stringify(obj))
			return true
		}
		this.mod.log('warn', `${APPS[this.key].name} is not connected — is it running on ${this.url.replace('/ws?lite=1', '')}?`)
		return false
	}
	stop() {
		this.closed = true
		if (this.retry) clearTimeout(this.retry)
		this.retry = null
		if (this.ws) {
			try {
				this.ws.onclose = null
				this.ws.close()
			} catch {}
		}
		this.ws = null
		const was = this.connected
		this.connected = false
		this.state = null
		if (was) this.mod.linkChanged()
	}
}

// =====================================================================================================
// The module
// =====================================================================================================
class ProductionPlus {
	constructor() {
		this.ipc = new Ipc({
			init: (p) => this.handleInit(p),
			destroy: () => this.destroy(),
			updateConfigAndLabel: (p) => this.configUpdated(p.config, p.label),
			updateConfig: async () => {},
			executeAction: (p) => this.executeAction(p),
			updateFeedbacks: (p) => this.updateFeedbacks(p.feedbacks),
			updateActions: async () => {},
			getConfigFields: async () => ({ fields: this.configFields() }),
			handleHttpRequest: async () => {
				throw new Error('Not supported')
			},
			learnAction: async () => ({ options: undefined }),
			learnFeedback: async () => ({ options: undefined }),
			startStopRecordActions: async () => {
				throw new Error('Not supported')
			},
			variablesChanged: async () => {},
			sharedUdpSocketMessage: async () => {},
			sharedUdpSocketError: async () => {},
		})
		this.config = {}
		this.links = {}
		for (const k of Object.keys(APPS)) this.links[k] = new AppLink(this, k)
		this.feedbacks = new Map() // instance id -> { id, controlId, feedbackId, options }
		this.vars = {}
		this.blink = false
		this.blinkTimer = null
		this.timer = null // last Timer+ state message
		this.custom = [] // the timers added in Timer+: { id, name, mode }. Kept while Timer+ is off, so the lists don't empty
		this.rec = null // last Sentry+ recorder state, null when its agent doesn't answer
		this.recTimer = null
	}

	// -------------------------------------------------------------------------------- Sentry+ recorder (read-only)
	startRecorder() {
		if (this.recTimer) clearInterval(this.recTimer)
		this.recTimer = null
		this.rec = null
		if (!this.config.recOn) return this.showRecorder()
		const host = (this.config.recHost || this.config.host || '127.0.0.1').trim()
		const poll = async () => {
			let s = null
			try {
				const r = await fetch(`http://${host}:9089/api/agent/recorder`, { signal: AbortSignal.timeout(1500) })
				if (r.ok) s = await r.json()
			} catch {}
			if (!s && this.rec) this.log('warn', `Sentry+ recorder: no answer from the Production+ agent on ${host}`)
			this.rec = s
			this.showRecorder()
		}
		poll()
		this.recTimer = setInterval(poll, 2000)
	}

	/** Target n (1-based) as one word or two: REC, MC, REC+MC, off, NOT REC, no vMix. */
	recWord(t) {
		if (!t) return ''
		if (!t.reachable) return 'no vMix'
		const on = [t.record && t.recording ? 'REC' : null, t.multiCorder && t.multiCording ? 'MC' : null].filter(Boolean).join('+')
		if (t.missing) return on ? on + ' (part)' : 'NOT REC'
		return on || 'off'
	}

	showRecorder() {
		const s = this.rec
		const time = (iso) => (iso ? new Date(iso).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' }) : '')
		const v = {
			rec_status: !this.config.recOn ? 'off' : !s ? 'offline' : !s.armed ? 'disarmed' : (s.targets || []).some((t) => t.missing) ? 'missing' : 'armed',
			rec_next: s && s.next ? time(s.next.at) : '',
			rec_next_label: s && s.next ? s.next.label : '',
		}
		for (let i = 1; i <= 4; i++) {
			const t = s && s.targets && s.targets[i - 1]
			v[`rec_${i}_name`] = t ? t.name : ''
			v[`rec_${i}_state`] = this.recWord(t)
		}
		this.setVars(v)
		// the feedbacks' PC lists show the names from Sentry+: offer them again when they change
		const names = JSON.stringify(((s && s.targets) || []).map((t) => t.name))
		if (names !== this.recNames && this.fbDefs) {
			this.recNames = names
			this.defineAll()
		}
		this.checkFeedbacks()
	}

	/** Targets picked by a feedback's option: 'any' or a 1-based number. */
	recTargets(which) {
		const all = (this.rec && this.rec.targets) || []
		return which === 'any' || !which ? all : all.slice(Number(which) - 1, Number(which))
	}

	/** One added timer's live state, or undefined. */
	customState(id) {
		return this.timer && (this.timer.timers || []).find((c) => c.id === id)
	}

	/** The timers were added to, removed or renamed in Timer+: offer them by name everywhere. */
	setCustom(timers) {
		const list = (timers || []).map(({ id, name, mode }) => ({ id, name, mode }))
		if (JSON.stringify(list) === JSON.stringify(this.custom)) return
		this.custom = list
		this.defineAll()
	}

	log(level, message) {
		this.ipc.send('log-message', { level, message })
	}

	// -------------------------------------------------------------------------------- lifecycle
	async handleInit(p) {
		let config = p.config || {}
		if (p.isFirstInit || !config.host) {
			config = {}
			for (const f of this.configFields()) if ('default' in f) config[f.id] = f.default
			this.ipc.send('saveConfig', { config })
		}
		this.config = config
		this.label = p.label || 'prodplus'
		await this.ipc.call('upgradedItems', { updatedActions: {}, updatedFeedbacks: {} }).catch(() => {})
		this.defineAll()
		this.connectAll()
		this.startRecorder()
		this.blinkTimer = setInterval(() => this.onBlink(), 500)
		// feedback instances that already exist on buttons
		setImmediate(() => this.updateFeedbacks(p.feedbacks || {}))
		return { hasHttpHandler: false, hasRecordActionsHandler: false, newUpgradeIndex: -1, updatedConfig: this.config }
	}

	async configUpdated(config, label) {
		this.config = config || {}
		if (label && label !== this.label) {
			this.label = label
			this.ipc.send('setPresetDefinitions', { presets: require('./presets.js')(C, this.label, this.custom) })
		}
		this.connectAll()
		this.startRecorder()
	}

	async destroy() {
		if (this.blinkTimer) clearInterval(this.blinkTimer)
		if (this.recTimer) clearInterval(this.recTimer)
		for (const l of Object.values(this.links)) l.stop()
	}

	configFields() {
		return [
			{ type: 'static-text', id: 'info', width: 12, label: 'Production+', value: 'Controls Timer+, PPT+ and Prompt+. Use 127.0.0.1 when Companion runs on the same PC as the apps.' },
			{ type: 'textinput', id: 'host', label: 'Production+ PC (IP or name)', width: 6, default: '127.0.0.1' },
			{ type: 'checkbox', id: 'timerOn', label: 'Timer+', width: 2, default: true },
			{ type: 'number', id: 'timerPort', label: 'Timer+ port', width: 4, default: 9093, min: 1, max: 65535 },
			{ type: 'checkbox', id: 'pptOn', label: 'PPT+', width: 2, default: true },
			{ type: 'number', id: 'pptPort', label: 'PPT+ remote port', width: 4, default: 9090, min: 1, max: 65535 },
			{ type: 'checkbox', id: 'promptOn', label: 'Prompt+', width: 2, default: true },
			{ type: 'number', id: 'promptPort', label: 'Prompt+ remote port', width: 4, default: 9091, min: 1, max: 65535 },
			{ type: 'checkbox', id: 'recOn', label: 'Sentry+ recorder', width: 2, default: false },
			{ type: 'textinput', id: 'recHost', label: 'PC whose Sentry+ holds the record schedule (empty: the PC above)', width: 10, default: '' },
		].map((f) => ({ ...f, isVisibleFn: undefined }))
	}

	connectAll() {
		const host = (this.config.host || '127.0.0.1').trim()
		for (const [k, app] of Object.entries(APPS)) {
			const on = this.config[app.onKey] !== false
			if (on) this.links[k].start(host, Number(this.config[app.portKey]) || app.defaultPort)
			else this.links[k].stop()
		}
		this.linkChanged()
	}

	linkChanged() {
		const on = Object.entries(APPS).filter(([, a]) => this.config[a.onKey] !== false)
		const up = on.filter(([k]) => this.links[k].connected)
		if (on.length === 0) this.ipc.send('set-status', { status: 'bad_config', message: 'No apps enabled' })
		else if (up.length === on.length) this.ipc.send('set-status', { status: 'ok', message: null })
		else if (up.length === 0) this.ipc.send('set-status', { status: 'connection_failure', message: 'Waiting for ' + on.map(([, a]) => a.name).join(', ') })
		else this.ipc.send('set-status', { status: 'unknown_warning', message: 'Not running: ' + on.filter(([k]) => !this.links[k].connected).map(([, a]) => a.name).join(', ') })
		this.setVars({
			timer_connected: this.links.timer.connected ? 'yes' : 'no',
			ppt_connected: this.links.ppt.connected ? 'yes' : 'no',
			prompt_connected: this.links.prompt.connected ? 'yes' : 'no',
		})
		if (!this.links.timer.connected) {
			this.timer = null
			this.setVars({ timer: 'Timer+ off', timer_state: 'offline' })
		}
		this.checkFeedbacks()
	}

	// -------------------------------------------------------------------------------- app state
	onAppMessage(key, m) {
		if (key === 'timer' && m.t === 'timer') {
			this.timer = m
			this.setCustom(m.timers)
			const t = m.timer
			const custom = {}
			for (const c of m.timers || []) {
				custom[`custom_${c.id}`] = c.text
				custom[`custom_${c.id}_name`] = c.name
				custom[`custom_${c.id}_state`] = c.running ? 'running' : 'stopped'
			}
			this.setVars({
				timer: t.text,
				timer_state: t.state,
				timer_seconds: String(t.seconds),
				timer_duration: t.durationText,
				timer_level: t.level,
				countup: m.countup.text,
				countup_state: m.countup.running ? 'running' : 'stopped',
				totime: m.totime.text,
				totime_target: m.totime.target,
				tod: m.tod.text,
				...custom,
			})
			this.checkFeedbacks()
		} else if ((key === 'ppt' || key === 'prompt') && m.t === 'state') {
			this.links[key].state = m
			if (key === 'ppt') this.setVars({ ppt_slide: String(m.slide ?? ''), ppt_count: String(m.count ?? ''), ppt_auto: m.playing ? 'on' : 'off' })
			else this.setVars({ prompt_playing: m.playing ? 'playing' : 'paused', prompt_speed: String(Math.round(m.speed ?? 0)), prompt_section: String(m.slide ?? '') })
			this.checkFeedbacks()
		}
	}

	onBlink() {
		this.blink = !this.blink
		const t = this.timer && this.timer.timer
		if (!t || t.over || !t.running) this.checkFeedbacks('timer_main')
		this.checkFeedbacks('rec_alarm')
	}

	// -------------------------------------------------------------------------------- variables
	variableDefs() {
		return [
			['timer', 'Timer: display (05:00, +00:12 …)'],
			['timer_state', 'Timer: state (running, paused, stopped, over, over-paused, offline)'],
			['timer_seconds', 'Timer: seconds left (negative when over)'],
			['timer_duration', 'Timer: programmed duration'],
			['timer_level', 'Timer: colour level (green, yellow, red, over)'],
			['countup', 'Count up: display'],
			['countup_state', 'Count up: running / stopped'],
			['totime', 'Countdown to time: display'],
			['totime_target', 'Countdown to time: target'],
			['tod', 'Time of day (from the Timer+ PC)'],
			['timer_connected', 'Timer+ connected (yes/no)'],
			['ppt_slide', 'PPT+: current slide'],
			['ppt_count', 'PPT+: slide count'],
			['ppt_auto', 'PPT+: notes auto-scroll (on/off)'],
			['ppt_connected', 'PPT+ connected (yes/no)'],
			['prompt_playing', 'Prompt+: playing / paused'],
			['prompt_speed', 'Prompt+: speed'],
			['prompt_section', 'Prompt+: section'],
			['prompt_connected', 'Prompt+ connected (yes/no)'],
			['rec_status', 'Sentry+ recorder: off, offline, disarmed, armed, missing (should be recording but isn\'t)'],
			['rec_next', 'Sentry+ recorder: next start time'],
			['rec_next_label', 'Sentry+ recorder: what the next start is for'],
			...[1, 2, 3, 4].flatMap((i) => [
				[`rec_${i}_name`, `Sentry+ recorder: vMix PC ${i} name`],
				[`rec_${i}_state`, `Sentry+ recorder: vMix PC ${i} (REC, MC, REC+MC, off, NOT REC, no vMix)`],
			]),
			...this.custom.flatMap((c) => [
				[`custom_${c.id}`, `Custom timer ${c.name}: display`],
				[`custom_${c.id}_name`, `Custom timer ${c.name}: name`],
				[`custom_${c.id}_state`, `Custom timer ${c.name}: running / stopped`],
			]),
		]
	}

	setVars(obj) {
		const newValues = []
		for (const [id, value] of Object.entries(obj)) {
			if (this.vars[id] === value) continue
			this.vars[id] = value
			newValues.push({ id, value })
		}
		if (newValues.length) this.ipc.send('setVariableValues', { newValues })
	}

	/** Every clock with an NDI output. */
	clockChoices() {
		return [
			{ id: 'timer', label: 'Speaker timer' },
			{ id: 'production', label: 'Production clock' },
			{ id: 'tod', label: 'Time of day' },
			...(this.custom.length ? this.custom : [{ id: 'totime', name: 'Countdown to time' }, { id: 'countup', name: 'Count up' }]).map((c) => ({ id: c.id, label: c.name })),
		]
	}

	/** A list of the added timers, of some modes only if given. */
	customOption(...modes) {
		const choices = this.custom.filter((c) => !modes.length || modes.includes(c.mode)).map((c) => ({ id: c.id, label: c.name }))
		if (!choices.length) choices.push({ id: '', label: this.custom.length ? 'No such timer in Timer+ yet' : 'Open Timer+ to see its timers' })
		return { type: 'dropdown', id: 'timer', label: 'Timer', default: choices[0].id, choices }
	}

	// -------------------------------------------------------------------------------- actions
	actionDefs() {
		const minutes = (id, label, def) => ({ type: 'textinput', id, label, default: def, useVariables: true, tooltip: 'Minutes (5), mm:ss (2:30), h:mm:ss (1:00:00) or seconds (90s)' })
		const onOff = { type: 'dropdown', id: 'on', label: 'Turn', default: 'toggle', choices: [{ id: 'on', label: 'On' }, { id: 'off', label: 'Off' }, { id: 'toggle', label: 'Toggle' }] }
		const kinds = this.clockChoices()
		const custom = (o, cmd, extra) => this.links.timer.send({ t: 'custom', id: o.timer, cmd, ...(extra || {}) })
		const dir = { type: 'dropdown', id: 'dir', label: 'Direction', default: '1', choices: [{ id: '1', label: 'Next / forward' }, { id: '-1', label: 'Previous / back' }] }
		const T = (cmd, extra) => async () => this.links.timer.send({ t: 'timer', cmd, ...(extra || {}) })
		return {
			// ---- Timer+
			timer_set: { name: 'Timer+: Set time', options: [minutes('time', 'Time', '5')], cb: async (o, parse) => this.links.timer.send({ t: 'timer', cmd: 'set', time: await parse(o.time) }) },
			timer_set_start: { name: 'Timer+: Set time and start', options: [minutes('time', 'Time', '5')], cb: async (o, parse) => this.links.timer.send({ t: 'timer', cmd: 'setstart', time: await parse(o.time) }) },
			timer_start: { name: 'Timer+: Start', options: [], cb: T('start') },
			timer_pause: { name: 'Timer+: Pause', options: [], cb: T('pause') },
			timer_toggle: { name: 'Timer+: Start / pause', options: [], cb: T('toggle') },
			timer_stop: { name: 'Timer+: Stop (back to the set time)', options: [], cb: T('stop') },
			timer_reset: { name: 'Timer+: Reset to the set time (keeps running)', options: [], cb: T('reset') },
			timer_adjust: {
				name: 'Timer+: Add / remove time',
				options: [{ type: 'textinput', id: 'time', label: 'Time (use - to remove, e.g. -1 or -0:30)', default: '1', useVariables: true }],
				cb: async (o, parse) => this.links.timer.send({ t: 'timer', cmd: 'adjust', time: await parse(o.time) }),
			},
			custom_control: {
				name: 'Timer+ custom timer: Start, pause, reset, stop',
				options: [
					this.customOption('down', 'up'),
					{
						type: 'dropdown',
						id: 'cmd',
						label: 'Do',
						default: 'toggle',
						choices: [
							{ id: 'toggle', label: 'Start / pause' },
							{ id: 'start', label: 'Start' },
							{ id: 'pause', label: 'Pause' },
							{ id: 'reset', label: 'Reset (keeps running)' },
							{ id: 'stop', label: 'Stop (back to the set time)' },
						],
					},
				],
				cb: async (o) => custom(o, o.cmd),
			},
			custom_set: {
				name: 'Timer+ custom timer: Set time',
				description: 'For a count-up timer this is the goal its colours work towards.',
				options: [this.customOption('down', 'up'), minutes('time', 'Time', '5'), { type: 'checkbox', id: 'start', label: 'Start it too', default: false }],
				cb: async (o, parse) => {
					custom(o, 'set', { time: await parse(o.time) })
					if (o.start) custom(o, 'start')
				},
			},
			custom_adjust: {
				name: 'Timer+ custom timer: Add / remove time',
				options: [this.customOption('down', 'up'), { type: 'textinput', id: 'time', label: 'Time (use - to remove, e.g. -1 or -0:30)', default: '1', useVariables: true }],
				cb: async (o, parse) => custom(o, 'adjust', { time: await parse(o.time) }),
			},
			custom_target: {
				name: 'Timer+ custom timer: Set the time of day it counts to',
				options: [this.customOption('totime'), { type: 'textinput', id: 'time', label: 'Time of day (19:30 or 7:30 PM)', default: '19:30', useVariables: true }],
				cb: async (o, parse) => custom(o, 'target', { time: await parse(o.time) }),
			},
			countup_control: {
				name: 'Timer+: Count up',
				options: [{ type: 'dropdown', id: 'cmd', label: 'Do', default: 'toggle', choices: ['start', 'pause', 'toggle', 'reset', 'stop'].map((c) => ({ id: c, label: c[0].toUpperCase() + c.slice(1) })) }],
				cb: async (o) => this.links.timer.send({ t: 'countup', cmd: o.cmd }),
			},
			totime_target: {
				name: 'Timer+: Countdown to time — set target',
				options: [{ type: 'textinput', id: 'time', label: 'Time of day (19:30 or 7:30 PM)', default: '19:30', useVariables: true }],
				cb: async (o, parse) => this.links.timer.send({ t: 'totime', cmd: 'target', time: await parse(o.time) }),
			},
			clock_output: {
				name: 'Timer+: Clock output on / off',
				options: [{ type: 'dropdown', id: 'kind', label: 'Clock', default: 'tod', choices: kinds }, onOff],
				cb: async (o) => this.links.timer.send({ t: 'clock', cmd: 'enable', kind: o.kind, on: o.on === 'toggle' ? 'toggle' : o.on === 'on' }),
			},
			// ---- PPT+
			ppt_slide: { name: 'PPT+: Next / previous slide', options: [dir], cb: async (o) => this.links.ppt.send({ t: 'slide', dir: Number(o.dir) }) },
			ppt_notes_page: { name: 'PPT+: Notes page down / up', options: [dir], cb: async (o) => this.links.ppt.send({ t: 'page', dir: Number(o.dir) }) },
			ppt_notes_top: { name: 'PPT+: Notes to top', options: [], cb: async () => this.links.ppt.send({ t: 'top' }) },
			ppt_auto: {
				name: 'PPT+: Notes auto-scroll',
				options: [onOff],
				cb: async (o) => {
					const s = this.links.ppt.state
					const play = o.on === 'toggle' ? !(s && s.playing) : o.on === 'on'
					this.links.ppt.send({ t: 'auto', playing: play })
				},
			},
			ppt_font: { name: 'PPT+: Notes text bigger / smaller', options: [{ ...dir, choices: [{ id: '1', label: 'Bigger' }, { id: '-1', label: 'Smaller' }] }], cb: async (o) => this.links.ppt.send({ t: 'fontStep', dir: Number(o.dir) }) },
			// ---- Prompt+
			prompt_play: {
				name: 'Prompt+: Play / pause',
				options: [{ ...onOff, label: 'Play', choices: [{ id: 'on', label: 'Play' }, { id: 'off', label: 'Pause' }, { id: 'toggle', label: 'Toggle' }] }],
				cb: async (o) => {
					const s = this.links.prompt.state
					const play = o.on === 'toggle' ? !(s && s.playing) : o.on === 'on'
					this.links.prompt.send({ t: 'auto', playing: play })
				},
			},
			prompt_speed: {
				name: 'Prompt+: Speed faster / slower',
				options: [
					{ type: 'number', id: 'step', label: 'Step', default: 20, min: 1, max: 200 },
					{ ...dir, choices: [{ id: '1', label: 'Faster' }, { id: '-1', label: 'Slower' }] },
				],
				cb: async (o) => {
					const s = this.links.prompt.state
					const cur = s && typeof s.speed === 'number' ? s.speed : 0
					this.links.prompt.send({ t: 'auto', speed: Math.max(-400, Math.min(400, cur + Number(o.dir) * Number(o.step || 20))) })
				},
			},
			prompt_section: { name: 'Prompt+: Next / previous section', options: [dir], cb: async (o) => this.links.prompt.send({ t: 'slide', dir: Number(o.dir) }) },
			prompt_page: { name: 'Prompt+: Page down / up', options: [dir], cb: async (o) => this.links.prompt.send({ t: 'page', dir: Number(o.dir) }) },
			prompt_top: { name: 'Prompt+: Back to the top', options: [], cb: async () => this.links.prompt.send({ t: 'top' }) },
		}
	}

	async executeAction(p) {
		const a = p.action
		const def = this.actions[a.actionId]
		if (!def) throw new Error('Unknown action: ' + a.actionId)
		const parse = async (text) => {
			if (typeof text !== 'string' || !text.includes('$(')) return text
			const r = await this.ipc.call('parseVariablesInString', { text, controlId: a.controlId, actionInstanceId: a.id, feedbackInstanceId: undefined })
			return r && typeof r.text === 'string' ? r.text : text
		}
		await def.cb(a.options || {}, parse)
	}

	// -------------------------------------------------------------------------------- feedbacks
	feedbackDefs() {
		const t = () => this.timer && this.timer.timer
		const recPick = {
			type: 'dropdown',
			id: 'which',
			label: 'vMix PC (in the order of Sentry+\'s recorder list)',
			default: 'any',
			choices: [{ id: 'any', label: 'Any PC' }, ...[1, 2, 3, 4].map((i) => ({ id: String(i), label: `vMix PC ${i}` + (this.rec && this.rec.targets && this.rec.targets[i - 1] ? `: ${this.rec.targets[i - 1].name}` : '') }))],
		}
		return {
			timer_main: {
				type: 'advanced',
				name: 'Timer+: Main timer button (colours and flashing)',
				description: 'Running: green / yellow / red by time left. Paused or stopped: flashes yellow and black. Over time: flashes red and yellow.',
				options: [{ type: 'checkbox', id: 'levels', label: 'Colour by time left while running', default: true }],
				cb: (fb) => {
					const s = t()
					if (!s) return { bgcolor: C.grey, color: C.dim }
					if (s.over) return this.blink ? { bgcolor: C.yellow, color: C.brightRed } : { bgcolor: C.brightRed, color: C.yellow }
					if (!s.running) return this.blink ? { bgcolor: C.black, color: C.yellow } : { bgcolor: C.yellow, color: C.black }
					if (fb.options.levels === false) return { bgcolor: C.black, color: C.white }
					if (s.level === 'green') return { bgcolor: C.green, color: C.white }
					if (s.level === 'yellow') return { bgcolor: C.yellow, color: C.black }
					return { bgcolor: C.red, color: C.white }
				},
			},
			timer_state: {
				type: 'boolean',
				name: 'Timer+: Timer is …',
				defaultStyle: { bgcolor: C.green, color: C.white },
				options: [
					{
						type: 'dropdown',
						id: 'state',
						label: 'State',
						default: 'running',
						choices: [
							{ id: 'running', label: 'Running' },
							{ id: 'paused', label: 'Paused (not moving)' },
							{ id: 'over', label: 'Over time' },
						],
					},
				],
				cb: (fb) => {
					const s = t()
					if (!s) return false
					if (fb.options.state === 'running') return !!s.running
					if (fb.options.state === 'paused') return !s.running
					return !!s.over
				},
			},
			timer_level: {
				type: 'boolean',
				name: 'Timer+: Time left is …',
				defaultStyle: { bgcolor: C.red, color: C.white },
				options: [
					{
						type: 'dropdown',
						id: 'level',
						label: 'Level',
						default: 'red',
						choices: [
							{ id: 'green', label: 'Green (plenty)' },
							{ id: 'yellow', label: 'Yellow (getting close)' },
							{ id: 'red', label: 'Red (nearly out)' },
							{ id: 'over', label: 'Over time' },
						],
					},
				],
				cb: (fb) => {
					const s = t()
					return !!s && s.level === fb.options.level
				},
			},
			custom_colour: {
				type: 'advanced',
				name: 'Timer+ custom timer: Its live colour',
				description: 'The button text takes the colour the timer has in Timer+, flashing over time included.',
				options: [this.customOption()],
				cb: (fb) => {
					const c = this.customState(fb.options.timer)
					return c ? { bgcolor: C.black, color: parseInt(c.color.slice(1), 16) } : { bgcolor: C.grey, color: C.dim }
				},
			},
			custom_running: {
				type: 'boolean',
				name: 'Timer+ custom timer: Is running',
				defaultStyle: { bgcolor: C.green, color: C.white },
				options: [this.customOption('down', 'up')],
				cb: (fb) => !!(this.customState(fb.options.timer) || {}).running,
			},
			countup_running: { type: 'boolean', name: 'Timer+: Count up is running', defaultStyle: { bgcolor: C.green, color: C.white }, options: [], cb: () => !!(this.timer && this.timer.countup.running) },
			clock_output: {
				type: 'boolean',
				name: 'Timer+: Clock output is on',
				defaultStyle: { bgcolor: C.orange, color: C.black },
				options: [
					{
						type: 'dropdown',
						id: 'kind',
						label: 'Clock',
						default: 'tod',
						choices: this.clockChoices(),
					},
				],
				cb: (fb) => !!(this.timer && this.timer.enabled && this.timer.enabled[fb.options.kind]),
			},
			app_connected: {
				type: 'boolean',
				name: 'Production+: App is connected',
				defaultStyle: { bgcolor: C.green, color: C.white },
				options: [{ type: 'dropdown', id: 'app', label: 'App', default: 'timer', choices: Object.entries(APPS).map(([id, a]) => ({ id, label: a.name })) }],
				cb: (fb) => !!(this.links[fb.options.app] && this.links[fb.options.app].connected),
			},
			rec_recording: {
				type: 'boolean',
				name: 'Sentry+ recorder: vMix is recording',
				description: 'From the Sentry+ recorder. "Any PC" is true when at least one is recording.',
				defaultStyle: { bgcolor: C.brightRed, color: C.white },
				options: [
					recPick,
					{ type: 'dropdown', id: 'mode', label: 'Recording', default: 'either', choices: [{ id: 'either', label: 'Record or MultiCorder' }, { id: 'record', label: 'Record' }, { id: 'mc', label: 'MultiCorder' }] },
				],
				cb: (fb) =>
					this.recTargets(fb.options.which).some((t) => t.reachable && (fb.options.mode === 'record' ? t.recording : fb.options.mode === 'mc' ? t.multiCording : t.recording || t.multiCording)),
			},
			rec_alarm: {
				type: 'advanced',
				name: 'Sentry+ recorder: Alarm (flashes when it should be recording but isn\'t)',
				description: 'Flashes red and yellow during a start time while a vMix PC isn\'t recording or can\'t be reached. Grey when the recorder is off or its agent doesn\'t answer.',
				options: [recPick],
				cb: (fb) => {
					if (!this.rec || !this.rec.armed) return { bgcolor: C.grey, color: C.dim }
					const ts = this.recTargets(fb.options.which)
					const bad = ts.some((t) => t.missing || (!t.reachable && this.rec.active))
					if (bad) return this.blink ? { bgcolor: C.yellow, color: C.brightRed } : { bgcolor: C.brightRed, color: C.yellow }
					return ts.some((t) => t.reachable && (t.recording || t.multiCording)) ? { bgcolor: C.brightRed, color: C.white } : { bgcolor: C.black, color: C.white }
				},
			},
			rec_unreachable: {
				type: 'boolean',
				name: 'Sentry+ recorder: vMix can\'t be reached',
				defaultStyle: { bgcolor: C.orange, color: C.black },
				options: [recPick],
				cb: (fb) => !this.rec || this.recTargets(fb.options.which).some((t) => !t.reachable),
			},
			ppt_auto: { type: 'boolean', name: 'PPT+: Notes auto-scroll is on', defaultStyle: { bgcolor: C.pink, color: C.white }, options: [], cb: () => !!(this.links.ppt.state && this.links.ppt.state.playing) },
			prompt_playing: { type: 'boolean', name: 'Prompt+: Playing', defaultStyle: { bgcolor: C.emerald, color: C.white }, options: [], cb: () => !!(this.links.prompt.state && this.links.prompt.state.playing) },
		}
	}

	async updateFeedbacks(map) {
		for (const [id, fb] of Object.entries(map || {})) {
			if (!fb || fb.disabled) this.feedbacks.delete(id)
			else this.feedbacks.set(id, fb)
		}
		this.checkFeedbacks()
	}

	checkFeedbacks(only) {
		const values = []
		for (const fb of this.feedbacks.values()) {
			if (only && fb.feedbackId !== only) continue
			const def = this.fbDefs[fb.feedbackId]
			if (!def) continue
			let value
			try {
				value = def.cb({ ...fb, options: fb.options || {} })
			} catch (e) {
				continue
			}
			const key = JSON.stringify(value)
			if (fb._last === key) continue
			fb._last = key
			values.push({ id: fb.id, controlId: fb.controlId, value })
		}
		if (values.length) this.ipc.send('updateFeedbackValues', { values })
	}

	// -------------------------------------------------------------------------------- definitions
	defineAll() {
		this.actions = this.actionDefs()
		this.fbDefs = this.feedbackDefs()
		this.ipc.send('setActionDefinitions', {
			actions: Object.entries(this.actions).map(([id, a]) => ({
				id,
				name: a.name,
				description: a.description,
				options: a.options.map((o) => ({ ...o, isVisibleFn: undefined })),
				hasLearn: false,
				learnTimeout: undefined,
			})),
		})
		this.ipc.send('setFeedbackDefinitions', {
			feedbacks: Object.entries(this.fbDefs).map(([id, f]) => ({
				id,
				name: f.name,
				description: f.description,
				options: f.options.map((o) => ({ ...o, isVisibleFn: undefined })),
				type: f.type,
				defaultStyle: f.type === 'boolean' ? f.defaultStyle : undefined,
				hasLearn: false,
				learnTimeout: undefined,
				showInvert: f.type === 'boolean',
			})),
		})
		const defs = this.variableDefs()
		this.ipc.send('setVariableDefinitions', {
			variables: defs.map(([id, name]) => ({ id, name })),
			newValues: defs.map(([id]) => ({ id, value: this.vars[id] ?? '' })),
		})
		this.vars = Object.fromEntries(defs.map(([id]) => [id, this.vars[id] ?? '']))
		this.ipc.send('setPresetDefinitions', { presets: require('./presets.js')(C, this.label, this.custom) })
	}
}

// =====================================================================================================
// Entry point (what @companion-module/base's runEntrypoint does)
// =====================================================================================================
async function main() {
	if (!process.send) throw new Error('Module is not being run with ipc')
	const manifest = JSON.parse(fs.readFileSync(process.env.MODULE_MANIFEST, 'utf8'))
	const connectionId = process.env.CONNECTION_ID
	const verificationToken = process.env.VERIFICATION_TOKEN
	if (!connectionId || !verificationToken) throw new Error('Missing CONNECTION_ID / VERIFICATION_TOKEN')
	if (typeof WebSocket === 'undefined') throw new Error('This module needs Node 22 (built-in WebSocket)')
	const mod = new ProductionPlus()
	await mod.ipc.call('register', { apiVersion: manifest.runtime.apiVersion, connectionId, verificationToken })
	console.log('Module-host accepted registration')
}

main().catch((e) => {
	console.error('Failed to start Production+ module:', e && e.stack ? e.stack : e)
	process.exit(1)
})
