import { appendFileSync, existsSync, mkdirSync, renameSync, statSync } from "node:fs";
import { homedir } from "node:os";
import { dirname, join } from "node:path";

type JsonRecord = Record<string, unknown>;

const logPath = join(homedir(), ".agent-halo", "logs", "pi-status.jsonl");
const maxLogBytes = 2 * 1024 * 1024;

export default function registerAgentHaloPiStatus(pi: any) {
  let state = "idle";
  let stateDetails: JsonRecord = {};
  let waitingForUser = false;

  const terminalFailure = (assistant: any): JsonRecord | null => {
    const stopReason = assistant?.stopReason;
    if (stopReason !== "error" && stopReason !== "aborted") return null;
    return {
      stopReason,
      errorMessage: assistant?.errorMessage
        ?? (stopReason === "aborted" ? "Interrupted" : null),
    };
  };

  const latestAssistant = (ctx: any): any => {
    try {
      const branch = ctx.sessionManager?.getBranch?.() ?? [];
      for (let index = branch.length - 1; index >= 0; index -= 1) {
        const message = branch[index]?.message;
        if (message?.role === "assistant") return message;
      }
    } catch {
      // A partially-written session must never interrupt Pi.
    }
    return null;
  };

  const publishStatus = (event: string, ctx: any) => {
    try {
      const context = ctx.getContextUsage?.() ?? null;
      // Only publish context fields as a complete set. A lone model.contextWindow
      // without tokens makes readers show a false 0% pill.
      const hasContextUsage = context != null
        && typeof context.tokens === "number"
        && typeof context.contextWindow === "number"
        && context.contextWindow > 0;
      const assistant = latestAssistant(ctx);
      const usage = assistant?.usage ?? {};
      const model = ctx.model ?? {};
      const record: JsonRecord = {
        version: 1,
        timestamp: new Date().toISOString(),
        source: "pi-extension",
        event,
        state: waitingForUser ? "attention" : state,
        pid: process.pid,
        sessionId: ctx.sessionManager?.getSessionId?.() ?? null,
        cwd: ctx.cwd ?? process.cwd(),
        provider: model.provider ?? assistant?.provider ?? null,
        model: model.id ?? assistant?.model ?? null,
        contextTokens: hasContextUsage ? context.tokens : null,
        contextWindow: hasContextUsage ? context.contextWindow : null,
        contextPercent: hasContextUsage ? (context.percent ?? null) : null,
        inputTokens: usage.input ?? null,
        outputTokens: usage.output ?? null,
        cacheRead: usage.cacheRead ?? null,
        cacheWrite: usage.cacheWrite ?? null,
        ...stateDetails,
      };
      mkdirSync(dirname(logPath), { recursive: true });
      if (existsSync(logPath) && statSync(logPath).size >= maxLogBytes) {
        try { renameSync(logPath, `${logPath}.1`); } catch { /* keep appending */ }
      }
      appendFileSync(logPath, `${JSON.stringify(record)}\n`, "utf8");
    } catch {
      // Monitoring is observational and must never break an agent session.
    }
  };

  const writeStatus = (event: string, nextState: string, ctx: any,
    extra: JsonRecord = {}) => {
    state = nextState;
    stateDetails = extra;
    publishStatus(event, ctx);
  };

  pi.on("session_start", (_event: any, ctx: any) => {
    waitingForUser = false;
    writeStatus("session_start", "idle", ctx);
  });
  pi.on("session_shutdown", (event: any, ctx: any) => {
    waitingForUser = false;
    writeStatus("session_shutdown", "offline", ctx,
      { reason: event?.reason ?? null });
  });

  // Pi coalesces overlapping dialogs into one waiting span. Keep tracking
  // task activity underneath it so another tool cannot dismiss the alert.
  pi.on("ui_prompt_start", (_event: any, ctx: any) => {
    if (waitingForUser || state === "offline") return;
    if (state === "done") {
      state = "idle";
      stateDetails = {};
    }
    waitingForUser = true;
    publishStatus("ui_prompt_start", ctx);
  });
  pi.on("ui_prompt_end", (_event: any, ctx: any) => {
    if (!waitingForUser) return;
    waitingForUser = false;
    publishStatus("ui_prompt_end", ctx);
  });
  // `input` fires for queued prompts and before Pi finishes model/provider
  // preflight. Wait for the authoritative agent lifecycle so rejected or
  // queued input cannot publish false thinking activity.
  pi.on("before_agent_start", (_event: any, ctx: any) =>
    writeStatus("before_agent_start", "thinking", ctx));
  pi.on("agent_start", (_event: any, ctx: any) =>
    writeStatus("agent_start", "thinking", ctx));
  pi.on("turn_start", (_event: any, ctx: any) =>
    writeStatus("turn_start", "thinking", ctx));

  pi.on("message_update", (event: any, ctx: any) => {
    const updateType = event?.assistantMessageEvent?.type ?? "";
    // A start event is sufficient to change the ring. Ignoring token deltas
    // avoids synchronous disk I/O for every streamed token.
    if (updateType === "thinking_start") {
      writeStatus("message_update", "thinking", ctx, { updateType });
    } else if (updateType === "text_start" || updateType === "toolcall_start") {
      writeStatus("message_update", "working", ctx, { updateType });
    }
  });

  pi.on("tool_execution_start", (event: any, ctx: any) =>
    writeStatus("tool_execution_start", "working", ctx,
      { toolName: event?.toolName ?? null }));
  pi.on("tool_execution_end", (event: any, ctx: any) =>
    writeStatus("tool_execution_end", "thinking", ctx,
      { toolName: event?.toolName ?? null, toolError: event?.isError === true }));

  pi.on("message_end", (event: any, ctx: any) => {
    const message = event?.message;
    if (message?.role !== "assistant") return;
    const failure = terminalFailure(message);
    if (failure != null) {
      writeStatus("message_end", "error", ctx, failure);
    }
  });

  // agent_end may be followed by retry, compaction or queued continuation.
  // agent_settled is Pi's authoritative terminal point for the whole turn.
  pi.on("agent_settled", (_event: any, ctx: any) => {
    const assistant = latestAssistant(ctx);
    const failure = terminalFailure(assistant);
    if (failure != null) {
      writeStatus("agent_settled", "error", ctx, failure);
      return;
    }
    writeStatus("agent_settled", "done", ctx,
      { stopReason: assistant?.stopReason ?? null });
  });

  pi.on("model_select", (_event: any, ctx: any) =>
    publishStatus("model_select", ctx));
}
