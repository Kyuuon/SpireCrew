import { test } from 'node:test'
import assert from 'node:assert/strict'
import { EventEmitter } from 'node:events'
import { PassThrough } from 'node:stream'
import { setImmediate } from 'node:timers/promises'
import { CodexPlayer } from '../codex.mjs'

// A deterministic JSONL peer. No CLI process, login or model is used.
function mock(t, options = {}) {
  const child = Object.assign(new EventEmitter(), {
    stdin: new PassThrough(), stdout: new PassThrough(), kill() { this.stdout.end() }
  })
  const messages = []
  const calls = method => messages.filter(m => m.method === method)
  const send = message => child.stdout.write(JSON.stringify(message) + '\n')
  const event = (method, params) => send({ method, params })
  const ack = (id, result) => send({ id, result })
  const player = new CodexPlayer({}, () => child)
  t.after(() => player.close())
  child.stdin.on('data', raw => {
    const msg = JSON.parse(raw)
    messages.push(msg)
    const { method, id, params: p } = msg
    if (id == null || !method) return
    if (method in options) return options[method](msg, ack, event)
    if (method === 'account/read') return ack(id, { account: { type: 'chatgpt', email: 'private' } })
    if (method === 'thread/start') return ack(id, {
      model: p.model, reasoningEffort: p.config.model_reasoning_effort, serviceTier: p.serviceTier,
      approvalPolicy: p.approvalPolicy, sandbox: { type: 'readOnly', networkAccess: false },
      thread: { id: 's' + calls(method).length, ephemeral: true, environments: [] }
    })
    if (method === 'turn/start') return ack(id, { turn: { id: 't' + calls(method).length } })
    ack(id, {})
  })
  child.stdin.on('finish', () => child.emit('close', 0))
  function usage(threadId, turnId, input, output) {
    event('thread/tokenUsage/updated', { threadId, turnId, tokenUsage: { total: {
      totalTokens: input + output, inputTokens: input, outputTokens: output,
      cachedInputTokens: input / 2, reasoningOutputTokens: output / 2
    } } })
  }
  function finish(threadId, id, text, status = 'completed') {
    event('turn/completed', { threadId, turn: { id, status, items: [{ type:'agentMessage', text }] } })
  }
  return { player, calls, ack, send, event, usage, finish, child }
}

const seat = { session: 'game-1/seat-1', model: 'alpha', effort: 'low', tier: 'default', prompt: 'first' }

test('one login bounds bursts, backs off on retry and removes cancelled tickets', async t => {
  const { player, calls, event, finish } = mock(t)
  const phases = Array.from({ length: 6 }, () => [])
  const jobs = phases.map((log, i) => player.play({ ...seat, session: 'slot' + i, progress: p => log.push(p) }))
  await setImmediate()
  assert.equal(calls('turn/start').length, 3)
  assert.deepEqual(phases[3], ['queued'])
  event('error', { threadId:'s1', turnId:'t1', willRetry:true, error:{message:'429'} })
  event('error', { threadId:'s1', turnId:'other', willRetry:true })
  assert.deepEqual(phases[0], ['queued','thinking','retry'])
  await Promise.all([player.forget('slot3'),assert.rejects(jobs[3], {name:'AbortError'})])
  finish('s3','t3','ok')
  await setImmediate()
  assert.equal(calls('turn/start').length, 3)
  finish('s2','t2','ok')
  await setImmediate()
  assert.deepEqual(phases[3], ['queued'])
  assert.deepEqual(phases[4], ['queued','thinking'])
  assert.deepEqual(phases[5], ['queued'])
  finish('s1','t1','ok')
  await setImmediate()
  finish('s4','t4','ok')
  finish('s5','t5','ok')
  await Promise.all(jobs.filter((_,i) => i !== 3))
  for (const n of [6,7]) {
    const job = player.play(seat)
    await setImmediate()
    finish('s6','t'+n,'ok')
    await job
  }
  const recovered = [0,1,2].map(i => player.play({...seat,session:'slot'+i}))
  await setImmediate()
  assert.equal(calls('turn/start').length,10)
  for (let i=0;i<3;i++) finish('s'+(i+1),'t'+(i+8),'ok')
  await Promise.all(recovered)
})

test('deck and relics only repeat on change or a new thread', async t => {
  const { player, calls, finish, event } = mock(t)
  const lengths = []
  for (const [index,loadout] of ['deck1','deck1','deck2','deck2'].entries()) {
    if (index === 3) event('thread/closed',{ threadId:'s1' })
    const pending = player.play({ ...seat, loadout })
    await setImmediate()
    const { threadId,input } = calls('turn/start').at(-1).params
    lengths.push(input[0].text.includes(loadout))
    finish(threadId,'t'+(index+1),'ok')
    await pending
  }
  assert.deepEqual(lengths, [true,false,true,true])
})

test('account gate and current paginated model capabilities', async t => {
  const { player, calls } = mock(t, {
    'model/list': ({ id, params: { cursor } }, ack) => ack(id, {
      nextCursor: cursor ? null : 'next',
      data: [{ model: cursor || 'alpha', displayName: 'A', defaultReasoningEffort: 'low',
        supportedReasoningEfforts: [{ reasoningEffort: 'low' }, { reasoningEffort: 'high' }],
        additionalSpeedTiers: ['fast'], serviceTiers: cursor ? [] :
          [{ id: 'priority', name: 'Fast' }, { id: 'ultrafast', name: 'Ultrafast' }] }, { hidden: true }]
    })
  })
  const models = await player.models()
  assert.deepEqual(models[0], { id: 'alpha', label: 'A', efforts: ['low','high'], defaultEffort: 'low',
    tiers: ['default','priority','ultrafast'], tierLabels: { default:'标准', priority:'Fast', ultrafast:'Ultrafast' } })
  assert.deepEqual(models[1].tiers, ['default','priority'])
  assert.deepEqual(calls('account/read')[0].params, { refreshToken:false })
  assert.equal(calls('account/login/start').length, 0)
  const guest = mock(t, { 'account/read': ({ id }, ack) => ack(id, { account:null }) })
  await assert.rejects(guest.player.models(), /登录/)
  assert.equal(guest.calls('model/list').length, 0)
})

test('separate seats run in parallel, consecutive turns preserve only their own thread and usage delta', async t => {
  const { player, calls, usage, event, finish } = mock(t)
  const one = player.play(seat)
  const two = player.play({ ...seat, session: 'game-1/seat-2' })
  const next = player.play({ ...seat, prompt:'second', model:'beta', effort:'high', tier:'priority' })
  await setImmediate()
  assert.equal(calls('initialize').length, 1)
  assert.equal(calls('turn/start').length, 2)
  for (const { params } of calls('thread/start')) {
    assert.deepEqual(params.environments, [])
    assert.deepEqual(params.dynamicTools, [])
    assert.deepEqual(params.config.mcp_servers, {})
    assert.equal(params.approvalPolicy, 'never')
    assert.equal(params.sandbox, 'read-only')
    assert.equal(params.ephemeral, true)
  }
  const [a,b] = calls('turn/start').map(x => x.params.threadId)
  assert.notEqual(a,b)
  event('item/completed', { threadId:b, turnId:'t2', item:{ type:'agentMessage', phase:'commentary', text:'wait' } })
  finish(b, 't2', 'block')
  assert.deepEqual(await two, { text:'block', usage:null, model:'alpha' })
  usage(a,'t1',20,2)
  usage(a,'t1',20,8)
  event('item/completed', { threadId:a, turnId:'t1', item:{ type:'agentMessage', phase:'final_answer', text:'attack' } })
  finish(a,'t1')
  assert.deepEqual(await one, { text:'attack', model:'alpha', usage:{ total:28,input:20,output:8,cached:10,reasoning:4 } })
  await setImmediate()
  const last = calls('turn/start').at(-1).params
  assert.equal(last.threadId, a)
  assert.equal(last.serviceTierForTurn, 'priority')
  assert.equal(last.model, 'beta')
  assert.equal(last.effort, 'high')
  assert.deepEqual(last.input, [{ type:'text', text:'second' }])
  finish(a,'t1','stale')
  usage(a,'t3',60,14)
  event('model/rerouted',{ threadId:a,turnId:'t3',toModel:'beta-actual' })
  finish(a,'t3','ok')
  assert.deepEqual(await next, { text:'ok', model:'beta-actual', usage:{ total:46,input:40,output:6,cached:20,reasoning:3 } })
  await player.forget(seat.session)
  assert.deepEqual(calls('thread/unsubscribe').map(m => m.params), [{ threadId:a }])
  const fresh = player.play(seat)
  await setImmediate()
  assert.equal(calls('thread/start').length, 3)
  finish('s3','t4','fresh')
  assert.equal((await fresh).text, 'fresh')
})

test('late acknowledgement cancels precisely its turn and waits for terminal state before reusing the seat', async t => {
  const { player, calls, ack, usage, finish } = mock(t, { 'turn/start': () => {} })
  const abort = new AbortController()
  const first = player.play({ ...seat, signal:abort.signal })
  await setImmediate()
  abort.abort()
  await assert.rejects(first, { name:'AbortError' })
  const second = player.play(seat)
  ack(calls('turn/start')[0].id, { turn: { id:'t1' } })
  await setImmediate()
  assert.deepEqual(calls('turn/interrupt').map(m => m.params), [{ threadId:'s1',turnId:'t1' }])
  assert.equal(calls('turn/start').length, 1)
  usage('s1','t1',10,2)
  finish('s1','t1',null,'interrupted')
  await setImmediate()
  usage('s1','t2',30,6)
  finish('s1','t2','ok')
  ack(calls('turn/start')[1].id, { turn: { id:'t2' } })
  assert.equal((await second).usage.total,24)
})

test('rejects unsafe threads, hides service errors and refuses approval requests', async t => {
  const unsafe = mock(t,{ 'thread/start': ({ id }, ack) => ack(id, { thread:{ id:'bad', ephemeral:false } }) })
  await assert.rejects(unsafe.player.play(seat), /隔离/)
  assert.equal(unsafe.calls('turn/start').length,0)
  const { player, send, calls, child } = mock(t)
  const pending = player.play(seat)
  await setImmediate()
  send({ id:17, method:'item/commandExecution/requestApproval', params:{} })
  assert.equal(calls(undefined).at(-1).error.code, -32601)
  child.stdout.end()
  await assert.rejects(pending,/已断开/)
  const failed = mock(t, { 'thread/start': ({ id }) => failed.send({ id,error:{ message:'private' } }) })
  await assert.rejects(failed.player.play(seat), e => !e.message.includes('private'))
})

test('forget stops outstanding and queued work and releases just its thread', async t => {
  const { player, calls, finish } = mock(t)
  const first = player.play(seat)
  const queued = player.play(seat)
  await setImmediate()
  const released = player.forget(seat.session)
  await Promise.all([first, queued].map(work => assert.rejects(work, { name:'AbortError' })))
  assert.equal(calls('turn/interrupt').length, 1)
  finish('s1', 't1', null, 'interrupted')
  await released
  assert.equal(calls('turn/start').length, 1)
  assert.deepEqual(calls('thread/unsubscribe')[0].params, { threadId:'s1' })
  player.close()
  await assert.rejects(player.play(seat), /不可用/)
})

test('an idle thread closed by the runtime is replaced before the next play', async t => {
  const { player, calls, event, finish } = mock(t)
  const first = player.play(seat)
  await setImmediate()
  finish('s1','t1','one')
  await first
  event('thread/closed', { threadId:'s1' })
  const second = player.play(seat)
  await setImmediate()
  assert.equal(calls('turn/start')[1].params.threadId, 's2')
  finish('s2','t2','two')
  assert.equal((await second).text,'two')
})

test('the current turn gets its own output schema on a persistent thread', async t => {
  const { player, calls, finish } = mock(t)
  for (const [i, type] of ['array', 'object'].entries()) {
    const outputSchema = { type: 'object', properties: { action: { type } } }
    const pending = player.play({ ...seat, outputSchema })
    await setImmediate()
    assert.deepEqual(calls('turn/start')[i].params.outputSchema, outputSchema)
    finish('s1', 't' + (i + 1), '{}')
    await pending
  }
  assert.equal(calls('thread/start').length, 1)
})
