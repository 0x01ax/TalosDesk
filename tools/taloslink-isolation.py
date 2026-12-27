"""读取既有测试机环境；不操作日常桌面、不记录凭据。"""
import ast
import hashlib
import sys
import time
from pathlib import Path
import paramiko

root = Path(__file__).resolve().parents[1]
source = ast.parse((root / "artifacts" / "deploy-18050.py").read_text(encoding="utf-8"))
settings = {}
for node in source.body:
    if isinstance(node, ast.Assign) and isinstance(node.value, ast.Constant):
        for target in node.targets:
            if isinstance(target, ast.Name) and target.id in {"HOST", "USER", "PWD"}:
                settings[target.id] = node.value.value

if settings.get("HOST") != "192.168.180.50":
    raise RuntimeError("测试仅允许在用户授权的 192.168.180.50 执行")

client = paramiko.SSHClient()
client.load_system_host_keys()
# 沿用用户已授权的既有测试机；未写入本机 known_hosts。
client.set_missing_host_key_policy(paramiko.AutoAddPolicy())
client.connect(settings["HOST"], 22, settings["USER"], settings["PWD"],
               timeout=10, banner_timeout=10, auth_timeout=10,
               allow_agent=False, look_for_keys=False)
try:
    command = "command -v dotnet Xvfb Xephyr xterm xev xdotool; loginctl list-sessions --no-legend; loginctl show-session c1 -p Type -p Display -p Active -p LockedHint -p Class; ls /tmp/.X11-unix; find ~/.dotnet -maxdepth 1 -name dotnet 2>/dev/null; uname -m"
    _, stdout, stderr = client.exec_command(command, timeout=30)
    print(stdout.read().decode("utf-8", "replace"))
    print(stderr.read().decode("utf-8", "replace"))
    if "--run" in sys.argv:
        remote = "/tmp/taloslink-isolated-" + str(int(time.time()))
        sftp = client.open_sftp()
        sftp.mkdir(remote)
        probe = root / "artifacts" / "taloslinkcheck-linux" / "taloslinkcheck"
        with probe.open("rb") as source:
            digest = hashlib.file_digest(source, "sha256").hexdigest()
        sftp.put(str(probe), remote + "/taloslinkcheck")
        sftp.chmod(remote + "/taloslinkcheck", 0o700)
        with sftp.file(remote + "/taloslinkcheck", "rb") as uploaded:
            if hashlib.sha256(uploaded.read()).hexdigest() != digest:
                raise RuntimeError("探针部署 SHA-256 不一致")
        print("deployed-sha256=" + digest)
        if "--release" in sys.argv:
            app = root / "artifacts" / "TalosDesk-1.2.2-linux-x64" / "TalosDesk"
            with app.open("rb") as source:
                app_digest = hashlib.file_digest(source, "sha256").hexdigest()
            sftp.put(str(app), remote + "/TalosDesk")
            sftp.chmod(remote + "/TalosDesk", 0o700)
            with sftp.file(remote + "/TalosDesk", "rb") as uploaded:
                if hashlib.sha256(uploaded.read()).hexdigest() != app_digest:
                    raise RuntimeError("发行程序 SHA-256 不一致")
            print("release-deployed-sha256=" + app_digest)
        script = r'''
import os, subprocess, sys, time
from pathlib import Path
if Path('/tmp/.X11-unix/X93').exists():
    raise RuntimeError('隔离显示 :93 已占用')
env = dict(os.environ, DISPLAY=':2', XDG_SESSION_TYPE='x11')
env.pop('WAYLAND_DISPLAY', None)
env['XAUTHORITY'] = str(Path.home() / '.Xauthority')
xephyr = subprocess.Popen(['Xephyr', ':93', '-screen', '800x600', '-nolisten', 'tcp', '-ac'], env=env,
                          stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
try:
    for _ in range(30):
        if xephyr.poll() is not None:
            raise RuntimeError(xephyr.stderr.read().decode())
        if Path('/tmp/.X11-unix/X93').exists():
            break
        time.sleep(0.1)
    result = subprocess.run([sys.argv[1], ':93'], env=env, capture_output=True, timeout=40)
    print(result.stdout.decode('utf-8', 'replace'))
    print(result.stderr.decode('utf-8', 'replace'))
    if result.returncode != 0:
        sys.exit(result.returncode)
    video = subprocess.run([sys.argv[1], '--video-check'], env=env, capture_output=True, timeout=40)
    print(video.stdout.decode('utf-8', 'replace'))
    print(video.stderr.decode('utf-8', 'replace'))
    if video.returncode != 0:
        sys.exit(video.returncode)
    if len(sys.argv) > 2:
        home = Path(sys.argv[2]).parent / 'smoke-home'
        home.mkdir()
        smoke_env = dict(env, HOME=str(home), XDG_DATA_HOME=str(home / 'data'), XDG_CONFIG_HOME=str(home / 'config'))
        with open(home / 'app.log', 'w+') as log:
            app = subprocess.Popen([sys.argv[2]], env=smoke_env, stdout=log, stderr=log)
            try:
                time.sleep(10)
                if app.poll() is not None:
                    log.seek(0)
                    raise RuntimeError('发行程序提前退出: ' + log.read())
                windows = subprocess.run(['xdotool', 'search', '--pid', str(app.pid)], env=env, capture_output=True)
                if windows.returncode != 0:
                    raise RuntimeError('发行程序没有创建桌面窗口')
                print('linux-release-1.2.2-window=PASS isolated-home=YES')
            finally:
                if app.poll() is None:
                    app.terminate()
                    app.wait(timeout=10)
    sys.exit(0)
finally:
    xephyr.terminate()
    xephyr.wait(timeout=5)
'''
        with sftp.file(remote + "/run.py", "w") as target:
            target.write(script)
        sftp.close()
        release_arg = " " + remote + "/TalosDesk" if "--release" in sys.argv else ""
        _, stdout, stderr = client.exec_command("python3 " + remote + "/run.py " + remote + "/taloslinkcheck" + release_arg, timeout=90)
        result = stdout.read().decode("utf-8", "replace") + stderr.read().decode("utf-8", "replace")
        print(result)
        (root / "artifacts" / "taloslink-native-linux.txt").write_text(result, encoding="utf-8")
        if stdout.channel.recv_exit_status() != 0:
            raise RuntimeError("Linux 隔离验证失败")
finally:
    client.close()
