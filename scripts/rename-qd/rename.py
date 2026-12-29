#!/usr/bin/env python3
"""The qcli -> qd rename of the .NET server (spec 2026-12-29-qd-rename-design.md), applied to the files git tracks.

usage: python3 scripts/rename-qd/rename.py [--dry]
Order: protected strings (frozen / legacy names) -> package, project and namespace names -> `qcli` words (routes,
variables, tokens, tables, ids, headers, cookies, loggers) -> identifiers (`Cli` word part -> `Qd`, except the command
model, see kept-identifiers.txt) -> the lower-case builder variable `cli` -> file and folder moves (git mv).
"""
import os, re, subprocess, sys

ROOT = subprocess.check_output(['git', 'rev-parse', '--show-toplevel'], text=True).strip()
os.chdir(ROOT)
DRY = '--dry' in sys.argv

# files the rename never touches: history, the shared upgrade fixture, the 3.0.0 data sets, lock files, binaries
SKIP_FILE = re.compile(r'(^|/)(CHANGELOG\.md|package-lock\.json)$|^fixtures/upgrade/|^scripts/rename-qd/|\.(png|svg|db|jpg|ico|woff2?|nupkg|dll)$')
SKIP_FILE_DATA = re.compile(r'connections-and-secrets-fixtures/(dotnet|node|python)-written/')

# strings that keep their bytes: the vault AAD, the messaging key info (spec: frozen), the first-generation table names
# that the upgrade renames from (named constants with a comment are added by hand after the run)
PROTECT = [
    'qcli-secret-key:', 'qcli-secret:', '"qcli-messaging"u8',
    'n => "qcli_" + n', '"qcli_api_usage"',
]

# `Cli` word parts that stay: the command model (spec) and the plugin-assembly metadata keys
KEEP_RULE = re.compile(r'Command|Processor|Module|Output|ResponseBuilder|StructuredResponse')
NOT_COMMAND_MODULE = re.compile(r'Console(Module|Extension)|Dashboard')

# Types a command processor receives, returns or writes to its output (output blocks and their values, prompts, the execute response): the command model
KEEP_OUTPUT_TYPES = {'CliTones', 'CliColumnTypes', 'CliColumn', 'CliAction', 'CliTableOptions', 'CliIcons', 'CliSpan', 'CliTreeNode', 'CliChartItem', 'CliLinkValue', 'CliBadge', 'CliServerResponse', 'CliPromptOption', 'CliPromptAnswer', 'CliPromptAnswerRequest', 'CliPromptRequest', 'CliPromptStream', 'CliPromptBroker', 'CliPromptUnavailableException', 'CliTablePage', 'CliTyped', 'CliSessionUnavailableException', 'ICliProgress'}

def kept(tok):
    if tok in KEEP_OUTPUT_TYPES:
        return True
    if tok.startswith('QodalisCli'):
        return True
    if not re.match(r'^I?Cli(?![a-z])', tok):
        return False
    if NOT_COMMAND_MODULE.search(tok):
        return False
    return bool(KEEP_RULE.search(tok))

TOKEN = re.compile(r'[A-Za-z_][A-Za-z0-9_]*')

def ident(tok):
    if tok in ('Cli', 'cli') or 'Cli' not in tok and not re.match(r'^cli[A-Z_0-9]', tok) or kept(tok):
        return tok
    # `WebCli` is the web CLI product, which keeps its name
    t = re.sub(r'(?<![A-Za-z])ICli(?![a-z])', 'IQd', tok.replace('WebCli', 'Web\x00'))
    t = re.sub(r'(?<![A-Za-z])Cli(?![a-z])', 'Qd', t)
    t = re.sub(r'(?<=[a-z0-9])Cli(?![a-z])', 'Qd', t)
    t = re.sub(r'^cli(?=[A-Z_0-9])', 'qd', t)
    t = re.sub(r'(?<=_)cli(?=[A-Z_0-9])', 'qd', t)
    return t.replace('Web\x00', 'WebCli')

def idents(text):
    return TOKEN.sub(lambda m: ident(m.group(0)), text)

def words(text):
    """`qcli` in any case: routes, variables, tokens, tables, ids, headers, cookies, loggers."""
    text = text.replace('QCLI', 'QD').replace('Qcli', 'Qd').replace('qcli', 'qd')
    return text

def names(text):
    # packages, repositories, projects, namespaces
    keep_web = {}
    def hold(m):
        k = f'\x00W{len(keep_web)}\x00'; keep_web[k] = m.group(0); return k
    # the web CLI's own client plugins keep their names
    text = re.sub(r'@qodalis/cli-server(?:-logs|-jobs)?(?![\w-])', hold, text)
    text = re.sub(r'@qodalis/cli-server-(node|abstractions|plugin-|portal)', r'@qodalis/server-\1', text)
    text = text.replace('Qodalis.Cli.Server', 'Qodalis.Server.Demo')
    text = re.sub(r'\bQodalis\.Cli\b', 'Qodalis.Server', text)
    text = text.replace('qodalis_cli', 'qodalis_server')
    text = re.sub(r'qodalis-solutions/cli-server-(dotnet|node|python)', r'qodalis-solutions/server-\1', text)
    text = re.sub(r'\bcli-server-(dotnet|node|python)\b', r'server-\1', text)
    for k, v in keep_web.items():
        text = text.replace(k, v)
    return text

# --- C# scanner: code / string / comment segments --------------------------------------------------------------

def segments(src):
    out, i, n = [], 0, len(src)
    cur_start, cur_kind = 0, 'code'
    def flush(end, kind):
        nonlocal cur_start, cur_kind
        if end > cur_start: out.append((cur_kind, src[cur_start:end]))
        cur_start, cur_kind = end, kind
    while i < n:
        c = src[i]
        if src.startswith('//', i):
            flush(i, 'comment'); j = src.find('\n', i); j = n if j < 0 else j
            i = j; flush(i, 'code'); continue
        if src.startswith('/*', i):
            flush(i, 'comment'); j = src.find('*/', i + 2); j = n if j < 0 else j + 2
            i = j; flush(i, 'code'); continue
        m = re.match(r'(\$?@?|@?\$?)"""', src[i:i + 6])
        if m or (c in '$@"' and re.match(r'[$@]*"', src[i:i + 4])):
            m2 = re.match(r'[$@]*(""")', src[i:i + 8])
            flush(i, 'string')
            if m2:
                q = m2.end(); j = src.find('"""', i + q)
                j = n if j < 0 else j + 3
                while j < n and src[j] == '"': j += 1
            else:
                pre = re.match(r'[$@]*"', src[i:]).group(0)
                verbatim = '@' in pre
                j = i + len(pre)
                while j < n:
                    if verbatim:
                        if src[j] == '"':
                            if j + 1 < n and src[j + 1] == '"': j += 2; continue
                            j += 1; break
                    else:
                        if src[j] == '\\': j += 2; continue
                        if src[j] == '"': j += 1; break
                        if src[j] == '\n': break
                    j += 1
            i = j; flush(i, 'code'); continue
        if c == "'":
            m = re.match(r"'(\\.[^']*|[^\\'])'", src[i:i + 12])
            if m: i += m.end(); continue
        i += 1
    flush(n, 'code')
    return out

CLI_VAR_CODE = re.compile(r'(?<![\w.\-/@:])cli(?![\w\-])')
CLI_VAR_COMMENT = re.compile(r'(?<![\w.\-/@:`])cli(?=\.[A-Z])|(?<=name=")cli(?=")|(?<=cref=")cli(?=")')

def cs_text(text):
    parts = []
    for kind, seg in segments(text):
        if kind == 'code':
            seg = CLI_VAR_CODE.sub('qd', idents(seg))
        elif kind == 'comment':
            seg = CLI_VAR_COMMENT.sub('qd', idents(seg))
        else:
            seg = idents(seg)
        parts.append(seg)
    return ''.join(parts)

def other_text(text):
    text = idents(text)
    text = re.sub(r'(?<![\w.\-/@:`])cli(?=\.[A-Z])', 'qd', text)
    text = re.sub(r'(?<=\bvar )cli\b|(?<=CliBuilder )cli\b|(?<=QdBuilder )cli\b|(?<=\()cli(?=\) =>)', 'qd', text)
    return text

def transform(path, text):
    held = {}
    for p in PROTECT:
        while p in text:
            k = f'\x00P{len(held)}\x00'; held[k] = p; text = text.replace(p, k, 1)
    text = names(text)
    text = words(text)
    text = cs_text(text) if path.endswith('.cs') else other_text(text)
    for k, v in held.items():
        text = text.replace(k, v)
    return text

def new_path(path):
    parts = path.split('/')
    out = []
    for i, seg in enumerate(parts):
        s = seg
        if s == 'Qodalis.Cli.Server' or s.startswith('Qodalis.Cli.Server.'):
            s = s.replace('Qodalis.Cli.Server', 'Qodalis.Server.Demo', 1)
        s = re.sub(r'\bQodalis\.Cli\b', 'Qodalis.Server', s)
        # file names follow their main export
        stem_parts = s.split('.')
        stem_parts = [idents(words(p)) if i == len(parts) - 1 or True else p for p in stem_parts]
        s = '.'.join(stem_parts)
        out.append(s)
    return '/'.join(out)

def main():
    files = subprocess.check_output(['git', 'ls-files'], text=True).split('\n')
    files = [f for f in files if f]
    changed = 0
    for f in files:
        if SKIP_FILE.search(f) or SKIP_FILE_DATA.search(f): continue
        try:
            raw = open(f, 'rb').read()
            text = raw.decode('utf-8')
        except (UnicodeDecodeError, FileNotFoundError):
            continue
        out = transform(f, text)
        if out != text:
            changed += 1
            if not DRY: open(f, 'wb').write(out.encode('utf-8'))
    moves = []
    for f in files:
        if f.startswith('fixtures/upgrade/') or f.startswith('scripts/rename-qd/') or f == 'CHANGELOG.md': continue
        n = new_path(f)
        if n != f: moves.append((f, n))
    dests = {}
    for a, b in moves:
        dests.setdefault(b, []).append(a)
    clash = {b: a for b, a in dests.items() if len(a) > 1 or b in files}
    if clash: print('CLASH', clash); sys.exit(1)
    print(f'{changed} files rewritten, {len(moves)} moves')
    if not DRY:
        for a, b in moves:
            os.makedirs(os.path.dirname(b) or '.', exist_ok=True)
            subprocess.check_call(['git', 'mv', a, b])

if __name__ == '__main__':
    main()
