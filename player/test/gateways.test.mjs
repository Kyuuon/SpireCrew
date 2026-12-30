import { test } from 'node:test'
import assert from 'node:assert/strict'
import { mkdtempSync, readFileSync, writeFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { catalog, configure, enabled } from '../gateways.mjs'

const desktop = `
model = "org/demo"
model_provider = "lab"
[model_providers.lab]
name = "实验"
base_url = "https://example.org/v1"
env_key = "LAB_KEY"
[model_providers.local]
base_url = "http://127.0.0.1:1234/v1"
`

test('desktop settings only supply supported gateway connection details', () => {
  const list = catalog(desktop + `
[model_providers.openai]
base_url = "https://example.org/v1"
[model_providers.command]
base_url = "https://example.org/v1"
auth = {command = "helper"}
[model_providers.token]
base_url = "https://example.org/v1"
experimental_bearer_token = "private"
[model_providers.headers]
base_url = "https://example.org/v1"
http_headers = {Authorization = "private"}
[model_providers.query]
base_url = "https://example.org/v1?key=private"
[model_providers.insecure]
base_url = "http://example.org/v1"
[model_providers.account]
base_url = "https://example.org/v1"
requires_openai_auth = true
[model_providers.chat]
base_url = "https://example.org/v1"
wire_api = "chat"
`)
  assert.deepEqual(list.map(g => g.id), ['lab','local'])
  assert.equal(list[0].suggested, 'org/demo')
  assert.throws(() => catalog('invalid = private'), e => !e.message.includes('private'))
})

test('only approved addresses and variable names receive credentials', t => {
  const warnings = []
  t.mock.method(console, 'warn', line => warnings.push(line))
  const list = catalog(desktop)
  const choice = { id:'lab', url:'https://example.org/v1', variable:'LAB_KEY', models:['demo'] }
  const env = { LAB_KEY:'private', OTHER:'private' }
  assert.deepEqual(enabled(list, [], env), [])
  assert.deepEqual(enabled(list, [choice], {}), [])
  for (const override of [{url:'https://changed.org/v1'}, {variable:'OTHER'}, {id:'other'}])
    assert.deepEqual(enabled(list, [{...choice, ...override}], env), [])
  assert.equal(warnings.length, 4)
  assert.doesNotMatch(warnings.join(''), /private/)
  const [gateway] = enabled(list, [choice], env)
  assert.equal(gateway.key, 'private')
  assert.notEqual(gateway.provider.env_key, 'LAB_KEY')
  assert.doesNotMatch(JSON.stringify(gateway.provider), /private/)
  assert.equal(enabled(list, [list[1]], env)[0].provider.env_key, undefined)
})

test('a key pasted into the variable field is never echoed or persisted on setup failure', async t => {
  const root = mkdtempSync(join(tmpdir(), 'crew-config-'))
  const original = process.env.CODEX_HOME
  t.after(() => {
    if (original === undefined) delete process.env.CODEX_HOME
    else process.env.CODEX_HOME = original
    rmSync(root, { recursive:true, force:true })
  })
  process.env.CODEX_HOME = root
  const file = join(root, 'gateways.json')
  writeFileSync(file, '[]')
  const messages = []
  for (const key of ['log','warn']) t.mock.method(console, key, (...parts) => messages.push(...parts))
  writeFileSync(join(root, 'config.toml'), desktop.replace('LAB_KEY','sk_fake_pasted_key'))
  const answers = ['1','demo']
  await assert.rejects(configure(file, async prompt => { messages.push(prompt); return answers.shift() }), /未更改/)
  assert.equal(readFileSync(file, 'utf8'), '[]')
  assert.equal(catalog(desktop.replace('LAB_KEY','sk-fake_pasted_key')).length, 1)
  assert.doesNotMatch(messages.join(' '), /fake_pasted_key/)
})
