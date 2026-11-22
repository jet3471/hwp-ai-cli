#!/usr/bin/env python3
"""Check `hwp-ai setup` against a throw-away home folder.

Usage: setup_check.py <bin> <home as the binary sees it> <home on this system> <linux|windows|macos>

HWPAI_SETUP_HOME points every path the wizard touches into the throw-away home,
so the real user profile, registry PATH and Claude Code are never changed.

Release builds print one note on stderr when HWPAI_SETUP_HOME is set; the checks read
stdout and stderr together and only look for the words they need.

This file contains no Korean characters; the one Korean message the setup prints is
written as code points below.
"""
import json
import os
import shutil
import subprocess
import sys
import tomllib

bin_path, home_arg, home, kind = sys.argv[1:5]
bin_path = os.path.abspath(bin_path)
if kind not in ("linux", "windows", "macos"):
    sys.exit("kind must be linux, windows or macos, got: " + kind)
win = kind == "windows"
mac = kind == "macos"
sep = "\\" if win else "/"
errors = []
# macOS opens Terminal.app with zsh; Linux checks use bash.
SHELL_PATH = "/bin/zsh" if mac else "/bin/bash"
RC_NAME = ".zshrc" if mac else ".bashrc"
NOTE = "HWPAI_SETUP_HOME is set"
ANSI = "\x1b["


def j(*parts):
    return os.path.join(home, *parts)


def as_bin(*parts):
    return home_arg.rstrip(sep) + sep + sep.join(parts)


def run(args, stdin_text=None, shell=None):
    env = dict(os.environ)
    env["HWPAI_SETUP_HOME"] = home_arg
    env["HWPAI_LANG"] = "en"
    env["SHELL"] = shell or SHELL_PATH
    if win:
        env["WSLENV"] = "HWPAI_SETUP_HOME:HWPAI_LANG"
    r = subprocess.run([bin_path, "setup", *args], input=stdin_text if stdin_text is not None else "",
                       capture_output=True, text=True, encoding="utf-8", env=env, timeout=300)
    return r.returncode, (r.stdout or "") + (r.stderr or "")


def read(*parts):
    with open(j(*parts), encoding="utf-8") as f:
        return f.read()


def write(text, *parts):
    os.makedirs(os.path.dirname(j(*parts)), exist_ok=True)
    with open(j(*parts), "w", encoding="utf-8", newline="") as f:
        f.write(text)


shutil.rmtree(home, ignore_errors=True)
os.makedirs(j("Documents"))
write('{\n  "mcpServers": {\n    "other": {"command": "x"}\n  }\n}\n', ".cursor", "mcp.json")
write('model = "m"\n\n[mcp_servers.hwp-ai]\ncommand = "old"\n\n[mcp_servers.hwp-ai.env]\nA = "1"\n\n[profiles.p]\nmodel = "n"\n',
      ".codex", "config.toml")
if win:
    write('{"preferences": {"keep": true}}', "AppData", "Local", "Claude-Data", "Claude_test", "claude_desktop_config.json")
    os.makedirs(j("AppData", "Roaming", "Claude"))
    desktop = ("AppData", "Local", "Claude-Data", "Claude_test", "claude_desktop_config.json")
elif mac:
    os.makedirs(j("Library", "Application Support", "Claude"))
    desktop = ("Library", "Application Support", "Claude", "claude_desktop_config.json")
else:
    os.makedirs(j(".config", "Claude"))
    desktop = (".config", "Claude", "claude_desktop_config.json")
docs = as_bin("Documents")

# 1. No input and no --yes: nothing changes.
code, out = run([])
if code != 0 or "Nothing was changed" not in out or os.path.exists(j(".local")) or os.path.exists(j("AppData", "Local", "Programs")):
    errors.append(f"setup without input changed something or failed (exit {code}): {out}")

# 1b. Korean messages come from the embedded resource.
env_ko = {**os.environ, "HWPAI_SETUP_HOME": home_arg, "HWPAI_LANG": "ko", "WSLENV": "HWPAI_SETUP_HOME:HWPAI_LANG"}
r = subprocess.run([bin_path, "setup"], input="", capture_output=True, text=True, encoding="utf-8", env=env_ko, timeout=300)
# "Nothing was changed" in Korean, spelled with code points so this file holds no Korean characters.
KO_NOTHING_CHANGED = "".join(chr(c) if c != 0x20 else " " for c in (
    0xC544, 0xBB34, 0xAC83, 0xB3C4, 0x20, 0xBC14, 0xAFB8, 0xC9C0, 0x20, 0xC54A, 0xC558, 0xC2B5, 0xB2C8, 0xB2E4))
if KO_NOTHING_CHANGED not in r.stdout:
    errors.append(f"Korean setup messages missing: {r.stdout}")

# 1c. No argument and no terminal (pipes, an agent, CI): print the help, never the wizard (BUG-01).
# TERM_PROGRAM is unset and also set to a value other than Apple_Terminal, the way a macOS shell
# outside Terminal.app (iTerm, VS Code, ssh) looks.
for term in (None, "xterm-256color", "vscode", "Apple_Terminal"):
    env_help = {**os.environ, "HWPAI_SETUP_HOME": home_arg, "HWPAI_LANG": "en"}
    env_help.pop("CI", None)
    if term is None:
        env_help.pop("TERM_PROGRAM", None)
    else:
        env_help["TERM_PROGRAM"] = term
    if win:
        env_help["WSLENV"] = "HWPAI_SETUP_HOME:HWPAI_LANG:TERM_PROGRAM"
    r = subprocess.run([bin_path], input="", capture_output=True, text=True, encoding="utf-8", env=env_help,
                       timeout=60, cwd=home)
    shown = (r.stdout or "") + (r.stderr or "")
    if r.returncode != 0 or "Usage:" not in r.stdout or "hwp-ai create" not in r.stdout \
            or "Nothing was changed" in shown or "Press Enter" in shown:
        errors.append(f"no-argument run (TERM_PROGRAM={term!r}) did not print the help (exit {r.returncode}): {shown[:400]}")
    if ANSI in shown:
        errors.append(f"no-argument run (TERM_PROGRAM={term!r}) wrote terminal control sequences: {shown[:200]!r}")
    if os.path.exists(j(".local")) or os.path.exists(j(RC_NAME)):
        errors.append(f"no-argument run (TERM_PROGRAM={term!r}) changed the home folder")

# 2. --yes installs, sets PATH (Linux and macOS) and registers every app found.
code, out = run(["--yes"])
if code != 0:
    errors.append(f"setup --yes exit {code}: {out}")
if out.count(NOTE) != 1:
    errors.append(f"setup --yes should print the HWPAI_SETUP_HOME note exactly once: {out}")
if ANSI in out:
    errors.append(f"setup --yes output has terminal control sequences although it is not a terminal: {out!r}")
installed = j("AppData", "Local", "Programs", "hwp-ai", "hwp-ai.exe") if win else j(".local", "bin", "hwp-ai")
if not os.path.isfile(installed) or (not win and not os.access(installed, os.X_OK)):
    errors.append(f"binary not installed at {installed}")
exe = as_bin("AppData", "Local", "Programs", "hwp-ai", "hwp-ai.exe") if win else as_bin(".local", "bin", "hwp-ai")
want = {"command": exe, "args": ["mcp", "--root", docs]}

cursor = json.loads(read(".cursor", "mcp.json"))
if cursor.get("mcpServers", {}).get("hwp-ai") != want or "other" not in cursor.get("mcpServers", {}):
    errors.append(f"Cursor mcp.json wrong: {cursor}")
dj = json.loads(read(*desktop))
if dj.get("mcpServers", {}).get("hwp-ai") != want or dj.get("preferences") != ({"keep": True} if win else None):
    errors.append(f"Claude Desktop config wrong: {dj}")
if win and os.path.exists(j("AppData", "Roaming", "Claude", "claude_desktop_config.json")):
    errors.append("Claude Desktop config also written to Roaming although Claude-Data has one")
codex_text = read(".codex", "config.toml")
codex = tomllib.loads(codex_text)
if codex.get("mcp_servers", {}).get("hwp-ai") != want or codex.get("model") != "m" or codex.get("profiles", {}).get("p", {}).get("model") != "n":
    errors.append(f"Codex config wrong: {codex_text}")
if not win:
    rc = read(RC_NAME)
    if rc.count("export PATH=") != 1 or j(".local", "bin") not in rc:
        errors.append(f"{RC_NAME} PATH line wrong: {rc}")
    # Only the shell's own file is written (zsh on macOS, bash elsewhere), never the other one.
    other_rc = [".bashrc", ".bash_profile"] if mac else [".zshrc", ".bash_profile"]
    for name in other_rc:
        if os.path.exists(j(name)):
            errors.append(f"{name} was written although SHELL is {SHELL_PATH}")
if mac and (os.path.getsize(installed) == 0 or not os.access(installed, os.X_OK)):
    errors.append(f"macOS install {installed} is empty or not executable")
for word in ["Claude Desktop", "Cursor", "Codex", "Not installed: Claude Code", "fully closed and opened again", "Say this to your AI app"]:
    if word not in out:
        errors.append(f"summary lacks '{word}': {out}")
# a sample report for the first try is written into the document folder (and the try is not sent: --yes)
sample = j("Documents", "report.hwpx")
if not os.path.isfile(sample) or "Trying it once" in out:
    errors.append(f"sample report missing at {sample} or an automatic try was sent under --yes: {out}")
else:
    r = subprocess.run([bin_path, "read", as_bin("Documents", "report.hwpx"), "--json"], capture_output=True, text=True, encoding="utf-8", timeout=120)
    if "Weekly report" not in r.stdout:
        errors.append(f"sample report has no text: {r.stdout[:300]}")

# 3. A second run changes nothing.
before = {p: read(*p) for p in [(".cursor", "mcp.json"), (".codex", "config.toml"), desktop] + ([] if win else [(RC_NAME,)])}
code, out = run(["--yes"])
after = {p: read(*p) for p in before}
if code != 0 or before != after:
    errors.append(f"second setup run changed files or failed (exit {code}): {out}")

# 3b. The installed copy recognises itself and does not copy again.
if win:
    os.chmod(installed, 0o755)  # a file written by a Windows process into the Linux file system has no x bit
r = subprocess.run([installed, "setup", "--yes", "--no-path", "--no-apps"], input="", capture_output=True, text=True, encoding="utf-8",
                   env={**os.environ, "HWPAI_SETUP_HOME": home_arg, "HWPAI_LANG": "en", "WSLENV": "HWPAI_SETUP_HOME:HWPAI_LANG"}, timeout=300)
if r.returncode != 0 or "already installed" not in r.stdout:
    errors.append(f"installed copy did not recognise itself (exit {r.returncode}): {r.stdout}{r.stderr}")

# 4. A JSON file with comments is left alone and reported as a failure.
bad = '{\n  // comment\n  "mcpServers": {}\n}\n'
write(bad, ".cursor", "mcp.json")
code, out = run(["--yes"])
if code != 3 or "[FAIL] MCP Cursor" not in out or read(".cursor", "mcp.json") != bad:
    errors.append(f"commented mcp.json not refused (exit {code}): {out}")

# 5. A missing --root folder fails.
code, out = run(["--yes", "--root", as_bin("nope")])
if code != 3 or "Folder not found" not in out:
    errors.append(f"missing --root not refused (exit {code}): {out}")

# 5b. --no-root registers the server without a folder limit, in every app.
code, out = run(["--yes", "--no-path", "--no-root"])
nolimit = {"command": exe, "args": ["mcp"]}
if code != 3 or json.loads(read(*desktop)).get("mcpServers", {}).get("hwp-ai") != nolimit \
        or tomllib.loads(read(".codex", "config.toml")).get("mcp_servers", {}).get("hwp-ai") != nolimit or "any folder (no limit)" not in out:
    errors.append(f"--no-root did not register without a limit (exit {code}): {out}")
code, out = run(["--yes", "--root", docs, "--no-root"])
if code != 1 or "cannot be used together" not in out:
    errors.append(f"--root with --no-root not refused (exit {code}): {out}")

# 6. Unknown option.
code, out = run(["--bogus"])
if code != 1 or "E_INVALID_OPTION" not in out:
    errors.append(f"unknown option not refused (exit {code}): {out}")

# 7. macOS only: a bash user (Terminal.app starts login shells) gets .bash_profile, not .bashrc.
if mac:
    for name in (".zshrc", ".bash_profile", ".bash_login", ".profile", ".bashrc"):
        if os.path.exists(j(name)):
            os.remove(j(name))
    code, out = run(["--yes", "--no-apps"], shell="/bin/bash")
    if code != 0:
        errors.append(f"macOS bash setup exit {code}: {out}")
    elif not os.path.isfile(j(".bash_profile")) or read(".bash_profile").count("export PATH=") != 1 \
            or j(".local", "bin") not in read(".bash_profile") or os.path.exists(j(".bashrc")):
        errors.append(f"macOS bash user: PATH line not in .bash_profile only: {out}")
    # An existing .profile is used when there is no .bash_profile or .bash_login.
    os.remove(j(".bash_profile"))
    write("# my profile\n", ".profile")
    code, out = run(["--yes", "--no-apps"], shell="/bin/bash")
    if code != 0 or read(".profile").count("export PATH=") != 1 or os.path.exists(j(".bash_profile")):
        errors.append(f"macOS bash user with .profile: PATH line not appended to .profile (exit {code}): {out}")
    # No SHELL at all on macOS means zsh.
    os.remove(j(".profile"))
    env_noshell = {k: v for k, v in os.environ.items() if k != "SHELL"}
    env_noshell.update({"HWPAI_SETUP_HOME": home_arg, "HWPAI_LANG": "en"})
    r = subprocess.run([bin_path, "setup", "--yes", "--no-apps"], input="", capture_output=True, text=True,
                       encoding="utf-8", env=env_noshell, timeout=300)
    if r.returncode != 0 or not os.path.isfile(j(".zshrc")) or read(".zshrc").count("export PATH=") != 1:
        errors.append(f"macOS without SHELL should use .zshrc (exit {r.returncode}): {r.stdout}{r.stderr}")

shutil.rmtree(home, ignore_errors=True)
if errors:
    print("\n".join(errors))
    sys.exit(1)
