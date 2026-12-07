# 常驻协议测试：模拟 Unity 客户端，走一遍启动、预热、sync（无变化 / 换 dll + 改文件）、断线重连、begin、出补丁、错误口令、exit。
# usage: python -I Tests~/resident_test.py <server.dll> <config.json> <work_dir>
#   config.json：Unity 写出的服务配置；Game.dll/.pdb 复制一份到 work_dir 模拟重新编译，改动只写 work_dir 里的 Extra.cs，不碰工程文件
# 任一步不符合预期以非 0 退出。
import json, os, shutil, socket, subprocess, sys, time

dll, base_cfg, work = sys.argv[1:4]
PROTOCOL = 2  # 与 Editor/AirHRProtocol.cs 的 AirHRProtocol.Version 一致
out = lambda s: (sys.stdout.buffer.write((s + '\n').encode('utf-8')), sys.stdout.flush())
failures = []


def check(ok, what):
    out(('  ok   ' if ok else '  FAIL ') + what)
    if not ok:
        failures.append(what)


os.makedirs(work, exist_ok=True)
for f in os.listdir(work):
    p = os.path.join(work, f)
    shutil.rmtree(p) if os.path.isdir(p) else os.remove(p)

cfg = json.load(open(base_cfg, encoding='utf-8-sig'))
game = next(a for a in cfg['assemblies'] if a['name'] == 'Game')
sim_dll = os.path.join(work, 'Game.dll')
src_dll = game['outputPath'] if os.path.isabs(game['outputPath']) else os.path.join(cfg['projectRoot'], game['outputPath'])
shutil.copyfile(src_dll, sim_dll)
# baseline 靠 pdb 里的源文件哈希认内容，一起复制；Extra.cs 不在 pdb 里，始终没有 baseline
shutil.copyfile(os.path.splitext(src_dll)[0] + '.pdb', os.path.splitext(sim_dll)[0] + '.pdb')
extra = os.path.join(work, 'Extra.cs').replace('\\', '/')
open(extra, 'w').write('namespace AirHRSim { public class Extra { public int A() => 1; } }\n')
time.sleep(0.05)
os.utime(sim_dll)
game['outputPath'] = sim_dll
game['sourceFiles'] = game['sourceFiles'] + [extra]
cfg.update(outputDir=os.path.join(work, 'out'), cacheDir=os.path.join(work, 'cache'), sessionId='resid', token='tok123', portFile=os.path.join(work, 'out', 'port'), parentPid=os.getpid())
cfg_path = os.path.join(work, 'config.json')
json.dump(cfg, open(cfg_path, 'w', encoding='utf-8'))

t0 = time.time()
os.makedirs(os.path.join(work, 'out'), exist_ok=True)
proc = subprocess.Popen(['dotnet', dll, cfg_path], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
deadline = time.time() + 30
while not os.path.exists(cfg['portFile']) and time.time() < deadline:
    time.sleep(0.05)
port = int(open(cfg['portFile']).read())
out(f'port {port} after {time.time() - t0:.2f}s')


def connect(token='tok123', protocol=PROTOCOL):
    s = socket.create_connection(('127.0.0.1', port))
    s.settimeout(60)
    s.sendall((json.dumps({'cmd': 'hello', 'token': token, 'protocol': protocol}) + '\n').encode())
    return s, s.makefile('r', encoding='utf-8')


def mem_mb(pid):
    try:
        r = subprocess.run(['powershell', '-NoProfile', '-Command', f'(Get-Process -Id {pid}).WorkingSet64/1MB'], capture_output=True, text=True, timeout=20)
        return r.stdout.strip().split('.')[0]
    except Exception:
        return '?'


def send(s, **kw):
    s.sendall((json.dumps(kw) + '\n').encode())


def wait(f, pred, timeout=120):
    end = time.time() + timeout
    while time.time() < end:
        try:
            line = f.readline()
        except socket.timeout:
            return None
        if not line: return None
        m = json.loads(line)
        if m['type'] == 'log': out('  log ' + m['message'][:200])
        if m['type'] in ('patch', 'error', 'empty', 'skipped'): out(f"  {m['type']} {m['assembly']} {[os.path.basename(x) for x in m['files']]} {m['errors'][:1]}")
        if pred(m): return m
    return None


try:
    s, f = connect()
    m = wait(f, lambda m: m['type'] == 'ready')
    check(m is not None, 'ready')
    out(f"ready {m and m['ms']}ms ({time.time() - t0:.2f}s)")
    m = wait(f, lambda m: m['type'] == 'synced')
    check(m is not None, 'synced after start (caches built)')
    out(f"synced {m and m['ms']}ms {m and m['message']} ({time.time() - t0:.2f}s)")

    t = time.time(); send(s, cmd='sync', config=cfg_path)
    m = wait(f, lambda m: m['type'] == 'synced')
    # 工程里别的程序集可能刚好有人在改，只要求 Game 没有变动
    check(m is not None and 'Game ' not in m['message'], 'sync(no change) -> Game 无变动')
    out(f"sync(no change) -> {m and m['ms']}ms {m and m['message']} total {time.time() - t:.2f}s")

    open(extra, 'w').write('namespace AirHRSim { public class Extra { public int A() => 2; public int B() => 3; } }\n')
    time.sleep(0.05); os.utime(sim_dll)
    t = time.time(); send(s, cmd='sync', config=cfg_path)
    m = wait(f, lambda m: m['type'] == 'synced')
    check(m is not None and 'Game 骨架 1 baseline 0' in m['message'], 'sync(dll+file) -> Game 骨架 1 baseline 0')
    out(f"sync(dll+file) -> {m and m['ms']}ms {m and m['message']} total {time.time() - t:.2f}s")

    # 断开重连：断开期间的消息补发
    s.close()
    s, f = connect()
    send(s, cmd='begin', serial=7)
    m = wait(f, lambda m: m['type'] == 'begun', 30)
    check(m is not None and m['id'] == 7, 'begun carries serial 7')
    out(f"begun {m and m['message']} {m and m['ms']}ms")
    m = wait(f, lambda m: m['type'] == 'warm')
    check(m is not None, 'warm after begin')
    out(f"warm#{m and m['id']} {m and m['ms']}ms {m and m['message']}")

    t = time.time()
    open(extra, 'w').write('namespace AirHRSim { public class Extra { public int A() => 5; public int B() => 3; } }\n')
    m = wait(f, lambda m: m['type'] in ('patch', 'error', 'empty') and any('Extra' in x for x in m['files']))
    check(m is not None and m['type'] == 'patch' and m['newTypes'] == 1, 'edit Extra.cs -> patch with 1 new type')
    if m: out(f"edit -> {m['type']} methods={m['methods']} newTypes={m['newTypes']} ms={m['ms']} wall {time.time() - t:.2f}s {m['errors'][:2]} {m['notices'][:2]}")

    # 改回 begin 时的内容：仍要出补丁（Play 里已经换成了 A() => 5，要换回来）
    t = time.time()
    open(extra, 'w').write('namespace AirHRSim { public class Extra { public int A() => 2; public int B() => 3; } }\n')
    m = wait(f, lambda m: m['type'] in ('patch', 'error', 'empty') and any('Extra' in x for x in m['files']))
    check(m is not None and m['type'] == 'patch', 'revert Extra.cs -> patch')
    if m: out(f"revert -> {m['type']} ms={m['ms']} wall {time.time() - t:.2f}s")
    send(s, cmd='end')
    time.sleep(1.5)
    out('after end: server working set %s MB' % mem_mb(proc.pid))

    # 错误口令：应被断开
    b, bf = connect('wrong')
    check(bf.readline() == '', 'wrong token closed')
    # 协议版本不一致：回 fatal 后断开
    b, bf = connect(protocol=PROTOCOL - 1)
    line = bf.readline()
    check(line != '' and json.loads(line)['type'] == 'fatal' and bf.readline() == '', 'old protocol -> fatal + closed')
    send(s, cmd='exit')
    proc.wait(5)
    check(proc.returncode == 0, 'exit code 0')
finally:
    if proc.poll() is None: proc.kill()

out('RESULT ' + ('PASS' if not failures else 'FAIL: ' + '; '.join(failures)))
sys.exit(1 if failures else 0)
