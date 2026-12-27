"""给 DeepSeek Harness 装托管联动插件（说明见 dsh/away-steer.mjs）。

用法：
  python -I hooks/install_dsh.py                安装或更新
  python -I hooks/install_dsh.py 对话名         同时打开「往旧编号发消息时提醒」（名字加进 hud-redirect.json）
  python -I hooks/install_dsh.py --remove       卸载
  加 --home 目录                                指定 DSH 目录，默认 DSH_HOME 或 ~/.dsh

只在 cordis.patch.yml 末尾加一段带标记的配置，别的行一个字不动，改之前备份。重开 DSH 后生效。
"""
import datetime
import json
import os
import shutil
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.join(os.environ["LOCALAPPDATA"], "CodexAwaySteer")
FOLDER = os.path.join(ROOT, "dsh")
REDIRECT = os.path.join(ROOT, "hud-redirect.json")
FILES = (os.path.join(HERE, "..", "dsh", "away-steer.mjs"), os.path.join(HERE, "away_hook.py"))
BEGIN, END = "# >>> away-steer", "# <<< away-steer"


def without(text):
    """去掉我们那一段。标记不成对就不动，交给人看。"""
    if text.count(BEGIN) != text.count(END) or text.count(BEGIN) > 1:
        raise SystemExit("cordis.patch.yml 里 away-steer 的标记不完整，请先手动看一下，没有改动")
    if BEGIN not in text:
        return text
    a, b = text.index(BEGIN), text.index(END)
    if b < a:
        raise SystemExit("cordis.patch.yml 里 away-steer 的标记顺序不对，没有改动")
    return text[:a] + text[b + len(END):].lstrip("\r\n")


def write(path, text):
    tmp = path + ".away-tmp"
    with open(tmp, "w", encoding="utf-8", newline="") as f:
        f.write(text)
    os.replace(tmp, path)


def main():
    args = sys.argv[1:]
    home = os.environ.get("DSH_HOME") or os.path.join(os.path.expanduser("~"), ".dsh")
    if "--home" in args:
        i = args.index("--home")
        if i + 1 >= len(args):
            raise SystemExit("--home 后面要写目录")
        home = args[i + 1]
        del args[i:i + 2]
    remove = args == ["--remove"]
    if not remove and (len(args) > 1 or any(not a.strip() or a.startswith("--") for a in args)):
        raise SystemExit(__doc__)
    if not os.path.isdir(home):
        raise SystemExit("没找到 DSH 目录：" + home)
    path = os.path.join(home, "cordis.patch.yml")
    old = ""
    if os.path.exists(path):
        with open(path, encoding="utf-8", newline="") as f:
            old = f.read()
    new = without(old)
    if not remove:
        exe = sys.executable
        if not exe or "WindowsApps" in exe:
            raise SystemExit("请用真正的 Python 运行本脚本（不是 WindowsApps 里的 python.exe）")
        if new.strip() in ("[]", "{}"):
            raise SystemExit("cordis.patch.yml 是空列表写法，请先删掉那一行再装，没有改动")
        os.makedirs(FOLDER, exist_ok=True)
        for f in FILES:
            shutil.copyfile(f, os.path.join(FOLDER, os.path.basename(f)))
        nl = "\r\n" if "\r\n" in new else "\n"
        q = json.dumps  # YAML 的双引号写法和 JSON 一致
        block = [BEGIN + "（托管小工具；卸载：hooks/install_dsh.py --remove）", "- insert:", "    - id: away-steer",
                 "      name: " + q(os.path.join(FOLDER, "away-steer.mjs"), ensure_ascii=False), "      config:",
                 "        python: " + q(exe, ensure_ascii=False),
                 "        script: " + q(os.path.join(FOLDER, "away_hook.py"), ensure_ascii=False), END, ""]
        new = new + (nl if new and not new.endswith("\n") else "") + nl.join(block)
    if new != old:
        if old:
            backup = "%s.away-backup-%s" % (path, datetime.datetime.now().strftime("%Y%m%d-%H%M%S-%f"))
            shutil.copy2(path, backup)
            print("已备份：" + backup)
        write(path, new)
    if args and not remove:
        names = []
        if os.path.exists(REDIRECT):
            with open(REDIRECT, encoding="utf-8-sig") as f:
                names = json.load(f)["names"]
        if args[0] not in names:
            write(REDIRECT, json.dumps({"names": names + [args[0]]}, ensure_ascii=False, indent=2) + "\n")
    print("已卸载，重开 DSH 后生效。" if remove else "已安装，重开 DSH 后生效。")


if __name__ == "__main__":
    main()
