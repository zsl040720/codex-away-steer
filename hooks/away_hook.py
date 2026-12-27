"""托管联动：让 Claude Code（和 Codex）知道用户正在托管，并记录替用户做的选择。

用法
  钩子：python -I away_hook.py hook        从标准输入读 Claude Code 的钩子 JSON
  钩子：python -I away_hook.py codex       给 Codex 用，只改收件地址，别的都不管
  插件：python -I away_hook.py dsh         给 DeepSeek Harness 的插件用（dsh/away-steer.mjs）：要拦就输出 {"deny": 理由}
  记录：python -I away_hook.py record      从标准输入读一条记录（JSON）

底线
  - 读不到状态、状态坏了、心跳超时、程序出错：一律当作「不在托管」，什么都不拦。
  - 托管只用来跳过普通提问，不算任何授权，不碰权限确认。
    唯一写 allow 的地方是给 Codex 改收件地址：Codex 规定改参数时必须带上它，权限确认照走。

改收件地址（可选，和托管无关）
  同名对话换了编号后，经 Agent HUD 发往旧编号的消息会送不到。hud-redirect.json 里写了名字
  （{"names": ["对话名"]}）才起作用：把旧编号或名字换成同名对话里最近在用的那个。
  对话改过名的，再写 "renamed": {"旧名字": "新名字"}，发往旧名字那些编号的也会转到新的。
  只改 to 一项，权限照旧；拿不准或出错就原样放行。
  DeepSeek Harness 不能改参数，所以拦一次、告诉它新编号，由它重发；它在命令行里用
  orca agent send 也管：旧编号已经不在 Orca 里、同名对话又正好只有一个时才拦。
"""
import datetime
import json
import os
import re
import shutil
import subprocess
import sys
import time

ROOT = os.path.join(os.environ.get("LOCALAPPDATA", ""), "CodexAwaySteer")
STATE = os.environ.get("AWAY_STATE_FILE") or os.path.join(ROOT, "state.json")
DECISIONS = os.environ.get("AWAY_DECISIONS_DIR") or os.path.join(ROOT, "decisions")
REDIRECT = os.environ.get("AWAY_REDIRECT_FILE") or os.path.join(ROOT, "hud-redirect.json")
REDIRECT_LOG = os.environ.get("AWAY_REDIRECT_LOG") or os.path.join(ROOT, "logs", "redirect.log")
PROJECTS = os.environ.get("AWAY_PROJECTS_DIR") or os.path.join(os.path.expanduser("~"), ".claude", "projects")
SEND_TOOLS = ("mcp__agent-hud__send_message", "mcp__agent_hud__send_message")  # Claude 和 Codex 的写法
ORCA_TITLES = os.environ.get("AWAY_ORCA_TITLES") or os.path.join(ROOT, "orca-titles.json")
ORCA_SEND = re.compile(r"(?:^|[\n;&|({])\s*(?:&\s*)?[\"']?(?:[^\s\"']*[\\/])?orca(?:\.exe|\.cmd)?[\"']?\s+agent\s+send\s+"
                       r"(?:--id[ =])?[\"']?((?:orca_session_id:)?([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}))\b", re.I)
SESSION_ID = re.compile(r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}")
TAIL_BYTES = 16 * 1024 * 1024  # 标题会反复写进记录，从尾部往前最多找这么多
TIE_SECONDS = 60  # 同名对话的活动时间差不到这么多，就算并列：旧的关掉时也会写一笔，不能只看谁更新
STALE_SECONDS = 30
LIMIT = 600  # 单个字段最多保留的字数，防止把大段内容写进记录

SELF = os.path.abspath(__file__)
PY = sys.executable or "python"

MUST_BE_USER = (
    "进游戏或实机测试；花钱；输入密码、卡密、token 或真实登录；点任何权限确认；"
    "下载官方开发工具以外的东西；对外发消息或公开发布（发帖、回玩家、往公开仓库推、发 Release）；"
    "上传安装包、升后台版本号；不可逆的删除（删用户数据、强推覆盖、删别人的会话或分支）；"
    "改用户的安全设置或权限模式；确认计划方案"
)

RECORD_HOWTO = (
    "记录方法（每个选择或待办记一条，用 Bash）：\n"
    f"\"{PY}\" -I \"{SELF}\" record <<'EOF'\n"
    '{"kind":"chosen","project":"项目目录","session":"本会话名或ID","question":"问题",'
    '"options":["选项1","选项2"],"chosen":"选项1","reason":"为什么","undo":"怎么改回去"}\n'
    "EOF\n"
    'kind 只有两种：chosen（已代选）和 pending（必须用户亲手做，先挂起）。'
    "pending 时 chosen 留空，undo 写「等用户回来做」。"
    "不要写密钥、账号、卡密或消息正文。"
)

RULES = (
    "用户现在正在托管（人不在电脑前），所以这次不弹出提问。请按下面的规则办：\n"
    "1. 普通选择：按推荐项自己定；两个都拿不准时，选好撤回的那个。然后记一条 chosen，接着往下做。\n"
    f"2. 必须用户亲手做的，不要做，记一条 pending，先做别的不依赖它的事。这些包括：{MUST_BE_USER}。\n"
    "3. 托管不算任何授权。权限确认照旧等用户来点。\n"
    + RECORD_HOWTO
)

DSH_HOWTO = (
    "记录方法：每个选择或待办调用一次 away_record 工具。kind 填 chosen（已代选）或 "
    "pending（必须用户亲手做，先挂起）。不要写密钥、账号、卡密或消息正文。"
)

PLAN_RULES = (
    "用户现在正在托管，计划方案的确认要等用户本人来定。"
    "请把计划要点记一条 pending（question 写「确认计划：…」），先不要动手实施，"
    "能做的只读调查可以继续，然后结束这一轮等用户回来。\n" + RECORD_HOWTO
)

OFFER_RULES = (
    "用户现在正在托管，没人点「New session / Do it here」卡片。请自己定："
    "能在这里做就直接在这里做；确实需要另开会话的，改用 own_initiative 留一张卡片等用户回来。"
    "无论怎么选，都记一条 chosen。\n" + RECORD_HOWTO
)

CONTEXT = (
    "（托管提示）用户现在正在托管，人不在电脑前，这条消息可能来自手机或别的会话。"
    "需要问用户时不要停下来等：普通选择按推荐项自己定并记录；"
    f"必须用户亲手做的（{MUST_BE_USER}）先挂起并记录，做别的。"
    "托管不算授权，权限确认照旧由用户来点。提问时会自动告诉你怎么记录。"
)


def hosting():
    try:
        with open(STATE, encoding="utf-8-sig") as f:
            s = json.load(f)
        if not isinstance(s, dict) or s.get("hosting") is not True:
            return None
        beat = float(s.get("heartbeat", 0)) / 1000.0
        if abs(time.time() - beat) > STALE_SECONDS:
            return None
        return s
    except Exception:
        return None


def deny(reason):
    out = {"hookSpecificOutput": {
        "hookEventName": "PreToolUse",
        "permissionDecision": "deny",
        "permissionDecisionReason": reason,
    }}
    sys.stdout.write(json.dumps(out, ensure_ascii=False))


def title_of(path):
    """对话眼下的标题：从文件尾部往前找最后一条标题记录，别的内容不解析。"""
    with open(path, "rb") as f:
        pos = f.seek(0, os.SEEK_END)
        stop, rest = max(0, pos - TAIL_BYTES), b""
        while pos > stop:
            size = min(1 << 20, pos - stop)
            pos -= size
            f.seek(pos)
            lines = (f.read(size) + rest).split(b"\n")
            rest = lines.pop(0) if pos > 0 else b""  # 开头半行留给前一块拼
            for line in reversed(lines):
                if len(line) > 4096 or b'"custom-title"' not in line:
                    continue
                try:
                    row = json.loads(line)
                except ValueError:
                    continue
                if isinstance(row, dict) and row.get("type") == "custom-title":
                    return row.get("customTitle")
    return None


def sessions():
    """{对话编号: (最近活动时间, 记录文件)}。同一编号可能在两个项目目录里，取新的。"""
    found = {}
    for project in os.scandir(PROJECTS):
        if not project.is_dir():
            continue
        for f in os.scandir(project.path):
            sid, ext = os.path.splitext(f.name)
            if ext != ".jsonl" or not SESSION_ID.fullmatch(sid):
                continue
            at = f.stat().st_mtime
            if sid not in found or at > found[sid][0]:
                found[sid] = (at, f.path)
    return found


def closed(path):
    """对话关掉时，Claude 会在记录最后写一行 cost-state；看不出来就当没关"""
    try:
        with open(path, "rb") as f:
            f.seek(max(0, os.path.getsize(path) - 256 * 1024))
            return json.loads(f.read().strip().split(b"\n")[-1]).get("type") == "cost-state"
    except (OSError, ValueError, AttributeError):
        return False


def current_id(to):
    """该改成哪个编号；不用改、拿不准时返回 None"""
    if not isinstance(to, str) or not to or not os.path.exists(REDIRECT):
        return None
    with open(REDIRECT, encoding="utf-8-sig") as f:
        conf = json.load(f)
    names, renamed = conf["names"], conf.get("renamed")
    if not isinstance(names, list):
        return None
    known = sessions()
    name = title_of(known[to][1]) if to in known else to
    if isinstance(renamed, dict) and isinstance(name, str):
        name = renamed.get(name, name)  # 对话改过名：旧名字按新名字找
    if not isinstance(name, str) or name not in names:
        return None
    same = []
    for sid, (at, path) in sorted(known.items(), key=lambda x: -x[1][0]):
        if same and same[0][1] - at >= TIE_SECONDS:
            break
        if title_of(path) == name:
            same.append((sid, at, path))
    if not same:
        return None
    current = same[0]  # 最近活动的
    if len(same) > 1:  # 并列时先跳过已经关掉的；都关了或都开着，还是选最近活动的
        current = next((x for x in same if not closed(x[2])), current)
    if current[0] == to:
        return None
    log_redirect(to if to in known else "（按名字）", current[0])
    return current[0]


def log_redirect(old, new):
    try:
        os.makedirs(os.path.dirname(REDIRECT_LOG), exist_ok=True)
        with open(REDIRECT_LOG, "a", encoding="utf-8", newline="\n") as f:
            f.write("%s  改收件地址：%s -> %s\n" % (datetime.datetime.now().isoformat(" ", "seconds"), old, new))
    except OSError:
        pass  # 记不了不影响改地址


def redirect(tool_input, codex=False):
    new = current_id(tool_input.get("to"))
    if new is None:
        return
    out = {"hookEventName": "PreToolUse", "updatedInput": dict(tool_input, to=new)}
    if codex:
        out["permissionDecision"] = "allow"
    sys.stdout.write(json.dumps({"hookSpecificOutput": out}, ensure_ascii=False))


def orca_agents():
    """Orca 里眼下的对话 {编号: 标题}；列不全或出错返回 None"""
    exe = os.environ.get("AWAY_ORCA") or shutil.which("orca") or os.path.join(
        os.environ.get("LOCALAPPDATA", ""), "Programs", "orca", "resources", "bin", "orca.exe")
    p = subprocess.run([exe, "agent", "list", "--json"], capture_output=True, timeout=5,
                       stdin=subprocess.DEVNULL, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    data = json.loads(p.stdout.decode("utf-8"))
    if data.get("ok") is not True or data["result"].get("truncated"):
        return None
    return {str(a["orcaSessionId"]).lower(): str(a.get("title") or "") for a in data["result"]["agents"]}


def orca_check(command):
    """命令里发往旧编号时返回提醒；顺手记下编号对应的标题，换了编号才认得出旧的。"""
    if re.search(r"--(?:environment|pairing-code)\b", command):
        return None  # 发往别的电脑，这里的列表管不着
    now = orca_agents()
    if not now:
        return None
    try:
        with open(ORCA_TITLES, encoding="utf-8") as f:
            seen = json.load(f)
        if not isinstance(seen, dict):
            seen = {}
    except (OSError, ValueError):
        seen = {}
    merged = {k: v for k, v in seen.items() if k not in now}
    merged.update((k, v) for k, v in now.items() if v)
    merged = dict(list(merged.items())[-300:])
    if merged != seen:
        try:
            tmp = "%s.%d.tmp" % (ORCA_TITLES, os.getpid())
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(merged, f, ensure_ascii=False)
            os.replace(tmp, ORCA_TITLES)
        except OSError:
            pass
    for m in ORCA_SEND.finditer(command):
        old = m.group(2).lower()
        title = merged.get(old)
        same = [k for k, v in now.items() if v == title] if title and old not in now else []
        if len(same) == 1:
            log_redirect("Orca " + old, same[0])
            return ("这条命令没有执行。「%s」换了编号：%s 已经不在 Orca 里，现在是 %s。"
                    "把编号换成新的，其余不变，再发一次。" % (title, old, same[0]))
    return None


def run_dsh():
    data = json.load(sys.stdin)
    tool, tool_input = data.get("tool"), data.get("input")
    if not isinstance(tool_input, dict):
        tool_input = {}
    reason = None
    if tool in SEND_TOOLS:
        new = current_id(tool_input.get("to"))
        if new:
            reason = ("这条消息没有发出。收件对话换了编号，现在是 %s。"
                      "把 to 换成它，其余不变，再发一次。" % new)
    elif tool in ("pwsh", "bash"):
        reason = orca_check(str(tool_input.get("command") or ""))
    elif hosting() is not None:
        rules = {"ask_user_question": RULES, "exit_plan_mode": PLAN_RULES}.get(tool)
        reason = rules and rules.replace(RECORD_HOWTO, DSH_HOWTO)
    if reason:
        sys.stdout.write(json.dumps({"deny": reason}, ensure_ascii=False))
    return 0


def run_hook(codex=False):
    try:
        data = json.load(sys.stdin)
    except Exception:
        return 0
    if not isinstance(data, dict):
        return 0
    if data.get("hook_event_name") == "PreToolUse" and data.get("tool_name") in SEND_TOOLS:
        if isinstance(data.get("tool_input"), dict):
            redirect(data["tool_input"], codex)
        return 0
    if codex:
        return 0
    if hosting() is None:
        return 0
    event = data.get("hook_event_name")
    if event == "PreToolUse":
        tool = str(data.get("tool_name") or "")
        tool_input = data.get("tool_input") if isinstance(data.get("tool_input"), dict) else {}
        if tool == "AskUserQuestion":
            deny(RULES)
        elif tool == "ExitPlanMode":
            deny(PLAN_RULES)
        elif tool.endswith("start_session") and tool_input.get("initiation") == "offer":
            deny(OFFER_RULES)
    elif event == "UserPromptSubmit":
        out = {"hookSpecificOutput": {"hookEventName": "UserPromptSubmit", "additionalContext": CONTEXT}}
        sys.stdout.write(json.dumps(out, ensure_ascii=False))
    return 0


def text(v):
    if v is None:
        return ""
    return str(v).strip()[:LIMIT]


def run_record():
    raw = sys.stdin.buffer.read().decode("utf-8-sig", errors="replace")
    try:
        rec = json.loads(raw)
    except Exception as e:
        print("记录失败：不是合法的 JSON（%s）" % e.__class__.__name__)
        return 1
    if not isinstance(rec, dict):
        print("记录失败：要一个 JSON 对象")
        return 1
    kind = text(rec.get("kind"))
    if kind not in ("chosen", "pending"):
        print("记录失败：kind 只能是 chosen 或 pending")
        return 1
    question = text(rec.get("question"))
    if not question:
        print("记录失败：question 不能为空")
        return 1
    options = rec.get("options") or []
    if not isinstance(options, list):
        options = [options]
    options = [text(o) for o in options if text(o)][:12]
    chosen = text(rec.get("chosen"))
    if kind == "chosen" and not chosen:
        print("记录失败：chosen 类型要写选了哪个")
        return 1
    entry = {
        "time": datetime.datetime.now().isoformat(timespec="seconds"),
        "kind": kind,
        "project": text(rec.get("project")),
        "session": text(rec.get("session")),
        "question": question,
        "options": options,
        "chosen": chosen,
        "reason": text(rec.get("reason")),
        "undo": text(rec.get("undo")) or ("等用户回来做" if kind == "pending" else ""),
    }
    os.makedirs(DECISIONS, exist_ok=True)
    path = os.path.join(DECISIONS, datetime.date.today().isoformat() + ".jsonl")
    with open(path, "a", encoding="utf-8", newline="\n") as f:
        f.write(json.dumps(entry, ensure_ascii=False) + "\n")
    print("已记录：" + ("已代选" if kind == "chosen" else "等用户回来做") + " · " + question[:40])
    return 0


def main():
    mode = sys.argv[1] if len(sys.argv) > 1 else "hook"
    for stream in (sys.stdin, sys.stdout):
        try:
            stream.reconfigure(encoding="utf-8")
        except Exception:
            pass
    try:
        if mode == "record":
            return run_record()
        if mode == "dsh":
            return run_dsh()
        return run_hook(mode == "codex")
    except Exception:
        # 钩子出错一律放行：不输出任何东西
        return 0 if mode != "record" else 1


if __name__ == "__main__":
    sys.exit(main())
