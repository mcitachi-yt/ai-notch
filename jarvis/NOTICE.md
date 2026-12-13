# Third-party notice: JARVIS (Mark-LVIII)

`jarvis/` holds an unmodified subset of **MARK 58 — JARVIS** by
[FatihMakes](https://github.com/FatihMakes/Mark-LVIII), bundled so GhostyNav's
desktop tools work from a plain clone of this repository.

| | |
| --- | --- |
| Upstream | https://github.com/FatihMakes/Mark-LVIII |
| Copyright | Copyright (c) 2026 FatihMakes |
| Licence | CC BY-NC 4.0 (see `LICENSE` in this folder) |
| Changes | none to the Python sources; this copy is a subset of the upstream tree |

The full licence text ships as `jarvis/LICENSE`. It is the Creative Commons
Attribution-NonCommercial 4.0 International licence:
https://creativecommons.org/licenses/by-nc/4.0/legalcode

## What this means

CC BY-NC 4.0 allows sharing and adaptation for **non-commercial** purposes
only, and requires attribution. GhostyNav's own code stays MIT (see the
repository `LICENSE`); nothing in `jarvis/` is MIT, so it cannot be sold or
used commercially. If you fork this repository, keep this notice, `LICENSE` and
the attribution above intact.

## Not part of this copy

Only the modules the bridge uses are included. Deliberately left out:

- `config/api_keys.json` — your Gemini key is never shipped. Create it yourself
  (see the README) if you want the document and flight tools.
- `memory/`, `models/`, `gui/`, `agents/` and the rest of the upstream app —
  GhostyNav has its own UI and five-type memory.

## How GhostyNav uses it

`Services/Assistant/JarvisBridge.py` starts a fresh Python process per request,
adds this folder to `sys.path`, imports one action module and calls it. Nothing
is imported into the GhostyNav process and no file under `jarvis/` is modified.
