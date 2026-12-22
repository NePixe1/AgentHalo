import assert from 'node:assert/strict'
import { mkdtemp, readFile, writeFile, rm } from 'node:fs/promises'
import { spawnSync } from 'node:child_process'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { zstdCompressSync } from 'node:zlib'

const temp = await mkdtemp(join(tmpdir(), 'agent-halo-deepseek-'))
const source = await readFile(new URL('../src/shared/integrations/deepseek/read-sessions.cjs', import.meta.url))
const file = join(temp, 'session.v4.jsonl.zstd')
const encode = value => Buffer.from(value).toString('base64')
const frame = row => zstdCompressSync(Buffer.from(JSON.stringify(row) + '\n'))
const header = frame({ type: 'session', id: 'root', createdAt: 1, delegationDepth: 0 })
let time = 1
const event = (type, data) => frame({ type, time: ++time, data })
const frames = [header, event('turn/start', { turn: 1 }), event('request/context', { model: 'test', contextWindow: 1000 })]

async function check(state) {
  await writeFile(file, Buffer.concat(frames))
  const output = spawnSync(process.execPath, ['-e', "eval(Buffer.from(process.argv[1],'base64').toString())",
    encode(source), encode(JSON.stringify([file]))], { encoding: 'utf8' })
  assert.equal(output.status, 0, output.stderr)
  const [row] = JSON.parse(output.stdout)
  assert.equal(row.state, state)
  return row
}

try {
  await check('thinking')
  frames.push(event('tool/call', { turn: 1, callId: 'tool', arguments: 'private args' }))
  await check('working')
  frames.push(event('approval/asked', { id: 'approval', reason: 'private dialog' }))
  assert.ok(!JSON.stringify(await check('attention')).includes('private'))
  frames.push(event('approval/decided', { id: 'approval' }))
  await check('working')
  frames.push(event('tool/result', { turn: 1, message: { toolCallId: 'tool' } }))
  await check('thinking')
  frames.push(event('assistant/message', { turn: 1, usage: { inputTokens: 11, outputTokens: 4, totalTokens: 18 } }),
    event('turn/end', { turn: 1, reason: { kind: 'completed' } }), event('turn/start', { turn: 2 }).subarray(0, 15))
  const done = await check('done')
  assert.deepEqual([done.input, done.output, done.context, done.contextWindow], [11, 4, 18, 1000])
  console.log('PASS: DeepSeek Harness compressed lifecycle, approval, usage, and torn append.')
} finally {
  await rm(temp, { recursive: true })
}
