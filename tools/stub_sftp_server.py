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
import hashlib
import os
import socket
import struct
import threading

import paramiko
from paramiko.message import Message
from paramiko.sftp import (
    CMD_EXTENDED,
    CMD_EXTENDED_REPLY,
    CMD_INIT,
    CMD_VERSION,
    SFTP_FAILURE,
    SFTP_OK,
    SFTP_OP_UNSUPPORTED,
)

# paramiko 默认只注册 md5/sha1;测试桩补上强哈希扩展。
paramiko.sftp_server._hash_class["sha256"] = hashlib.sha256


class StubFileHandle(paramiko.SFTPHandle):
    """真实文件句柄:stat 走真实路径,别让基类返回 UNSUPPORTED。"""

    def stat(self):
        try:
            return paramiko.SFTPAttributes.from_stat(os.stat(self.filename))
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)


class StubSftpInterface(paramiko.SFTPServerInterface):
    """把 SFTP 的虚拟路径映射到 --root 指定的真实目录上。"""

    def __init__(self, server, root, malicious_names=False, fake_symlink=False,
                 realpath_home=None):
        super().__init__(server)
        self.root = os.path.abspath(root)
        self.malicious_names = malicious_names
        self.fake_symlink = fake_symlink
        # 模拟 OpenSSH 的 sftp-server:对 REALPATH "." 回的是家目录绝对路径(如 /root)。
        # 留空则维持 paramiko 默认行为(回 "/")。
        self.realpath_home = realpath_home or ""
        self.trace = False

    def record(self, text):
        if self.trace:
            with open(os.path.join(self.root, "operations.log"), "a", encoding="utf-8") as log:
                log.write(text + "\n")

    # ---- 路径 ----

    def _strip_home(self, path):
        """把家目录前缀折回桩根目录,让 /root/xxx 落到 --root 之下。"""
        home = self.realpath_home
        if not home:
            return path
        if path == home:
            return "/"
        if path.startswith(home + "/"):
            return path[len(home):]
        return path

    def _real(self, path):
        """把客户端给的路径落到 root 之下,顺手挡住 ../ 逃逸。"""
        if not path or path == ".":
            path = "/"
        path = self._strip_home(path)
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
        if self.realpath_home and path in ("", ".", "./"):
            return self.realpath_home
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
                attrs.append(paramiko.SFTPAttributes.from_stat(os.lstat(full), filename=name))
            except OSError:
                continue
        if self.malicious_names:
            attrs.append(paramiko.SFTPAttributes.from_stat(os.stat(real), filename="../escape.txt"))
        return attrs

    def stat(self, path):
        try:
            return paramiko.SFTPAttributes.from_stat(os.stat(self._real(path)))
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)

    def lstat(self, path):
        if self.fake_symlink and path == "/linked.txt":
            attrs = paramiko.SFTPAttributes()
            attrs.st_mode = 0o120777
            attrs.st_size = len("target-content")
            return attrs
        try:
            return paramiko.SFTPAttributes.from_stat(os.lstat(self._real(path)))
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)

    # ---- 文件 ----

    def open(self, path, flags, attr):
        real = self._real(path)
        self.record(f"OPEN {path} {flags}")

        # 注意 os.O_RDONLY 是 0,拿它做位与永远为假 ——
        # 所以判断"能不能写"要靠 O_WRONLY/O_RDWR,而不是反过来。
        writable = bool(flags & (os.O_WRONLY | os.O_RDWR))

        try:
            if writable:
                if flags & os.O_CREAT:
                    os.makedirs(os.path.dirname(real), exist_ok=True)
                fd = os.open(real, flags | getattr(os, "O_BINARY", 0),
                             attr.st_mode if attr.st_mode is not None else 0o666)
                file = os.fdopen(fd, "r+b")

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
        self.record(f"RENAME {oldpath} {newpath}")
        try:
            os.replace(self._real(oldpath), self._real(newpath))
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)
        return paramiko.SFTP_OK

    def posix_rename(self, oldpath, newpath):
        return self.rename(oldpath, newpath)

    def link(self, oldpath, newpath):
        try:
            os.link(self._real(oldpath), self._real(newpath))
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

    def chattr(self, path, attr):
        try:
            if attr.st_uid is not None and attr.st_gid is not None and hasattr(os, "chown"):
                os.chown(self._real(path), attr.st_uid, attr.st_gid)
            if attr.st_mode is not None:
                os.chmod(self._real(path), attr.st_mode & 0o7777)
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)
        return paramiko.SFTP_OK


class StubSftpServer(paramiko.SFTPServer):
    """在标准 paramiko 行为上注入协议边界与故障用例。"""

    def __init__(self, channel, name, server, *args, **kwargs):
        self.extended_data = kwargs.pop("extended_data", False)
        self.readdir_failure = kwargs.pop("readdir_failure", False)
        self.rename_failure = kwargs.pop("rename_failure", False)
        self.no_lstat = kwargs.pop("no_lstat", False)
        self.no_posix_rename = kwargs.pop("no_posix_rename", False)
        self.no_link = kwargs.pop("no_link", False)
        self.hardlink_only = kwargs.pop("hardlink_only", False)
        self.read_failure_after = kwargs.pop("read_failure_after", None)
        self.write_failure_after = kwargs.pop("write_failure_after", None)
        self.no_hash = kwargs.pop("no_hash", False)
        self.hash_unsupported = kwargs.pop("hash_unsupported", False)
        self.close_failure = kwargs.pop("close_failure", False)
        self.edit_mutation = kwargs.pop("edit_mutation", False)
        trace = kwargs.pop("trace", False)
        super().__init__(channel, name, server, *args, **kwargs)
        self.server.trace = trace

    def _send_server_version(self):
        packet_type, data = self._read_packet()
        if packet_type != CMD_INIT:
            raise paramiko.SFTPError("Incompatible sftp protocol")
        version = struct.unpack(">I", data[:4])[0]
        extensions = []
        if not self.no_hash:
            extensions += ["check-file", "sha256"]
        if not self.no_lstat:
            extensions += ["lstat@openssh.com", ""]
        if not self.no_posix_rename:
            extensions += ["posix-rename@openssh.com", ""]
        if not self.no_link:
            extensions += ["hardlink@openssh.com" if self.hardlink_only else "link@openssh.com", ""]
        message = Message()
        message.add_int(3)
        message.add(*extensions)
        self._send_packet(CMD_VERSION, message)
        if self.extended_data:
            self.sock.sendall_stderr(b"diagnostic-on-extended-data")
        return version

    def _process(self, packet_type, request_number, message):
        if packet_type in (paramiko.sftp.CMD_WRITE, paramiko.sftp.CMD_CLOSE):
            saved = Message(message.get_remainder())
            handle = saved.get_binary()
            file = self.file_table.get(handle)
            path = getattr(file, "filename", "")
            operation = "WRITE" if packet_type == paramiko.sftp.CMD_WRITE else "CLOSE"
            self.server.record(f"{operation} {os.path.basename(path)}")
            if os.path.basename(path).startswith(".talos-edit-"):
                if packet_type == paramiko.sftp.CMD_WRITE and self.edit_mutation:
                    self.edit_mutation = False
                    target = self.server._real("/edit.txt")
                    previous = os.stat(target)
                    with open(target, "wb") as changed:
                        changed.write(b"other")
                    os.utime(target, ns=(previous.st_atime_ns, previous.st_mtime_ns))
                if packet_type == paramiko.sftp.CMD_CLOSE and self.close_failure:
                    self.close_failure = False
                    self.file_table.pop(handle).close()
                    self._send_status(request_number, SFTP_FAILURE, "injected-close-failure")
                    return
        if packet_type == paramiko.sftp.CMD_READ and self.read_failure_after is not None:
            if self.read_failure_after == 0:
                self.read_failure_after = -1
                self._send_status(request_number, SFTP_FAILURE, "injected-read-failure")
                return
            if self.read_failure_after > 0:
                self.read_failure_after -= 1

        if packet_type == paramiko.sftp.CMD_WRITE and self.write_failure_after is not None:
            if self.write_failure_after == 0:
                self.write_failure_after = -1
                self._send_status(request_number, SFTP_FAILURE, "injected-write-failure")
                return
            if self.write_failure_after > 0:
                self.write_failure_after -= 1

        if packet_type == CMD_EXTENDED:
            # Paramiko 4 的 Message 不再暴露私有游标;保存剩余报文,供未知扩展回退。
            saved_data = message.asbytes()
            tag = message.get_text()
            if tag == "lstat@openssh.com" and not self.no_lstat:
                path = message.get_text()
                result = self.server.lstat(path)
                if isinstance(result, paramiko.SFTPAttributes):
                    self._response(request_number, paramiko.sftp.CMD_ATTRS, result)
                else:
                    self._send_status(request_number, result)
                return
            if tag in ("link@openssh.com", "hardlink@openssh.com") and not self.no_link:
                oldpath = message.get_text()
                newpath = message.get_text()
                self._send_status(request_number, self.server.link(oldpath, newpath))
                return
            if tag == "posix-rename@openssh.com" and not self.no_posix_rename:
                oldpath = message.get_text()
                newpath = message.get_text()
                if self.rename_failure:
                    self.rename_failure = False
                    self._send_status(request_number, SFTP_FAILURE, "injected-rename-failure")
                else:
                    self._send_status(request_number, self.server.posix_rename(oldpath, newpath))
                return
            message = Message(saved_data)
            # asbytes() 包含请求号;Paramiko 调用 _process 时游标已经越过它。
            message.get_int()

        super()._process(packet_type, request_number, message)

    def _check_file(self, request_number, message):
        """按客户端请求返回单个整区间 SHA256,避免分块摘要被误当成整文件摘要。"""
        handle = message.get_binary()
        algorithms = message.get_list()
        start = message.get_int64()
        length = message.get_int64()
        block_size = message.get_int()
        if self.no_hash or self.hash_unsupported or "sha256" not in algorithms:
            self._send_status(request_number, SFTP_OP_UNSUPPORTED, "sha256 unavailable")
            return
        if handle not in self.file_table:
            self._send_status(request_number, paramiko.SFTP_BAD_MESSAGE, "Invalid handle")
            return
        if block_size < 256:
            self._send_status(request_number, SFTP_FAILURE, "Block size too small")
            return
        file_handle = self.file_table[handle]
        if length == 0:
            attrs = file_handle.stat()
            if not isinstance(attrs, paramiko.SFTPAttributes):
                self._send_status(request_number, attrs, "Unable to stat file")
                return
            length = attrs.st_size - start

        digest = hashlib.sha256()
        position = start
        remaining = length
        while remaining > 0:
            data = file_handle.read(position, min(65536, remaining))
            if not isinstance(data, bytes) or not data:
                self._send_status(request_number, SFTP_FAILURE, "Unable to hash file")
                return
            digest.update(data)
            position += len(data)
            remaining -= len(data)

        response = Message()
        response.add_int(request_number)
        response.add_string("check-file")
        response.add_string("sha256")
        response.add_bytes(digest.digest())
        self._send_packet(CMD_EXTENDED_REPLY, response)

    def _read_folder(self, request_number, folder):
        if self.readdir_failure:
            self.readdir_failure = False
            self._send_status(request_number, paramiko.SFTP_FAILURE, "injected-readdir-failure")
            return
        super()._read_folder(request_number, folder)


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


def serve(host, port, root, no_sftp, ready, require_key=False,
          extended_data=False, readdir_failure=False, host_key_path="",
          rename_failure=False, no_lstat=False, no_posix_rename=False,
          no_link=False, read_failure_after=None, malicious_names=False,
          fake_symlink=False, no_hash=False, write_failure_after=None,
          hash_unsupported=False, realpath_home="", hardlink_only=False,
          close_failure=False, edit_mutation=False, trace=False):
    host_key = (paramiko.RSAKey.from_private_key_file(host_key_path)
                if host_key_path else paramiko.RSAKey.generate(2048))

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
        threading.Thread(
            target=handle,
            args=(client, host_key, root, no_sftp, require_key, extended_data,
                  readdir_failure, rename_failure, no_lstat, no_posix_rename,
                  no_link, read_failure_after, malicious_names, fake_symlink,
                  no_hash, write_failure_after, hash_unsupported, realpath_home,
                  hardlink_only, close_failure, edit_mutation, trace),
            daemon=True,
        ).start()


def handle(client, host_key, root, no_sftp, require_key=False,
            extended_data=False, readdir_failure=False, rename_failure=False,
            no_lstat=False, no_posix_rename=False, no_link=False,
            read_failure_after=None, malicious_names=False, fake_symlink=False,
            no_hash=False, write_failure_after=None, hash_unsupported=False,
            realpath_home="", hardlink_only=False, close_failure=False,
            edit_mutation=False, trace=False):
    try:
        transport = paramiko.Transport(client)
        transport.add_server_key(host_key)

        # 不注册 handler 时,paramiko 的默认实现会直接回 CHANNEL_FAILURE ——
        # 这正好是网络设备拒绝 SFTP 子系统的情形。
        if not no_sftp:
            transport.set_subsystem_handler(
                "sftp", StubSftpServer, StubSftpInterface, root, malicious_names,
                fake_symlink, extended_data=extended_data, readdir_failure=readdir_failure,
                rename_failure=rename_failure, no_lstat=no_lstat,
                no_posix_rename=no_posix_rename, no_link=no_link,
                hardlink_only=hardlink_only,
                read_failure_after=read_failure_after,
                write_failure_after=write_failure_after, no_hash=no_hash,
                hash_unsupported=hash_unsupported, realpath_home=realpath_home,
                close_failure=close_failure, edit_mutation=edit_mutation, trace=trace,
            )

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
    parser.add_argument("--extended-data", action="store_true",
                        help="协商后发送 CHANNEL_EXTENDED_DATA,验证它不污染 SFTP 流")
    parser.add_argument("--readdir-failure", action="store_true",
                        help="第一次 READDIR 返回非 EOF STATUS")
    parser.add_argument("--ready", default="", help="就绪后把端口写到这个文件")
    parser.add_argument("--host-key", default="", help="固定测试主机密钥 PEM 路径")
    parser.add_argument("--rename-failure", action="store_true", help="第一次原子 rename 失败")
    parser.add_argument("--no-lstat", action="store_true", help="不声明 lstat 扩展")
    parser.add_argument("--no-posix-rename", action="store_true", help="不声明原子 rename 扩展")
    parser.add_argument("--no-link", action="store_true", help="不声明原子 no-clobber link 扩展")
    parser.add_argument("--hardlink-only", action="store_true",
                        help="像 OpenSSH 一样只声明 hardlink@openssh.com(不声明 link@openssh.com)")
    parser.add_argument("--read-failure-after", type=int, default=None, help="成功读取 N 块后注入失败")
    parser.add_argument("--malicious-names", action="store_true", help="READDIR 返回 ../escape.txt")
    parser.add_argument("--fake-symlink", action="store_true", help="LSTAT 把 /linked.txt 模拟为符号链接")
    parser.add_argument("--no-hash", action="store_true", help="不声明 check-file/SHA256 扩展")
    parser.add_argument("--write-failure-after", type=int, default=None, help="成功写入 N 块后注入失败")
    parser.add_argument("--hash-unsupported", action="store_true", help="声明 check-file 但实际返回不支持")
    parser.add_argument("--realpath-home", default="",
                        help="模拟 OpenSSH:REALPATH '.' 回这个家目录绝对路径(如 /root)")
    parser.add_argument("--close-failure", action="store_true", help="文本临时文件关闭失败")
    parser.add_argument("--edit-mutation", action="store_true", help="写文本临时文件时修改目标")
    parser.add_argument("--trace", action="store_true", help="记录文件操作顺序")
    args = parser.parse_args()

    root = os.path.abspath(args.root)
    os.makedirs(root, exist_ok=True)

    serve(
        args.host, args.port, root, args.no_sftp, args.ready, args.require_key,
        args.extended_data, args.readdir_failure, args.host_key,
        args.rename_failure, args.no_lstat, args.no_posix_rename, args.no_link,
        args.read_failure_after, args.malicious_names, args.fake_symlink,
        args.no_hash, args.write_failure_after, args.hash_unsupported,
        args.realpath_home, args.hardlink_only, args.close_failure, args.edit_mutation, args.trace,
    )


if __name__ == "__main__":
    main()
