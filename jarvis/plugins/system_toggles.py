"""
Airplane mode, Bluetooth and Night Light for Windows.

The two switches JARVIS was missing. `computer_settings` has WiFi, dark mode and
power, but Windows has no public API for airplane mode at all, so it is done the
only way that works without admin rights: switch every radio off through
Windows.Devices.Radios (the same thing the Action Center's airplane button does),
then read the radios back and say what actually happened.

Night Light is likewise API-less. Its state is a CloudStore blob Windows watches;
the format here is the one reverse-engineered by nightlight-cli and used by the
notch app, byte for byte.

Nothing is claimed unless it was read back. A radio that Windows refuses to
switch (the airplane flag can hold it off) is reported as refused, not as done.
"""

import os
import subprocess
import sys
import tempfile

PLUGIN = {
    "name": "system_toggles",
    "description": (
        "Turns Airplane mode, Bluetooth, or Night Light on or off on Windows. "
        "Use for: 'airplane mode', 'flight mode', 'turn Bluetooth on/off', "
        "'night light', 'night mode', 'blue light filter'. "
        "Airplane mode switches every radio off, so WiFi and Bluetooth go with it; "
        "'airplane mode off' switches them back on. "
        "Do NOT use for WiFi alone - computer_settings has toggle_wifi. "
        "Do NOT use for volume, brightness or dark mode - those are computer_settings too."
    ),
    "brief": "Toggles Airplane mode, Bluetooth or Night Light on Windows.",
    "parameters": {
        "type": "OBJECT",
        "properties": {
            "action": {
                "type": "STRING",
                "description": (
                    "One of: airplane_on, airplane_off, bluetooth_on, bluetooth_off, "
                    "night_light_on, night_light_off, night_light_toggle."
                ),
            },
        },
        "required": ["action"],
    },
}

_WIN = sys.platform == "win32"
_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)

# The state of every radio, read back after switching. Written by the script below.
_RADIO_SCRIPT = r'''param([string]$Target, [int]$On)
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Devices.Radios.Radio,Windows.System.Devices,ContentType=WindowsRuntime]
$asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
})[0]
function Await($op, $t) {
    $task = $asTaskGeneric.MakeGenericMethod($t).Invoke($null, @($op))
    $task.Wait(-1) | Out-Null
    $task.Result
}
function Get-Radios {
    Await ([Windows.Devices.Radios.Radio]::GetRadiosAsync()) ([System.Collections.Generic.IReadOnlyList[Windows.Devices.Radios.Radio]])
}
$wanted = @()
if ($Target -eq 'airplane') { $wanted = @('WiFi','Bluetooth') }
elseif ($Target -eq 'wifi') { $wanted = @('WiFi') }
else { $wanted = @('Bluetooth') }
$state = [Windows.Devices.Radios.RadioState]::Off
if ($On -eq 1) { $state = [Windows.Devices.Radios.RadioState]::On }

# One radio at a time. A second SetStateAsync issued while the first is still
# in flight makes Windows quietly drop the first one - the radio stays as it was.
$found = 0
foreach ($r in (Get-Radios)) {
    if ($wanted -notcontains [string]$r.Kind) { continue }
    $found++
    if ([string]$r.State -ne [string]$state) {
        $unused = $r.SetStateAsync($state)
        for ($i = 0; $i -lt 10; $i++) {
            Start-Sleep -Milliseconds 250
            $now = (Get-Radios) | Where-Object { [string]$_.Kind -eq [string]$r.Kind }
            if ($now -and [string]$now.State -eq [string]$state) { break }
        }
    }
}
if ($found -eq 0) { Write-Output 'NONE'; exit 0 }

$lines = @()
foreach ($r in (Get-Radios)) { $lines += ("{0}={1}" -f [string]$r.Kind, [string]$r.State) }
Write-Output ($lines -join ';')
'''

_radio_script_path = None


def _script_path() -> str:
    """Write the PowerShell once, then reuse it. One file, not one per call."""
    global _radio_script_path
    if _radio_script_path and os.path.exists(_radio_script_path):
        return _radio_script_path
    path = os.path.join(tempfile.gettempdir(), "jarvis_radio_toggle.ps1")
    with open(path, "w", encoding="utf-8") as f:
        f.write(_RADIO_SCRIPT)
    _radio_script_path = path
    return path


def _switch_radios(target: str, on: bool) -> dict:
    """Switch and read back. Returns {Kind: 'On'|'Off'}; {} means no such radio."""
    result = subprocess.run(
        ["powershell", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
         "-File", _script_path(), "-Target", target, "-On", "1" if on else "0"],
        capture_output=True, text=True, timeout=15, stdin=subprocess.DEVNULL,
        creationflags=_NO_WINDOW,
    )
    out = (result.stdout or "").strip()
    if out == "NONE":
        return {}
    states = {}
    for chunk in out.split(";"):
        if "=" in chunk:
            kind, value = chunk.split("=", 1)
            states[kind.strip()] = value.strip()
    return states


def _radio_phrase(states: dict) -> str:
    parts = []
    if "WiFi" in states:
        parts.append("Wi-Fi is " + ("on" if states["WiFi"] == "On" else "off"))
    if "Bluetooth" in states:
        parts.append("Bluetooth is " + ("on" if states["Bluetooth"] == "On" else "off"))
    return ", ".join(parts)


# Night Light: a CloudStore blob Windows watches. No public API exists.
_NIGHT_KEY = (r"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current"
              r"\default$windows.data.bluelightreduction.bluelightreductionstate"
              r"\windows.data.bluelightreduction.bluelightreductionstate")


def _night_light_state():
    """True/False, or None when Windows has never stored the setting."""
    import winreg
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, _NIGHT_KEY) as key:
            data, _ = winreg.QueryValueEx(key, "Data")
    except FileNotFoundError:
        return None
    except OSError:
        return None
    if not isinstance(data, (bytes, bytearray)) or len(data) < 19:
        return None
    return data[18] == 0x15


def _set_night_light(on: bool):
    """Returns (ok, state). ok is False when Windows has no blob to edit yet."""
    import winreg
    try:
        key = winreg.OpenKey(winreg.HKEY_CURRENT_USER, _NIGHT_KEY, 0,
                             winreg.KEY_READ | winreg.KEY_WRITE)
    except FileNotFoundError:
        return False, None
    except OSError:
        return False, None
    with key:
        try:
            data, _ = winreg.QueryValueEx(key, "Data")
        except OSError:
            return False, None
        if not isinstance(data, (bytes, bytearray)) or len(data) < 41:
            return False, None
        data = bytearray(data)
        current = data[18] == 0x15
        if current == on:
            return True, on

        if current:                      # on -> off: drop the two marker bytes
            next_data = bytearray(len(data) - 2)
            next_data[:23] = data[:23]
            next_data[23:] = data[25:]
            next_data[18] = 0x13
        else:                            # off -> on: add them back
            next_data = bytearray(len(data) + 2)
            next_data[:23] = data[:23]
            next_data[25:] = data[23:]
            next_data[18] = 0x15
            next_data[23] = 0x10
            next_data[24] = 0x00

        # The embedded timestamp is how Windows notices the blob changed.
        for i in range(10, 15):
            if next_data[i] != 0xFF:
                next_data[i] = (next_data[i] + 1) & 0xFF
                break

        winreg.SetValueEx(key, "Data", 0, winreg.REG_BINARY, bytes(next_data))

    return True, _night_light_state()


def _bluetooth(action: str) -> str:
    want_on = action == "bluetooth_on"
    states = _switch_radios("bluetooth", want_on)
    if not states:
        return "This computer has no Bluetooth radio."
    if "Bluetooth" not in states:
        return "I could not find the Bluetooth radio."
    now_on = states["Bluetooth"] == "On"
    if now_on == want_on:
        return f"Bluetooth is {'on' if now_on else 'off'}."
    return ("Windows did not let Bluetooth switch "
            f"{'on' if want_on else 'off'}. It is still {'on' if now_on else 'off'}.")


def _airplane(action: str) -> str:
    mode_on = action == "airplane_on"
    states = _switch_radios("airplane", not mode_on)
    if not states:
        return "This computer has no Wi-Fi or Bluetooth radios to switch."
    phrase = _radio_phrase(states)
    radios_off = all(v == "Off" for v in states.values())
    radios_on = all(v == "On" for v in states.values())
    if mode_on and radios_off:
        return f"Airplane mode is on. {phrase}."
    if mode_on:
        return (f"Windows only switched some radios: {phrase}. "
                "Say it once more, or switch it in Settings.")
    if radios_on:
        return f"Airplane mode is off. {phrase}."
    return (f"Windows is still holding airplane mode, so {phrase}. "
            "Switch it off once in Settings.")


def _night_light(action: str) -> str:
    state = _night_light_state()
    if state is None:
        return ("Night Light has never been set up on this account. "
                "Turn it on once in Windows Settings, then I can switch it.")
    want_on = not state if action == "night_light_toggle" else action == "night_light_on"
    ok, now = _set_night_light(want_on)
    if not ok:
        return ("Windows would not store the Night Light change. "
                "Turn it on once in Settings first.")
    if now == want_on:
        return f"Night Light is {'on' if want_on else 'off'}."
    return f"Night Light did not change. It is still {'on' if state else 'off'}."


def run(parameters: dict, player=None, session_memory=None) -> str:
    action = str(parameters.get("action", "")).strip().lower()
    if not _WIN:
        return "Airplane mode, Bluetooth and Night Light are Windows-only for now."
    try:
        if action.startswith("bluetooth_"):
            text = _bluetooth(action)
        elif action.startswith("airplane_"):
            text = _airplane(action)
        elif action.startswith("night_light_"):
            text = _night_light(action)
        else:
            text = ("I can switch airplane mode, Bluetooth or Night Light. "
                    "Say which one, and on or off.")
    except subprocess.TimeoutExpired:
        text = "Windows did not answer in time. Nothing was changed for certain."
    except Exception as e:
        text = f"Sir, the system toggles failed: {e}"

    if player:
        try:
            player.write_log(f"JARVIS: {text}")
        except Exception:
            pass
    return text
