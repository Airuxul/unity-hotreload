# 回归：用指定服务端构建跑全部用例，补丁源码和结果摘要与 golden 逐字比对（metadata token 归一化）。
# usage: python -I Tests~/regress.py <server_build_dir> <config.json> [--update] [--out <dir>] [--exclude <glob>]
#   config.json：Unity 写出的服务配置（Temp/AirHotReload/<session>/config.json），补丁出到它的 outputDir
#   用例：本包 TestTarget 的进仓库（golden/）；工程用例写在 cases.local.txt（每行 "名字 once|bench 路径"，不进仓库，golden 落 golden.local/）
#   --update：把本次结果写成 golden
import difflib, json, os, re, shutil, subprocess, sys

sys.stdout.reconfigure(encoding='utf-8')
HERE = os.path.dirname(os.path.abspath(__file__))
PKG = os.path.dirname(HERE)

args = sys.argv[1:]
update = '--update' in args
out_root = os.path.join(HERE, 'out')
if '--out' in args:
    out_root = args[args.index('--out') + 1]
pos = [a for i, a in enumerate(args) if not a.startswith('--') and (i == 0 or args[i - 1] not in ('--out', '--exclude'))]
if len(pos) < 2:
    sys.exit('usage: regress.py <server_build_dir> <config.json> [--update] [--out <dir>]')
dll = os.path.join(pos[0], 'AirHotReload.Server.dll')
cfg = json.load(open(pos[1], encoding='utf-8-sig'))
# 缓存放测试输出目录，不碰工程正在用的那份；--exclude <glob> 测排除配置
cfg['cacheDir'] = os.path.join(out_root, 'cache')
if '--exclude' in args:
    cfg['exclude'] = [args[args.index('--exclude') + 1]]
os.makedirs(out_root, exist_ok=True)
cfg_path = os.path.join(out_root, 'config.json')
json.dump(cfg, open(cfg_path, 'w', encoding='utf-8'))
patch_root = cfg['outputDir'] if os.path.isabs(cfg['outputDir']) else os.path.join(cfg['projectRoot'], cfg['outputDir'])

cases = [
    ('fixture', 'once', os.path.join(PKG, 'TestTarget', 'Fixtures~', 'NewMembers.cs'), 'golden'),
    ('sample', 'bench', os.path.join(PKG, 'TestTarget', 'Sample.cs'), 'golden'),
]
local = os.path.join(HERE, 'cases.local.txt')
if os.path.exists(local):
    for line in open(local, encoding='utf-8'):
        parts = line.split(None, 2)
        if len(parts) == 3 and not line.startswith('#'):
            cases.append((parts[0], parts[1], parts[2].strip(), 'golden.local'))

TOKEN = re.compile(r'0x[0-9A-F]{8}')
# #line / #pragma checksum 里是原文件的绝对路径，换成占位符，golden 不随机器变
ROOTS = [(os.path.normpath(PKG), '<pkg>'), (os.path.normpath(cfg['projectRoot']), '<project>')]


def normalize(text):
    text = TOKEN.sub('0xTOKEN', text)
    for root, mark in ROOTS:
        text = text.replace(root + os.sep, mark + '/')
    return text
LAP = re.compile(r'\b[a-z]+ \d+ms\b\s*')


def notice_text(n):
    if not n.get('file'):
        return n['message']
    return f"{n['file']}({n['line']}): {n['message']}" if n.get('line') else f"{n['file']}：{n['message']}"


def summarize(mode, stdout):
    """结果摘要：只留和耗时无关的部分。"""
    lines = []
    for line in stdout.splitlines():
        if mode == 'once':
            try:
                m = json.loads(line)
            except ValueError:
                continue
            if m.get('type') in ('patch', 'error', 'empty'):
                d = {k: m.get(k) for k in ('type', 'methods', 'newTypes', 'types')}
                d['warnings'] = m['warnings'] if 'warnings' in m else [notice_text(n) for n in m.get('notices') or []]
                d['errors'] = m.get('errors')
                lines.append(json.dumps(d, ensure_ascii=False))
        elif line.startswith('#'):
            lines.append(LAP.sub('', line.replace(' | ', ' ')).rstrip())
        elif line.startswith('  warn '):
            lines.append(line.rstrip())
    return '\n'.join(lines) + '\n'


def run(name, mode, path):
    for d in os.listdir(patch_root) if os.path.isdir(patch_root) else []:
        if d.startswith('patch_'):
            shutil.rmtree(os.path.join(patch_root, d))
    cmd = ['dotnet', dll, cfg_path] + (['--once', path] if mode == 'once' else ['--bench', '1', path])
    p = subprocess.run(cmd, capture_output=True, timeout=600)
    stdout = p.stdout.decode('utf-8', 'replace')
    out = os.path.join(out_root, name)
    shutil.rmtree(out, ignore_errors=True)
    os.makedirs(out)
    open(os.path.join(out, 'run.log'), 'w', encoding='utf-8').write(stdout + p.stderr.decode('utf-8', 'replace'))
    open(os.path.join(out, 'summary.txt'), 'w', encoding='utf-8').write(summarize(mode, stdout))
    src = os.path.join(patch_root, 'patch_1')
    if os.path.isdir(src):
        for f in os.listdir(src):
            if f.endswith('.cs'):
                text = open(os.path.join(src, f), encoding='utf-8-sig').read()
                open(os.path.join(out, f), 'w', encoding='utf-8').write(normalize(text))
    return out


def compare(out, golden):
    """返回差异描述列表，空表示一致。"""
    if not os.path.isdir(golden):
        return ['没有 golden：' + golden]
    names = lambda d: {f for f in os.listdir(d) if f != 'run.log'}
    a, b = names(golden), names(out)
    diffs = [f'只在 golden：{f}' for f in sorted(a - b)] + [f'只在本次：{f}' for f in sorted(b - a)]
    for f in sorted(a & b):
        x = open(os.path.join(golden, f), encoding='utf-8').read().splitlines()
        y = open(os.path.join(out, f), encoding='utf-8').read().splitlines()
        if x != y:
            d = list(difflib.unified_diff(x, y, 'golden/' + f, 'out/' + f, n=1, lineterm=''))
            diffs.append('\n'.join(d[:40]) + ('\n  ...' if len(d) > 40 else ''))
    return diffs


failed = 0
for name, mode, path, kind in cases:
    out = run(name, mode, path)
    golden = os.path.join(HERE, kind, name)
    if update:
        shutil.rmtree(golden, ignore_errors=True)
        shutil.copytree(out, golden, ignore=shutil.ignore_patterns('run.log'))
        print(f'{name}: golden 已更新')
        continue
    diffs = compare(out, golden)
    summary = open(os.path.join(out, 'summary.txt'), encoding='utf-8').read().splitlines()[:1]
    print(f"{name}: {'SAME' if not diffs else 'DIFF'}  {summary[0] if summary else ''}")
    for d in diffs:
        print('  ' + d.replace('\n', '\n  '))
    failed += bool(diffs)
sys.exit(1 if failed else 0)
