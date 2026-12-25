# -*- coding: utf-8 -*-
"""等待脚本的检查：只用临时文件。"""
import json, os, subprocess, sys, tempfile, time

here = os.path.dirname(os.path.abspath(__file__))
script = os.path.join(here, "..", "scripts", "wait_presence.py")
sys.stdout.reconfigure(encoding="utf-8")
passed = 0


def check(ok, label):
    global passed
    if not ok:
        print("FAIL " + label)
        sys.exit(1)
    passed += 1


with tempfile.TemporaryDirectory(prefix="away-presence-") as tmp:
    path = os.path.join(tmp, "state.json")
    A, B = "2026-01-01T23:10:00", "2026-01-02T23:10:00"
    last = {"id": A, "from": A, "to": "2026-01-02T07:30:00"}

    def put(presence=None, sleep=None, last=None, beat=0):
        d = {"hosting": False, "heartbeat": int((time.time() + beat) * 1000)}
        if presence: d["presence"] = presence
        if sleep: d["sleep"] = {"id": sleep, "from": sleep}
        if last: d["lastSleep"] = last
        with open(path + ".tmp", "w", encoding="utf-8") as f: json.dump(d, f)
        for _ in range(50):
            try: os.replace(path + ".tmp", path); return
            except PermissionError: time.sleep(0.01)

    def start(handled=""):
        cmd = [sys.executable, "-I", script, "--state", path, "--every", "0.05"]
        return subprocess.Popen(cmd + (["--handled", handled] if handled else []), stdout=subprocess.PIPE, encoding="utf-8")

    def end(p):
        try: return p.communicate(timeout=8)[0]
        except subprocess.TimeoutExpired: p.kill(); return "超时"

    def quiet(p, change=None):
        time.sleep(0.6)
        if change: change(); time.sleep(0.6)
        alive = p.poll() is None
        p.kill(); p.communicate()
        return alive

    check(quiet(start(), lambda: put("here")), "没有文件时等着，不出错")
    check(quiet(start(), lambda: put("away")), "白天走开不报")
    put("away"); p = start(); time.sleep(0.6); put("asleep", A); out = end(p)
    check("新状态：睡了" in out and "处理标记：%s/asleep" % A in out and "结束：还没结束" in out, "睡了就报")
    check(quiet(start(A + "/asleep")), "报过的不再报")
    p = start(A + "/asleep"); time.sleep(0.6); put("here", A)
    check("暂时回来了" in end(p), "夜里解锁先报停手")
    put("asleep", A); check("新状态：睡了" in end(start(A + "/paused")), "又睡着再报")
    put("here", None, last); out = end(start(A + "/asleep"))
    check("旧状态：睡了" in out and "新状态：醒了" in out and "结束：2026-01-02T07:30:00" in out, "漏掉的醒了，一启动就报")
    check(quiet(start(A + "/awake")) and quiet(start()), "醒了报过、或头一次启动，都不重复报旧的")
    put("asleep", B, last); out = end(start(A + "/asleep"))
    check("处理标记：%s/asleep" % B in out and "上一觉：" + A in out, "隔了一天才启动，报新的一觉，也带上一觉")
    put("asleep", B, last, -60); check("(lost)" in end(start(B + "/asleep")).replace("（", "(").replace("）", ")"), "心跳断了只叫停手")
    put(); check("/lost" in end(start(B + "/asleep")), "功能关了也叫停手")
    put("here", B); check(quiet(start()), "没报过睡了就不报停手")
    with open(path, "w") as f: f.write("{坏")
    p = start(B + "/asleep"); time.sleep(0.5); put("here", None, last)
    check("新状态：醒了" in end(p), "写到一半的文件跳过，下次再读")
    bad = subprocess.run([sys.executable, "-I", script, "--handled", "乱写"], capture_output=True)
    check(bad.returncode == 2, "标记写错直接报错，不会一直等")
print("presence checks: %d passed" % passed)
