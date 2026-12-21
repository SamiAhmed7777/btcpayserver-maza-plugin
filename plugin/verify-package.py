#!/usr/bin/env python3
"""Verify unpublished PluginPacker/Builder output against an exact publish directory."""
import hashlib
import json
from pathlib import Path
import stat
import sys
import zipfile

PLUGIN = 'BTCPayServer.Plugins.Maza'
VERSION = '0.2.0'
FILES = {PLUGIN + '.dll', PLUGIN + '.deps.json'}
MAX_SIZE = 64 * 1024 * 1024


def verify(stage, archive, manifest):
    stage, archive, manifest = map(Path, (stage, archive, manifest))
    if stage.is_symlink() or not stage.is_dir():
        raise ValueError('Invalid publish directory')
    if {p.name for p in stage.iterdir()} != FILES:
        raise ValueError('Unexpected publish directory entries')
    for p in (*stage.iterdir(), archive, manifest):
        if p.is_symlink() or not p.is_file() or not 0 < p.stat().st_size <= MAX_SIZE:
            raise ValueError(f'Invalid artifact: {p.name}')
    meta = json.loads(manifest.read_bytes())
    if (meta['Identifier'], meta['Version']) != (PLUGIN, VERSION):
        raise ValueError('Wrong plugin identity/version')
    if not any(d['Identifier'] == 'BTCPayServer' and d['Condition'] == '>=2.5.1' for d in meta['Dependencies']):
        raise ValueError('Missing pinned host compatibility declaration')
    with zipfile.ZipFile(archive) as z:
        if len(z.infolist()) != len(FILES) or set(z.namelist()) != FILES:
            raise ValueError('Unexpected or duplicate archive entry')
        for entry in z.infolist():
            p = stage / entry.filename
            mode = entry.external_attr >> 16
            if stat.S_ISLNK(mode) or entry.is_dir() or entry.file_size != p.stat().st_size:
                raise ValueError(f'Invalid archive entry: {entry.filename}')
            if z.read(entry) != p.read_bytes():
                raise ValueError(f'Archive differs from publish: {entry.filename}')
    return {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in (archive, manifest)}


if __name__ == '__main__':
    for name, sha in verify(*sys.argv[1:]).items():
        print(f'{sha}  {name}')
    print('PASS exact MAZA package identity, dependency, and byte allowlist')
