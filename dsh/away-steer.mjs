// 托管联动：DeepSeek Harness 插件（安装见 hooks/install_dsh.py）。
//
// - 托管时拦下 ask_user_question 和 exit_plan_mode，把「怎么自己定、怎么记录」告诉模型；
// - 往旧编号发消息时拦一次，告诉它新编号（DSH 的 pre-execute 不能改参数，只能让它重发）；
// - away_status 查用户在不在，away_record 记「已代选／等用户回来做」。
//
// 规则都在 away_hook.py 里，这里只转交。只会拒绝，从不放行别人要拦的：不拦时一律交给下一个。
// 读不到、超时、出错：照常放行。漏出去的异常会让整个 DSH 停掉，所以每一步都自己接住。
// 只用 ctx 和 Node 自带的模块。
import { spawn } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

export const name = "away-steer";
export const inject = ["tools"];

const ROOT = path.join(process.env.LOCALAPPDATA ?? "", "CodexAwaySteer");
const STALE_MS = 30_000;
const TIMEOUT_MS = 8_000;
const QUESTIONS = new Set(["ask_user_question", "exit_plan_mode"]);
const SEND = "mcp__agent-hud__send_message";
const SHELLS = new Set(["pwsh", "bash"]);
const ORCA = /\borca(?:\.exe|\.cmd)?["']?\s+agent\s+(?:send|list)\b/i;

const alive = (pid) => {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try { process.kill(pid, 0); return true; } catch (e) { return e?.code === "EPERM"; }
};

/**
 * 托管程序写的状态。托管、离开、睡着时心跳每几秒刷新，过期就不算数；
 * 人在电脑前时只在变化时写一次，心跳本来就旧，改看程序还在不在。
 */
export function status(file = process.env.AWAY_STATE_FILE || path.join(ROOT, "state.json")) {
  const none = { running: false, hosting: false, presence: "unknown" };
  try {
    const s = JSON.parse(fs.readFileSync(file, "utf8").replace(/^\uFEFF/, ""));
    if (!(Math.abs(Date.now() - Number(s.heartbeat)) <= STALE_MS)) {
      const running = alive(s.pid);
      return { running, hosting: false, presence: running && s.hosting === false && s.presence === "here" ? "here" : "unknown" };
    }
    const known = ["here", "away", "asleep"].includes(s.presence);
    return { running: true, hosting: s.hosting === true, presence: known ? s.presence : "unknown" };
  } catch {
    return none;
  }
}

/** 跑一次 away_hook.py；出错、超时返回 undefined，不抛。 */
function python(config, mode, payload, signal) {
  return new Promise((resolve) => {
    let child, timer;
    const chunks = [];
    const done = (value) => {
      clearTimeout(timer);
      signal?.removeEventListener?.("abort", stop);
      resolve(value);
    };
    const stop = () => {
      try { child?.kill(); } catch {}
      done(undefined);
    };
    try {
      if (signal?.aborted) return resolve(undefined);
      child = spawn(config.python, ["-I", config.script, mode], { windowsHide: true, stdio: ["pipe", "pipe", "ignore"] });
      timer = setTimeout(stop, config.timeoutMs ?? TIMEOUT_MS);
      signal?.addEventListener?.("abort", stop, { once: true });
      child.on("error", () => done(undefined));
      child.stdin.on("error", () => {});
      child.stdout.on("data", (x) => chunks.push(x));
      child.on("close", (code) => done({ code, text: Buffer.concat(chunks).toString("utf8").trim() }));
      child.stdin.end(JSON.stringify(payload));
    } catch {
      stop();
    }
  });
}

/** 这次调用要不要问 away_hook.py。绝大多数工具在这里就放行，不起进程。 */
function relevant(exec) {
  if (QUESTIONS.has(exec.name)) return status().hosting;
  if (exec.name === SEND) return true;
  return SHELLS.has(exec.name) && ORCA.test(String(exec.arguments?.command ?? ""));
}

async function verdict(config, exec) {
  try {
    if (!relevant(exec)) return undefined;
    const out = await python(config, "dsh", { tool: exec.name, input: exec.arguments }, exec.signal);
    const reason = out?.code === 0 && out.text ? JSON.parse(out.text).deny : undefined;
    return typeof reason === "string" && reason ? reason : undefined;
  } catch {
    return undefined;
  }
}

const TEXT = { type: "string" };
const render = (_args, value) => [{ type: "text", text: JSON.stringify(value) }];

function tools(config) {
  return [
    {
      name: "away_status",
      description: "查用户现在在不在电脑前（托管小工具提供）。hosting 为 true 表示正在托管；presence：here 在、away 离开、"
        + "asleep 睡着、unknown 不知道（当作在）。只供参考，不算任何授权。",
      parameters: { type: "object", additionalProperties: false, properties: {} },
      output: {
        schema: {
          type: "object", additionalProperties: false, required: ["running", "hosting", "presence"],
          properties: { running: { type: "boolean" }, hosting: { type: "boolean" }, presence: TEXT },
        },
        render,
      },
      isConcurrencySafe: () => true,
      execute: async () => status(),
    },
    {
      name: "away_record",
      description: "用户托管或离开时，记下替他做的普通选择（chosen），或必须他亲手做、先挂起的事（pending），他回来会看到。"
        + "每件事记一条。不要写密钥、账号、卡密或消息正文。记录不算授权。",
      parameters: {
        type: "object", additionalProperties: false, required: ["kind", "question"],
        properties: {
          kind: { type: "string", enum: ["chosen", "pending"] },
          question: { type: "string", description: "什么事" },
          options: { type: "array", items: TEXT, description: "有哪些选项" },
          chosen: { type: "string", description: "选了哪个；chosen 必填" },
          reason: { type: "string", description: "为什么" },
          undo: { type: "string", description: "怎么改回去" },
          project: { type: "string", description: "项目目录" },
          session: { type: "string", description: "本会话的名字" },
        },
      },
      output: {
        schema: { type: "object", additionalProperties: false, required: ["message"], properties: { message: TEXT } },
        render,
      },
      execute: async (args, exec) => {
        const out = await python(config, "record", args ?? {}, exec?.signal);
        if (out?.code !== 0) throw new Error(out?.text || "记录失败：没能运行记录程序");
        return { message: out.text };
      },
    },
  ];
}

export function apply(ctx, config) {
  const here = path.dirname(fileURLToPath(import.meta.url));
  const settings = { python: "python", script: path.join(here, "away_hook.py"), ...config };
  for (const tool of tools(settings)) ctx.tools.register(tool);
  ctx.on("tools/pre-execute", async (exec, next) => {
    const reason = await verdict(settings, exec);
    return reason === undefined ? next() : { kind: "deny", reason };
  });
}
