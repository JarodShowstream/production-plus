// Builds "Timer+ page.companionconfig": the user's vMix timer page (page 3) rebuilt on the Production+ module.
const fs = require('fs'), path = require('path')
const out = process.argv[2]
const CID = 'ProdPlusTimerPage0001'
let n = 0
const rid = () => 'pp' + (n++).toString(36).padStart(4, '0') + Math.random().toString(36).slice(2, 14)
const style = (text, color = 16777215, bgcolor = 0, size = 'auto') => ({ text, textExpression: false, size, png64: null, alignment: 'center:center', pngalignment: 'center:center', color, bgcolor, show_topbar: 'default', latch: false })
const act = (definitionId, options = {}) => ({ type: 'action', id: rid(), definitionId, connectionId: CID, options })
const fb = (definitionId, options = {}, st) => ({ type: 'feedback', id: rid(), definitionId, connectionId: CID, options, isInverted: false, ...(st ? { style: st } : {}) })
const button = (st, down = [], feedbacks = []) => ({
  type: 'button', style: st, options: { stepProgression: 'auto', stepExpression: '', rotaryActions: false }, feedbacks,
  steps: { 0: { action_sets: { down, up: [] }, options: { runWhileHeld: [] } } }, localVariables: [],
})
const c = { 0: {}, 1: {}, 2: {}, 3: {} }
c[0][0] = { type: 'pageup' }; c[1][0] = { type: 'pagenum' }; c[2][0] = { type: 'pagedown' }
;[1, 5, 10, 15, 30, 60].forEach((m, i) => {
  c[0][i + 1] = button(style(`Timer ${m}`), [act('timer_set', { time: String(m) })])
  c[1][i + 1] = button(style(`+${m}`), [act('timer_adjust', { time: String(m) })])
  c[2][i + 1] = button(style(`-${m}`), [act('timer_adjust', { time: `-${m}` })])
})
c[0][7] = button(style('Start', 16777215, 52326), [act('timer_start')], [fb('timer_state', { state: 'running' }, { bgcolor: 2865482, color: 16777215 })])
c[1][7] = button(style('PAUSE', 0, 16776960), [act('timer_pause')])
c[2][7] = button(style('STOP', 16777215, 16711680), [act('timer_stop')])
c[3][1] = button(style('Timer 3'), [act('timer_set', { time: '3' })])
c[3][3] = button(style('Back'), [{ type: 'action', id: rid(), definitionId: 'set_page', connectionId: 'internal', options: { controller_from_variable: false, controller: 'self', controller_variable: 'self', page_from_variable: false, page: 1, page_variable: '1' }, children: {} }])
c[3][4] = button(style('$(prodplus:timer)', 16777215, 0, '24'), [act('timer_toggle')], [fb('timer_main', { levels: true })])
c[3][5] = button(style('Set to\n$(prodplus:timer_duration)'), [])
c[3][6] = button(style('Start /\nPause'), [act('timer_toggle')], [fb('timer_state', { state: 'running' }, { bgcolor: 52326, color: 16777215 })])
c[3][7] = button(style('Reset'), [act('timer_reset')])
const page = {
  version: 9, type: 'page', companionBuild: '4.1.3+8475-stable-02928d8be8',
  page: { id: 'ProdPlusTimerPage0000', name: 'Timer+', controls: c, gridSize: { minColumn: 0, maxColumn: 7, minRow: 0, maxRow: 3 } },
  instances: {
    [CID]: {
      instance_type: 'showstream-productionplus', moduleVersionId: '1.0.0', updatePolicy: 'manual', sortOrder: 0, label: 'prodplus', isFirstInit: false,
      config: { host: '127.0.0.1', timerOn: true, timerPort: 9093, pptOn: true, pptPort: 9090, promptOn: true, promptPort: 9091 },
      secrets: {}, lastUpgradeIndex: -1, enabled: true,
    },
  },
  connectionCollections: [], oldPageNumber: 3,
}
fs.writeFileSync(out, JSON.stringify(page, null, '\t'))
console.log('wrote', out)
