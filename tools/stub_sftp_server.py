"""本机假 SSH 服务端,专门用来验证 SFTP 自动挂载。

它提供完整的 SFTP 子系统(能列目录、能读写文件),
所以 TalosDesk 连上它之后应该自动展开底部的文件面板。

用法:
    python tools/stub_sftp_server.py --port 2222 --root <目录> [--no-sftp]

--no-sftp 用来模拟"不支持 SFTP 的网络设备":服务端会拒绝子系统请求,
客户端应当收到 CHANNEL_FAILURE,然后安静地收起文件面板而不是弹错误。

不需要真口令 —— 口令写死在 --password 里。
"""

import argparse
import errno
import os
import socket
import threading

import paramiko


class StubFileHandle(paramiko.SFTPHandle):
    """真实文件句柄:stat 走真实路径,别让基类返回 UNSUPPORTED。"""

    def stat(self):
        try:
            return paramiko.SFTPAttributes.from_stat(os.stat(self.filename))
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)


class StubSftpInterface(paramiko.SFTPServerInterface):
    """把 SFTP 的虚拟路径映射到 --root 指定的真实目录上。"""

    def __init__(self, server, root):
        super().__init__(server)
        self.root = os.path.abspath(root)

    # ---- 路径 ----

    def _real(self, path):
        """把客户端给的路径落到 root 之下,顺手挡住 ../ 逃逸。"""
        if not path or path == ".":
            path = "/"
        path = path.replace("\\", "/")
        if not path.startswith("/"):
            path = "/" + path

        parts = []
        for part in path.split("/"):
            if part in ("", "."):
                continue
            if part == "..":
                if parts:
                    parts.pop()
                continue
            parts.append(part)

        return os.path.join(self.root, *parts)

    def canonicalize(self, path):
        return "/" + "/".join(
            p for p in self._real(path)[len(self.root):].replace("\\", "/").split("/") if p
        )

    # ---- 目录 ----

    def list_folder(self, path):
        real = self._real(path)
        if not os.path.isdir(real):
            return paramiko.SFTP_NO_SUCH_FILE

        try:
            names = os.listdir(real)
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)

        attrs = []
        for name in names:
            full = os.path.join(real, name)
            try:
                attrs.append(paramiko.SFTPAttributes.from_stat(os.stat(full), filename=name))
            except OSError:
                continue
        return attrs

    def stat(self, path):
        try:
            return paramiko.SFTPAttributes.from_stat(os.stat(self._real(path)))
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)

    def lstat(self, path):
        try:
            return paramiko.SFTPAttributes.from_stat(os.lstat(self._real(path)))
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)

    # ---- 文件 ----

    def open(self, path, flags, attr):
        real = self._real(path)

        # 注意 os.O_RDONLY 是 0,拿它做位与永远为假 ——
        # 所以判断"能不能写"要靠 O_WRONLY/O_RDWR,而不是反过来。
        writable = bool(flags & (os.O_WRONLY | os.O_RDWR))

        try:
            if writable:
                if flags & os.O_CREAT and not os.path.exists(real):
                    os.makedirs(os.path.dirname(real), exist_ok=True)
                    file = open(real, "w+b")
                elif flags & os.O_TRUNC:
                    file = open(real, "w+b")
                else:
                    file = open(real, "r+b")

                handle = StubFileHandle(flags)
                handle.filename = real
                # 读写共用一个文件对象:基类只维护一个位置游标,
                # 两个对象各记各的位置会互相把游标搅乱。
                handle.readfile = file
                handle.writefile = file
                return handle

            handle = StubFileHandle(flags)
            handle.filename = real
            handle.readfile = open(real, "rb")
            return handle
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)

    def remove(self, path):
        try:
            os.remove(self._real(path))
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)
        return paramiko.SFTP_OK

    def rename(self, oldpath, newpath):
        try:
            os.rename(self._real(oldpath), self._real(newpath))
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)
        return paramiko.SFTP_OK

    def mkdir(self, path, attr):
        try:
            os.mkdir(self._real(path))
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)
        return paramiko.SFTP_OK

    def rmdir(self, path):
        try:
            os.rmdir(self._real(path))
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)
        return paramiko.SFTP_OK


class StubServer(paramiko.ServerInterface):
    """认证一律放行,其它都走默认。

    require_key=True 时只认公钥:none/密码都拒 ——
    用来逼客户端真的拿出私钥(验带口令私钥的解密链路)。
    """

    def __init__(self, require_key=False):
        super().__init__()
        self.require_key = require_key

    def check_auth_password(self, username, password):
        if self.require_key:
            return paramiko.AUTH_FAILED
        return paramiko.AUTH_SUCCESSFUL

    def check_auth_publickey(self, username, key):
        return paramiko.AUTH_SUCCESSFUL

    def check_auth_none(self, username):
        if self.require_key:
            return paramiko.AUTH_FAILED
        return paramiko.AUTH_SUCCESSFUL

    def get_allowed_auths(self, username):
        if self.require_key:
            return "publickey"
        return "password,publickey,none"

    def check_channel_request(self, kind, chanid):
        if kind == "session":
            return paramiko.OPEN_SUCCEEDED
        return paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED


def serve(host, port, root, no_sftp, ready, require_key=False):
    host_key = paramiko.RSAKey.generate(2048)

    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind((host, port))
    sock.listen(16)

    actual = sock.getsockname()[1]
    print(f"stub sftp server on {host}:{actual} root={root} sftp={'off' if no_sftp else 'on'}", flush=True)

    # 端口 0 时是系统挑的,得把实际端口告诉调用方。
    # 注意别把变量叫 handle —— 下面同名的是处理连接的函数,会被盖掉。
    if ready:
        with open(ready, "w", encoding="utf-8") as ready_file:
            ready_file.write(str(actual))

    while True:
        client, _ = sock.accept()
        threading.Thread(target=handle, args=(client, host_key, root, no_sftp, require_key), daemon=True).start()


def handle(client, host_key, root, no_sftp, require_key=False):
    try:
        transport = paramiko.Transport(client)
        transport.add_server_key(host_key)

        # 不注册 handler 时,paramiko 的默认实现会直接回 CHANNEL_FAILURE ——
        # 这正好是网络设备拒绝 SFTP 子系统的情形。
        if not no_sftp:
            transport.set_subsystem_handler("sftp", paramiko.SFTPServer, StubSftpInterface, root)

        transport.start_server(server=StubServer(require_key))

        channel = transport.accept(20)
        if channel is None:
            return

        while transport.is_active():
            transport.join(0.5)
    except Exception as exc:  # noqa: BLE001 - 测试桩,报错打出来就行
        print(f"connection error: {exc}", flush=True)
    finally:
        try:
            client.close()
        except OSError:
            pass


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=2222)
    parser.add_argument("--root", default=os.path.expanduser("~"))
    parser.add_argument("--password", default="test")
    parser.add_argument("--no-sftp", action="store_true",
                        help="模拟不支持 SFTP 的网络设备")
    parser.add_argument("--require-key", action="store_true",
                        help="只认公钥认证:none/密码都拒,逼客户端用私钥")
    parser.add_argument("--ready", default="", help="就绪后把端口写到这个文件")
    args = parser.parse_args()

    root = os.path.abspath(args.root)
    os.makedirs(root, exist_ok=True)

    serve(args.host, args.port, root, args.no_sftp, args.ready, args.require_key)


if __name__ == "__main__":
    main()
