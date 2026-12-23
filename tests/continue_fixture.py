"""仅在 run-sim 本轮目录建立合成 Codex 数据，不查找用户目录。"""
import datetime
import json
import pathlib
import sqlite3
import sys
import time
import uuid

root = pathlib.Path(sys.argv[1]).resolve()
root.mkdir(parents=True, exist_ok=False)
now = int(time.time())
stamp = datetime.datetime.fromtimestamp(now - 21, datetime.timezone.utc).isoformat()

def key(i):
    return str(uuid.UUID(int=i))

def event(kind, name, **args):
    return json.dumps(dict(timestamp=stamp, type=kind, payload=dict(type=name, **args))) + "\n"

with sqlite3.connect(root / "state_5.sqlite") as db:
    db.execute("""CREATE TABLE threads (id TEXT, name TEXT, rollout_path TEXT, reasoning_effort TEXT, model TEXT,
                archived INTEGER, agent_path TEXT, agent_role TEXT, source TEXT, updated_at_ms INTEGER, updated_at INTEGER)""")
    db.execute("CREATE TABLE thread_spawn_edges(child_thread_id TEXT)")
    for i in range(1, 25):
        path = root / f"mock-{i}.jsonl"
        path.write_text(event("event_msg", "task_started", turn_id=key(i + 100)) +
                        event("response_item", "message", role="user", content="MOCK_PAYLOAD") +
                        event("event_msg", "token_count", rate_limits={"primary": {"used_percent": 12}}),
                        encoding="utf-8")
        updated = now - (100000 if i in (1, 24) else i)
        db.execute("INSERT INTO threads VALUES (?,?,?,?,?,?,?,?,?,?,?)", (
            key(i), "对话" + str(10 if i == 24 else i), ("\\\\?\\" if i == 1 else "") + str(path),  # 真实库里新旧两种路径写法都有
            "persistent" if i < 10 else None,
            "another" if i == 9 else "gpt-6.3-astra", int(i == 5), "/child" if i == 6 else None, None,
            "subagent" if i == 7 else "vscode", updated * 1000, updated))
    db.execute("INSERT INTO thread_spawn_edges VALUES (?)", (key(8),))

with sqlite3.connect(root / "thread_history_1.sqlite") as db:
    db.execute("""CREATE TABLE thread_turns(thread_id TEXT,turn_id TEXT,status TEXT,
                rollout_ordinal INTEGER,error_json TEXT,completed_at INTEGER)""")
    for i in range(1,25):
        error = {2:"serverOverloaded",3:"usageLimitExceeded",4:{"responseStreamDisconnected":{"httpStatusCode":None}},
                 9:"contentPolicyViolation",10:"unknown",11:"unauthorized"}.get(i)
        db.execute("INSERT INTO thread_turns VALUES (?,?,?,?,?,?)", (key(i),key(i+100),
                   "failed" if error else "inProgress",2,json.dumps({"codexErrorInfo":error,"message":"MOCK_PAYLOAD"}),now))
    db.execute("INSERT INTO thread_turns VALUES (?,?,?,?,?,?)", (key(1),"old","completed",1,None,now))

with sqlite3.connect(root / "logs_2.sqlite") as db:
    db.execute("CREATE TABLE logs(id INTEGER,thread_id TEXT,target TEXT,feedback_log_body TEXT,ts INTEGER)")
    # 对话12：五分钟前重试过，之后又有进度，属于过时的繁忙记录
    for i, thread, turn, delay, ts in [(1,1,101,"20s",now-20),(2,1,101,"368s",now-20),(3,1,102,"500ms",now-20),(4,12,112,"368s",now-300)]:
        db.execute("INSERT INTO logs VALUES (?,?,?,?,?)", (i,key(thread),"codex_core::responses_retry",
                   f'turn_id={key(turn)} error_kind="server_overloaded" delay={delay} retries=1', ts))
    # 对话13：最后一条记录之后开始压缩；对话14：压缩早已结束，之后又有进度
    for i, thread, ts in [(5,13,now-15),(6,14,now-300)]:
        db.execute("INSERT INTO logs VALUES (?,?,?,?,?)", (i,key(thread),"codex_core::compact_remote_v2::attempt","MOCK_PAYLOAD",ts))
