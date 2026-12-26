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

  const seats = new Map(), releases = []
  const player = {
    models: async () => [{ id: 'mock' }],
    play({ session, model, prompt, outputSchema, signal, progress }) {
      assert.equal(model, 'mock')
      progress('queued')
      progress('thinking')
      const work = Promise.withResolvers()
      signal.addEventListener('abort', () => work.reject(signal.reason))
      seats.set(session, { ...work, signal, outputSchema, state: JSON.parse(prompt.split('\n').at(-1)) })
      return work.promise
    },
    async forget(id) { releases.push(id) }
  }
  const done = connect(client, player)
  const lines = createInterface({ input: game })[Symbol.asyncIterator]()
  const send = request => game.write(JSON.stringify(request) + '\n')
  const read = async () => JSON.parse((await lines.next()).value)
  const get = (id, session, kind, message) => send({ id, op: 'play', observation: {
    session, seat: session === 'alpha' ? 1 : 2, kind, message, speaker: message ? "小白" : undefined, team: ["小黑 · 先打后排"],
    results: ['played card'], settings: { model: 'mock', style: 'collect relics' }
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
  assert.deepEqual(seats.get('alpha').state.team,['小黑 · 先打后排'])
  assert.equal(seats.get('alpha').state.style, 'collect relics')
  assert.deepEqual(seats.get('alpha').state.results, ['played card'])
  seats.get('beta').resolve({ text: '{"pause":true,"say":"好","id":1,"extra":42}' })
  assert.deepEqual(await read(), { id: 2, pause: true, say: '好' })
  seats.get('alpha').resolve({ text: '{"action":{"plays":[]}}', usage: { total: 21 } })
  assert.deepEqual(await read(), { id: 1, action: { plays: [] }, usage: { total: 21 } })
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
    ['[1]', /顶层对象/], ['{"action":[1],"say":null}', null]]) {
    get(5, 'beta', 'event')
    await sync()
    const event = seats.get('beta')
    assert.equal(event.outputSchema.properties.action.minItems, 1)
    assert.equal(event.outputSchema.properties.action.maxItems, 1)
    assert.equal(event.outputSchema.additionalProperties, false)
    event.resolve({ text, usage: { total: 9 } })
    const result = await read()
    assert.equal(result.usage.total, 9)
    if (error) {
      assert.match(result.error, error)
      assert.equal(result.action, undefined)
    } else assert.deepEqual(result.action, [1])
  }
  send({ id: 6, op: 'play', observation: { session:'alpha', seat:1, kind:'chat', progress:true,
    state:{ routes:'0 第1列商店' }, message:'跟我投', settings:{model:'mock'} } })
  assert.deepEqual(await read(), {id:6,phase:'queued'})
  assert.deepEqual(await read(), {id:6,phase:'thinking'})
  const ballot = seats.get('alpha')
  assert.equal(ballot.outputSchema.properties.route.minimum, -1)
  ballot.resolve({ text:'{"route":-1,"say":null,"pause":null}' })
  assert.deepEqual(await read(), {id:6,route:-1})
  send({ op: 'end', session: 'alpha' })
  await sync()
  assert.deepEqual(releases, ['alpha'])
  game.end()
  await done
  assert.deepEqual(releases, ['alpha', 'beta'])
})

