import { createConnection } from 'node:net'
import { createInterface } from 'node:readline'
import { setTimeout as sleep } from 'node:timers/promises'
import { CodexPlayer } from './codex.mjs'

const address = '\\\\.\\pipe\\SpireCrew.Player.v1'

const object = properties => ({ type: 'object', properties, required: Object.keys(properties), additionalProperties: false })
const integer = { type: 'integer' }
const list = (items, minItems, maxItems) => ({ type: 'array', items, minItems, maxItems })
const moves = object({ plays: list(list(integer, 2, 2)) })

// Constrain the wire format per turn. Game legality still belongs to the game.
function responseSchema(kind, mapChat, quiet) {
  const say = { type: ['string', 'null'] }
  if (mapChat) return object({ say, pause: { type: ['boolean', 'null'] }, route: { type: ['integer', 'null'], minimum: -1 } })
  if (kind === 'chat') return object({
    say, pause: { type: ['boolean', 'null'] }, action: { anyOf: [moves, { type: 'null' }] }
  })
  const speech = quiet || kind === 'map' ? {} : { say }
  if (kind === 'combat') return object({ action: moves, ...speech })
  if (kind === 'sphere') return object({ action: list(list(integer, 3, 3)), ...speech })
  const single = kind === 'event' || kind === 'map'
  const optional = kind === 'rest' || kind === 'chest'
  return object({ action: list({ type: 'integer', minimum: 0 }, single ? 1 : 0, single || optional ? 1 : undefined), ...speech })
}

async function play(player, observation, signal, progress) {
  const { session, settings, seat, kind, state, options, results, message, speaker, team } = observation
  const { model, effort, tier, style } = settings
  const { deck, relics, ...live } = state ?? {}
  const loadout = deck ? JSON.stringify({ deck, relics }) : undefined
  const mapChat = kind === 'chat' && !!live.routes
  const prompt = JSON.stringify({ seat, name: settings.name, style: style || undefined, kind,
    state: state && live, results: results?.length ? results : undefined,
    message: message ?? undefined, speaker: speaker ?? undefined, team: team ?? undefined, options })
  const quiet = settings.respond === false && !settings.highlights && !team?.length
  const answer = await player.play({ session, model, effort, tier, prompt, loadout,
    outputSchema: responseSchema(kind, mapChat, quiet), signal, progress })
  const info = { model: answer.model, usage: answer.usage }
  let value
  try { value = JSON.parse(answer.text) }
  catch { return { ...info, error: 'Codex 回复不是有效 JSON' } }
  if (!value || typeof value !== 'object' || Array.isArray(value))
    return { ...info, error: 'Codex 回复缺少顶层对象' }
  const { action, say, pause } = value
  if (kind !== 'chat' && action == null)
    return { ...info, error: 'Codex 回复缺少 action' }
  if (action != null && (kind === 'combat' || kind === 'chat' ? !Array.isArray(action.plays) : !Array.isArray(action)))
    return { ...info, error: 'Codex 动作格式不符合当前选择' }
  return { ...info, action: action ?? undefined,
    route: mapChat && Number.isSafeInteger(value.route) ? value.route : undefined, say: typeof say === 'string' ? say : undefined,
    pause: kind === 'chat' && typeof pause === 'boolean' ? pause : undefined }
}

// Every connection belongs to one game. Dispatch without blocking the pipe reader.
export async function connect(socket, player) {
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
    let reply
    try {
      if (op === 'models') reply = { models: await player.models() }
      else if (op === 'play' && observation?.session) {
        sessions.add(observation.session)
        const progress = phase => {
          if (observation.progress && !controller.signal.aborted && !socket.destroyed)
            socket.write(JSON.stringify({ id, phase }) + '\n')
        }
        reply = await play(player, observation, controller.signal, progress)
      } else reply = { error: '不支持的请求' }
    } catch (error) {
      reply = { error: 'Codex 请求失败，请检查登录、模型或额度', usage: error.usage }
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

export async function serve({ home, cwd }) {
  const player = new CodexPlayer({ home, cwd })
  console.log('等待游戏连接。进入多人选角，按 F7 添加队友。按 Ctrl+C 退出。')
  process.once('SIGINT', () => { player.close(); process.exit(0) })
  while (true) {
    const socket = createConnection(address)
    socket.once('connect', () => {
      console.log('已连接。你的 Agent 将使用本机授权，发送游戏状态、策略与已共享的队伍对话给所选模型。')
      socket.once('close', () => console.log('游戏连接已断开，等待重连。'))
    })
    try { await connect(socket, player) } catch { socket.destroy() }
    await sleep(1000)
  }
}
