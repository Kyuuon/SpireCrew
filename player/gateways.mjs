import { existsSync, readFileSync, writeFileSync } from 'node:fs'
import { homedir } from 'node:os'
import { join } from 'node:path'
import toml from './smol-toml.cjs' // smol-toml 1.9.1, upstream dist/index.cjs (BSD-3-Clause)

const builtin = new Set(['openai', 'ollama', 'lmstudio', 'amazon-bedrock', 'amazon-bedrock-runtime', 'gcp'])
const clean = s => typeof s === 'string' && s.trim() !== '' && !/[\p{Cc}\p{Cf}]/u.test(s)

// Only take connection details. Never run helpers or load desktop credentials,
// instructions, plugins or project settings into the game's Codex home.
export function catalog(source) {
  let config
  try { config = toml.parse(source) }
  catch { throw new Error('无法解析 Codex 的 config.toml，请在 Codex 中检查配置。') }
  const gateways = []
  for (const [id, p] of Object.entries(config.model_providers ?? {})) {
    if (!clean(id) || builtin.has(id) || !clean(p?.base_url) || (p.wire_api ?? 'responses') !== 'responses') continue
    const url = URL.parse(p.base_url)
    if (!url || url.username || url.password || url.search || url.hash ||
        !(url.protocol === 'https:' || (url.protocol === 'http:' &&
          ['localhost','127.0.0.1','[::1]'].includes(url.hostname)))) continue
    if (p.requires_openai_auth || p.auth || p.gateway_oauth || p.experimental_bearer_token ||
        p.http_headers || p.env_http_headers || p.query_params || p.aws) continue
    if (p.env_key != null && (!clean(p.env_key) || !/^[a-zA-Z_][a-zA-Z_0-9]*$/.test(p.env_key))) {
      console.warn(`已跳过 ${id}。请在 Codex 中填写 API 密钥的环境变量名，例如 MY_GATEWAY_KEY。`)
      continue
    }
    gateways.push({ id, name: clean(p.name) ? p.name : id, url: url.href, variable: p.env_key,
      suggested: config.model_provider === id && clean(config.model) ? config.model : '' })
  }
  return gateways
}

function readCatalog() {
  const path = join(process.env.CODEX_HOME || join(homedir(), '.codex'), 'config.toml')
  return existsSync(path) ? catalog(readFileSync(path, 'utf8')) : []
}

function approved(list, { id, url, variable }) {
  return list.find(g => g.id === id && g.url === url && g.variable === variable)
}

export function enabled(list, choices, env = process.env) {
  const result = []
  for (const choice of choices) {
    const g = approved(list, choice)
    if (!g) {
      console.warn('有网关已移除或地址、认证方式已变化，已停用。请运行 gateways.cmd 重新选择。')
      continue
    }
    const { id, name, url, variable } = g
    const key = variable && Object.hasOwn(env, variable) ? env[variable] : undefined
    if (variable && !clean(key)) {
      // Some clients normalize pasted keys into valid identifiers. Don't echo them.
      console.warn(`已跳过 ${name}。请在 Codex 中填写环境变量名，将密钥设为该变量的值，再重新启动玩家程序。`)
      continue
    }
    const provider = { name, base_url: url, wire_api: 'responses' }
    if (variable) provider.env_key = 'SPIRECREW_GATEWAY_KEY_' + result.length
    result.push({ id, provider, key, models: choice.models })
  }
  return result
}

function saved(file) {
  if (!existsSync(file)) return []
  try {
    const items = JSON.parse(readFileSync(file, 'utf8'))
    if (Array.isArray(items) && items.every(x => clean(x.id) && clean(x.url) &&
        Array.isArray(x.models) && x.models.length && x.models.every(clean))) return items
  } catch {}
  console.warn('无法读取已保存的网关选择，请运行 gateways.cmd 重新设置。')
  return []
}

export function loadGateways(file) {
  const choices = saved(file)
  if (!choices.length) return []
  try { return enabled(readCatalog(), choices) }
  catch {
    console.warn('无法读取 Codex 网关配置，已跳过网关。请检查 config.toml。')
    return []
  }
}

export async function configure(file, ask) {
  const list = readCatalog()
  const previous = saved(file)
  console.log('请仅选择可信的 Responses 网关。所选模型会收到局面、策略和已共享的聊天。')
  for (const [i, g] of list.entries()) {
    const models = approved(previous, g)?.models
    const auth = !g.variable ? '无认证' : clean(process.env[g.variable]) ? '环境变量已设置' : '未找到环境变量'
    console.log(`${i + 1}. ${g.name} [${g.id}]  ${g.url}  ${auth}`,
      models ? '已选 ' + models.join(', ') : '')
  }
  if (!list.length) {
    const hint = '未找到可用网关。请在 Codex 设置 → 模型提供商与网关中添加 HTTPS 网关，使用环境变量认证或无认证。本机可用 HTTP。'
    if (!previous.length) throw new Error(hint)
    console.log(hint)
  }
  const input = await ask('输入要启用的全部编号（多个用空格分隔，- 清空，回车取消）')
  if (!input) return null
  const choices = []
  for (const n of input === '-' ? [] : new Set(input.split(/[，,\s]+/))) {
    const g = list[Number(n) - 1]
    if (!g || !/^[1-9]\d*$/.test(n)) throw new Error('编号无效，原有设置未更改。')
    const { id, name, url, variable } = g
    const current = approved(previous, g)?.models.join(', ') || g.suggested
    const value = await ask(`${name} 的模型 ID（多个用逗号分隔${current ? '，回车使用 ' + current : ''}）`)
    const models = [...new Set((value || current).split(/[,，]/).map(x => x.trim()))]
    if (!models.every(clean)) throw new Error('需要有效的模型 ID，原有设置未更改。')
    choices.push({ id, url, variable, models })
  }
  const gateways = enabled(list, choices)
  if (gateways.length !== choices.length) throw new Error('所选网关未全部就绪，原有设置未更改。')
  writeFileSync(file, JSON.stringify(choices, null, 2))
  console.log('已保存网关选择。以后直接运行 start.cmd。')
  return gateways
}
