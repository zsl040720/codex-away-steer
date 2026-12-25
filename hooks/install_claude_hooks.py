"""把托管联动钩子装进 Claude Code 的用户级设置（~/.claude/settings.json）。

用法：
  python -I hooks/install_claude_hooks.py            安装或更新
  python -I hooks/install_claude_hooks.py --remove   卸载
  python -I hooks/install_claude_hooks.py --redirect 对话名   安装，并打开「改收件地址」（说明见 away_hook.py）

做的事：
  1. 把 away_hook.py 复制到 %LOCALAPPDATA%\\CodexAwaySteer\\hooks\\（和托管工具放一起，不依赖仓库位置）。
  2. 备份 settings.json（同目录 settings.json.away-backup-时间），再追加两条钩子：
     PreToolUse（AskUserQuestion / ExitPlanMode / 开会话卡片）和 UserPromptSubmit。
  只动指向 away_hook.py 的条目，别的钩子原样保留；重复运行不会重复添加。
"""
import datetime
import json
import os
import shutil
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
TARGET_DIR = os.path.join(os.environ["LOCALAPPDATA"], "CodexAwaySteer", "hooks")
TARGET = os.path.join(TARGET_DIR, "away_hook.py")
SETTINGS = os.path.join(os.path.expanduser("~"), ".claude", "settings.json")
REDIRECT = os.path.join(os.environ["LOCALAPPDATA"], "CodexAwaySteer", "hud-redirect.json")
MARK = "away_hook.py"
PRE_MATCHER = "AskUserQuestion|ExitPlanMode|mcp__ccd_session__start_session"


def python_exe():
    exe = sys.executable
    # Windows 应用商店的 python.exe 只是个跳转壳，钩子里不能用它
    if not exe or "WindowsApps" in exe:
        raise SystemExit("请用真正的 Python 运行本脚本（不是 WindowsApps 里的 python.exe）")
    return exe


def ours(group):
    return any(MARK in " ".join([h.get("command", "")] + list(h.get("args") or []))
               for h in group.get("hooks", []))


def main():
    remove = "--remove" in sys.argv
    name = None
    if "--redirect" in sys.argv:
        i = sys.argv.index("--redirect") + 1
        name = sys.argv[i].strip() if i < len(sys.argv) else ""
        if not name or name.startswith("--"):
            raise SystemExit("--redirect 后面要写对话名")
    with open(SETTINGS, encoding="utf-8") as f:
        raw = f.read()
    data = json.loads(raw)
    hooks = data.setdefault("hooks", {})
    for event in ("PreToolUse", "UserPromptSubmit"):
        groups = [g for g in hooks.get(event, []) if not ours(g)]
        hooks[event] = groups
    if not remove:
        os.makedirs(TARGET_DIR, exist_ok=True)
        shutil.copyfile(os.path.join(HERE, "away_hook.py"), TARGET)
        entry = {"type": "command", "command": python_exe(), "args": ["-I", TARGET, "hook"], "timeout": 10}
        if name:
            with open(REDIRECT, "w", encoding="utf-8", newline="\n") as f:
                json.dump({"names": [name]}, f, ensure_ascii=False)
        matcher = PRE_MATCHER + ("|mcp__agent-hud__send_message" if os.path.exists(REDIRECT) else "")
        hooks["PreToolUse"].append({"matcher": matcher, "hooks": [dict(entry)]})
        hooks["UserPromptSubmit"].append({"hooks": [dict(entry)]})
    for event in ("PreToolUse", "UserPromptSubmit"):
        if not hooks[event]:
            del hooks[event]
    # 第一次装之前的原样只备份一次，之后不覆盖；每次改动另存一份带毫秒的备份
    original = SETTINGS + ".away-backup-original"
    if not os.path.exists(original):
        shutil.copyfile(SETTINGS, original)
    backup = SETTINGS + ".away-backup-" + datetime.datetime.now().strftime("%Y%m%d-%H%M%S-%f")
    shutil.copyfile(SETTINGS, backup)
    tmp = SETTINGS + ".away-tmp"
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        json.dump(data, f, ensure_ascii=False, indent=2)
        f.write("\n")
    json.load(open(tmp, encoding="utf-8"))  # 写出来的必须能读回
    os.replace(tmp, SETTINGS)
    print(("已卸载" if remove else "已安装") + "托管联动钩子。装之前的原设置：" + original + "；这次改动前的备份：" + backup)
    if not remove:
        print("钩子脚本：" + TARGET)


if __name__ == "__main__":
    main()
