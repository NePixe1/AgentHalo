import assert from 'node:assert/strict'
import { mkdtemp, readFile, readdir, rm } from 'node:fs/promises'
import { tmpdir, homedir } from 'node:os'
import { join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'

const home = await mkdtemp(join(tmpdir(), 'agent-halo-opencode-test-'))
const original = { HOME: process.env.HOME, USERPROFILE: process.env.USERPROFILE }
process.env.HOME = process.env.USERPROFILE = home
assert.equal(homedir(), home, 'test must never write into the real user profile')
let plugin
let disposeV2
try {
  const source = await readFile(new URL('../src/shared/integrations/opencode/agent-halo-status.js', import.meta.url), 'utf8')
  const { AgentHaloStatus, default: dualPlugin } = await import('data:text/javascript;base64,' + Buffer.from(source).toString('base64'))
  const client = {
    provider: { list: async () => ({ data: { all: [{ id: 'test', models: { model: { limit: { context: 1000 } } } }] } }) },
    session: {
      get: async ({ path }) => ({ data: { title: 'Session ' + path.id, parentID: path.id === 'child' ? 'root' : undefined } }),
      messages: async () => ({ data: [] }),
      status: async () => ({ data: {} }),
      list: async () => ({ data: [] }),
    },
  }
  plugin = await AgentHaloStatus({ client, directory: home })
  const event = (type, properties = {}) => plugin.event({ event: { type, properties: { sessionID: 'root', ...properties } } })
  const read = async (id = 'root') => {
    const root = join(home, '.agent-halo', 'cache', 'opencode')
    const after = Date.now()
    // Read a published snapshot from after the action, not a previous file
    // that happens to still be present during the debounced atomic write.
    while (Date.now() - after < 6000) {
      const files = (await readdir(root)).filter(f => f.endsWith('.json'))
      if (files.length) {
        const data = JSON.parse(await readFile(join(root, files[0]), 'utf8'))
        if (Date.parse(data.timestamp) > after) return id ? data.sessions.find(s => s.id === id) : data
      }
      await delay(25)
    }
    assert.fail('OpenCode did not publish a fresh snapshot')
  }
  assert.equal((await read(null)).sessions.length, 0)
  await plugin['chat.message']({ sessionID: 'root', model: { providerID: 'test', modelID: 'model' } })
  assert.equal((await read()).state, 'thinking')
  for (const callID of ['a', 'b']) await plugin['tool.execute.before']({ sessionID: 'root', callID, tool: 'bash' })
  await plugin['tool.execute.after']({ sessionID: 'root', callID: 'a' })
  assert.equal((await read()).state, 'working', 'parallel tool still active')
  await event('permission.asked', { id: 'permit' })
  assert.equal((await read()).state, 'attention')
  await event('permission.replied', { requestID: 'permit' })
  assert.equal((await read()).state, 'working')
  await plugin['tool.execute.after']({ sessionID: 'root', callID: 'b' })
  assert.equal((await read()).state, 'thinking')
  await event('message.part.updated', { part: { sessionID: 'root', type: 'text', text: 'intermediate answer' } })
  assert.equal((await read()).state, 'thinking', 'text does not imply completion')
  await event('session.status', { status: { type: 'retry' } })
  assert.equal((await read()).state, 'thinking', 'retry is not fatal')
  await plugin['experimental.session.compacting']({ sessionID: 'root' })
  assert.equal((await read()).state, 'working')
  await event('session.compacted')
  await event('message.updated', { info: { role: 'assistant', modelID: 'model', providerID: 'test', tokens: { input: 100, output: 20, cache: { read: 30, write: 10 } } } })
  let state = await read()
  assert.equal(state.context, 160)
  assert.equal(state.contextWindow, 1000)
  await event('message.updated', { info: { role: 'assistant', tokens: { input: 0, output: 0, cache: { read: 0, write: 0 } } } })
  state = await read()
  assert.equal(state.input, 100, 'streaming zero must not erase previous input')
  assert.equal(state.output, 20, 'streaming zero must not erase previous output')
  assert.equal(state.context, 160, 'streaming zero must not erase context')
  client.session.messages = async () => ({ data: [
    { info: { role: 'assistant', modelID: 'model', providerID: 'test', tokens: { input: 321, output: 45 } } },
    { info: { role: 'assistant', tokens: { input: 0, output: 0 } } },
  ] })
  await plugin['chat.message']({ sessionID: 'resumed', model: { providerID: 'test', modelID: 'model' } })
  assert.equal((await read('resumed')).input, 321, 'known model still hydrates last usable usage')
  await event('session.idle')
  state = await read()
  assert.equal(state.state, 'done')
  await event('session.status', { status: { type: 'idle' } })
  assert.equal((await read()).completedAt, state.completedAt, 'duplicate idle does not flash again')
  await event('permission.asked', { id: 'child-permit', sessionID: 'child' })
  assert.equal((await read('child')).parentID, 'root')
  assert.equal((await read()).state, 'done', 'child events never change parent')
  await event('session.error')
  await event('session.idle')
  assert.equal((await read()).state, 'error', 'idle does not erase terminal error')
  await event('session.error', { error: { name: 'MessageAbortedError' } })
  assert.equal((await read()).state, 'idle', 'user cancellation is not a red fault')
  const deferred = () => {
    let resolve
    const promise = new Promise(done => { resolve = done })
    return { promise, resolve }
  }
  // Both successful and SDK-shaped 404 responses can arrive after deletion.
  for (const response of [{ data: { title: 'Late title' } }, { error: { name: 'NotFoundError' }, response: { status: 404 } }]) {
    const pending = deferred()
    client.session.get = () => pending.promise
    await event('session.created', { sessionID: 'deleted' })
    await event('session.deleted', { sessionID: 'deleted' })
    pending.resolve(response)
    assert.equal(await read('deleted'), undefined, 'late metadata cannot resurrect a deleted session')
  }
  let unknownFetches = 0
  client.session.get = async () => { unknownFetches++; return { data: { title: 'Unknown' } } }
  await event('session.deleted', { sessionID: 'unknown' })
  assert.equal(await read('unknown'), undefined, 'deleting an unknown id must not create it')
  assert.equal(unknownFetches, 0, 'deletion never fetches metadata')

  const oldMetadata = deferred()
  client.session.get = () => oldMetadata.promise
  await event('session.created', { sessionID: 'reused' })
  await event('session.deleted', { sessionID: 'reused' })
  client.session.get = async () => ({ data: { title: 'New generation', parentID: 'new-parent' } })
  await event('session.created', { sessionID: 'reused' })
  await read('reused')
  oldMetadata.resolve({ data: { title: 'Old generation', parentID: 'old-parent' } })
  assert.equal((await read('reused')).title, 'New generation', 'old metadata cannot mutate a recreated id')
  assert.equal((await read('reused')).parentID, 'new-parent')

  const oldMessages = deferred()
  const messagesStarted = deferred()
  client.session.messages = () => { messagesStarted.resolve(); return oldMessages.promise }
  await event('session.created', { sessionID: 'usage-reused' })
  await messagesStarted.promise
  await event('session.deleted', { sessionID: 'usage-reused' })
  const newMessages = deferred()
  const newMessagesStarted = deferred()
  client.session.messages = () => { newMessagesStarted.resolve(); return newMessages.promise }
  await event('session.created', { sessionID: 'usage-reused' })
  await newMessagesStarted.promise
  oldMessages.resolve({ data: [{ info: { role: 'assistant', tokens: { input: 999, output: 1 } } }] })
  assert.equal((await read('usage-reused')).input, 0, 'late usage cannot mutate a recreated session')
  newMessages.resolve({ data: [{ info: { role: 'assistant', tokens: { input: 123, output: 4 } } }] })
  assert.equal((await read('usage-reused')).input, 123, 'stale usage must not bump the new generation revision and suppress hydration')
  await plugin.dispose()
  assert.equal((await readdir(join(home, '.agent-halo', 'cache', 'opencode'))).filter(f => f.endsWith('.json')).length, 0)
  for (const phase of ['status', 'list']) {
    const startup = deferred()
    const started = deferred()
    const startupClient = {
      provider: { list: async () => ({ data: { all: [] } }) },
      session: {
        get: async () => ({ data: { title: 'Fresh session' } }),
        messages: async () => ({ data: [] }),
        status: async () => {
          if (phase !== 'status') return { data: {} }
          started.resolve(); return startup.promise
        },
        list: async () => {
          if (phase !== 'list') return { data: [] }
          started.resolve(); return startup.promise
        },
      },
    }
    plugin = await AgentHaloStatus({ client: startupClient, directory: home })
    await started.promise
    await event('session.deleted', { sessionID: 'startup-deleted' })
    startup.resolve(phase === 'status'
      ? { data: { 'startup-deleted': { type: 'busy' } } }
      : { data: [{ id: 'startup-deleted', title: 'Stale startup', directory: home, time: { updated: 1 } }] })
    assert.equal(await read('startup-deleted'), undefined, `late startup ${phase} must not resurrect a deleted id`)
    await plugin['chat.message']({ sessionID: 'startup-deleted' })
    assert.equal((await read('startup-deleted')).state, 'thinking', 'a real subsequent event can recreate the id')
    await plugin.dispose()
  }
  const queue = []
  let wake
  let forms = []
  let listForms = () => forms
  const publishV2 = (type, data = {}) => {
    queue.push({ type, data: { sessionID: 'root', ...data } })
    wake?.()
  }
  disposeV2 = await dualPlugin.setup({
    location: { directory: home },
    session: { get: async () => ({}), list: async () => ({ data: [] }), form: { list: async () => listForms() } },
    model: { list: async () => ({ data: [{ providerID: 'test', id: 'test-model', limit: { context: 1000 } }] }) },
    event: {
      async *subscribe({ signal }) {
        signal.addEventListener('abort', () => wake?.(), { once: true })
        while (!signal.aborted) {
          if (queue.length) yield queue.shift()
          else await new Promise(resolve => { wake = resolve })
        }
      },
    },
  })
  publishV2('session.execution.started')
  publishV2('session.step.started', { model: { providerID: 'test', id: 'test-model' } })
  publishV2('session.tool.called', { assistantMessageID: 'm1', id: 'parallel' })
  publishV2('session.tool.called', { assistantMessageID: 'm2', id: 'parallel' })
  publishV2('session.tool.success', { assistantMessageID: 'm1', id: 'parallel' })
  assert.equal((await read()).state, 'working', 'V2 parallel calls have step-scoped ids')
  publishV2('permission.asked', { id: 'approval' })
  publishV2('session.tool.success', { assistantMessageID: 'm2', id: 'parallel' })
  assert.equal((await read()).state, 'attention', 'V2 permission outlives parallel tool results')
  publishV2('permission.replied', { requestID: 'approval' })
  publishV2('session.step.ended', { tokens: { input: 25, output: 10, cache: { read: 5, write: 0 } } })
  const working = await read()
  assert.deepEqual([working.state, working.context, working.contextWindow], ['thinking', 40, 1000])
  publishV2('session.execution.succeeded')
  assert.equal((await read()).state, 'done', 'V2 execution boundary completes the turn')
  forms = [{ id: 'question-1' }]
  publishV2('form.created', { form: { id: 'question-1' } })
  assert.equal((await read()).waitKind, 'form', 'V2 form is distinguished from permission')
  await delay(3200)
  assert.ok((await read()).formVerifiedAt, 'pending form is corroborated by the server')
  forms = []
  await delay(3200)
  assert.equal((await read()).state, 'idle', 'a form missing from the live list clears without a reply event')
  publishV2('form.created', { form: { id: 'question-2' } })
  publishV2('form.cancelled', { formID: 'question-2' })
  assert.equal((await read()).state, 'idle', 'cancel clears a form by its request id')
  publishV2('form.created', { form: { id: 'question-3' } })
  publishV2('session.execution.succeeded')
  assert.equal((await read()).waitKind, '', 'completion cannot leave a form waiting')
  publishV2('session.execution.started')
  publishV2('session.tool.called', { assistantMessageID: 'm3', id: 'question-tool' })
  publishV2('form.created', { form: { id: 'question-4', metadata: { tool: { id: 'question-tool' } } } })
  const question = await read()
  assert.equal(question.waitToolId, 'question-tool')
  assert.equal(question.fallbackState, 'working')
  publishV2('session.tool.called', { assistantMessageID: 'm3', id: 'another-tool' })
  assert.equal((await read()).waitSince, question.waitSince, 'other activity does not restart the debounce')
  publishV2('session.tool.success', { assistantMessageID: 'm3', id: 'question-tool' })
  assert.equal((await read()).state, 'working', 'matching tool completion clears the form without a reply event')
  forms = [{ id: 'parallel-form' }]
  const first = { assistantMessageID: 'm4', id: 'parallel' }
  const second = { assistantMessageID: 'm5', id: 'parallel' }
  publishV2('session.tool.called', first)
  publishV2('session.tool.called', second)
  publishV2('form.created', { form: { id: 'parallel-form', metadata: { tool: second } } })
  publishV2('session.tool.success', first)
  const parallel = await read()
  assert.equal(parallel.state, 'attention', 'another message completing cannot clear this form')
  assert.equal(parallel.waitKind, 'form')
  assert.equal(parallel.waitMessageId, 'm5')
  publishV2('session.tool.failed', second)
  assert.equal((await read()).state, 'working', 'matching failure clears its own form')

  forms = [{ id: 'unscoped' }]
  publishV2('session.tool.called', first)
  publishV2('session.tool.called', second)
  publishV2('form.created', { form: { id: 'unscoped', metadata: { tool: { id: 'parallel' } } } })
  publishV2('session.tool.failed', first)
  publishV2('session.tool.success', second)
  assert.equal((await read()).waitKind, 'form', 'ambiguous IDs must wait for form reconciliation')
  publishV2('form.replied', { formID: 'unscoped' })

  const startedList = deferred(), oldList = deferred()
  listForms = () => { startedList.resolve(); return oldList.promise }
  publishV2('form.created', { form: { id: 'old' } })
  const timeout = new AbortController()
  try {
    await Promise.race([startedList.promise,
      delay(6000, null, { signal: timeout.signal }).then(() => assert.fail('form query did not start'))])
  } finally { timeout.abort() }
  publishV2('form.cancelled', { formID: 'old' })
  publishV2('form.created', { form: { id: 'new' } })
  assert.equal((await read()).formVerifiedAt, null)
  listForms = () => null // No fresh evidence for the replacement.
  oldList.resolve([])
  const replacement = await read()
  assert.equal(replacement.waitKind, 'form')
  assert.equal(replacement.formVerifiedAt, null, 'a stale list cannot verify a replacement form')
  await disposeV2()
  console.log('PASS: OpenCode V1 and V2 lifecycle, parallel tools, permissions, usage and cleanup')
} finally {
  await disposeV2?.()
  await plugin?.dispose()
  for (const [key, value] of Object.entries(original)) {
    if (value === undefined) delete process.env[key]
    else process.env[key] = value
  }
  await rm(home, { recursive: true, force: true })
}
