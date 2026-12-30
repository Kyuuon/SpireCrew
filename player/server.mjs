import { appendFileSync, mkdirSync } from 'node:fs'
import { createConnection } from 'node:net'
import { dirname, join } from 'node:path'
import { createInterface } from 'node:readline'
import { setTimeout as sleep } from 'node:timers/promises'
import { CodexPlayer } from './codex.mjs'

const address = '\\\\.\\pipe\\SpireCrew.Player.batch2'
const object = properties => ({ type: 'object', properties, required: Object.keys(properties), additionalProperties: false })
const integer = { type: 'integer' }
const list = (items, minItems, maxItems) => ({ type: 'array', items, minItems, maxItems })

function responseSchema(kind, next, maxWaitMs) {
  const say = { type: ['string', 'null'] }
  if (kind === 'chat') return object({ say, pause: { type: ['boolean','null'] } })
  if (!next?.length) throw new Error('缺少可用操作')
  const action = kind === 'combat' ? object({ undoEnd:{ type:'boolean' }, plays: list(list(integer, 2, 2)), picks: list(list(integer, 1)) }) :
    kind === 'sphere' ? list(list(integer, 3, 3)) :
    list({ type: 'integer', minimum: 0 }, 0)
  const waitMs = { type: ['integer','null'], minimum: 1, maximum: maxWaitMs }
  return object({ action, next: { type: 'string', enum: next }, waitMs, say, sayAfter: say })
}

function summarizeTrigger(observation) {
  if (observation.message) return 'speech'
  const results = observation.results ?? []
  if (results.some(r => r.includes('主动等待已到期'))) return 'wait_expired'
  if (results.some(r => r.includes('未执行') || r.includes('已撤销'))) return 'plan_invalidated'
  if (results.some(r => r.includes(' · '))) return 'team_event'
  if (results.length > 0) return 'after_action'
  return 'open'
}

async function play(player, observation, signal, onRetry, trace) {
  const { session, settings, seat, kind, state, options, results, message, speaker, team, next } = observation
  const { model, effort, tier, style } = settings
  const maxWaitMs = kind === 'chat' ? undefined : settings.maxWaitMs
  const { deck, relics, routes, ...current } = state ?? {}
  const reference = { loadout: JSON.stringify({deck, relics}), routes }
  const prompt = JSON.stringify({ seat, name: settings.name, style, kind, state: current, results, message, speaker, team, options, next, maxWaitMs })
  const started = performance.now()
  const answer = await player.play({ session, model, effort, tier, prompt, reference, outputSchema: responseSchema(kind, next, maxWaitMs), signal, onRetry })
  const ms = Math.round(performance.now() - started)
  const info = { model: answer.model, usage: answer.usage }
  let value
  try { value = JSON.parse(answer.text) }
  catch { return { ...info, error: 'Codex 回复不是有效 JSON' } }
  if (!value || typeof value !== 'object' || Array.isArray(value))
    return { ...info, error: 'Codex 回复缺少顶层对象' }
  const { action, say, pause } = value
  if (kind === 'chat') {
    trace?.({ seat, name: settings.name, kind, trigger: summarizeTrigger(observation), ms, pause, tokens: answer.usage?.total })
    return { ...info, say: say ?? undefined, pause: typeof pause === 'boolean' ? pause : undefined }
  }
  if (action == null) return { ...info, error: 'Codex 回复缺少 action' }
  if (kind === 'combat' ? !Array.isArray(action.plays) : !Array.isArray(action))
    return { ...info, error: 'Codex 动作格式不符合当前选择' }
  if (!next.includes(value.next)) return { ...info, error: 'Codex 没有指定有效的后续操作' }
  const waitMs = ['wait','watch'].includes(value.next) && Number.isSafeInteger(value.waitMs) && value.waitMs>0
    ? Math.min(value.waitMs, maxWaitMs) : undefined
  trace?.({
    seat, name: settings.name, kind, tier, trigger: summarizeTrigger(observation),
    floor: current.floor, room: current.room, action, next: value.next, waitMs, ms,
    ...player.lastStats, tokens: answer.usage?.total
  })
  return { ...info, action, next: value.next, waitMs, say: typeof say === 'string' ? say : undefined,
    sayAfter: typeof value.sayAfter === 'string' ? value.sayAfter : undefined }
}

// Every connection belongs to one game. Dispatch without blocking the pipe reader.
export async function connect(socket, player, trace) {
  const calls = new Map()
  const sessions = new Set()
  async function request({ id, op, observation, session }) {
    if (op === 'end') {
      if (sessions.delete(session)) await player.forget(session)
      return
    }
    if (op === 'cancel') return calls.get(id)?.abort()
    if (!Number.isSafeInteger(id) || calls.has(id)) return
    const controller = new AbortController()
    calls.set(id, controller)
    const notifyRetry = retryMs => {
      if (!controller.signal.aborted && !socket.destroyed && Number.isFinite(retryMs) && retryMs > 0)
        socket.write(JSON.stringify({ id, retryMs: Math.ceil(retryMs) }) + '\n')
    }
    let reply
    try {
      if (op === 'models') reply = { models: await player.models() }
      else if (op === 'play' && observation?.session) {
        sessions.add(observation.session)
        reply = await play(player, observation, controller.signal, notifyRetry, trace)
      } else reply = { error: '不支持的请求' }
    } catch (error) {
      if (!controller.signal.aborted && observation)
        trace?.({ seat: observation.seat, kind: observation.kind, trigger: summarizeTrigger(observation), error: error?.message, ...player.lastStats })
      reply = { error: 'Codex 请求失败，请检查登录、网关、模型或额度', usage: error.usage }
    } finally {
      calls.delete(id)
    }
    if (!controller.signal.aborted && !socket.destroyed)
      socket.write(JSON.stringify({ id, ...reply }) + '\n')
  }
  try {
    const lines = createInterface({ input: socket, crlfDelay: Infinity })
    for await (const line of lines) {
      if (line.length > 1048576) break
      request(JSON.parse(line)).catch(() => socket.destroy())
    }
  } finally {
    for (const c of calls.values()) c.abort()
    socket.destroy()
    await Promise.allSettled([...sessions].map(s => player.forget(s)))
  }
}

export async function serve(options) {
  const player = new CodexPlayer(options)
  const { home } = options
  const traceFile = home ? join(dirname(home), 'Logs', 'requests.jsonl') : null
  const trace = traceFile ? entry => {
    try {
      mkdirSync(dirname(traceFile), { recursive: true })
      appendFileSync(traceFile, JSON.stringify({ ts: new Date().toISOString(), ...entry }) + '\n')
    } catch {}
  } : undefined
  console.log('等待游戏连接。进入多人选角，按 F7 添加队友。按 Ctrl+C 退出。')
  process.once('SIGINT', () => { player.close(); process.exit(0) })
  while (true) {
    const socket = createConnection(address)
    socket.once('connect', () => {
      console.log('已连接。你的 Agent 将使用本机授权，发送游戏状态、策略与已共享的队伍对话给所选模型。')
      socket.once('close', () => console.log('游戏连接已断开，等待重连。'))
    })
    try { await connect(socket, player, trace) } catch { socket.destroy() }
    await sleep(1000)
  }
}
