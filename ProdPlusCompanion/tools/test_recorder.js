// Runs the module without Companion against a stand-in Production+ agent on 127.0.0.2:9089 (a real agent on 127.0.0.1 is untouched).
//   node test_recorder.js
// Checks the Sentry+ recorder variables and feedbacks.
const { fork } = require('child_process')
const http = require('http')
const path = require('path')
const assert = require('assert')
const root = path.join(__dirname, '..')
const HOST = '127.0.0.2' // its own loopback address, so a real agent on 127.0.0.1:9089 is untouched

let state = {
	armed: true,
	machine: 'TEST',
	targets: [
		{ name: 'Main vMix', host: 'x', record: true, multiCorder: false, reachable: true, recording: true, multiCording: false, missing: false, note: '' },
		{ name: 'Gatekeeper', host: 'y', record: true, multiCorder: true, reachable: true, recording: false, multiCording: false, missing: true, note: 'should be recording' },
	],
	next: { at: '2026-12-07T13:20:00', label: 'After coffee' },
	active: { at: '2026-12-07T12:20:00', label: 'After lunch' },
}
const server = http.createServer((req, res) => {
	assert.equal(req.method, 'GET')
	assert.equal(req.url, '/api/agent/recorder')
	res.setHeader('content-type', 'application/json')
	res.end(JSON.stringify(state))
})

server.listen(9089, HOST, () => {
	const child = fork(path.join(root, 'main.js'), [], {
		env: { ...process.env, MODULE_MANIFEST: path.join(root, 'companion/manifest.json'), CONNECTION_ID: 'x', VERIFICATION_TOKEN: 'y' },
	})
	const got = {}
	const vars = {}
	const fbs = {}
	let id = 1
	const call = (name, payload) => child.send({ direction: 'call', name, payload: JSON.stringify(payload), callbackId: id++ })
	child.on('message', (m) => {
		const p = m.payload ? JSON.parse(m.payload) : undefined
		if (m.direction === 'response') return
		if (m.callbackId !== undefined) child.send({ direction: 'response', callbackId: m.callbackId, success: true, payload: JSON.stringify({}) })
		got[m.name] = p
		if (p && p.newValues) for (const v of p.newValues) vars[v.id] = v.value
		if (m.name === 'updateFeedbackValues') for (const v of p.values) fbs[v.id] = v.value
		if (m.name === 'register')
			call('init', { label: 'prod', isFirstInit: false, config: { host: '127.0.0.9', timerOn: false, pptOn: false, promptOn: false, recOn: true, recHost: HOST }, feedbacks: {}, actions: {} })
	})
	const wait = (ms) => new Promise((r) => setTimeout(r, ms))
	;(async () => {
		await wait(1500)
		call('updateFeedbacks', {
			feedbacks: {
				a: { id: 'a', controlId: 'c', feedbackId: 'rec_recording', options: { which: '1', mode: 'record' } },
				b: { id: 'b', controlId: 'c', feedbackId: 'rec_recording', options: { which: '2', mode: 'either' } },
				c: { id: 'c', controlId: 'c', feedbackId: 'rec_alarm', options: { which: 'any' } },
				d: { id: 'd', controlId: 'c', feedbackId: 'rec_unreachable', options: { which: 'any' } },
			},
		})
		await wait(1200)
		assert.equal(vars.rec_status, 'missing')
		assert.equal(vars.rec_1_name, 'Main vMix')
		assert.equal(vars.rec_1_state, 'REC')
		assert.equal(vars.rec_2_state, 'NOT REC')
		assert.equal(vars.rec_next_label, 'After coffee')
		assert.equal(fbs.a, true)
		assert.equal(fbs.b, false)
		assert.equal(fbs.d, false)
		const alarm1 = JSON.stringify(fbs.c)
		await wait(600)
		assert.notEqual(JSON.stringify(fbs.c), alarm1, 'alarm should flash')
		const pick = got.setFeedbackDefinitions.feedbacks.find((f) => f.id === 'rec_recording').options[0].choices
		assert.equal(pick[1].label, 'vMix PC 1: Main vMix')
		assert(got.setPresetDefinitions.presets.some((p) => p.category === 'Sentry+ recorder'))

		state = { ...state, targets: [{ ...state.targets[0], reachable: false, note: 'vMix doesn\'t answer at x' }], active: null }
		await wait(2600)
		assert.equal(vars.rec_1_state, 'no vMix')
		assert.equal(vars.rec_2_state, '')
		assert.equal(fbs.d, true)
		server.close()
		await wait(2600)
		assert.equal(vars.rec_status, 'offline')
		console.log('PASS: recorder variables, feedbacks, flashing alarm, PC names, presets, vMix down, agent gone')
		child.kill()
		process.exit(0)
	})().catch((e) => {
		console.error('FAIL', e.message)
		child.kill()
		process.exit(1)
	})
})
