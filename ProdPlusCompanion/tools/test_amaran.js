// Runs the module without Companion against a test copy of Amaran+:  node test_amaran.js <port>
// Start the copy first: AmaranPlus.exe --settings test.json --background   (test.json sets RemotePort; never use a show copy)
const { fork } = require('child_process')
const path = require('path')
const assert = require('assert')
const root = path.join(__dirname, '..')
const port = Number(process.argv[2])
assert(port && port !== 9095, 'give the port of a test copy of Amaran+')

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
	if (m.name === 'set-status') console.log('status:', p.status, p.message || '')
	if (p && p.newValues) for (const v of p.newValues) vars[v.id] = v.value
	if (m.name === 'register')
		call('init', { label: 'prod', isFirstInit: false, config: { host: '127.0.0.1', timerOn: false, pptOn: false, promptOn: false, amaranOn: true, amaranPort: port }, feedbacks: {}, actions: {} })
})
const wait = (ms) => new Promise((r) => setTimeout(r, ms))
const act = (actionId, options) => call('executeAction', { action: { id: 'a' + id, controlId: 'c', actionId, options } })
;(async () => {
	await wait(2500)
	assert.equal(vars.amaran_connected, 'yes', 'module did not connect')
	const recall = got.setActionDefinitions.actions.find((a) => a.id === 'amaran_recall')
	const presets = recall.options[0].choices
	console.log('presets offered:', presets.map((p) => p.label).join(', '))
	const targets = got.setActionDefinitions.actions.find((a) => a.id === 'amaran_level').options[0].choices
	console.log('targets offered:', targets.map((t) => t.label).join(', '))
	assert(targets.some((t) => t.id.startsWith('group:')) && targets.some((t) => t.id.startsWith('light:')))
	const cats = [...new Set(got.setPresetDefinitions.presets.map((p) => p.category))].filter((c) => c.startsWith('Amaran+'))
	console.log('preset groups:', cats.join(' | '))
	const dial = got.setPresetDefinitions.presets.find((p) => p.name.startsWith('Master dial'))
	assert(dial.options.rotaryActions && dial.steps[0].rotate_left.length && dial.steps[0].rotate_right.length, 'dial preset has no rotation')

	act('amaran_master', { value: '40', fade: '' })
	await wait(400)
	assert.equal(vars.amaran_master, '40')
	act('amaran_nudge_master', { delta: '-5' })
	await wait(400)
	assert.equal(vars.amaran_master, '35')
	call('updateFeedbacks', { feedbacks: { f1: { id: 'f1', controlId: 'c', feedbackId: 'amaran_blackout', options: {} }, f2: { id: 'f2', controlId: 'c', feedbackId: 'amaran_preset', options: { preset: presets[0].id } } } })
	act('amaran_blackout', { on: 'on', fade: '' })
	await wait(400)
	assert.equal(vars.amaran_blackout, 'on')
	act('amaran_blackout', { on: 'toggle', fade: '0.3' })
	act('amaran_recall', { preset: presets[0].id, fade: '0.5' })
	await wait(1200)
	assert.equal(vars.amaran_blackout, 'off')
	assert.equal(vars.amaran_master, '35')
	assert.equal(vars.amaran_preset, presets[0].label, 'preset not active after recall')
	const fb = got.updateFeedbackValues.values
	console.log('feedbacks:', JSON.stringify(fb))
	assert(fb.some((v) => v.id === 'f2' && v.value === true), 'preset feedback not lit')
	act('amaran_command', { json: '{"cmd":"createGroup","name":"From Companion","ids":[]}' })
	await wait(1500)
	assert(got.setPresetDefinitions.presets.some((p) => p.category === 'Amaran+ group: From Companion'), 'new group did not rebuild the presets')
	console.log('OK')
	child.kill()
	process.exit(0)
})().catch((e) => {
	console.error('FAILED', e.message)
	child.kill()
	process.exit(1)
})
