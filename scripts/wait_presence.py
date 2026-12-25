# -*- coding: utf-8 -*-
"""等「睡了 / 醒了」有变化，打印一次就退出。只读 state.json，不改任何东西。

用法：python wait_presence.py [--handled 上次打印的「处理标记」] [--state 文件] [--every 秒]
只报和睡觉有关的变化，白天走开、回来不报：
  asleep 睡了    paused 夜里解锁了（还没确认醒，先停手）    awake 醒了（有起止时间，可以汇总）
  lost   心跳断了或功能关了，按「在」处理：停手，不要汇总
传了 --handled，启动时发现已经和它不一样，马上报出来；不传就从现在的状态开始等。
"""
import argparse, json, os, sys, time

STALE = 30.0
NAMES = {"asleep": "睡了", "paused": "暂时回来了", "awake": "醒了", "lost": "不确定（按在处理）", "none": "没有记录"}


def read(path):
    """读到的内容；正在被替换、暂时读不了时返回 None。"""
    try:
        with open(path, encoding="utf-8") as f:
            d = json.load(f)
        return d if isinstance(d, dict) else {}
    except FileNotFoundError:
        return {}
    except (OSError, ValueError):
        return None


def part(d, name):
    x = d.get(name)
    return x if isinstance(x, dict) else {}


def judge(d, now):
    """现在是哪一觉的哪一步：(编号, 种类)。"""
    now_id, last = part(d, "sleep").get("id"), part(d, "lastSleep")
    if now_id:
        if d.get("presence") != "asleep":
            return now_id, "paused"
        try:
            fresh = abs(now - float(d.get("heartbeat", 0)) / 1000.0) <= STALE
        except (TypeError, ValueError):
            fresh = False
        return now_id, "asleep" if fresh else "lost"
    if last.get("id") and last.get("to"):
        return last["id"], "awake"
    return "", "none"


def step(prev, cur):
    """从 prev 到 cur 要不要报，报成什么。"""
    if cur == prev:
        return None
    if cur[1] == "none":  # 记录没了：原来睡着的要收回，别的没什么可报
        return (prev[0], "lost") if prev[1] in ("asleep", "paused") else None
    if cur[1] == "paused" and prev != (cur[0], "asleep") and prev != (cur[0], "lost"):
        return None  # 没报过睡了，就不用报「先停手」
    return cur


def main():
    ap = argparse.ArgumentParser()
    root = os.path.join(os.environ.get("LOCALAPPDATA", ""), "CodexAwaySteer")
    ap.add_argument("--state", default=os.path.join(root, "state.json"))
    ap.add_argument("--handled", default="")
    ap.add_argument("--every", type=float, default=3.0)
    a = ap.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    prev = None
    if a.handled:
        i, _, k = a.handled.rpartition("/")
        if k not in NAMES:
            ap.error("--handled 要用上次打印的处理标记")
        prev = (i, k)
    bad = 0
    while True:
        d = read(a.state)
        bad = bad + 1 if d is None else 0
        if d is not None or bad * a.every > STALE:
            d = d or {}
            cur = judge(d, time.time())
            if prev is None:
                prev = cur
            new = step(prev, cur)
            if new:
                s, last = part(d, "sleep"), part(d, "lastSleep")
                x = s if s.get("id") == new[0] else last if last.get("id") == new[0] else {}
                print("旧状态：%s\n新状态：%s（%s）\n编号：%s\n开始：%s\n结束：%s" % (
                    NAMES[prev[1]], NAMES[new[1]], new[1], new[0], x.get("from", "不知道"), x.get("to", "还没结束")))
                if new[1] != "awake" and last.get("to") and last.get("id") != new[0]:
                    print("上一觉：%s 到 %s" % (last.get("from"), last["to"]))
                print("处理标记：%s/%s" % new, flush=True)
                return 0
        time.sleep(max(0.05, a.every))


if __name__ == "__main__":
    sys.exit(main())
