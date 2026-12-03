// Runs the module without Companion against a running Timer+:  node test_module.js <timer port>
// Plays Companion's side of the protocol, then presses "start" on the first custom timer and checks it starts.
// Use a test copy of Timer+ (TimerPlus.exe --settings file.json), never one on a show.
const { fork } = require('child_process')
const path = require('path')
const assert = require('assert')
const root = path.join(__dirname, '..')
const port = Number(process.argv[2])
assert(port && port !== 9093, 'give the port of a test copy of Timer+')

const child = fork(path.join(root, 'main.js'), [], {
	env: { ...process.env, MODULE_MANIFEST: path.join(root, 'companion/manifest.json'), CONNECTION_ID: 'x', VERIFICATION_TOKEN: 'y' },
})
const got = {}
const vars = {}
let id = 1
const call = (name, payload) => child.send({ direction: 'call', name, payload: JSON.stringify(payload), callbackId: id++ })
child.on('message', (m) => {
	const p = m.payload ? JSON.parse(m.payload) : undefined
	if (m.direction === 'response') return m.success === false && console.error('refused', p)
	if (m.callbackId !== undefined) child.send({ direction: 'response', callbackId: m.callbackId, success: true, payload: JSON.stringify({}) })
	got[m.name] = p
	if (p && p.newValues) for (const v of p.newValues) vars[v.id] = v.value
	if (m.name === 'register') call('init', { label: 'prod', isFirstInit: false, config: { host: '127.0.0.1', timerPort: port, pptOn: false, promptOn: false }, feedbacks: {}, actions: {} })
})
const wait = (ms) => new Promise((r) => setTimeout(r, ms))
;(async () => {
	await wait(2500)
	const act = got.setActionDefinitions.actions.find((a) => a.id === 'custom_control')
	const timers = act.options[0].choices
	console.log('timers offered:', timers.map((t) => t.label).join(', '))
	const t = timers[0].id
	assert(t, 'no custom timers')
	const press = (cmd) => call('executeAction', { action: { id: 'a', controlId: 'c', actionId: 'custom_control', options: { timer: t, cmd } } })
	press('stop')
	await wait(600)
	assert.equal(vars[`custom_${t}_state`], 'stopped')
	press('start')
	call('updateFeedbacks', { feedbacks: { f: { id: 'f', controlId: 'c', feedbackId: 'custom_colour', options: { timer: t } } } })
	await wait(2300)
	assert.equal(vars[`custom_${t}_state`], 'running')
	console.log('display:', vars[`custom_${t}_name`], vars[`custom_${t}`], 'colour:', JSON.stringify(got.updateFeedbackValues.values))
	const groups = [...new Set(got.setPresetDefinitions.presets.map((p) => p.category))]
	console.log('preset groups:', groups.join(' | '))
	assert(groups.some((g) => g.startsWith('Timer+ custom: ')))
	press('stop')
	await wait(300)
	console.log('OK')
	child.kill()
	process.exit(0)
})().catch((e) => {
	console.error('FAILED', e.message)
	child.kill()
	process.exit(1)
})
