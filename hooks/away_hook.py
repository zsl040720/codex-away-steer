"""托管联动：让 Claude Code（和 Codex）知道用户正在托管，并记录替用户做的选择。

用法
  钩子：python -I away_hook.py hook        从标准输入读 Claude Code 的钩子 JSON
  记录：python -I away_hook.py record      从标准输入读一条记录（JSON）

底线
  - 读不到状态、状态坏了、心跳超时、程序出错：一律当作「不在托管」，什么都不拦。
  - 托管只用来跳过普通提问，不算任何授权；从不输出 allow，不碰权限确认。
"""
import datetime
import json
import os
import sys
import time

ROOT = os.path.join(os.environ.get("LOCALAPPDATA", ""), "CodexAwaySteer")
STATE = os.environ.get("AWAY_STATE_FILE") or os.path.join(ROOT, "state.json")
DECISIONS = os.environ.get("AWAY_DECISIONS_DIR") or os.path.join(ROOT, "decisions")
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


def run_hook():
    try:
        data = json.load(sys.stdin)
    except Exception:
        return 0
    if not isinstance(data, dict) or hosting() is None:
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
        return run_hook()
    except Exception:
        # 钩子出错一律放行：不输出任何东西
        return 0 if mode != "record" else 1


if __name__ == "__main__":
    sys.exit(main())
