"""给 Codex 装「改收件地址」钩子（说明见 away_hook.py），只管 Agent HUD 的 send_message。

用法：
  python -I hooks/install_codex_hooks.py 对话名           安装或更新；名字加进 hud-redirect.json，已有的保留
  python -I hooks/install_codex_hooks.py --remove         卸载（只去掉 Codex 这一条）
  加 --home 目录                                          指定 Codex 配置目录，默认 CODEX_HOME 或 ~/.codex

只在 hooks.json 的 PreToolUse 末尾加一条，别的钩子和顺序都不动；改之前备份 hooks.json 和 config.toml。
装好后要用户自己在 Codex 里输入 /hooks，看过并信任这一条，它才会运行。本脚本不碰信任记录。
"""
import datetime
import json
import os
import shutil
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.join(os.environ["LOCALAPPDATA"], "CodexAwaySteer")
TARGET = os.path.join(ROOT, "hooks", "away_hook.py")
REDIRECT = os.path.join(ROOT, "hud-redirect.json")
MATCHER = "^mcp__agent[-_]hud__send_message$"


def ours(group):
    return any("away_hook.py" in str(h.get("command")) for h in group.get("hooks", []))


def command():
    exe = sys.executable
    if not exe or "WindowsApps" in exe:
        raise SystemExit("请用真正的 Python 运行本脚本（不是 WindowsApps 里的 python.exe）")
    a, b = exe.replace("\\", "/"), TARGET.replace("\\", "/")
    # Codex 在 Windows 上用 PowerShell 跑钩子：带引号开头要加 &。
    # 退出码 2 会被当成「拦截」，而 Python 找不到脚本时正好返回 2，所以固定返回 0。
    line = "%s -I %s codex" % (a, b) if " " not in a + b else '& "%s" -I "%s" codex' % (a, b)
    return line + "; exit 0"


def write(path, data):
    tmp = path + ".away-tmp"
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        json.dump(data, f, ensure_ascii=False, indent=2)
        f.write("\n")
    with open(tmp, encoding="utf-8") as f:
        json.load(f)  # 写出来的必须能读回
    os.replace(tmp, path)


def main():
    args = sys.argv[1:]
    home = os.environ.get("CODEX_HOME") or os.path.join(os.path.expanduser("~"), ".codex")
    if "--home" in args:
        i = args.index("--home")
        if i + 1 >= len(args):
            raise SystemExit("--home 后面要写目录")
        home = args[i + 1]
        del args[i:i + 2]
    remove = args == ["--remove"]
    if not remove and (len(args) != 1 or not args[0].strip() or args[0].startswith("--")):
        raise SystemExit(__doc__)
    if not os.path.isdir(home):
        raise SystemExit("没有这个目录：" + home)
    path = os.path.join(home, "hooks.json")
    data = {}
    if os.path.exists(path):
        with open(path, encoding="utf-8-sig") as f:
            data = json.load(f)
    hooks = data.setdefault("hooks", {})
    groups = [g for g in hooks.get("PreToolUse", []) if not ours(g)]
    if not remove:
        entry = {"type": "command", "command": command(), "timeout": 10}
        groups.append({"matcher": MATCHER, "hooks": [entry]})  # 放最后：信任记录按位置认，插前面会打乱别人的
    if groups:
        hooks["PreToolUse"] = groups
    else:
        hooks.pop("PreToolUse", None)

    stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S-%f")
    for name in ("hooks.json", "config.toml"):
        f = os.path.join(home, name)
        if os.path.exists(f):
            shutil.copyfile(f, f + ".away-backup-" + stamp)
    if not remove:
        names = []
        if os.path.exists(REDIRECT):
            with open(REDIRECT, encoding="utf-8-sig") as f:
                names = json.load(f)["names"]
        if args[0].strip() not in names:
            write(REDIRECT, {"names": names + [args[0].strip()]})
        os.makedirs(os.path.dirname(TARGET), exist_ok=True)
        shutil.copyfile(os.path.join(HERE, "away_hook.py"), TARGET)
    write(path, data)
    print(("已卸载：" if remove else "已安装：") + path + "；备份后缀 .away-backup-" + stamp)
    if not remove:
        print("还差一步：请用户在 Codex 里输入 /hooks，看过后信任 PreToolUse 里指向 away_hook.py 的那一条。")


if __name__ == "__main__":
    main()
