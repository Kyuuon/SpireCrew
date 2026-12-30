import { spawnSync } from 'node:child_process'
import { mkdirSync, mkdtempSync, rmdirSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { isAbsolute, join } from 'node:path'
import { createInterface } from 'node:readline'
import { cli, cliEnv } from './cli.mjs'
import { configure, loadGateways } from './gateways.mjs'

async function setup(file, edit) {
  const lines = createInterface({ input: process.stdin, output: process.stdout })
  const answers = lines[Symbol.asyncIterator]()
  const ask = async prompt => {
    console.log(prompt)
    const answer = await answers.next()
    if (answer.done) throw new Error('设置已取消。')
    return answer.value.trim()
  }
  try {
    if (!edit) {
      const choice = await ask('按回车登录 OpenAI，输入 G 使用已配置的 Codex 网关，输入 Q 退出。')
      if (!choice) return 'login'
      if (choice.toLowerCase() !== 'g') return null
    }
    return await configure(file, ask)
  } finally { lines.close() }
}

async function start() {
  const args = process.argv.slice(2)
  if (args.length > 1 || (args.length && !['--logout','--login','--gateways'].includes(args[0])))
    throw new Error('用法为 start.cmd [--login | --logout | --gateways]')
  if (Number(process.versions.node.split('.')[0]) < 22) throw new Error('请安装 Node.js 22 或更高版本。')
  const base = process.env.LOCALAPPDATA
  if (!base || !isAbsolute(base)) throw new Error('无法确定本机应用数据目录，已停止启动。')

  console.log('尖塔队友 · Codex 玩家')
  console.log('只需保持此玩家进程运行，无需另开游戏。此程序不会启动或关闭 Steam 或游戏。')
  const command = cli()
  const home = join(base, 'SpireCrew', 'Codex')
  mkdirSync(home, { recursive: true })
  const cwd = mkdtempSync(join(tmpdir(), 'SpireCrew-'))
  process.once('exit', () => {
    // Remove only the empty workspace created above. Never touch the login profile.
    try { rmdirSync(cwd) } catch {}
  })

  const env = cliEnv(home)
  function run(params, quiet = false) {
    const result = spawnSync(command.file, [...command.args, '-c', 'cli_auth_credentials_store="file"', ...params], {
      cwd, env, stdio: quiet ? 'ignore' : 'inherit', windowsHide: true
    })
    if (result.error) throw result.error
    if (result.signal) throw new Error('Codex CLI 已中断。')
    return result.status === 0
  }

  if (args[0] === '--logout') {
    if (!run(['logout'])) throw new Error('未能退出尖塔队友的独立 Codex 账号。')
    console.log('已退出尖塔队友的独立 Codex 账号。')
    return
  }

  const file = join(base, 'SpireCrew', 'gateways.json')
  let openai = run(['login', 'status'], true)
  const edit = args[0] === '--gateways'
  let gateways = edit ? [] : loadGateways(file)
  if (edit || (!openai && !gateways.length && !args.length)) {
    const choice = await setup(file, edit)
    if (choice === null) return
    if (choice !== 'login') {
      gateways = choice
      if (!openai && !gateways.length) throw new Error('没有启用的网关。可运行 start.cmd 登录 OpenAI。')
    }
  }
  if (!openai && (args[0] === '--login' || !gateways.length)) {
    if (!run(['login']) || !run(['login', 'status'], true)) {
      throw new Error('Codex 授权未完成。请重新打开 start.cmd 再试。')
    }
    openai = true
  }
  for (const g of gateways) console.log(`网关 · ${g.provider.name} · ${g.models.join(', ')}`)
  console.log('如需调整第三方网关，请关闭此窗口后运行 gateways.cmd。')
  const { serve } = await import('./server.mjs')
  await serve({ home, cwd, openai, gateways })
}

try {
  await start()
} catch (error) {
  console.error(error.message)
  process.exitCode = 1
}
