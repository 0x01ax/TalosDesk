"""本机假 SSH 服务端,给转发探活和断线重连做验证用。

不连外网、不要真口令:主机密钥现场生成,口令写死在 --password 里。

拓扑:
    被测端 --(:gateway)--> 可冻结的网关 --> paramiko sshd

网关单独一层的意义在于复现"死连接":真机上中间设备把会话表清掉时,两端都收不到
任何东西,也不会关机。把网关冻住就能精确造出这个状态,而掐断网关则相当于网络真的断了。
用 --control 指向一个 JSON 文件(examples: {"mode": "freeze"}),脚本每秒读一次:
    ok      正常转发
    freeze  停止转发但不断开连接 —— 链路看起来还在,字节不再流动
    drop    掐断所有已建立的连接

启动后会把实际网关端口写进 --ready,供调用方读。
"""

import argparse
import json
import os
import socket
import sys
import threading
import time

import paramiko

_running = True
_mode = "ok"
_connections = []
_lock = threading.Lock()


class Gate:
    """把阀门状态和活动连接收在一起,控制线程和转发线程共用。"""

    def __init__(self):
        self.mode = "ok"
        self.closed = False

    def freeze(self):
        with _lock:
            self.mode = "freeze"

    def resume(self):
        with _lock:
            self.mode = "ok"

    def drop(self):
        with _lock:
            self.closed = True
        for client, upstream in list(_connections):
            for sock in (client, upstream):
                try:
                    sock.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass


# 控制线程要能在 accept 阻塞时把网关关掉,所以用带超时的 accept 轮询。
def accept_loop(listener, upstream_port, gate):
    listener.settimeout(0.5)
    while not gate.closed:
        try:
            client, _ = listener.accept()
        except socket.timeout:
            continue
        except OSError:
            return

        try:
            upstream = socket.create_connection(("127.0.0.1", upstream_port), timeout=10)
        except OSError:
            client.close()
            continue

        client.settimeout(None)
        upstream.settimeout(None)
        with _lock:
            _connections.append((client, upstream))

        threading.Thread(target=pump, args=(client, upstream, gate), daemon=True).start()
        threading.Thread(target=pump, args=(upstream, client, gate), daemon=True).start()


def pump(src, dst, gate):
    """一个方向。冻结期间收到的字节先攥在手里,不发出去 —— 这就是丢表的样子。"""
    try:
        while not gate.closed:
            data = src.recv(65536)
            if not data:
                return
            # 收到之后再看一眼阀门:冻结是在"数据已经在路上"的瞬间才生效的,
            # 这里必须拦住,否则冻结之后还会漏几包过去。
            while gate.mode == "freeze" and not gate.closed:
                time.sleep(0.02)
            if gate.closed:
                return
            dst.sendall(data)
    except OSError:
        pass


class StubServer(paramiko.ServerInterface):
    def __init__(self, password, quirk=False, authlog=None, offer_ki=False, reject_key=False,
                 otp=False, exec_nonzero=False):
        self._password = password
        self._otp = otp
        self._exec_nonzero = exec_nonzero
        self.exec_commands = {}
        # direct-tcpip 的目标要从这里带出去:paramiko 只负责把请求交给我们裁决,
        # 真正"连到目标再搬字节"是服务端自己的事。按通道号存,免得两条通道串味。
        self.destinations = {}
        # quirk = 老 Comware 的认证状态机:只收密码,先收到 publickey 探测就把
        # 这条连接毒化 —— 之后连正确密码也一律拒。真机(H3C S5560)上踩过。
        self._quirk = quirk
        self._poisoned = False
        self._authlog = authlog
        # offer_ki = 像华为 USG 那样同时广告 password 与 keyboard-interactive,
        # 用来盯着客户端被拒后会不会拿同一串密码换个通道再试一次(那会多耗一次失败计数)。
        self._offer_ki = offer_ki
        # reject_key = 广告 publickey 但一律拒绝,用于验证试登录能如实报告密钥被拒。
        self._reject_key = reject_key

    def _note(self, method, ok):
        if self._authlog:
            try:
                with open(self._authlog, "a", encoding="utf-8") as handle:
                    handle.write(f"{method} {'ok' if ok else 'fail'}\n")
            except OSError:
                pass

    def check_auth_password(self, username, password):
        ok = not self._poisoned and password == self._password
        self._note("password", ok)
        return paramiko.AUTH_SUCCESSFUL if ok else paramiko.AUTH_FAILED

    def check_auth_publickey(self, username, key):
        # 任何公钥都收:UI 演练时设备记录里只挂一个私钥文件,免掉口令弹窗这一步。
        # quirk 的毒化不在这里:paramiko 对不带签名的探测根本不调这个方法,
        # 而真机是任何 publickey 请求都卡状态机 —— 所以在报文层拦(见 handle)。
        ok = not self._poisoned and not self._reject_key
        self._note("publickey", ok)
        return paramiko.AUTH_SUCCESSFUL if ok else paramiko.AUTH_FAILED

    def check_auth_none(self, username):
        # paramiko 默认 none 直接失败,这里显式写出来:客户端靠它拿方式清单。
        self._note("none", False)
        return paramiko.AUTH_FAILED

    def get_allowed_auths(self, username):
        if self._otp:
            return "keyboard-interactive"
        methods = ["password"]
        if self._offer_ki:
            methods.append("keyboard-interactive")
        if not self._quirk:
            methods.append("publickey")
        return ",".join(methods)

    def check_auth_interactive(self, username, submethods):
        if self._otp:
            self._note("keyboard-interactive-prompt", True)
            return paramiko.InteractiveQuery(
                "2FA", "password + otp",
                ("Password:", False),
                ("Verification code:", True))
        # 只记录,不真发追问:本类测试关心的是"客户端有没有在这个通道上浪费一次尝试"。
        self._note("keyboard-interactive", False)
        return paramiko.AUTH_FAILED

    def check_auth_interactive_response(self, username, submethods, responses):
        self._note("interactive-response", responses == [self._password, self._password])
        return paramiko.AUTH_FAILED

    def check_channel_exec_request(self, channel, command):
        if self._exec_nonzero:
            self.exec_commands[channel.get_id()] = command
            return True
        return False

    def note_pkalg(self, alg):
        if not self._authlog:
            return
        try:
            with open(self._authlog, "a", encoding="utf-8") as handle:
                handle.write(f"pkalg {alg}\n")
        except OSError:
            pass

    def check_channel_request(self, kind, chanid):
        if kind in ("session", "direct-tcpip"):
            return paramiko.OPEN_SUCCEEDED
        return paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def check_channel_pty_request(self, channel, term, width, height, pixelwidth, pixelheight, modes):
        return True

    def check_channel_shell_request(self, channel):
        return True

    def check_channel_direct_tcpip_request(self, chanid, origin, destination):
        self.destinations[chanid] = destination
        return paramiko.OPEN_SUCCEEDED


def install_pkalg_hook():
    original = paramiko.AuthHandler._parse_userauth_request

    def logging_parse(self, m):
        m.get_text()
        m.get_text()
        method = m.get_text()
        if method == "publickey":
            m.get_boolean()
            alg = m.get_text()
            server = self.transport.server_object
            if hasattr(server, "note_pkalg"):
                server.note_pkalg(alg)
        m.rewind()
        return original(self, m)

    paramiko.AuthHandler._parse_userauth_request = logging_parse


def serve(sshd_port, password, host_key, stop, quirk, authlog, compress, offer_ki, reject_key, extra):
    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    listener.bind(("127.0.0.1", sshd_port))
    listener.listen(8)
    listener.settimeout(0.5)

    while not stop.is_set():
        try:
            client, _ = listener.accept()
        except socket.timeout:
            continue
        except OSError:
            return
        threading.Thread(target=handle,
                         args=(client, password, host_key, quirk, authlog, compress, offer_ki, reject_key, extra),
                         daemon=True).start()

    listener.close()


def install_quirk_hook():
    """在报文层拦 publickey:不带签名的探测也要毒化,这才是真机的样子。

    paramiko 对不带签名的探测只调 check_auth_publickey 问"这把钥匙行不行",
    而老 Comware 是任何 publickey 请求都卡状态机 —— 所以得在解析入口拦。
    auth_handler 是懒创建的,连接前拿不到实例,只能在类上打补丁;
    非 quirk 的 StubServer 没有 _quirk 标记,直接走原路径。
    """
    original = paramiko.AuthHandler._parse_userauth_request

    def poisoned_parse(self, m):
        server = self.transport.server_object
        if getattr(server, "_quirk", False):
            # 报文开头是 username/service/method 三段,读完倒回去再交给原解析。
            m.get_text()
            m.get_text()
            method = m.get_text()
            m.rewind()
            if method == "publickey":
                server._poisoned = True
                server._note("publickey", False)
        return original(self, m)

    paramiko.AuthHandler._parse_userauth_request = poisoned_parse


def run_rekey_session(transport, channel, server):
    try:
        time.sleep(1.0)
        channel.send(b"rekey-before\r\n")
        transport.renegotiate_keys()
        server._note("rekey", True)
        channel.send(b"rekey-after\r\n")
        channel.send_exit_status(0)
        channel.close()
    except Exception as ex:
        server._note("rekey", False)
        print(f"rekey session ended: {ex}", flush=True)


def run_exec_nonzero(channel, server):
    deadline = time.time() + 8
    while time.time() < deadline and channel.get_id() not in server.exec_commands:
        time.sleep(0.05)
    try:
        channel.sendall(b"partial-output")
        channel.send_stderr(b"stub failure detail\r\n")
        channel.send_exit_status(7)
        channel.close()
    except Exception:
        pass


def handle(client, password, host_key, quirk, authlog, compress, offer_ki, reject_key, extra):
    rekey_shell = extra.get("rekey_shell", False)
    otp = extra.get("otp", False)
    exec_nonzero = extra.get("exec_nonzero", False)
    try:
        transport = paramiko.Transport(client)
        transport.add_server_key(host_key)
        if compress:
            # paramiko 默认只 offer none;开了才 offer zlib@openssh.com/zlib,
            # 用来验证客户端的延迟压缩(认证成功后才启用)。
            transport.use_compression(True)
        server = StubServer(password, quirk, authlog, offer_ki, reject_key, otp, exec_nonzero)
        transport.start_server(server=server)

        rekey_started = False
        exec_started = set()
        while transport.is_active():
            channel = transport.accept(0.2)
            if channel is None:
                continue
            destination = server.destinations.pop(channel.get_id(), None)
            if destination is None:
                if rekey_shell and not rekey_started:
                    rekey_started = True
                    threading.Thread(target=run_rekey_session, args=(transport, channel, server), daemon=True).start()
                if exec_nonzero and channel.get_id() not in exec_started:
                    exec_started.add(channel.get_id())
                    threading.Thread(target=run_exec_nonzero, args=(channel, server), daemon=True).start()
                continue
            threading.Thread(target=bridge, args=(channel, destination), daemon=True).start()
    except Exception as ex:  # 连接断了是常态,不当作错误
        print(f"session ended: {ex}", flush=True)


def bridge(channel, destination):
    """把一条 direct-tcpip 通道接到本机的目标端口上。

    没有这一段,服务端只是"答应了开通道"却什么都不做:客户端写进来的字节石沉大海,
    -L 转发看起来通了,实际转发不了任何东西。
    """
    try:
        sock = socket.create_connection(destination, timeout=5)
    except OSError as ex:
        print(f"bridge: cannot reach {destination}: {ex}", flush=True)
        channel.close()
        return

    print(f"bridge -> {destination}", flush=True)

    def channel_to_socket():
        try:
            while True:
                data = channel.recv(65536)
                if not data:
                    break
                sock.sendall(data)
        except Exception:
            pass
        try:
            sock.shutdown(socket.SHUT_WR)
        except OSError:
            pass

    threading.Thread(target=channel_to_socket, daemon=True).start()

    try:
        while True:
            data = sock.recv(65536)
            if not data:
                break
            channel.sendall(data)
    except Exception:
        pass

    channel.close()
    sock.close()


def watch_control(path, gate):
    """控制文件是外部改的,读失败(正在被写)就下一轮再来。"""
    while not gate.closed:
        time.sleep(0.2)
        try:
            with open(path, "r", encoding="utf-8") as handle:
                mode = (json.load(handle) or {}).get("mode", "ok")
        except (OSError, ValueError):
            continue

        if mode == "freeze":
            gate.freeze()
        elif mode == "ok":
            gate.resume()
        elif mode == "drop":
            gate.drop()
            return


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--gateway", type=int, default=0, help="对外端口,0 = 自动分配")
    parser.add_argument("--sshd", type=int, default=0, help="内部 sshd 端口,0 = 自动分配")
    parser.add_argument("--password", default="talos-stub")
    parser.add_argument("--control", help="模式控制文件")
    parser.add_argument("--ready", help="启动完成后把网关端口写进这个文件")
    parser.add_argument("--quirk", action="store_true",
                        help="模拟老 Comware:只收密码,publickey 先到则毒化连接")
    parser.add_argument("--authlog", help="把每次认证尝试(方式+结果)追加到这个文件")
    parser.add_argument("--compress", action="store_true",
                        help="offer zlib@openssh.com/zlib 压缩,验证客户端压缩通道")
    parser.add_argument("--offer-ki", action="store_true",
                        help="同时广告 keyboard-interactive(模拟华为 USG),记录客户端是否换通道重试")
    parser.add_argument("--reject-key", action="store_true",
                        help="广告 publickey 但一律拒绝,验证试登录对密钥被拒的判定")
    parser.add_argument("--host-key", default="", help="固定测试主机密钥 PEM 路径")
    parser.add_argument("--rekey-shell", action="store_true", help="shell 打开后主动重协商一次再发数据并关闭")
    parser.add_argument("--otp", action="store_true", help="keyboard-interactive 同时问密码与 OTP 验证码")
    parser.add_argument("--exec-nonzero", action="store_true", help="exec 命令返回退出码 7 与 stderr")
    parser.add_argument("--log-pkalg", action="store_true", help="把公钥请求里的签名算法名写入 authlog")
    args = parser.parse_args()

    if args.quirk:
        install_quirk_hook()
    if args.log_pkalg:
        install_pkalg_hook()
    extra = {"rekey_shell": args.rekey_shell, "otp": args.otp, "exec_nonzero": args.exec_nonzero}

    sshd = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sshd.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sshd.bind(("127.0.0.1", args.sshd))
    sshd_port = sshd.getsockname()[1]
    sshd.close()

    # 未指定时现场生成;测试通过 --host-key 固定身份。
    host_key = (paramiko.RSAKey.from_private_key_file(args.host_key)
                if args.host_key else paramiko.RSAKey.generate(2048))
    stop = threading.Event()
    threading.Thread(target=serve,
                     args=(sshd_port, args.password, host_key, stop, args.quirk, args.authlog,
                           args.compress, args.offer_ki, args.reject_key, extra),
                     daemon=True).start()

    # 等 sshd 真的开始监听再对外开网关,否则第一个连接会撞空。
    for _ in range(100):
        try:
            probe = socket.create_connection(("127.0.0.1", sshd_port), timeout=1)
            probe.close()
            break
        except OSError:
            time.sleep(0.1)

    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    listener.bind(("127.0.0.1", args.gateway))
    listener.listen(8)
    port = listener.getsockname()[1]

    if args.ready:
        with open(args.ready, "w", encoding="utf-8") as handle:
            handle.write(str(port))

    print(f"stub ssh ready: gateway=127.0.0.1:{port} sshd=127.0.0.1:{sshd_port}", flush=True)

    gate = Gate()
    if args.control:
        threading.Thread(target=watch_control, args=(args.control, gate), daemon=True).start()

    try:
        accept_loop(listener, sshd_port, gate)
    except KeyboardInterrupt:
        pass
    finally:
        stop.set()


if __name__ == "__main__":
    sys.exit(main())
