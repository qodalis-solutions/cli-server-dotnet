#!/usr/bin/env python3
"""Fails when a name the rename removed is still in a tracked file (spec 2026-12-29-qd-rename-design, "How it is verified").

Forbidden (case-insensitive): qcli, cli-server, Qodalis.Cli, qodalis_cli. A hit is excused only by scripts/check-names.allow:
  path <glob>              the whole file (history, the migration code that names old tables and folders, frozen fixtures)
  line <glob> <regex>      the lines of the files that match <glob> where <regex> matches (a frozen constant, a web CLI plugin's name)
Every entry has a reason after `#`. usage: python3 scripts/check-names.py
"""
import fnmatch, os, re, subprocess, sys

root = subprocess.check_output(['git', 'rev-parse', '--show-toplevel'], text=True).strip()
os.chdir(root)
FORBIDDEN = re.compile(r'qcli|cli-server|qodalis\.cli(?![a-z])|qodalis_cli', re.IGNORECASE)

paths, lines = [], []
for raw in open('scripts/check-names.allow', encoding='utf-8'):
    entry = raw.split('#', 1)[0].strip()
    if not entry:
        continue
    kind, _, rest = entry.partition(' ')
    if kind == 'path':
        paths.append(rest.strip())
    elif kind == 'line':
        glob, _, regex = rest.strip().partition(' ')
        lines.append((glob, re.compile(regex.strip())))
    else:
        sys.exit(f'check-names.allow: unknown entry: {raw.strip()}')

def path_allowed(f):
    return any(fnmatch.fnmatchcase(f, g) or f.startswith(g.rstrip('*')) and g.endswith('/*') for g in paths)

bad = []
used = set()
for f in subprocess.check_output(['git', 'ls-files'], text=True).split('\n'):
    if not f or path_allowed(f):
        continue
    try:
        text = open(f, encoding='utf-8').read()
    except (UnicodeDecodeError, FileNotFoundError, IsADirectoryError):
        continue
    for number, line in enumerate(text.split('\n'), 1):
        if not FORBIDDEN.search(line):
            continue
        excused = False
        for glob, regex in lines:
            if fnmatch.fnmatchcase(f, glob):
                # every forbidden match of the line must be inside an allowed match
                spans = [m.span() for m in regex.finditer(line)]
                if spans and all(any(s <= m.start() and m.end() <= e for s, e in spans) for m in FORBIDDEN.finditer(line)):
                    excused = True
                    used.add((glob, regex.pattern))
                    break
        if not excused:
            bad.append(f'{f}:{number}: {line.strip()[:160]}')

for glob, regex in lines:
    if (glob, regex.pattern) not in used:
        print(f'note: allow entry matches nothing: line {glob} {regex.pattern}')
for b in bad:
    print(b)
print(f'{len(bad)} forbidden name(s) outside scripts/check-names.allow')
sys.exit(1 if bad else 0)
