#!/usr/bin/env python3
"""Agate Termux PTY 桥：在 Termux 内常驻，为 Agate 控制台提供多实例 bash PTY。

启动：
    python3 agate-pty-bridge.py
可选端口：
    python3 agate-pty-bridge.py 8099

协议（127.0.0.1:8099，每行一条，Base64 URL-safe 无填充）：
    SPAWN <cwd_b64>            -> OK <id> | ERR <msg_b64>
    WRITE <id> <text_b64>      -> OK      | ERR <msg_b64>
    READ  <id>                 -> OK <1|0> <out_b64> | ERR <msg_b64>
    CLOSE <id>                 -> OK
"""
import base64
import os
import pty
import select
import socketserver
import subprocess
import sys
import threading

PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 8099
SHELL = os.environ.get('SHELL') or '/data/data/com.termux/files/usr/bin/bash'
if not os.path.exists(SHELL):
    SHELL = '/system/bin/sh'

_sessions = {}
_seq = 0
_lock = threading.Lock()


def b64(text):
    return base64.urlsafe_b64encode(text.encode('utf-8')).decode('ascii').rstrip('=')


def unb64(text):
    s = text + '=' * (-len(text) % 4)
    return base64.urlsafe_b64decode(s.encode('ascii')).decode('utf-8', 'replace')


class Session:
    def __init__(self, cwd):
        master, slave = pty.openpty()
        self.master = master
        self.buffer = bytearray()
        self.alive = True
        try:
            self.proc = subprocess.Popen(
                [SHELL], stdin=slave, stdout=slave, stderr=slave,
                cwd=cwd if os.path.isdir(cwd) else os.path.expanduser('~'),
                preexec_fn=os.setsid, close_fds=True)
        finally:
            os.close(slave)

    def pump(self):
        try:
            while True:
                r, _, _ = select.select([self.master], [], [], 0.02)
                if not r:
                    break
                try:
                    chunk = os.read(self.master, 4096)
                except OSError:
                    break
                if not chunk:
                    break
                self.buffer.extend(chunk)
        except Exception:
            pass
        if self.proc.poll() is not None:
            self.alive = False

    def write(self, text):
        os.write(self.master, text.encode('utf-8'))

    def drain(self):
        self.pump()
        data = bytes(self.buffer)
        self.buffer.clear()
        if self.proc.poll() is not None:
            self.alive = False
        return self.alive, data

    def close(self):
        self.alive = False
        try:
            os.close(self.master)
        except OSError:
            pass
        try:
            self.proc.terminate()
            self.proc.wait(timeout=1)
        except Exception:
            try:
                self.proc.kill()
            except Exception:
                pass


class Handler(socketserver.StreamRequestHandler):
    def handle(self):
        line = self.rfile.readline()
        if not line:
            return
        parts = line.decode('utf-8', 'replace').strip().split(' ', 2)
        cmd = parts[0] if parts else ''
        try:
            if cmd == 'SPAWN':
                cwd = unb64(parts[1]) if len(parts) > 1 else os.path.expanduser('~')
                global _seq
                with _lock:
                    _seq += 1
                    sid = str(_seq)
                    _sessions[sid] = Session(cwd)
                self.wfile.write(('OK ' + sid + '\n').encode('ascii'))

            elif cmd == 'WRITE':
                sid, payload = parts[1], unb64(parts[2])
                s = _sessions.get(sid)
                if not s or not s.alive:
                    raise RuntimeError('session not alive')
                s.write(payload)
                self.wfile.write(b'OK\n')

            elif cmd == 'READ':
                sid = parts[1]
                s = _sessions.get(sid)
                if not s:
                    raise RuntimeError('session not found')
                alive, data = s.drain()
                self.wfile.write(('OK ' + ('1' if alive else '0') + ' ' + b64(data.decode('utf-8', 'replace')) + '\n').encode('ascii'))

            elif cmd == 'CLOSE':
                s = _sessions.pop(parts[1], None)
                if s:
                    s.close()
                self.wfile.write(b'OK\n')

            else:
                raise RuntimeError('unknown command: ' + cmd)
        except Exception as ex:
            self.wfile.write(('ERR ' + b64(str(ex)) + '\n').encode('ascii'))
        self.wfile.flush()


class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


if __name__ == '__main__':
    os.chdir(os.path.expanduser('~'))
    print('Agate Termux PTY bridge on 127.0.0.1:%d (shell=%s)' % (PORT, SHELL), flush=True)
    Server(('127.0.0.1', PORT), Handler).serve_forever()
