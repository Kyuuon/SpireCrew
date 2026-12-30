import { test } from 'node:test'
import assert from 'node:assert/strict'
import { EventEmitter } from 'node:events'
import { PassThrough } from 'node:stream'
import { setImmediate } from 'node:timers/promises'
import { CodexPlayer } from '../codex.mjs'

// A deterministic JSONL peer. No CLI process, login or model is used.
function mock(t, options = {}, config = {}) {
  const child = Object.assign(new EventEmitter(), {
    stdin: new PassThrough(), stdout: new PassThrough(), kill() { this.stdout.end() }
  })
  const messages = []
  const calls = method => messages.filter(m => m.method === method)
  const send = message => child.stdout.write(JSON.stringify(message) + '\n')
  const event = (method, params) => send({ method, params })
  const ack = (id, result) => send({ id, result })
  const player = new CodexPlayer(config, () => child)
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
      thread: { id: 's' + calls(method).length, modelProvider: p.modelProvider, ephemeral: true, environments: [] }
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

const gateways = ['a','b'].map(id => ({
  id, models: ['alpha', 'org/beta'], provider: {
    name: 'Gateway ' + id, base_url: `https://${id}.example.com/v1`, wire_api: 'responses', env_key: 'TEST_' + id
  }
}))

test('gateway-only catalog works without login and rejects stale or disabled choices', async t => {
  const { player, calls } = mock(t, {}, { openai: false, gateways })
  const catalog = await player.models()
  assert.deepEqual(catalog.map(m => m.id), ['@a/alpha','@a/org/beta','@b/alpha','@b/org/beta'])
  assert.deepEqual(catalog[0], { id: '@a/alpha', label: 'alpha · Gateway a', efforts: [],
    defaultEffort: '', tiers: ['default'], tierLabels: { default: '标准' } })
  assert.doesNotMatch(JSON.stringify(catalog), /TEST_|example.com/)
  await assert.rejects(player.play(seat), /未启用/)
  assert.equal(calls('account/read').length, 0)
  assert.equal(calls('model/list').length, 0)
  const guest = mock(t, { 'account/read': ({ id }, ack) => ack(id, { account:null }) }, { gateways })
  assert.deepEqual(await guest.player.models(), catalog)
  for (const model of ['@old/alpha', '@a/not-selected'])
    await assert.rejects(guest.player.play({ ...seat, model }), /未启用/)
  assert.equal(guest.calls('thread/start').length, 0)
})

test('gateways with identical names and models remain distinguishable in F7', async t => {
  const same = gateways.map(g => ({ ...g, provider: { ...g.provider, name: 'Local' } }))
  const { player } = mock(t, {}, { openai: false, gateways: same })
  const models = await player.models()
  assert.notEqual(models[0].label, models[2].label)
  assert.throws(() => new CodexPlayer({ gateways: [{ ...same[0], id: 'openai' }] }), /冲突/)
})

test('switching provider starts a clean thread, switching models on one gateway keeps its thread', async t => {
  const { player, calls, usage, finish } = mock(t, {
    'model/list': ({ id }, ack) => ack(id, { data: [{model:'alpha', supportedReasoningEfforts:[]}] })
  }, { gateways })
  assert.equal((await player.models())[0].id, 'alpha')
  assert.equal(calls('model/list')[0].params.modelProvider, 'openai')
  const choices = ['alpha','@a/alpha','@a/org/beta','@b/alpha','alpha']
  const pending = choices.map(model => player.play({ ...seat, model, reference: { loadout:'deck', routes:'map' } }))
  for (const [i, work] of pending.entries()) {
    await setImmediate()
    assert.equal(calls('turn/start').length, i + 1)
    const p = calls('turn/start')[i].params
    assert.equal(p.threadId, ['s1','s2','s2','s3','s4'][i])
    assert.equal(p.model, i === 2 ? 'org/beta' : 'alpha')
    assert.equal(p.input[0].text, i === 2 ? 'first' : 'loadout=deck\nroutes=map\nfirst')
    assert.equal(p.effort, choices[i].startsWith('@') ? undefined : 'low')
    usage(p.threadId,'t'+(i+1), 10*(i+1), 2)
    finish(p.threadId,'t'+(i+1),'ok')
    const answer = await work
    assert.equal(answer.usage.total, i === 2 ? 10 : 10*(i+1)+2)
    assert.equal(answer.model, choices[i])
  }
  const threads = calls('thread/start').map(m => m.params)
  assert.deepEqual(threads.map(p => p.modelProvider), ['openai','a','b','openai'])
  assert.deepEqual(threads.map(p => p.config.model_providers),
    [undefined, {a: gateways[0].provider}, {b: gateways[1].provider}, undefined])
  assert.ok(threads.every(p => p.allowProviderModelFallback === false))
  assert.deepEqual(calls('thread/unsubscribe').map(m => m.params.threadId), ['s1','s2','s3'])
})

test('a provider mismatch is refused before sending the prompt', async t => {
  const { player, calls } = mock(t, {
    'thread/start': ({ id }, ack) => ack(id, {
      model: 'alpha', sandbox: { type: 'readOnly', networkAccess: false }, approvalPolicy: 'never',
      thread: { id:'wrong', modelProvider:'openai', ephemeral:true, environments:[] }
    })
  }, { gateways })
  await assert.rejects(player.play({ ...seat, model:'@a/alpha' }), /隔离/)
  assert.equal(calls('turn/start').length, 0)
  assert.deepEqual(calls('thread/unsubscribe')[0].params, { threadId:'wrong' })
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

test('only omit unchanged loadout and routes on the same live thread', async t => {
  const { player, calls, finish, event } = mock(t)
  const reference = { loadout: 'deck1', routes:'map1' }
  async function send(turn, thread, data, expected) {
    const work = player.play({...seat,reference:data})
    await setImmediate()
    assert.equal(calls('turn/start').at(-1).params.input[0].text, expected)
    finish(thread,turn,'done')
    await work
  }
  await send('t1','s1',reference,'loadout=deck1\nroutes=map1\nfirst')
  await send('t2','s1',reference,'first')
  await send('t3','s1',{...reference,loadout:'deck2'},'loadout=deck2\nfirst')
  event('thread/closed',{threadId:'s1'})
  await send('t4','s2',reference,'loadout=deck1\nroutes=map1\nfirst')
})

test('rate-limit retry notification extends caller deadline and paces sibling seats during cooldown', async t => {
  const { player, calls, event, finish } = mock(t)
  const extensions = [], siblingExtensions = []
  const one = player.play({ ...seat, onRetry: ms => extensions.push(ms) })
  await setImmediate()
  assert.equal(calls('turn/start').length, 1)
  event('error', {
    threadId: 's1', turnId: 't1', willRetry: true,
    error: { message: '429 Too Many Requests: retry in 0.08s', codexErrorInfo: 'rateLimitExceeded' }
  })
  assert.equal(extensions.length, 1)
  assert.ok(extensions[0] >= 19_000)

  // Sibling seat starts while shared cooldown (~1000ms clamped minimum) is active:
  // it reports retry extension immediately and waits locally instead of hammering turn/start.
  const abortSibling = new AbortController()
  const two = player.play({ ...seat, session: 'game-1/seat-2', signal: abortSibling.signal, onRetry: ms => siblingExtensions.push(ms) })
  await setImmediate()
  assert.equal(calls('thread/start').length, 2)
  assert.equal(calls('turn/start').length, 1)
  assert.equal(siblingExtensions.length, 1)
  abortSibling.abort()
  await assert.rejects(two, { name: 'AbortError' })

  finish('s1', 't1', 'recovered')
  assert.equal((await one).text, 'recovered')
  assert.equal(player.lastStats.retries, 1)
})

test('a rate-limited gateway paces its other models but leaves other providers running', async t => {
  const { player, calls, event, finish } = mock(t, {}, { gateways })
  const first = player.play({ ...seat, model:'@a/alpha' })
  await setImmediate()
  event('error', { threadId:'s1', turnId:'t1', willRetry:true, error:{ message:'429' } })
  const controller = new AbortController()
  t.after(() => controller.abort())
  const delays = []
  const second = player.play({ ...seat, session:'second', model:'@a/org/beta',
    signal:controller.signal, onRetry:ms=>delays.push(ms) })
  const other = player.play({ ...seat, session:'other', model:'@b/alpha' })
  const official = player.play({ ...seat, session:'official' })
  await setImmediate()
  assert.deepEqual(calls('turn/start').map(m=>m.params.threadId), ['s1','s3','s4'])
  assert.equal(delays.length, 1)
  controller.abort()
  await assert.rejects(second, { name:'AbortError' })
  finish('s3','t2','gateway b')
  assert.equal((await other).text, 'gateway b')
  assert.equal(player.lastStats.window60s, 1)
  finish('s4','t3','official')
  assert.equal((await official).text, 'official')
  assert.equal(player.lastStats.window60s, 1)
  finish('s1','t1','gateway a')
  await first
  assert.deepEqual(player.lastStats, { retries:1, window60s:1 })
})
