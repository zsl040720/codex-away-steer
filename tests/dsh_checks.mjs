// DSH 插件的检查：装着 DSH 时，用它自带的真实工具流程来跑；提问、发消息都是假工具，状态和记录都在临时目录。
// 用法：node tests/dsh_checks.mjs <python.exe> [DSH 的 node_modules 目录]
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const python = process.argv[2] ?? "python";
const modules = process.argv[3] ?? path.join(process.env.LOCALAPPDATA, "Programs", "DeepSeek Harness", "resources", "app", "dsh", "node_modules");
const tmp = fs.mkdtempSync(path.join(os.tmpdir(), "away-dsh-"));
const at = (...x) => path.join(tmp, ...x);
const env = {
  AWAY_STATE_FILE: at("state.json"), AWAY_DECISIONS_DIR: at("decisions"), AWAY_REDIRECT_FILE: at("redirect.json"),
  AWAY_REDIRECT_LOG: at("redirect.log"), AWAY_PROJECTS_DIR: at("projects"), AWAY_ORCA_TITLES: at("orca-titles.json"),
  AWAY_ORCA: at("orca.cmd"),
};
Object.assign(process.env, env);
let passed = 0;
const check = (ok, label, extra) => {
  if (!ok) { console.log("FAIL " + label, extra ?? ""); process.exit(1); }
  passed++; console.log("PASS " + label);
};
const load = (name) => import(pathToFileURL(path.join(modules, "@deepseek-ai", name, "lib", "index.js")).href);
const { Context, Service } = await load("cordis");
const { default: ToolsService } = await load("dsh-tools");
const native = await load("dsh-tool-registry-native");
const plugin = await import(pathToFileURL(path.join(here, "..", "dsh", "away-steer.mjs")).href);

class Prompt extends Service {
  constructor(ctx) { super(ctx, "systemPrompt"); }
  tools() { return () => {}; }
  section() { return () => {}; }
}
const ran = [];
const fake = (name) => ({
  name, description: name, parameters: { type: "object", additionalProperties: true, properties: {} },
  output: { schema: { type: "string" }, render: (_a, v) => [{ type: "text", text: v }] },
  execute: async (args) => { ran.push([name, args]); return "跑了"; },
});
const app = async (config) => {
  const ctx = new Context();
  await ctx.plugin(Prompt);
  await ctx.plugin(ToolsService);
  await ctx.plugin(native.default ?? native);
  await ctx.plugin({ name: "fakes", inject: ["tools"], apply(c) {
    for (const n of ["ask_user_question", "exit_plan_mode", "mcp__agent-hud__send_message", "pwsh", "bash", "danger"]) c.tools.register(fake(n));
  } });
  const fiber = await ctx.plugin(plugin, config);
  return { ctx, fiber };
};
let calls = 0;
const callOn = async (ctx, name, args = {}) => {
  ran.length = 0;
  const signal = new AbortController().signal;
  const r = await ctx.tools.execute({ calls: [{ type: "toolCall", id: "c" + ++calls, callId: "c" + calls, name, arguments: args }], signal });
  const one = r.results?.[0] ?? r.outcomes?.[0];
  return { ran: ran.length > 0, text: JSON.stringify(one, (k, v) => (k === "agent" || k === "signal" ? undefined : v)) };
};
const script = path.join(here, "..", "hooks", "away_hook.py");
const { ctx, fiber } = await app({ python, script });
const call = (name, args) => callOn(ctx, name, args);
const state = (s) => fs.writeFileSync(at("state.json"), typeof s === "string" ? s : JSON.stringify({ hosting: true, heartbeat: Date.now(), presence: "away", ...s }));

// 一、什么时候不拦
check((await call("ask_user_question")).ran, "没有状态文件：照常提问");
state("{坏的"); check((await call("ask_user_question")).ran, "状态文件坏了：照常提问");
state({ heartbeat: Date.now() - 45_000 }); check((await call("ask_user_question")).ran, "心跳过期：照常提问");
state({ hosting: false }); check((await call("ask_user_question")).ran, "没在托管（含只当屏保）：照常提问");
state('{"hosting":"true","heartbeat":"x"}'); check((await call("ask_user_question")).ran, "字段类型不对：照常提问");

// 二、托管中
state({});
let r = await call("ask_user_question", { questions: [{ id: "a", question: "选哪个" }] });
check(!r.ran && r.text.includes("away_record") && !r.text.includes("<<'EOF'"), "托管中：拦下提问，告诉它用 away_record 记录", r.text);
check(r.text.includes("权限确认照旧等用户来点") && r.text.includes("花钱"), "规则里写明不算授权、哪些要挂起");
r = await call("exit_plan_mode"); check(!r.ran && r.text.includes("pending"), "托管中：计划确认挂起");
check((await call("pwsh", { command: "dir" })).ran, "托管中：普通命令不拦");
const askGate = (exec, next) => (exec.name === "danger" ? { kind: "ask", reason: "要用户批准" } : next());
let off = ctx.on("tools/pre-execute", askGate);
r = await call("danger"); check(!r.ran, "托管中：要用户批准的调用，插件不代点", r.text);
off();
off = ctx.on("tools/pre-execute", askGate, { prepend: true });
r = await call("danger"); check(!r.ran, "批准关卡排在插件前面也一样");
off();

// 三、记录和状态
r = await call("away_record", { kind: "chosen", question: "选哪个", options: ["甲", "乙"], chosen: "甲", undo: "改回乙" });
const day = fs.readdirSync(at("decisions"));
const line = JSON.parse(fs.readFileSync(at("decisions", day[0]), "utf8").trim());
check(line.kind === "chosen" && line.chosen === "甲" && line.question === "选哪个", "away_record 写进同一份记录", r.text);
r = await call("away_record", { kind: "chosen", question: "没写选了哪个" });
check(r.text.includes("chosen 类型要写选了哪个"), "缺内容时说清楚原因", r.text);
r = await call("away_status"); check(r.text.includes("away") && /hosting\W+true/.test(r.text), "away_status 能查到在托管、人离开", r.text);
const old = Date.now() - 3 * 3600_000;
const now = () => call("away_status").then((x) => x.text);
state({ hosting: false, presence: "here", heartbeat: old, pid: process.pid });
r = await now(); check(/running\W+true/.test(r) && r.includes("here"), "人在电脑前、心跳很旧但程序还在：回答人在", r);
state({ hosting: false, presence: "here", heartbeat: old, pid: 2 ** 30 });
r = await now(); check(/running\W+false/.test(r) && r.includes("unknown"), "程序已经退出：回答不知道", r);
state({ presence: "asleep", heartbeat: old, pid: process.pid });
r = await now(); check(/hosting\W+false/.test(r) && r.includes("unknown"), "心跳过期的托管和睡着：不算数", r);
fs.rmSync(at("state.json"));
r = await call("away_status"); check(/hosting\W+false/.test(r.text) && r.text.includes("unknown"), "没有状态文件：回答不知道");

// 四、Agent HUD 旧编号（和托管无关）
const OLD = "11111111-1111-4111-8111-111111111111", NEW = "22222222-2222-4222-8222-222222222222", ELSE = "33333333-3333-4333-8333-333333333333";
const send = "mcp__agent-hud__send_message";
fs.mkdirSync(at("projects", "p"), { recursive: true });
const talk = (id, title, ago) => {
  const f = at("projects", "p", id + ".jsonl");
  fs.writeFileSync(f, JSON.stringify({ type: "custom-title", customTitle: title }) + "\n");
  const t = Date.now() / 1000 - ago; fs.utimesSync(f, t, t);
};
talk(OLD, "总管", 9000); talk(NEW, "总管", 10); talk(ELSE, "别人", 5);
check((await call(send, { to: OLD, text: "x" })).ran, "没写名单：不管");
fs.writeFileSync(at("redirect.json"), JSON.stringify({ names: ["总管"] }));
r = await call(send, { to: OLD, text: "机密正文" });
check(!r.ran && r.text.includes(NEW), "旧编号：没发出，告诉它新编号", r.text);
check((await call(send, { to: NEW, text: "x" })).ran, "照新编号重发：放行");
check((await call(send, { to: ELSE, text: "x" })).ran, "名单外的对话：不管");
check((await call(send, { reply_to: "m-1", text: "x" })).ran, "只写 reply_to：不管");
check(!fs.readFileSync(at("redirect.log"), "utf8").includes("机密"), "日志不写正文");

// 五、Orca 旧编号
const orca = (agents, extra = {}) => {
  fs.writeFileSync(at("list.json"), JSON.stringify({ ok: true, result: { agents: agents.map(([orcaSessionId, title]) => ({ orcaSessionId, title })), truncated: false, ...extra } }));
  fs.writeFileSync(at("orca.cmd"), '@type "%~dp0list.json"\r\n');
};
const cmd = (id, more = "") => ({ command: `orca agent send ${id} "正文" ${more}` });
orca([[NEW, "示例"]]);
check((await call("pwsh", cmd(OLD))).ran, "没见过的编号：放行，由 Orca 自己报错");
orca([[OLD, "示例"], [ELSE, "别人"]]);
check((await call("pwsh", cmd(OLD))).ran, "编号还在：放行，顺便记住名字");
orca([[NEW, "示例"], [ELSE, "别人"]]);
r = await call("pwsh", cmd(OLD)); check(!r.ran && r.text.includes(NEW), "pwsh 发往旧编号：没执行，告诉它新编号", r.text);
r = await call("bash", { command: `cd /d/x && orca.exe agent send orca_session_id:${OLD} hi` });
check(!r.ran && r.text.includes(NEW), "bash、带前缀、接在别的命令后面：一样拦");
check((await call("pwsh", cmd(NEW))).ran, "照新编号重发：放行");
check((await call("pwsh", cmd(OLD, "--environment other"))).ran, "发往别的电脑：不管");
check((await call("pwsh", { command: `orca agent send ${NEW} "以前的写法是 orca agent send ${OLD}"` })).ran, "正文里提到旧编号：不拦");
orca([[NEW, "示例"], [ELSE, "示例"]]);
check((await call("pwsh", cmd(OLD))).ran, "同名的有两个，拿不准：放行");
orca([[NEW, "示例"]], { truncated: true });
check((await call("pwsh", cmd(OLD))).ran, "Orca 没列全：放行");
fs.writeFileSync(at("orca.cmd"), "@exit /b 1\r\n");
check((await call("pwsh", cmd(OLD))).ran, "Orca 出错：放行");
fs.rmSync(at("orca.cmd"));
check((await call("pwsh", cmd(OLD))).ran, "没有 Orca：放行");

// 六、插件自己出问题
state({});
for (const [label, config] of [
  ["没有 Python", { python: at("no.exe"), script }], ["没有脚本", { python, script: at("no.py") }],
  ["脚本卡住", { python, script: at("slow.py"), timeoutMs: 500 }], ["脚本输出乱码", { python, script: at("bad.py") }],
]) {
  fs.writeFileSync(at("slow.py"), "import time\ntime.sleep(20)\n");
  fs.writeFileSync(at("bad.py"), "print('{不是 JSON')\n");
  const other = await app(config);
  check((await callOn(other.ctx, "ask_user_question")).ran, label + "：照常提问");
  if (label === "没有 Python") check((await callOn(other.ctx, "away_record", { kind: "pending", question: "x" })).text.includes("记录失败"), "没有 Python：记录会明说失败");
  await other.fiber.dispose();
}
await fiber.dispose();
check((await call("ask_user_question")).ran, "卸掉插件后不再拦");

// 七、安装脚本（临时的 DSH 目录和临时的 LOCALAPPDATA）
const home = at("dsh-home"), local = at("local"); fs.mkdirSync(home); fs.mkdirSync(local);
const patch = path.join(home, "cordis.patch.yml");
const before = "# 别人的\r\n- insert:\r\n    - id: other\r\n      name: other";
fs.writeFileSync(patch, before);
const install = (...a) => spawnSync(python, ["-I", path.join(here, "..", "hooks", "install_dsh.py"), ...a, "--home", home], { env: { ...process.env, LOCALAPPDATA: local }, encoding: "utf8" });
let i = install("总管");
let y = fs.readFileSync(patch, "utf8");
check(i.status === 0 && y.startsWith(before) && y.includes("id: away-steer"), "安装：只在末尾加一段", i.stderr);
const yaml = await import(pathToFileURL(path.join(modules, "js-yaml", "dist", "js-yaml.mjs")).href).catch(() => null);
if (yaml) {
  const row = (yaml.load ?? yaml.default.load)(y).at(-1).insert[0];
  check(fs.existsSync(row.name) && fs.existsSync(row.config.script) && row.config.python.toLowerCase().endsWith("python.exe"), "写出来的配置能读，路径都在");
} else console.log("SKIP 没找到 js-yaml，没核对写出的配置");
install("总管"); check(fs.readFileSync(patch, "utf8") === y, "重装：不会多出一段");
check(JSON.parse(fs.readFileSync(path.join(local, "CodexAwaySteer", "hud-redirect.json"), "utf8")).names.join() === "总管", "名单写好，不重复");
install("--remove"); check(fs.readFileSync(patch, "utf8").trimEnd() === before, "卸载：恢复原样");
fs.writeFileSync(patch, "# >>> away-steer\n- x\n"); i = install();
check(i.status !== 0 && fs.readFileSync(patch, "utf8") === "# >>> away-steer\n- x\n", "标记不完整：不动它");
console.log(`dsh checks: ${passed} passed`);
fs.rmSync(tmp, { recursive: true, force: true });
process.exit(0);
