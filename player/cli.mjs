import { existsSync } from 'node:fs'
import { delimiter, isAbsolute, join } from 'node:path'

// On Windows the npm .cmd/.ps1 shims require a shell. Run the package's own
// entry point using the same Node executable as this player.
export function cli() {
  if (process.execPath === join(import.meta.dirname, 'node.exe'))
    return { file: join(import.meta.dirname, 'codex.exe'), args: [] }
  const dirs = (process.env.PATH || '').split(delimiter)
  if (process.env.APPDATA) dirs.unshift(join(process.env.APPDATA, 'npm'))
  for (const entry of new Set(dirs)) {
    const dir = entry.replace(/^"|"$/g, '')
    if (!isAbsolute(dir)) continue
    const script = join(dir, 'node_modules', '@openai', 'codex', 'bin', 'codex.js')
    if (existsSync(script)) return { file: process.execPath, args: [script] }
    const exe = join(dir, 'codex.exe')
    if (existsSync(exe)) return { file: exe, args: [] }
  }
  throw new Error('未找到 Codex CLI。请安装 Node.js 22 或更高版本，再运行 npm install -g @openai/codex，然后重新打开 start.cmd。')
}

// Share exactly the same isolated profile between login and app-server.
export function cliEnv(home) {
  if (!isAbsolute(home)) throw new Error('需要独立 Codex 目录的绝对路径。')
  const env = { CODEX_HOME: home }
  for (const key of [
    'SystemRoot', 'WINDIR', 'ComSpec', 'PATH', 'PATHEXT', 'TEMP', 'TMP',
    'USERPROFILE', 'USERNAME', 'USERDOMAIN', 'HOMEDRIVE', 'HOMEPATH',
    'APPDATA', 'LOCALAPPDATA', 'ProgramData', 'ProgramFiles', 'ProgramFiles(x86)',
    'ProgramW6432', 'SystemDrive', 'PROCESSOR_ARCHITECTURE', 'NUMBER_OF_PROCESSORS'
  ]) {
    if (process.env[key] !== undefined) env[key] = process.env[key]
  }
  return env
}
