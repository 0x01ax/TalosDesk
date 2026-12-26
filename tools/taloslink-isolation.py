"""读取既有测试机环境；不操作日常桌面、不记录凭据。"""
import ast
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
        sftp.put(str(root / "artifacts" / "taloslinkcheck-linux" / "taloslinkcheck"), remote + "/taloslinkcheck")
        sftp.chmod(remote + "/taloslinkcheck", 0o700)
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
    sys.exit(result.returncode)
finally:
    xephyr.terminate()
    xephyr.wait(timeout=5)
'''
        with sftp.file(remote + "/run.py", "w") as target:
            target.write(script)
        sftp.close()
        _, stdout, stderr = client.exec_command("python3 " + remote + "/run.py " + remote + "/taloslinkcheck", timeout=60)
        result = stdout.read().decode("utf-8", "replace") + stderr.read().decode("utf-8", "replace")
        print(result)
        (root / "artifacts" / "taloslink-native-linux.txt").write_text(result, encoding="utf-8")
        if stdout.channel.recv_exit_status() != 0:
            raise RuntimeError("Linux 隔离验证失败")
finally:
    client.close()
