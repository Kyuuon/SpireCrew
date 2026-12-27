import { test } from 'node:test'
import assert from 'node:assert/strict'
import { createServer, createConnection } from 'node:net'
import { once } from 'node:events'
import { createInterface } from 'node:readline'
import { connect } from '../server.mjs'

test('multiple seats, dialogue, actions, cancellation and release over one pipe', { timeout: 4000 }, async t => {
  const server = createServer()
  const path = process.platform === 'win32' ? '\\\\.\\pipe\\CrewNodeTest-' + process.pid : 0
  server.listen(path, '127.0.0.1')
  await once(server, 'listening')
  const entry = once(server, 'connection')
  const client = createConnection(server.address())
  const [game] = await entry
  t.after(() => { game.destroy(); client.destroy(); server.close() })

  const seats = new Map(), releases = [], traced = []
  const player = {
    lastStats: { retries: 1, window60s: 4 },
    models: async () => [{ id: 'mock' }],
    play({ session, model, prompt, outputSchema, signal, onRetry }) {
      assert.equal(model, 'mock')
      const work = Promise.withResolvers()
      signal.addEventListener('abort', () => work.reject(signal.reason))
      seats.set(session, { ...work, signal, outputSchema, onRetry, state: JSON.parse(prompt.split('\n').at(-1)) })
      return work.promise
    },
    async forget(id) { releases.push(id) }
  }
  const done = connect(client, player, entry => traced.push(entry))
  const lines = createInterface({ input: game })[Symbol.asyncIterator]()
  const send = request => game.write(JSON.stringify(request) + '\n')
  const read = async () => JSON.parse((await lines.next()).value)
  const get = (id, session, kind, message) => send({ id, op: 'play', observation: {
    session, seat: session === 'alpha' ? 1 : 2, kind, message, speaker: message ? "小白" : undefined, team: ["小黑 · 先打后排"],
    next: kind === 'chat' ? undefined : [kind === 'combat' ? 'end_turn' : 'submit', 'observe', 'wait', 'watch', 'keep'],
    state: { votes: [{ player: '@2 小白', row: 1, col: 3, type: 'Monster' }] },
    results: ['played card'], settings: { model: 'mock', style: 'collect relics', maxWaitMs: 3000 }
  } })
  const sync = async () => {
    send({ op: 'models', id: 111 })
    assert.deepEqual(await read(), { id: 111, models: [{ id: 'mock' }] })
  }
  get(1, 'alpha', 'combat')
  get(2, 'beta', 'chat', '你先别打，我看看牌')
  await sync()
  assert.equal(seats.size, 2)
  assert.equal(seats.get('alpha').outputSchema.properties.action.properties.plays.items.minItems, 2)
  assert.deepEqual(seats.get('beta').outputSchema.properties.pause.type, ['boolean','null'])
  assert.equal(seats.get('beta').state.message, '你先别打，我看看牌')
  assert.equal(seats.get('beta').state.speaker, '小白')
  assert.equal(seats.get('beta').state.maxWaitMs, undefined)
  assert.equal(seats.get('beta').outputSchema.properties.waitMs, undefined)
  assert.deepEqual(seats.get('alpha').state.team,['小黑 · 先打后排'])
  assert.equal(seats.get('alpha').state.style, 'collect relics')
  assert.deepEqual(seats.get('alpha').state.results, ['played card'])
  seats.get('beta').resolve({ text: '{"pause":true,"say":"好","id":1,"extra":42}' })
  assert.deepEqual(await read(), { id: 2, pause: true, say: '好' })
  seats.get('alpha').onRetry(46_500)
  assert.deepEqual(await read(), { id: 1, retryMs: 46_500 })
  seats.get('alpha').resolve({ text: '{"action":{"plays":[]},"next":"end_turn"}', usage: { total: 21 } })
  assert.deepEqual(await read(), { id: 1, action: { plays: [] }, next:"end_turn", usage: { total: 21 } })
  assert.ok(traced.some(e => e.kind === 'combat' && e.retries === 1 && e.window60s === 4))
  get(3, 'alpha', 'shop')
  get(4, 'beta', 'choice')
  send({ op: 'cancel', id: 3 })
  await sync()
  assert.ok(seats.get('alpha').signal.aborted)
  seats.get('beta').resolve({ text: 'invalid or empty' })
  const invalid = await read()
  assert.equal(invalid.id, 4)
  assert.match(invalid.error, /JSON/)
  assert.equal(invalid.action, undefined)
  for (const [text, error] of [['{"say":"test"}', /缺少 action/], ['{"action":1}', /动作格式/],
    ['[1]', /顶层对象/], ['{"action":[1],"say":null}', /后续操作/], ['{"action":[1],"next":"submit","say":null}', null]]) {
    get(5, 'beta', 'event')
    await sync()
    const event = seats.get('beta')
    assert.equal(event.outputSchema.properties.action.minItems, 0)
    assert.equal(event.outputSchema.properties.action.maxItems, undefined)
    assert.equal(event.outputSchema.additionalProperties, false)
    event.resolve({ text, usage: { total: 9 } })
    const result = await read()
    assert.equal(result.usage.total, 9)
    if (error) {
      assert.match(result.error, error)
      assert.equal(result.action, undefined)
    } else assert.deepEqual(result.action, [1])
  }
  for (const [kind,action,next,message] of [
    ['combat',{ plays:[[2,-1]] },'observe'],
    ['combat',{ plays:[[2,-1]] },'end_turn'],
    ['map',[],'wait','先问队友'],
    ['map',[1],'submit','麻烦你改到右边'],
    ['map',[5,2,1],'watch'],
    ['shop',[5,2],'submit'],
    ['shop',[3],'wait'],
    ['shop',[],'watch'],
    ['rest',[0],'wait'],
    ['choice',[],'watch'],
    ['reward',[1],'watch'],
    ['reward',[1],'wait'],
    ['combat',{ undoEnd:true,plays:[[2,-1]] },'end_turn'],
    ['reward',[0],'observe']
  ]) {
    get(10,'alpha',kind,message)
    await sync()
    const pending=seats.get('alpha')
    assert.equal(pending.state.kind,kind)
    assert.equal(pending.state.message,message)
    assert.ok(pending.outputSchema.properties.next.enum.includes(next))
    assert.ok(pending.outputSchema.properties.say.type.includes('string'))
    assert.ok(pending.outputSchema.properties.sayAfter.type.includes('string'))
    assert.deepEqual(pending.state.state.votes, [{ player: '@2 小白', row: 1, col: 3, type: 'Monster' }])
    assert.equal(pending.state.maxWaitMs,3000)
    assert.equal(pending.outputSchema.properties.waitMs.maximum,3000)
    const waitMs=next==='watch' ? 800 : kind==='shop' ? 10000 : null
    pending.resolve({text:JSON.stringify({action,next,waitMs,say:'走吧',sayAfter:'好了'})})
    const expected={id:10,action,next,say:'走吧',sayAfter:'好了'}
    if (next==='watch') expected.waitMs=800
    if (kind==='shop' && next==='wait') expected.waitMs=3000
    assert.deepEqual(await read(),expected)
  }
  send({ op: 'end', session: 'alpha' })
  await sync()
  assert.deepEqual(releases, ['alpha'])
  game.end()
  await done
  assert.deepEqual(releases, ['alpha', 'beta'])
})

