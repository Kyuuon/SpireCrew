import { spawnSync } from 'node:child_process'
import { mkdirSync, mkdtempSync, rmdirSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { isAbsolute, join } from 'node:path'
import { createInterface } from 'node:readline'
import { cli, cliEnv } from './cli.mjs'

async function confirmLogin() {
  console.log('尖塔队友的独立 Codex 账号尚未登录。')
  console.log('直接按回车，在浏览器中完成 OpenAI 官方授权。无需使用 Codex 时，输入 Q 后回车退出。')
  const lines = createInterface({ input: process.stdin, output: process.stdout })
  try {
    for await (const answer of lines) return answer.trim() === ''
    return false
  } finally {
    lines.close()
  }
}

async function start() {
  const args = process.argv.slice(2)
  if (args.length > 1 || (args.length && args[0] !== '--logout')) throw new Error('用法为 start.cmd 或 start.cmd --logout')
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

  if (!run(['login', 'status'], true)) {
    if (!await confirmLogin()) return
    if (!run(['login']) || !run(['login', 'status'], true)) {
      throw new Error('Codex 授权未完成。请重新打开 start.cmd 再试。')
    }
  }
  const { serve } = await import('./server.mjs')
  await serve({ home, cwd })
}

try {
  await start()
} catch (error) {
  console.error(error.message)
  process.exitCode = 1
}
