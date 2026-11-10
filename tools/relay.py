"""Loopback TCP relay, used by the live reconnect drill.

Listens on 127.0.0.1:--port and forwards every connection to --upstream.  Killing the
process is the cleanest way to reproduce "the link really went away": the client sees a
reset, the server sees a drop, and nothing in between pretends to still be alive.  The
far end stays the real sshd, so a reconnect really does re-authenticate and really does
re-request the forward.

    python tools/relay.py --port 62000 --upstream 203.0.113.27:22 --ready ready.txt
"""

import argparse
import socket
import threading


def pump(src, dst):
    try:
        while True:
            data = src.recv(16384)
            if not data:
                break
            dst.sendall(data)
    except OSError:
        pass
    finally:
        try:
            dst.shutdown(socket.SHUT_WR)
        except OSError:
            pass


def handle(client, upstream_host, upstream_port):
    try:
        upstream = socket.create_connection((upstream_host, upstream_port), timeout=10)
    except OSError:
        client.close()
        return

    upstream.settimeout(None)
    client.settimeout(None)

    back = threading.Thread(target=pump, args=(upstream, client), daemon=True)
    back.start()
    pump(client, upstream)
    back.join(1)

    try:
        client.close()
    except OSError:
        pass
    try:
        upstream.close()
    except OSError:
        pass


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, required=True)
    parser.add_argument("--upstream", required=True, help="host:port to forward to")
    parser.add_argument("--ready", default="", help="write this file once listening")
    args = parser.parse_args()

    host, port = args.upstream.rsplit(":", 1)
    port = int(port)

    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    listener.bind(("127.0.0.1", args.port))
    listener.listen(64)

    if args.ready:
        with open(args.ready, "w", encoding="ascii") as f:
            f.write(str(args.port))

    print("relay 127.0.0.1:%d -> %s:%d" % (args.port, host, port), flush=True)

    while True:
        try:
            client, _ = listener.accept()
        except OSError:
            return
        threading.Thread(target=handle, args=(client, host, port), daemon=True).start()


if __name__ == "__main__":
    main()
