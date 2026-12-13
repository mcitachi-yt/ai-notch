"""
Bridge that gives the GhostyNav notch assistant the desktop tools of JARVIS
(Mark-LVIII): browser control, pointer/keyboard control, files, windows,
settings, brightness/volume details and the system toggles.

GhostyNav starts this script once per request and speaks to it over one JSON
line on stdin, one JSON line on stdout:

    {"cmd": "manifest"}
        -> {"ok": true, "tools": [{"name": ..., "description": ..., "parameters": ...}]}

    {"cmd": "call", "tool": "browser_control", "parameters": {"action": "go_to", ...}}
        -> {"ok": true, "text": "..."}

Nothing is imported from JARVIS until a command arrives, and nothing from JARVIS
is ever imported into the notch process. The tool files stay untouched; this
script only reads them, so JARVIS keeps working exactly as before.

Run by path, never imported by GhostyNav itself.
"""

import json
import os
import re
import sys
import traceback
from pathlib import Path

# Where the JARVIS tools live. GHOSTYNAV_JARVIS_ROOT wins so a moved copy needs
# no edit. Otherwise the copy bundled next to this script (jarvis\, shipped with
# the app) is used, and a Mark-LVIII checkout in Downloads only as a fallback.
_SCRIPT_DIR = Path(__file__).resolve().parent
_BUNDLED_ROOT = _SCRIPT_DIR / "jarvis"
_CHECKOUT_ROOT = Path(os.environ.get("USERPROFILE", str(Path.home()))) / "Downloads" / "Mark-LVIII-main" / "Mark-LVIII-main"
_DEFAULT_ROOT = next((p for p in (_BUNDLED_ROOT, _CHECKOUT_ROOT) if (p / "actions").is_dir()), _CHECKOUT_ROOT)
MARK_ROOT = Path(os.environ.get("GHOSTYNAV_JARVIS_ROOT", str(_DEFAULT_ROOT)))

# Only the tools the notch cannot already do itself. open_app, web_search,
# youtube_video, routines and reminder are excluded because the notch has its
# own native versions and duplicate declarations make the model pick wrongly.
# send_message and video_player stay with JARVIS: both finish their work on a
# daemon thread or on JARVIS's own display, neither of which exists in this
# one-request process, so from here they would report a success that never
# happened.
_ALLOWED = {
    "browser_control",
    "computer_control",
    "computer_settings",
    "desktop_control",
    "window_control",
    "file_controller",
    "file_processor",
    "weather_report",
    "flight_finder",
    "game_updater",
    "system_toggles",
}

# Parameters a one-shot process cannot honour: game_updater's shutdown watcher
# is a daemon thread that dies when this process exits.
_PARAM_STRIP = {"game_updater": {"shutdown_when_done"}}

# Declaration keys Gemini does not accept must not reach the API.
_META = ("behavior", "scheduling", "tier", "brief")

# Irreversible, whole-machine actions are not handed to a voice agent that may
# mishear. The notch's own 'power' covers lock and sleep.
_DENIED_ACTIONS = {"computer_settings": {"restart", "shutdown"}}


class _QuietPlayer:
    """Stands in for JarvisUI. Tools may log to it; the notch shows its own line."""

    def __getattr__(self, _name):
        return lambda *args, **kwargs: None


def _lower_types(node):
    """Gemini wants JSON names: 'OBJECT' -> 'object', recursively."""
    if isinstance(node, dict):
        return {k: (v.lower() if k == "type" and isinstance(v, str) else _lower_types(v))
                for k, v in node.items()}
    if isinstance(node, list):
        return [_lower_types(v) for v in node]
    return node


def _set_path():
    root = str(MARK_ROOT)
    if root not in sys.path:
        sys.path.insert(0, root)


def _discover():
    """Returns (actions, plugins) registries. Imports JARVIS tool files only now."""
    _set_path()
    from core.action_loader import discover_actions
    from core.plugin_loader import discover_plugins

    actions = discover_actions(MARK_ROOT / "actions", set(), logger=lambda _s: None)
    plugins = discover_plugins(MARK_ROOT / "plugins", set(), logger=lambda _s: None)
    return actions, plugins


def _declarations(registry):
    out = []
    for decl in registry.get_tool_declarations():
        if not isinstance(decl, dict):
            continue
        name = decl.get("name")
        if not isinstance(name, str) or name not in _ALLOWED:
            continue
        clean = {k: v for k, v in decl.items() if k not in _META}
        if not clean.get("description"):
            continue
        # JARVIS points long page jobs at its screen_agent plugin, which this
        # checkout does not ship. Point the notch at steps that do exist.
        clean["description"] = re.sub(
            r"For a job on a page that takes several steps.*?that it actually worked\.\s*",
            "For a job on a page that takes several steps, call this tool once per step and check each result. ",
            str(clean["description"]), flags=re.S)
        clean["parameters"] = _lower_types(clean.get("parameters") or {"type": "object", "properties": {}})
        properties = clean["parameters"].get("properties")
        if isinstance(properties, dict):
            for key in _PARAM_STRIP.get(name, ()):
                properties.pop(key, None)
        if name == "computer_settings":
            action = (clean["parameters"].get("properties") or {}).get("action")
            if isinstance(action, dict) and isinstance(action.get("description"), str):
                action["description"] = action["description"].replace(" | restart | shutdown", "")
        out.append(clean)
    return out


def manifest():
    actions, plugins = _discover()
    tools = _declarations(actions) + _declarations(plugins)
    tools.sort(key=lambda t: t["name"])
    return {"ok": True, "tools": tools}


def call(tool: str, parameters: dict):
    if tool not in _ALLOWED:
        return {"ok": False, "error": f"'{tool}' is not exposed to the notch."}
    action = str(parameters.get("action", "")).lower()
    if action in _DENIED_ACTIONS.get(tool, ()):
        return {"ok": False, "error": f"'{action}' is not available from the notch."}
    stripped = _PARAM_STRIP.get(tool, ())
    if stripped:
        parameters = {k: v for k, v in parameters.items() if k not in stripped}
    actions, plugins = _discover()
    player = _QuietPlayer()
    if actions.has(tool):
        text = actions.run(tool, parameters, ctx={"player": player, "speak": lambda *a, **k: None})
    elif plugins.has(tool):
        text = plugins.run(tool, parameters, player=player)
    else:
        return {"ok": False, "error": f"'{tool}' was not found in JARVIS."}
    return {"ok": True, "text": str(text)}


def main() -> int:
    # Windows pipes are not UTF-8 by default; the notch reads UTF-8.
    try:
        sys.stdout.reconfigure(encoding="utf-8")
        sys.stdin.reconfigure(encoding="utf-8")
    except Exception:
        pass

    line = sys.stdin.readline()
    if not line.strip():
        print(json.dumps({"ok": False, "error": "No command on stdin."}))
        return 0

    try:
        request = json.loads(line)
        cmd = request.get("cmd")
        if cmd == "manifest":
            reply = manifest()
        elif cmd == "call":
            params = request.get("parameters")
            reply = call(str(request.get("tool", "")), params if isinstance(params, dict) else {})
        else:
            reply = {"ok": False, "error": f"Unknown command '{cmd}'."}
    except Exception as e:
        traceback.print_exc(file=sys.stderr)
        reply = {"ok": False, "error": f"Bridge failed: {e}"}

    print(json.dumps(reply, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
