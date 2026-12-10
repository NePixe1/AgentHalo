// Runs under Harness's bundled Node. Only the reduced state leaves this process.
const fs = require('node:fs')
const path = require('node:path')
const { zstdDecompressSync } = require('node:zlib')

function readSession(file) {
  const compressed = file.endsWith('.zstd')
  const bytes = fs.readFileSync(file)
  const result = { state: 'idle', context: -1 }
  const tools = new Set(), approvals = new Set()
  let turn = null
  let total = 0
  const update = (row, state) => {
    result.state = state
    result.updatedAt = row.time
    result.event = row.type
  }
  const activeState = () => approvals.size ? 'attention' : tools.size ? 'working' : 'thinking'
  const number = value => Number.isSafeInteger(value) && value >= 0 ? value : 0
  for (let offset = 0; offset < bytes.length;) {
    let frame
    if (compressed) {
      try {
        const decoded = zstdDecompressSync(bytes.subarray(offset), { info: true, maxOutputLength: 16 * 1024 * 1024 })
        if (!decoded.engine.bytesWritten) break
        offset += decoded.engine.bytesWritten
        frame = decoded.buffer
      } catch { break } // A concurrent append can leave the final frame incomplete.
    } else {
      frame = bytes
      offset = bytes.length
    }
    total += frame.length
    if (total > 64 * 1024 * 1024) return null
    const lastNewline = frame.lastIndexOf(10)
    for (const line of frame.toString('utf8', 0, lastNewline + 1).split('\n')) {
      if (!line) continue
      let row
      try { row = JSON.parse(line) } catch { continue }
      if (row.type === 'session' && typeof row.id === 'string') {
        if (row.delegationDepth > 0) return null
        Object.assign(result, { id: row.id, directory: row.cwd, updatedAt: row.createdAt })
        continue
      }
      const data = row.data || {}
      if (row.type === 'session/end-seed') {
        turn = null; tools.clear(); approvals.clear(); update(row, 'idle')
      } else if (row.type === 'session/title' && typeof data.title === 'string') {
        result.title = data.title.slice(0, 200)
      } else if (row.type === 'turn/start') {
        turn = data.turn; tools.clear(); approvals.clear(); update(row, 'thinking')
      } else if (turn == null || (data.turn != null && data.turn !== turn)) {
        continue
      } else if (row.type === 'turn/end') {
        turn = null; tools.clear(); approvals.clear()
        update(row, data.reason?.kind === 'completed' ? 'done' : data.reason?.kind === 'error' ? 'error' : 'idle')
      } else if (row.type === 'request/context') {
        const contextWindow = number(data.contextWindow)
        if (result.model !== data.model || result.contextWindow !== contextWindow) result.context = -1
        Object.assign(result, { model: data.model, contextWindow })
        update(row, activeState())
      } else if (row.type === 'tool/call') {
        if (data.callId) tools.add(data.callId)
        update(row, activeState())
      } else if (row.type === 'tool/result') {
        tools.delete(data.message?.toolCallId)
        update(row, activeState())
      } else if (row.type === 'approval/asked' || row.type === 'approval/decided') {
        if (row.type === 'approval/asked' && data.id) approvals.add(data.id)
        else approvals.delete(data.id)
        update(row, activeState())
      } else if (row.type === 'assistant/message') {
        const u = data.usage
        if (u) {
          const input = number(u.inputTokens), output = number(u.outputTokens)
          const read = number(u.cacheReadTokens), write = number(u.cacheWriteTokens)
          if (input || output || read || write) {
            Object.assign(result, { input, output, context: number(u.totalTokens) || input + output + read + write })
          }
        }
        update(row, activeState())
      }
    }
  }
  return result.id ? result : null
}

const args = JSON.parse(Buffer.from(process.argv[2], 'base64').toString('utf8'))
const results = args.map(file => {
  try {
    if (fs.statSync(file).size > 8 * 1024 * 1024) return null
    return readSession(path.resolve(file))
  } catch { return null }
})
process.stdout.write(JSON.stringify(results))
