// Agent Halo: local metadata only. No prompts, tool arguments or credentials.
import { mkdir, writeFile, rename, unlink } from "node:fs/promises"
import { join } from "node:path"
import { homedir } from "node:os"
import { randomUUID } from "node:crypto"

export const AgentHaloStatus = async ({ client, directory, v2 }) => {
  const root = join(homedir(), ".agent-halo", "cache", "opencode")
  const instance = randomUUID()
  const file = join(root, `${process.pid}-${instance}.json`)
  const startedAt = new Date(Date.now() - process.uptime() * 1000).toISOString()
  const sessions = new Map()
  // Startup SDK reads may finish after a deletion event. Keep tombstones only
  // until both startup reads settle; explicit new events can still recreate IDs.
  const startupDeleted = new Set()
  let startupHydrating = true
  let closed = false, timer, pending, writing = Promise.resolve()
  let models = new Map()
  let modelsLoading = false, modelsCheckedAt = 0
  const usageRevision = new Map()
  const session = (id) => {
    if (!id) return null
    if (!sessions.has(id)) sessions.set(id, {
      id, title: "", parentID: "", directory, state: "idle", active: false,
      tools: new Set(), waits: new Map(), updatedAt: new Date().toISOString(),
      completedAt: null, model: "", provider: "", input: 0, output: 0,
      cacheRead: 0, context: 0, contextWindow: 0, event: "session.created",
    })
    return sessions.get(id)
  }
  function touch(s, event) { s.updatedAt = new Date().toISOString(); s.event = event }
  function activeState(s) {
    s.state = s.waits.size ? "attention" : s.tools.size || s.compacting ? "working" : "thinking"
  }
  function clearWaitState(s) {
    if (s.active || s.waits.size) activeState(s)
    else if (s.state === "attention") s.state = "idle"
  }
  function addWait(s, key, tool) {
    const toolId = typeof tool?.id === "string" ? tool.id : null
    let messageId = tool?.assistantMessageID ?? tool?.messageID
    // Bind once, before parallel completions can make an ambiguous ID look unique.
    if (toolId && !messageId) {
      const calls = [...s.tools].filter(call => call.slice(call.indexOf("/") + 1) === toolId)
      if (calls.length === 1) messageId = calls[0].split("/", 1)[0]
    }
    if (typeof key === "string" && key && !s.waits.has(key)) s.waits.set(key, {
      at: new Date().toISOString(), toolId, messageId: typeof messageId === "string" ? messageId : null,
    })
  }
  let checkingForms = false
  async function verifyForms() {
    if (checkingForms || !v2?.session?.form?.list) return
    checkingForms = true
    try {
      const waiting = [...sessions.values()].filter(s => [...s.waits.keys()].some(key => key.startsWith("form/")))
      await Promise.all(waiting.slice(-32).map(async (s) => {
        const forms = [...s.waits].filter(([key]) => key.startsWith("form/"))
        if (!forms.length) return
        try {
          const checkedAt = new Date().toISOString()
          const list = await v2.session.form.list({ sessionID: s.id })
          if (closed || sessions.get(s.id) !== s || !Array.isArray(list)) return
          const pending = new Set(list.map(form => `form/${form.id}`))
          let removed = false
          // Reconcile only waits seen before this read; newer form events win.
          for (const [key, wait] of forms) {
            if (s.waits.get(key) !== wait) continue
            if (pending.has(key)) wait.verifiedAt = checkedAt
            else { s.waits.delete(key); removed = true }
          }
          if (removed) { clearWaitState(s); touch(s, "form.reconciled") }
          schedule()
        } catch {}
      }))
    } finally { checkingForms = false }
  }
  function snapshot() {
    return { version: 1, instance, pid: process.pid, startedAt,
      timestamp: new Date().toISOString(), directory,
      sessions: [...sessions.values()].map(({ tools, waits, ...s }) => {
        const input = [...waits].find(([key]) => !key.startsWith("form/"))
        const form = input ? null : [...waits.values()][0]
        const wait = input?.[1] ?? form
        return {
          ...s, waitKind: input ? "input" : form ? "form" : "",
          waitSince: wait?.at, waitToolId: wait?.toolId, waitMessageId: wait?.messageId,
          formVerifiedAt: form?.verifiedAt ?? null,
          fallbackState: s.active ? tools.size || s.compacting ? "working" : "thinking" : "idle",
        }
      }) }
  }
  function flush() {
    if (closed) return writing
    clearTimeout(pending)
    pending = null
    const data = JSON.stringify(snapshot())
    writing = writing.then(async () => {
      await mkdir(root, { recursive: true })
      await writeFile(file + ".tmp", data, "utf8")
      await rename(file + ".tmp", file)
    }).catch(() => {})
    return writing
  }
  function schedule() {
    if (!closed && !pending) { pending = setTimeout(flush, 50); pending.unref?.() }
  }
  async function metadata(id) {
    const s = sessions.get(id)
    if (!s || closed) return
    const revision = usageRevision.get(id) || 0
    const isCurrent = () => !closed && sessions.get(id) === s
    try {
      const { data } = await client.session.get({ path: { id } })
      if (!isCurrent() || !data) return
      if (data) { s.title = data.title || s.title; s.parentID = data.parentID || ""; schedule() }
      if (s) {
        const messages = await client.session.messages({ path: { id }, query: { directory, limit: 20 } })
        const latest = [...(messages.data || [])].reverse().find(m => m.info?.role === "assistant" && usableUsage(m.info))
        if (isCurrent() && latest && revision === (usageRevision.get(id) || 0)) { modelInfo(s, latest.info); schedule() }
      }
    } catch {}
  }
  function usableUsage(info) {
    const t = info.tokens
    return t && (t.input > 0 || t.output > 0 || t.cache?.read > 0 || t.cache?.write > 0)
  }
  async function refreshModels() {
    if (modelsLoading || Date.now() - modelsCheckedAt < 30000) return
    modelsLoading = true; modelsCheckedAt = Date.now()
    try {
      const list = v2 ? await v2.model.list() : null
      const data = v2 ? null : (await client.provider.list({ query: { directory } })).data
      for (const model of (Array.isArray(list) ? list : list?.data || [])) {
        if (!(model.limit?.context > 0)) continue
        models.set(`${model.providerID}/${model.id}`, model.limit.context)
        if (model.modelID) models.set(`${model.providerID}/${model.modelID}`, model.limit.context)
      }
      for (const provider of data?.all || []) for (const [id, model] of Object.entries(provider.models || {})) {
        if (!(model.limit?.context > 0)) continue
        models.set(`${provider.id}/${id}`, model.limit.context)
        if (model.id) models.set(`${provider.id}/${model.id}`, model.limit.context)
      }
      for (const s of sessions.values()) s.contextWindow = models.get(`${s.provider}/${s.model}`) || s.contextWindow
      schedule()
    } catch {} finally { modelsLoading = false }
  }
  const v2Events = new Set([
    "session.created", "session.renamed", "session.model.selected", "session.deleted",
    "session.execution.started", "session.execution.succeeded", "session.execution.failed",
    "session.execution.interrupted", "session.step.started", "session.step.ended", "session.step.failed",
    "session.tool.called", "session.tool.success", "session.tool.failed",
    "permission.asked", "permission.replied", "form.created", "form.replied", "form.cancelled",
    "session.compaction.started", "session.compaction.ended", "session.compaction.failed",
  ])
  async function v2Metadata(s) {
    try {
      const info = await v2.session.get({ sessionID: s.id })
      if (closed || sessions.get(s.id) !== s || !info) return
      s.title ||= info.title || ""
      s.parentID = info.parentID || ""
      s.directory = info.directory || s.directory
      if (!s.model && info.model) modelInfo(s, { modelID: info.model.id, providerID: info.model.providerID })
      schedule()
    } catch {}
  }
  function v2Event(event) {
    const type = event.type, data = event.data
    if (!v2Events.has(type) || !data) return
    const id = data.sessionID || data.form?.sessionID
    if (!id || id === "global") return
    if (type === "session.deleted") {
      if (startupHydrating) startupDeleted.add(id)
      sessions.delete(id); usageRevision.delete(id); schedule(); return
    }
    const isNew = !sessions.has(id)
    const s = session(id)
    if (type === "session.created") s.parentID = data.parentID || ""
    if (isNew) void v2Metadata(s)
    switch (type) {
      case "session.created":
        if (data.model) modelInfo(s, { modelID: data.model.id, providerID: data.model.providerID })
        s.title = data.title || s.title; break
      case "session.renamed": s.title = data.title || s.title; break
      case "session.execution.started":
        s.active = true; s.completedAt = null; activeState(s); break
      case "session.execution.succeeded":
      case "session.execution.failed":
      case "session.execution.interrupted":
        if (type === "session.execution.succeeded" && !s.active && !s.waits.size) return
        s.active = false; s.tools.clear(); s.waits.clear(); s.compacting = false
        s.state = type === "session.execution.succeeded" ? "done" :
          type === "session.execution.failed" ? "error" : "idle"
        s.completedAt = s.state === "done" ? new Date().toISOString() : null
        break
      case "session.model.selected":
      case "session.step.started":
        if (data.model) modelInfo(s, { modelID: data.model.id, providerID: data.model.providerID })
        if (type === "session.step.started") { s.active = true; activeState(s) }
        break
      case "session.step.ended":
      case "session.step.failed": modelInfo(s, { role: "assistant", tokens: data.tokens }); break
      case "session.tool.called":
        s.active = true; s.tools.add(`${data.assistantMessageID ?? ""}/${data.id}`); activeState(s); break
      case "session.tool.success":
      case "session.tool.failed":
        s.tools.delete(`${data.assistantMessageID ?? ""}/${data.id}`)
        if (data.id && data.assistantMessageID) for (const [key, wait] of s.waits) {
          if (key.startsWith("form/") && wait.toolId === data.id && wait.messageId === data.assistantMessageID)
            s.waits.delete(key)
        }
        clearWaitState(s)
        break
      case "permission.asked":
      case "form.created": {
        const request = type === "permission.asked" ? data.id : data.form?.id
        if (!request) return
        addWait(s, type === "permission.asked" ? `permission/${request}` : `form/${request}`, data.form?.metadata?.tool)
        s.state = "attention"; break
      }
      case "permission.replied":
      case "form.replied":
      case "form.cancelled":
        s.waits.delete(type === "permission.replied" ? `permission/${data.requestID ?? data.id}`
          : `form/${data.id ?? data.formID ?? data.form?.id}`)
        clearWaitState(s)
        break
      case "session.compaction.started": s.compacting = true; s.active = true; activeState(s); break
      case "session.compaction.ended":
      case "session.compaction.failed": s.compacting = false; if (s.active) activeState(s); break
    }
    touch(s, type === "session.compaction.started" ? "context.compacting" : type)
    schedule()
  }
  function modelInfo(s, info) {
    s.model = info.modelID || info.model?.modelID || s.model
    s.provider = info.providerID || info.model?.providerID || s.provider
    s.contextWindow = models.get(`${s.provider}/${s.model}`) || 0
    if (!s.contextWindow) void refreshModels()
    // New assistant records start at zero while streaming. Keep the last real usage.
    if (info.role === "assistant" && usableUsage(info)) {
      s.input = info.tokens.input || 0; s.output = info.tokens.output || 0
      s.cacheRead = info.tokens.cache?.read || 0
      s.context = s.input + s.cacheRead + (info.tokens.cache?.write || 0) + s.output
      usageRevision.set(s.id, (usageRevision.get(s.id) || 0) + 1)
    }
  }
  function toolPart(s, part) {
    const key = part.callID || part.id
    if (!key) return
    if (part.state?.status === "running" || part.state?.status === "pending") {
      s.active = true; s.tools.add(key)
    } else {
      s.tools.delete(key)
      s.waits.delete(key)
    }
    if (s.active) activeState(s)
  }
  async function eventHandler({ event }) {
    const p = event.properties || {}, info = p.info || {}, part = p.part || {}
    if (event.type === "server.instance.disposed") {
      if (!p.directory || p.directory === directory) await dispose()
      return
    }
    const id = p.sessionID || info.sessionID || part.sessionID ||
      (event.type.startsWith("session.") ? info.id : null)
    if (!id) return
    if (event.type === "session.deleted") {
      if (startupHydrating) startupDeleted.add(id)
      sessions.delete(id); usageRevision.delete(id); schedule(); return
    }
    const isNew = !sessions.has(id)
    const s = session(id)
    if (isNew) void metadata(id)
    if (event.type === "session.created" || event.type === "session.updated") {
      s.title = info.title || s.title; s.parentID = info.parentID || s.parentID
    } else if (event.type === "session.status" && p.status?.type !== "idle") {
      s.active = true; s.completedAt = null; activeState(s)
      // Retrying is still activity, not a terminal fault.
    } else if (event.type === "session.idle" ||
      (event.type === "session.status" && p.status?.type === "idle")) {
      if (s.waits.size) s.state = "attention"
      else if (s.state !== "error" && s.active) {
        s.state = "done"; s.active = false; s.completedAt = new Date().toISOString()
        s.tools.clear(); s.compacting = false
      }
    } else if (event.type === "permission.asked" || event.type === "question.asked") {
      addWait(s, p.id || event.type); s.active = true; s.state = "attention"
    } else if (["permission.replied", "question.replied", "question.rejected"].includes(event.type)) {
      s.waits.delete(p.requestID || p.id || (event.type.startsWith("permission") ? "permission.asked" : "question.asked"))
      activeState(s)
    } else if (event.type === "session.error") {
      s.state = p.error?.name === "MessageAbortedError" ? "idle" : "error"
      s.active = false; s.tools.clear(); s.waits.clear(); s.compacting = false
    } else if (event.type === "session.compacted") {
      s.compacting = false; if (s.active) activeState(s)
    } else if (event.type === "message.updated") {
      modelInfo(s, info)
      if (info.role === "user" && !info.summary && !info.synthetic) {
        s.active = true; s.completedAt = null; activeState(s)
      }
    } else if (event.type === "message.part.updated") {
      if (part.type === "tool") toolPart(s, part)
      // Text (including intermediate commentary) never marks completion.
    } else return
    touch(s, event.type); schedule()
  }
  async function dispose() {
    if (closed) return
    closed = true; clearInterval(timer); clearTimeout(pending)
    await writing
    await unlink(file).catch(() => {})
  }
  await flush()
  timer = setInterval(() => { void verifyForms(); void flush() }, 3000); timer.unref?.()
  if (v2) {
    const controller = new AbortController()
    void (async () => {
      try {
        for await (const event of v2.event.subscribe({ signal: controller.signal })) {
          if (closed) break
          v2Event(event)
        }
      } catch { /* The server can close the stream during reload. */ }
      if (!closed) await dispose()
    })()
    void (async () => {
      try {
        const page = await v2.session.list({ directory, limit: 20 })
        for (const info of page?.items || page?.data || []) {
          if (closed || startupDeleted.has(info.id) || sessions.has(info.id) || info.parentID) continue
          const s = session(info.id)
          s.title = info.title || ""; s.directory = info.directory || directory
          if (info.time?.updated) s.updatedAt = new Date(info.time.updated).toISOString()
          if (info.model) modelInfo(s, { modelID: info.model.id, providerID: info.model.providerID })
        }
      } catch {} finally { startupHydrating = false; startupDeleted.clear(); schedule() }
    })()
    return async () => { controller.abort(); await dispose() }
  }
  // SDK reads hydrate resumed sessions without turning historical idle into done.
  void (async () => {
    await refreshModels()
    try {
      const { data } = await client.session.status()
      for (const [id, status] of Object.entries(data || {})) {
        if (closed || startupDeleted.has(id) || sessions.has(id)) continue
        const s = session(id)
        if (status.type !== "idle") { s.active = true; activeState(s) }
        void metadata(id)
      }
    } catch {}
    try {
      const { data } = await client.session.list({ query: { directory, limit: 1 } })
      const latest = (data || []).filter(s => !s.parentID && (!s.directory || s.directory === directory))
        .sort((a, b) => (b.time?.updated || 0) - (a.time?.updated || 0))[0]
      if (!closed && latest && !startupDeleted.has(latest.id) && !sessions.has(latest.id)) {
        const s = session(latest.id); s.title = latest.title || ""; void metadata(s.id)
      }
    } catch {}
    startupHydrating = false
    startupDeleted.clear()
    schedule()
  })()
  return {
    event: eventHandler,
    "chat.message": async (input) => {
      const s = session(input.sessionID); if (!s) return
      s.active = true; s.completedAt = null; modelInfo(s, input); activeState(s)
      touch(s, "chat.message"); void metadata(s.id); schedule()
    },
    "tool.execute.before": async (input) => {
      const s = session(input.sessionID); if (!s) return
      s.active = true; s.tools.add(input.callID)
      if (input.tool === "question") addWait(s, input.callID)
      activeState(s); touch(s, "tool.execute.before"); schedule()
    },
    "tool.execute.after": async (input) => {
      const s = session(input.sessionID); if (!s) return
      s.tools.delete(input.callID); s.waits.delete(input.callID)
      if (s.active) activeState(s)
      touch(s, "tool.execute.after"); schedule()
    },
    "experimental.session.compacting": async ({ sessionID }) => {
      const s = session(sessionID); if (!s) return
      s.compacting = true; s.active = true; activeState(s)
      touch(s, "context.compacting"); schedule()
    },
    dispose,
  }
}

export default {
  id: "agent-halo-status",
  server: AgentHaloStatus,
  setup: (ctx) => AgentHaloStatus({ v2: ctx, directory: ctx.location.directory }),
}
