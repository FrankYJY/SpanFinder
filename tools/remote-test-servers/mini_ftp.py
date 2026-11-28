#!/usr/bin/env python3
"""Tiny dependency-free FTP/FTPS server for SPAN remote-provider tests.

This is intentionally minimal (passive mode, Unix LIST, REST/APPE, MFMT) and
only meant for localhost integration tests. It is not a production server.

Usage:
  python mini_ftp.py --root C:\\Temp\\ftp-root --port 2121 \
      --tls-port 2122 --cert cert.pem --key key.pem
"""
from __future__ import annotations

import argparse
import datetime as dt
import os
import socket
import ssl
import stat
import threading
import time
from pathlib import Path

BUFFER = 256 * 1024


class FtpState:
    def __init__(self, root: Path, user: str, password: str,
                 tls_context: ssl.SSLContext | None, implicit_tls: bool = False):
        self.root = root
        self.user = user
        self.password = password
        self.tls_context = tls_context
        self.implicit_tls = implicit_tls


def safe_path(root: Path, cwd: str, arg: str) -> Path:
    arg = (arg or "").strip().strip('"')
    if arg.startswith("/"):
        rel = arg[1:]
    else:
        rel = (cwd.strip("/") + "/" + arg).lstrip("/")
    target = (root / rel).resolve()
    if root.resolve() not in target.parents and target != root.resolve():
        raise PermissionError("path escapes root")
    return target


def ftp_time(path: Path) -> str:
    return dt.datetime.fromtimestamp(path.stat().st_mtime).strftime("%Y%m%d%H%M%S")


def list_line(path: Path) -> str:
    st = path.stat()
    mode = stat.filemode(st.st_mode)
    when = dt.datetime.fromtimestamp(st.st_mtime).strftime("%b %d %H:%M")
    name = path.name
    return f"{mode} 1 owner group {st.st_size:>10} {when} {name}\r\n"


def send(conn: socket.socket, text: str) -> None:
    conn.sendall(text.encode("utf-8", "replace"))


class Handler:
    def __init__(self, conn: socket.socket, addr, state: FtpState):
        self.conn = conn
        self.addr = addr
        self.state = state
        self.cwd = "/"
        self.rest = 0
        self.pasv: socket.socket | None = None
        self.secure = False
        self.prot_private = False
        self.quit = False
        self.buffer = b""

    def readline(self) -> str | None:
        while b"\n" not in self.buffer:
            chunk = self.conn.recv(4096)
            if not chunk:
                return None
            self.buffer += chunk
        line, self.buffer = self.buffer.split(b"\n", 1)
        return line.rstrip(b"\r").decode("utf-8", "replace")

    def open_data(self) -> socket.socket:
        if self.pasv is None:
            raise RuntimeError("no passive listener")
        data, _ = self.pasv.accept()
        self.pasv.close()
        self.pasv = None
        if self.secure and self.prot_private and self.state.tls_context:
            data = self.state.tls_context.wrap_socket(data, server_side=True)
        return data

    def reply(self, text: str) -> None:
        send(self.conn, text + "\r\n")

    def run(self) -> None:
        self.reply("220 SPAN mini FTP ready")
        while not self.quit:
            line = self.readline()
            if line is None:
                break
            parts = line.split(" ", 1)
            cmd = parts[0].upper()
            arg = parts[1] if len(parts) > 1 else ""
            try:
                self.dispatch(cmd, arg)
            except Exception as ex:
                self.reply(f"550 {ex}")
        try:
            self.conn.close()
        except OSError:
            pass

    def dispatch(self, cmd: str, arg: str) -> None:
        if cmd == "USER":
            self.reply("331 password required")
        elif cmd == "PASS":
            if arg == self.state.password or not self.state.password:
                self.reply("230 logged in")
            else:
                self.reply("530 login incorrect")
        elif cmd == "SYST":
            self.reply("215 UNIX Type: L8")
        elif cmd == "FEAT":
            self.reply("211-Features:")
            send(self.conn, " SIZE\r\n MDTM\r\n MFMT\r\n REST STREAM\r\n UTF8\r\n")
            self.reply("211 End")
        elif cmd in ("OPTS", "TYPE"):
            self.reply("200 ok")
        elif cmd == "PWD":
            self.reply(f'257 "{self.cwd}"')
        elif cmd == "CWD":
            target = safe_path(self.state.root, self.cwd, arg)
            if target.is_dir():
                rel = str(target.relative_to(self.state.root.resolve())).replace("\\", "/")
                self.cwd = "/" if rel in ("", ".") else "/" + rel.rstrip("/")
                self.reply("250 changed")
            else:
                self.reply("550 no such directory")
        elif cmd == "PASV":
            self.pasv = socket.socket()
            self.pasv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            self.pasv.bind(("127.0.0.1", 0))
            self.pasv.listen(1)
            self.pasv.settimeout(10)
            port = self.pasv.getsockname()[1]
            self.reply(f"227 Entering Passive Mode (127,0,0,1,{port >> 8},{port & 0xff})")
        elif cmd == "EPSV":
            self.pasv = socket.socket()
            self.pasv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            self.pasv.bind(("127.0.0.1", 0))
            self.pasv.listen(1)
            self.pasv.settimeout(10)
            self.reply(f"229 Entering Extended Passive Mode (|||{self.pasv.getsockname()[1]}|)")
        elif cmd in ("LIST", "NLST"):
            path_arg = " ".join(x for x in arg.split() if not x.startswith("-")).strip()
            target = safe_path(self.state.root, self.cwd, path_arg)
            if not target.exists():
                self.reply("550 no such path")
                return
            self.reply("150 opening data connection")
            data = self.open_data()
            try:
                if target.is_dir():
                    entries = sorted(target.iterdir(), key=lambda p: p.name.lower())
                else:
                    entries = [target]
                for entry in entries:
                    name = entry.name
                    if entry.is_dir():
                        line = f"{stat.filemode(entry.stat().st_mode)} 1 owner group 0 Jan 01 00:00 {name}\r\n"
                    else:
                        line = list_line(entry)
                    data.sendall(line.encode("utf-8", "replace"))
            finally:
                data.close()
            self.reply("226 transfer complete")
        elif cmd == "SIZE":
            target = safe_path(self.state.root, self.cwd, arg)
            if target.is_file():
                self.reply(f"213 {target.stat().st_size}")
            else:
                self.reply("550 not a file")
        elif cmd == "MDTM":
            target = safe_path(self.state.root, self.cwd, arg)
            if target.is_file():
                self.reply(f"213 {ftp_time(target)}")
            else:
                self.reply("550 not a file")
        elif cmd == "MFMT":
            parts = arg.split(" ", 1)
            if len(parts) != 2:
                self.reply("501 syntax")
                return
            stamp, name = parts
            target = safe_path(self.state.root, self.cwd, name)
            if not target.is_file():
                self.reply("550 not a file")
                return
            moment = dt.datetime.strptime(stamp[:14], "%Y%m%d%H%M%S").replace(
                tzinfo=dt.timezone.utc)
            ts = moment.timestamp()
            os.utime(target, (ts, ts))
            self.reply("213 modify time set")
        elif cmd == "REST":
            try:
                self.rest = int(arg)
                self.reply("350 restart position accepted")
            except ValueError:
                self.reply("501 bad offset")
        elif cmd == "RETR":
            target = safe_path(self.state.root, self.cwd, arg)
            if not target.is_file():
                self.reply("550 no such file")
                return
            self.reply("150 opening data")
            data = self.open_data()
            try:
                with target.open("rb") as source:
                    source.seek(self.rest)
                    while True:
                        chunk = source.read(BUFFER)
                        if not chunk:
                            break
                        data.sendall(chunk)
            finally:
                data.close()
                self.rest = 0
            self.reply("226 done")
        elif cmd in ("STOR", "APPE"):
            target = safe_path(self.state.root, self.cwd, arg)
            target.parent.mkdir(parents=True, exist_ok=True)
            self.reply("150 opening data")
            data = self.open_data()
            try:
                if cmd == "APPE":
                    mode = "ab"
                elif self.rest and target.exists():
                    mode = "r+b"
                else:
                    mode = "wb"
                with target.open(mode) as dest:
                    if cmd == "STOR" and self.rest:
                        dest.seek(self.rest)
                    while True:
                        chunk = data.recv(BUFFER)
                        if not chunk:
                            break
                        dest.write(chunk)
            finally:
                data.close()
                self.rest = 0
            self.reply("226 stored")
        elif cmd == "DELE":
            target = safe_path(self.state.root, self.cwd, arg)
            if target.is_file():
                target.unlink()
                self.reply("250 deleted")
            else:
                self.reply("550 no such file")
        elif cmd == "MKD":
            target = safe_path(self.state.root, self.cwd, arg)
            target.mkdir(parents=True, exist_ok=True)
            self.reply(f'257 "{target.name}" created')
        elif cmd == "RMD":
            target = safe_path(self.state.root, self.cwd, arg)
            if target.is_dir():
                target.rmdir()
                self.reply("250 removed")
            else:
                self.reply("550 no such directory")
        elif cmd == "RNFR":
            self._rename_from = safe_path(self.state.root, self.cwd, arg)
            self.reply("350 ready")
        elif cmd == "RNTO":
            src = getattr(self, "_rename_from", None)
            if src is None:
                self.reply("503 RNFR required")
                return
            dst = safe_path(self.state.root, self.cwd, arg)
            os.replace(src, dst)
            self._rename_from = None
            self.reply("250 renamed")
        elif cmd == "AUTH" and arg.upper() == "TLS":
            if not self.state.tls_context:
                self.reply("502 TLS not available")
                return
            self.reply("234 AUTH TLS OK")
            self.conn = self.state.tls_context.wrap_socket(self.conn, server_side=True)
            self.secure = True
            self.buffer = b""
        elif cmd == "PBSZ":
            self.reply("200 ok")
        elif cmd == "PROT":
            self.prot_private = arg.upper() == "P"
            self.reply("200 ok")
        elif cmd == "NOOP":
            self.reply("200 ok")
        elif cmd == "QUIT":
            self.reply("221 bye")
            self.quit = True
        else:
            self.reply("502 not implemented")


def serve(port: int, state: FtpState, label: str) -> None:
    server = socket.socket()
    server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    server.bind(("127.0.0.1", port))
    server.listen(20)
    print(f"{label} on 127.0.0.1:{port}", flush=True)

    def client_thread(conn: socket.socket, addr) -> None:
        try:
            if state.implicit_tls and state.tls_context:
                conn = state.tls_context.wrap_socket(conn, server_side=True)
            Handler(conn, addr, state).run()
        except Exception as ex:
            print(f"{label} client error: {ex}", flush=True)

    while True:
        conn, addr = server.accept()
        threading.Thread(target=client_thread, args=(conn, addr), daemon=True).start()


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", required=True)
    parser.add_argument("--port", type=int, default=2121)
    parser.add_argument("--tls-port", type=int, default=2122)
    parser.add_argument("--implicit-port", type=int)
    parser.add_argument("--user", default="span")
    parser.add_argument("--password", default="span")
    parser.add_argument("--cert")
    parser.add_argument("--key")
    args = parser.parse_args()

    root = Path(args.root).resolve()
    root.mkdir(parents=True, exist_ok=True)

    plain = FtpState(root, args.user, args.password, None)
    threading.Thread(target=serve, args=(args.port, plain, "FTP"), daemon=True).start()

    if args.cert and args.key:
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.load_cert_chain(args.cert, args.key)
        tls = FtpState(root, args.user, args.password, ctx)
        threading.Thread(target=serve, args=(args.tls_port, tls, "FTPS"), daemon=True).start()

        if args.implicit_port:
            implicit = FtpState(root, args.user, args.password, ctx, implicit_tls=True)
            threading.Thread(
                target=serve,
                args=(args.implicit_port, implicit, "FTPS-implicit"),
                daemon=True).start()

    try:
        while True:
            time.sleep(3600)
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
