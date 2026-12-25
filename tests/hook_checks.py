"""托管联动钩子的检查。用临时目录，不碰真实的状态文件和记录。
用法：python -I tests/hook_checks.py
"""
import json
import os
import subprocess
import sys
import tempfile
import time

HOOK = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "hooks", "away_hook.py")
tmp = tempfile.mkdtemp(prefix="away-hook-")
STATE = os.path.join(tmp, "state.json")
DEC = os.path.join(tmp, "decisions")
REDIR, RLOG, PROJ = (os.path.join(tmp, x) for x in ("redirect.json", "redirect.log", "projects"))
ENV = dict(os.environ, AWAY_STATE_FILE=STATE, AWAY_DECISIONS_DIR=DEC, AWAY_REDIRECT_FILE=REDIR,
           AWAY_REDIRECT_LOG=RLOG, AWAY_PROJECTS_DIR=PROJ)
passed = 0


def check(ok, label):
    global passed
    if not ok:
        raise SystemExit("FAIL " + label)
    passed += 1
    print("PASS " + label)


def run(mode, payload, raw=False):
    data = payload if raw else json.dumps(payload, ensure_ascii=False)
    p = subprocess.run([sys.executable, "-I", HOOK, mode], input=data.encode("utf-8"),
                       capture_output=True, env=ENV, timeout=20)
    return p.returncode, p.stdout.decode("utf-8")


def state(hosting=True, age=0.0, text=None):
    with open(STATE, "w", encoding="utf-8") as f:
        f.write(text if text is not None else json.dumps(
            {"hosting": hosting, "style": "dark", "since": "2026-12-20T23:00:00",
             "heartbeat": int((time.time() - age) * 1000), "pid": 1}))


ask = {"hook_event_name": "PreToolUse", "tool_name": "AskUserQuestion", "tool_input": {"questions": []}}
prompt = {"hook_event_name": "UserPromptSubmit", "prompt": "hi"}

# 放行的各种情况
if os.path.exists(STATE):
    os.remove(STATE)
check(run("hook", ask) == (0, ""), "没有状态文件：照常提问")
state(hosting=False)
check(run("hook", ask) == (0, ""), "没在托管：照常提问")
state(age=45)
check(run("hook", ask) == (0, ""), "心跳超过 30 秒（程序崩了）：照常提问")
state(text="{坏的")
check(run("hook", ask) == (0, ""), "状态文件坏了：照常提问")
state(text='{"hosting":"true","heartbeat":"x"}')
check(run("hook", ask) == (0, ""), "字段类型不对：照常提问")

# 托管中
state()
code, out = run("hook", ask)
o = json.loads(out)["hookSpecificOutput"]
check(code == 0 and o["permissionDecision"] == "deny" and "托管" in o["permissionDecisionReason"]
      and "record" in o["permissionDecisionReason"], "托管中：拦下提问并告诉它怎么自己定、怎么记录")
check("allow" not in out, "从不输出 allow")
code, out = run("hook", {"hook_event_name": "PreToolUse", "tool_name": "ExitPlanMode", "tool_input": {}})
check("deny" in out and "pending" in out, "托管中：计划确认挂起")
code, out = run("hook", {"hook_event_name": "PreToolUse", "tool_name": "mcp__ccd_session__start_session",
                         "tool_input": {"initiation": "offer"}})
check("deny" in out, "托管中：offer 卡片改为自己定")
check(run("hook", {"hook_event_name": "PreToolUse", "tool_name": "mcp__ccd_session__start_session",
                   "tool_input": {"initiation": "own_initiative"}}) == (0, ""), "own_initiative 卡片不拦")
check(run("hook", {"hook_event_name": "PreToolUse", "tool_name": "Bash", "tool_input": {"command": "ls"}}) == (0, ""),
      "别的工具不拦")
code, out = run("hook", prompt)
check("additionalContext" in out and "托管" in out, "托管中：每条消息附上托管提示")
check(run("hook", "不是 JSON", raw=True) == (0, ""), "输入坏了：放行")

# 记录
code, out = run("record", {"kind": "chosen", "project": "D:\\Dev\\X", "session": "测试", "question": "选哪个",
                           "options": ["甲", "乙"], "chosen": "甲", "reason": "好撤回", "undo": "改成乙"})
check(code == 0 and "已记录" in out, "记一条已代选")
code, out = run("record", {"kind": "pending", "question": "进游戏实测", "project": "D:\\Dev\\X"})
check(code == 0, "记一条等你做")
check(run("record", {"kind": "maybe", "question": "x"})[0] == 1, "kind 不对就拒绝")
check(run("record", {"kind": "chosen", "question": "x"})[0] == 1, "已代选必须写选了哪个")
check(run("record", "{坏", raw=True)[0] == 1, "坏 JSON 拒绝")
check(run("record", {"kind": "pending", "question": "长" * 5000})[0] == 0, "超长字段截断后照样能记")
files = os.listdir(DEC)
lines = open(os.path.join(DEC, files[0]), encoding="utf-8").read().splitlines()
rows = [json.loads(x) for x in lines]
check(len(files) == 1 and len(rows) == 3, "记录写进当天一个文件，每条一行")
check(rows[0]["chosen"] == "甲" and rows[0]["options"] == ["甲", "乙"] and rows[1]["undo"] == "等用户回来做"
      and len(rows[2]["question"]) == 600, "字段完整，待办默认写「等用户回来做」，超长截到 600 字")

# 改收件地址
NAME = "示例总管"
OLD, NEW, OTHER, THIRD = ("%08d-0000-4000-8000-000000000000" % i for i in range(1, 5))


def session(sid, title, age, before=b"", after=b"", project="p"):
    os.makedirs(os.path.join(PROJ, project), exist_ok=True)
    path = os.path.join(PROJ, project, sid + ".jsonl")
    row = json.dumps({"type": "custom-title", "customTitle": title, "sessionId": sid}, ensure_ascii=False).encode()
    with open(path, "wb") as f:
        f.write(before + row + b"\n" + after)
    at = time.time() - age
    os.utime(path, (at, at))
    return path


def send(tool="mcp__agent-hud__send_message", **inp):
    return run("hook", {"hook_event_name": "PreToolUse", "tool_name": tool, "tool_input": inp})


def moved(result, **want):
    return result[0] == 0 and json.loads(result[1]) == {
        "hookSpecificOutput": {"hookEventName": "PreToolUse", "updatedInput": want}}


state(hosting=False)
session(OLD, NAME, 7200)
session(NEW, NAME, 5)
session(OTHER, "别的对话", 1)
check(send(to=OLD, text="正文") == (0, ""), "没配置名字：不改地址")
with open(REDIR, "w", encoding="utf-8") as f:
    json.dump({"names": [NAME]}, f, ensure_ascii=False)
r = send(to=OLD, text="正文哨兵", require_reply=True, delivery="queue", replaces=["m1"])
check(moved(r, to=NEW, text="正文哨兵", require_reply=True, delivery="queue", replaces=["m1"]),
      "旧编号换成现在用的，其他字段原样，不替用户放行")
check(moved(send(to=NAME, text="x"), to=NEW, text="x"), "收件人直接写名字也认")
log = open(RLOG, encoding="utf-8").read()
check(OLD in log and NEW in log and "正文" not in log and len(log.splitlines()) == 2, "改一次记一行，不记正文")
check(send(to=NEW, text="x") == (0, ""), "本来就是现在用的：不输出")
check(send(to=OTHER, text="x") == (0, "") and send(to="没这个人", text="x") == (0, ""), "别的收件人和找不到的：不输出")
check(send(reply_to="m1", text="x") == (0, "") and send(to=7, text="x") == (0, ""), "没写 to 或类型不对：不输出")
check(send(tool="mcp__other__send_message", to=OLD, text="x") == (0, ""), "别的工具：不输出")
state()
check(moved(send(to=OLD, text="x"), to=NEW, text="x"), "托管中也一样改")
session(THIRD, NAME, 20)
check(send(to=OLD, text="x") == (0, ""), "两个都刚用过，分不清：不输出")
session(THIRD, "改过名了", 0, before=json.dumps({"type": "custom-title", "customTitle": NAME}).encode() + b"\n")
check(moved(send(to=OLD, text="x"), to=NEW, text="x"), "改过名的按最后一个标题算")
session(THIRD, "别的", 0, after=json.dumps({"type": "user", "message": '{"type":"custom-title","customTitle":"%s"}' % NAME},
                                         ensure_ascii=False).encode() + b"\n")
check(moved(send(to=OLD, text="x"), to=NEW, text="x"), "正文里抄的标题记录不算数")
line = b'{"type":"user","text":"' + b"x" * 300000 + b'"}\n'
big = session(NEW, NAME, 5, before=line * 1000, after=line * 20)
t0 = time.time()
ok = moved(send(to=OLD, text="x"), to=NEW, text="x")
used = time.time() - t0
check(ok and used < 2, "300 MB 的记录：标题在尾部 6 MB 处也找得到，用时 %.2f 秒" % used)
os.remove(big)
check(send(to=OLD, text="x") == (0, ""), "只剩旧的那个：不输出")
os.makedirs(os.path.join(PROJ, "p", NEW + ".jsonl"))
check(send(to=OLD, text="x") == (0, ""), "记录文件读不了：不输出")
with open(REDIR, "w") as f:
    f.write("{坏")
check(send(to=OLD, text="x") == (0, ""), "配置坏了：不输出")
print("hook checks: %d passed" % passed)
print("TMP " + tmp)
