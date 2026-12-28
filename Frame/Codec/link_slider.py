"""Reversible edit of the Steam Link target slider in an installed SteamVR schema."""
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile

SCHEMA = Path('drivers/vrlink/resources/settings/settingsschema.vrsettings')
TARGET = '/settings/driver_vrlink/targetBandwidth'
AUTO = '/settings/driver_vrlink/automaticBandwidth'
MAX_SIZE = 2 * 1024 * 1024
# Mask comments without moving any token or treating text inside a label as code.
_TOKENS = re.compile(rb'"(?:[^"\\]|\\.)*"|//[^\r\n]*|/\*.*?\*/', re.S)
_MAX = re.compile(rb'"max"\s*:\s*(350|500)(?:\.0+)?(?=\s*[,}])')


def _unique(pairs):
    obj = dict(pairs)
    if len(obj) != len(pairs):
        raise ValueError('Duplicate Steam Link schema keys. No slider change made.')
    return obj


def _target(data):
    found = []
    def visit(node):
        if isinstance(node, dict):
            if node.get('name') == TARGET:
                found.append(node)
            for item in node.values():
                visit(item)
        elif isinstance(node, list):
            for item in node:
                visit(item)
    visit(data)
    if len(found) != 1:
        raise ValueError('Expected exactly one Steam Link target bitrate control.')
    return found[0]


def _parse(raw):
    if len(raw) > MAX_SIZE or not raw:
        raise ValueError('Unexpected Steam Link schema size.')
    masked = _TOKENS.sub(lambda m: m[0] if m[0].startswith(b'"') else b' ' * len(m[0]), raw)
    # SteamVR also accepts trailing commas. A comma before a brace inside a
    # quoted string must stay untouched.
    masked = re.sub(rb'"(?:[^"\\]|\\.)*"|,(?=\s*[}\]])',
                    lambda m: b' ' if m[0] == b',' else m[0], masked)
    def reject(_):
        raise ValueError('Non-finite number in Steam Link schema.')
    parsed = json.loads(masked.decode('utf-8-sig'), object_pairs_hook=_unique, parse_constant=reject)
    slider = _target(parsed)
    requires = slider.get('requires')
    if (slider.get('control') != 'slider' or slider.get('min') != 25 or
            slider.get('decimals', 0) != 0 or slider.get('step', 1) != 1 or
            not isinstance(requires, dict) or requires.get(AUTO) is not False):
        raise ValueError('Unknown Steam Link slider or Auto condition. No slider change made.')
    if slider.get('max') not in (350, 500):
        raise ValueError('A custom or unknown bitrate range is already present. No slider change made.')
    return masked, parsed, slider


_WILDCARD = {"name": "/settings/driver_vrlink/*", "type": "wildcard"}
_SLIDER = {"name": TARGET, "control": "slider", "type": "float",
           "label": "#{vrlink}Setting_targetBandwidth", "min": 25, "max": 500, "decimals": 0,
           "detent": "/driver_vrlink/network_tested_bandwidth", "requires": {AUTO: False}}
_INSERT = json.dumps(_SLIDER, separators=(',', ':')).encode('ascii') + b','


def _wildcard_plan(raw, restore):
    """Preserve the dynamic list. Only the known single-page layout may receive an explicit binding."""
    if b'"wildcard"' not in raw:
        return None
    data = json.loads(raw.decode('utf-8-sig'), object_pairs_hook=_unique)
    original = [{"title": "#{vrlink}Settings_Title", "values": [_WILDCARD]}]
    expanded = [{"title": "#{vrlink}Settings_Title", "values": [_SLIDER, _WILDCARD]}]
    if data not in (original, expanded):
        raise ValueError('Unrecognized wildcard settings layout. No slider change made.')
    if (data == original) == restore:
        return raw
    openings = list(re.finditer(rb'"values"\s*:\s*\[', raw))
    if len(openings) != 1:
        raise ValueError('Cannot isolate the single Steam Link page.')
    pos = openings[0].end()
    if restore:
        if not raw.startswith(_INSERT, pos):
            raise ValueError('The explicit slider has changed. Leaving the Steam Link page alone.')
        result = raw[:pos] + raw[pos + len(_INSERT):]
    else:
        result = raw[:pos] + _INSERT + raw[pos:]
    if json.loads(result.decode('utf-8-sig'), object_pairs_hook=_unique) != (original if restore else expanded):
        raise ValueError('Unable to verify the Steam Link page.')
    return result


def plan(raw, restore=False):
    """Return the desired file, or the same bytes if already at the requested value."""
    if len(raw) > MAX_SIZE:
        raise ValueError('Unexpected Steam Link schema size.')
    dynamic = _wildcard_plan(raw, restore)
    if dynamic is not None:
        return dynamic
    masked, expected, slider = _parse(raw)
    desired = 350 if restore else 500
    if slider['max'] == desired:
        return raw
    previous = int(slider['max'])
    slider['max'] = desired
    # Locate the exact numeric token by comparing the decoded document.
    # Rewriting the entire JSON would lose comments, formatting and BOM.
    matches = [m for m in _MAX.finditer(masked) if int(m[1]) == previous]
    if len(matches) > 64:
        raise ValueError('Too many candidate slider limits.')
    for match in matches:
        start, end = match.span(1)
        changed = raw[:start] + str(desired).encode('ascii') + raw[end:]
        if _parse(changed)[1] == expected:
            return changed
    raise ValueError('Could not isolate the Steam Link target slider maximum.')


def _read(path):
    info = path.lstat()
    if (not stat.S_ISREG(info.st_mode) or getattr(info, 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            or info.st_size > MAX_SIZE):
        raise ValueError('Invalid Steam Link settings file or backup.')
    with path.open('rb') as stream:
        return stream.read(MAX_SIZE + 1)


def _stopped():
    # The app checks before launch. Recheck at the actual file replacement.
    if sys.platform != 'win32':
        raise RuntimeError('This operation requires Windows.')
    tool = Path(os.environ['SystemRoot']) / 'System32/tasklist.exe'
    result = subprocess.run([str(tool), '/FO', 'CSV', '/NH'], capture_output=True,
                            creationflags=subprocess.CREATE_NO_WINDOW, timeout=8)
    if result.returncode or not result.stdout.strip().startswith(b'"'):
        raise RuntimeError('Cannot verify that SteamVR is closed.')
    if re.search(rb'^"(?:vrserver|vrmonitor|vrcompositor)\.exe",', result.stdout, re.I | re.M):
        raise RuntimeError('Close SteamVR before changing its slider.')


def _write_new(path, data):
    with path.open('xb') as file:
        file.write(data)
        file.flush()
        os.fsync(file.fileno())


def _schema_path(root):
    root = Path(root).resolve(strict=True)
    schema = root / SCHEMA
    if schema.resolve(strict=True) != schema:
        raise ValueError('Unexpected redirect in the SteamVR settings path.')
    return schema


def _driver_defaults(schema):
    """Optional context for preflight only. Neither number is a slider limit."""
    try:
        raw = _read(schema.with_name('default.vrsettings'))
        values = json.loads(raw.decode('utf-8-sig'), object_pairs_hook=_unique)['driver_vrlink']
        auto, target = values['automaticBandwidth'], values['targetBandwidth']
        if type(auto) is bool and type(target) in (int, float) and 0 < target <= 10000:
            mode = 'Auto' if auto else 'manual mode'
            return f' The driver defaults to {mode} with a {target:g} Mbps target.'
    except (OSError, ValueError, KeyError, TypeError):
        pass
    return ''


def check(root):
    schema = _schema_path(root)
    raw = _read(schema)
    after = plan(raw)
    info = _driver_defaults(schema)
    if after == raw:
        if b'"wildcard"' in raw:
            return 'The wildcard schema includes a 500 Mbps binding. Check the visible slider in SteamVR.' + info
        return 'The Steam Link schema already specifies a 500 Mbps slider maximum.' + info
    if plan(after, restore=True) != raw:
        raise ValueError('Slider round trip failed.')
    if b'"wildcard"' in raw:
        return 'Verified a reversible 500 Mbps slider binding in memory. Check the wildcard menu in SteamVR.' + info
    return 'Verified 350 to 500 Mbps and back in memory. No SteamVR file was modified.' + info


def _backup_path(schema, original):
    return schema.with_name(schema.name + '.codecswapper-' + hashlib.sha256(original).hexdigest() + '.bak')


def status(root):
    """Read-only desktop status. Never offer restore without the matching original."""
    schema = _schema_path(root)
    current = _read(schema)
    expanded = plan(current)
    original = plan(expanded, restore=True)
    if plan(original) != expanded or current not in (expanded, original):
        raise ValueError('Slider round trip failed.')
    backup = _backup_path(schema, original)
    exists = backup.exists()
    if exists and _read(backup) != original:
        raise ValueError('Slider backup mismatch. No slider change made.')
    installed = current == expanded
    if installed:
        detail = '500 Mbps binding present. ' + ('Original backup verified.' if exists else
                  'No matching backup. Restore is unavailable.')
        if b'"wildcard"' in current:
            detail += ' Check the visible slider in SteamVR.'
    else:
        detail = ('Steam Link uses a dynamic settings page.' if b'"wildcard"' in current else
                  'Steam Link specifies a 350 Mbps slider.') + ' A 500 Mbps control is available.'
    return {'install': not installed, 'restore': installed and exists, 'message': detail}


def change(root, restore, stopped=_stopped):
    stopped()
    schema = _schema_path(root)
    before = _read(schema)
    after = plan(before, restore)
    if before == after:
        if b'"wildcard"' in before:
            return ('The original wildcard layout is already in place.' if restore else
                    'The 500 Mbps binding is already present. Check the visible slider in SteamVR.')
        return 'The Steam Link slider already has the requested range.'
    original = after if restore else before
    backup = _backup_path(schema, original)
    if not restore and not backup.exists():
        _write_new(backup, original)
    if not backup.exists() or _read(backup) != original:
        raise ValueError('No matching verified original. The Steam Link slider was left unchanged.')
    # The backup must reproduce this exact version, including any unrelated bytes.
    if plan(original) != (before if restore else after):
        raise ValueError('Steam Link slider verification failed.')
    with tempfile.TemporaryDirectory(prefix='.slider-', dir=schema.parent) as stage:
        candidate = Path(stage) / 'settingsschema.vrsettings'
        _write_new(candidate, after)
        if _read(candidate) != after:
            raise OSError('Failed to stage the Steam Link slider.')
        stopped()
        if _read(schema) != before or _read(backup) != original:
            raise RuntimeError('SteamVR settings changed during the operation. No slider change made.')
        os.replace(candidate, schema)
        if _read(schema) != after:
            raise RuntimeError('Unable to verify the new slider. Inspect the settings and retained backup.')
    if not restore and b'"wildcard"' in before:
        return 'Added a 500 Mbps control alongside Steam Link dynamic settings. Check the slider in SteamVR.'
    return ('Restored the original Steam Link slider.' if restore else
            'Steam Link manual slider set to 25-500 Mbps. Auto is unchanged.')


if __name__ == '__main__':
    if len(sys.argv) != 3 or sys.argv[1] not in ('check', 'status', 'install', 'restore'):
        sys.exit('Expected check, status, install or restore and the SteamVR directory.')
    try:
        if sys.argv[1] == 'status':
            print(json.dumps(status(sys.argv[2])))
        elif sys.argv[1] == 'check':
            print(check(sys.argv[2]))
        else:
            print(change(sys.argv[2], sys.argv[1] == 'restore'))
    except FileNotFoundError:
        sys.exit('Steam Link settings schema not found. Check the SteamVR installation.')
    except PermissionError:
        sys.exit('Windows denied access to the Steam Link settings folder.')
    except (ValueError, OSError, RuntimeError, subprocess.TimeoutExpired) as error:
        sys.exit(str(error))
