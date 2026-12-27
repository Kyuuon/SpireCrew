// Uses the shipped player and its own login. No mock decisions, only the isolated test pipe.
import { createConnection } from 'node:net'
import { once } from 'node:events'
import { setTimeout as sleep } from 'node:timers/promises'
import { join } from 'node:path'
import { CodexPlayer } from '../player/codex.mjs'
import { connect } from '../player/server.mjs'

const player = new CodexPlayer({ home: join(process.env.LOCALAPPDATA,'SpireCrew','Codex'), cwd: join(process.cwd(),'.tools') })
const sessions = new Set()
let calls = 0, ok = 0, tokens = 0
async function game() {
  for (let i=0;i<300;i++) {
    const pipe = createConnection('\\\\.\\pipe\\SpireCrew.Test.batch2')
    try { await once(pipe,'connect'); return pipe }
    catch (error) {
      pipe.destroy()
      if (!['ENOENT','EBUSY','ECONNREFUSED'].includes(error.code)) throw error
      await sleep(120)
    }
  }
  throw new Error('No sandbox pipe')
}
try {
  const pipe = await game()
  await connect(pipe, {
    models: () => player.models(),
    forget: session => player.forget(session),
    async play(input) {
      sessions.add(input.session)
      if (++calls>20 || sessions.size>1) {
        pipe.destroy()
        throw new Error('Sandbox exceeded its request limit')
      }
      const start=performance.now()
      const {kind,message,maxWaitMs,results,state,options}=JSON.parse(input.prompt.split('\n').at(-1))
      const answer=await player.play(input)
      ok++
      tokens+=answer.usage?.total ?? 0
      const {action,next,say,sayAfter,waitMs}=JSON.parse(answer.text)
      console.log(JSON.stringify({kind,message,votes:state.votes,changes:results.filter(x=>x.includes(' · ')),rest:kind==='rest' ? options.split('\n').filter(s=>/^\d+ (HEAL|SMITH|MEND|跳过营火)/.test(s)).map(s=>s.split(' ')[1]) : undefined,model:answer.model,ms:Math.round(performance.now()-start),action,next,waitMs,maxWaitMs,expired:results.filter(x=>x.includes('主动等待已到期')),say,sayAfter,tokens:answer.usage?.total}))
      return answer
    }
  })
  if (!ok || calls>20 || sessions.size!==1) throw new Error('Live test failed')
  console.log('PASS live sessions=1 calls=%d completed=%d tokens=%d',calls,ok,tokens)
} finally { player.close() }
