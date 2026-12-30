// Real Codex CLI, disposable profile, two loopback Responses endpoints. No account needed.
import assert from 'node:assert/strict'
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { createInterface } from 'node:readline'
import { Duplex, PassThrough } from 'node:stream'
import { once } from 'node:events'
import { CodexPlayer } from '../player/codex.mjs'
import { configure, loadGateways } from '../player/gateways.mjs'
import { connect } from '../player/server.mjs'

const requests = []
const both = Promise.withResolvers()
const combatAction = { undoEnd:false, plays:[[0,-1]], picks:[] }
const next = { map:['submit','wait','watch'], combat:['end_turn','observe','wait','watch'] }
const mock = createServer(async (req, res) => {
  let raw = ''
  for await (const chunk of req) raw += chunk
  const { model, text, input } = JSON.parse(raw)
  const route = req.url.split('/')[1]
  requests.push({ path:req.url, auth:req.headers.authorization, model, format:text.format, input })
  // Neither seat gets its first reply until both requests have arrived.
  if (requests.length === 2) both.resolve()
  await both.promise
  const combat = text.format.schema.properties.action.type === 'object'
  const reply = combat ? { action:combatAction, next:'end_turn', waitMs:null } :
    { action:[route === 'a' ? 0 : 1], next:'watch', waitMs:1500 }
  const item = { id:'msg_demo', type:'message', role:'assistant', status:'completed',
    content:[{ type:'output_text', text:JSON.stringify({ ...reply, say:null, sayAfter:'好了' }), annotations:[] }] }
  const usage = { input_tokens:5, output_tokens:2, total_tokens:7 }
  res.writeHead(200, { 'Content-Type':'text/event-stream' })
  let sequence_number = 0
  function send(type, data) {
    res.write('event: ' + type + '\ndata: ' + JSON.stringify({ type, sequence_number:sequence_number++, ...data }) + '\n\n')
  }
  send('response.created', { response:{ id:'resp_demo', status:'in_progress', output:[] } })
  // Close the first combat stream early to exercise Codex's retry notification.
  if (combat && requests.length === 3) return res.end()
  send('response.output_item.done', { item, output_index:0 })
  send('response.completed', { response:{ id:'resp_demo', status:'completed', output:[item], usage } })
  res.end()
})
mock.listen(0, '127.0.0.1')
await once(mock, 'listening')
mock.unref()
const root = await mkdtemp(join(tmpdir(), 'spirecrew-gateways-'))
process.env.CODEX_HOME = root
const file = join(root, 'gateways.json')
await writeFile(join(root, 'config.toml'), ['a','b'].map(id => `
[model_providers.${id}]
name = "${id.toUpperCase()}"
base_url = "http://127.0.0.1:${mock.address().port}/${id}"
wire_api = "responses"
env_key = "TEST_KEY_${id}"
`).join(''))
process.env.TEST_KEY_a = process.env.TEST_KEY_b = 'old-fake-key'
const answers = ['1 2', 'demo', 'demo']
const output = []
const { log, warn } = console
let gateways
try {
  console.log = console.warn = (...args) => output.push(...args)
  await configure(file, async prompt => { output.push(prompt); return answers.shift() })
  assert.equal(answers.length, 0)
  // A fresh launch must pick up rotated credentials without repeating setup.
  process.env.TEST_KEY_a = 'fake-a'
  process.env.TEST_KEY_b = 'fake-b'
  gateways = loadGateways(file)
  assert.doesNotMatch(await readFile(file, 'utf8'), /fake-/)
  assert.doesNotMatch(output.join('\n'), /fake-/)
} finally {
  Object.assign(console, { log, warn })
}
const player = new CodexPlayer({ home:join(root,'profile'), cwd:join(root,'work'), openai:false, gateways })
const fromGame = new PassThrough(), toGame = new PassThrough()
const done = connect(Duplex.from({ readable:fromGame, writable:toGame }), player)
const lines = createInterface({ input:toGame })[Symbol.asyncIterator]()
const send = req => fromGame.write(JSON.stringify(req) + '\n')
const read = async () => {
  const { value } = await lines.next()
  assert.doesNotMatch(value, /fake-/)
  return JSON.parse(value)
}
const timeout = setTimeout(() => { both.resolve(); player.close(); fromGame.end() }, 25_000)
try {
  send({ op:'models', id:1 })
  const { models } = await read()
  assert.equal(models.length, 2)
  const [a,b] = models.map(m => m.id)
  assert.notEqual(a,b)
  const play = (id,seat,model,kind='map') => send({ op:'play', id, observation:{ session:'seat-' + seat,
    seat, kind, next:next[kind], options:[0,1], state:{ deck:['deck-' + seat] }, settings:{ model, maxWaitMs:3000 } } })
  play(2,1,a)
  play(3,2,b)
  const replies = [await read(),await read()].sort((x,y) => x.id-y.id)
  play(4,1,b,'combat')
  let result = await read()
  assert.ok(result.retryMs > 0, JSON.stringify(result))
  while (result.retryMs != null) {
    assert.equal(result.id, 4)
    assert.ok(Number.isSafeInteger(result.retryMs) && result.retryMs > 0)
    assert.equal(result.action, undefined)
    result = await read()
  }
  replies.push(result)
  for (const [i, reply] of replies.entries()) {
    assert.equal(reply.error, undefined)
    assert.equal(reply.id, i+2)
    assert.equal(reply.model, i ? b : a)
    assert.deepEqual(reply.action, i === 2 ? combatAction : [i])
    assert.equal(reply.next, i === 2 ? 'end_turn' : 'watch')
    assert.equal(reply.waitMs, i === 2 ? undefined : 1500)
    assert.equal(reply.sayAfter, '好了')
    assert.equal(reply.usage.total, 7)
  }
  assert.deepEqual(requests.map(r => r.path).sort(), ['/a/responses','/b/responses','/b/responses','/b/responses'])
  for (const { path, auth, model, format } of requests) {
    assert.equal(auth, 'Bearer fake-' + path[1])
    assert.equal(model, 'demo')
    assert.equal(format.type, 'json_schema')
    const props = format.schema.properties
    assert.equal(props.waitMs.maximum, 3000)
    if (props.action.type === 'object') {
      assert.deepEqual(props.next.enum, next.combat)
      assert.deepEqual(props.action.required, ['undoEnd','plays','picks'])
    } else {
      assert.deepEqual(props.next.enum, next.map)
      assert.equal(props.action.minItems, 0)
    }
  }
  assert.match(JSON.stringify(requests[2].input), /deck-1/)
  assert.doesNotMatch(JSON.stringify(requests[2].input), /deck-2/)
  console.log('PASS · 网关选择、密钥轮换、并发席位、同名模型、切换网关、batch2 投票与战斗、主动等待、重试与用量')
} finally {
  clearTimeout(timeout)
  both.resolve()
  fromGame.end()
  await done
  player.close()
  mock.close()
  mock.closeAllConnections()
  if (dirname(root) === tmpdir()) await rm(root, { recursive:true, force:true, maxRetries:12 })
}
