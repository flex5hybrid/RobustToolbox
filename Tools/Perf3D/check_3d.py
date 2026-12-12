#!/usr/bin/env python3
"""Проверка протокола 3D v2 в локальной копии RobustToolbox. Python 3.10+.

Запуск после сборки Server3D и Client3D в Release
    python check_3d.py <каталог RobustToolbox>

Код выхода 0 означает успех. В stdout выводится JSON. Скрипт запускает
собственный сервер с динамическим портом и двумя локальными TCP-клиентами
без графики. Он не измеряет скорость и не изменяет файлы проекта.
"""
import argparse
from contextlib import ExitStack
import hashlib
import json
import math
from pathlib import Path
import queue
import re
import socket
import subprocess
import sys
import threading


WORLD = "Worlds/bootstrap-world3d.json"
SAMPLES = 12
COMMANDS = 24


def require(ok, message):
    if not ok:
        raise ValueError(message)


def receive(stream):
    line = stream.readline()
    require(line, "Сервер закрыл соединение до конца проверки")
    return json.loads(line)


def check(root):
    server = root / "bin" / "Server3D" / "Robust.Server3D.dll"
    require(server.is_file(), f"Сначала соберите сервер. Нет {server}")
    sha = hashlib.sha256((server.parent / WORLD).read_bytes()).hexdigest()
    client_sha = hashlib.sha256((root / "bin" / "Client3D" / WORLD).read_bytes()).hexdigest()
    require(sha == client_sha, "В сборках клиента и сервера разные байты мира")
    log = []
    ready = queue.Queue()

    def read_log(pipe):
        for line in pipe:
            log.append(line.rstrip())
            match = re.fullmatch(r"Server3D listening on 127\.0\.0\.1:(\d+)", line.strip())
            if match:
                ready.put(int(match[1]))
        ready.put(None)

    proc = subprocess.Popen(
        ["dotnet", str(server), "--port=0", "--ticks=480"],
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace",
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    reader = threading.Thread(target=read_log, args=(proc.stdout,), daemon=True)
    reader.start()
    try:
        try:
            port = ready.get(timeout=15)
        except queue.Empty as exc:
            raise TimeoutError("Сервер не сообщил порт за 15 секунд") from exc
        require(port, "Ошибка старта сервера. " + " ".join(log[-6:]))
        with ExitStack() as stack:
            peers = []
            for _ in range(2):
                conn = stack.enter_context(socket.create_connection(("127.0.0.1", port), timeout=5))
                stream = stack.enter_context(conn.makefile("rb"))
                hello = receive(stream)
                require(hello["kind"] == "hello" and hello["protocolVersion"] == 2, "Ожидался hello v2")
                require(hello["worldResource"] == WORLD and hello["worldSha256"].lower() == sha,
                        "Идентификатор мира в hello не совпал с локальным")
                require(math.isclose(hello["fixedDelta"], 1 / 120, abs_tol=1e-8), "Другой шаг мира")
                peers.append((conn, stream, hello["playerId"]))
            ids = sorted(p[2] for p in peers)
            require(ids == [1, 2], "Ожидались два игрока нового сервера")
            for conn, _, pid in peers:
                for seq in range(1, COMMANDS + 1):
                    msg = dict(kind="input", sequence=seq, movementX=0,
                               movementY=1 if seq < COMMANDS else 0, jump=False, facingYaw=0)
                    conn.sendall((json.dumps(msg) + "\n").encode())
            records = []
            for _, stream, _ in peers:
                frames = {}
                prev_tick = None
                prev_ack = [0, 0]
                while len(frames) < SAMPLES:
                    snap = receive(stream)
                    require(snap["kind"] == "snapshot", "Ожидался snapshot")
                    tick = snap["serverTick"]
                    require(tick % 6 == 0 and (prev_tick is None or tick == prev_tick + 6),
                            "Нарушена последовательность тиков снимков")
                    prev_tick = tick
                    players = snap["players"]
                    if len(players) == 1 and not frames:
                        continue
                    require([p["playerId"] for p in players] == ids, "Изменились состав или порядок")
                    acks = [p["acknowledgedInput"] for p in players]
                    require(all(a <= b <= COMMANDS for a, b in zip(prev_ack, acks)),
                            "Нарушена монотонность или верхняя граница ACK")
                    prev_ack = acks
                    frames[tick] = snap
                require(prev_ack == [COMMANDS, COMMANDS], "Сервер не подтвердил всю серию команд")
                records.append(frames)
            require(records[0] == records[1], "На одном тике клиенты получили разные состояния")
        code = proc.wait(timeout=10)
        reader.join(timeout=2)
        require(code == 0 and any("stopped at tick 480" in row for row in log),
                "Сервер завершился нештатно. " + " ".join(log[-6:]))
        return dict(ok=True, protocol=2, clients=2, world_sha256=sha, first_tick=min(records[0]),
                    last_tick=max(records[0]), equal_snapshots=SAMPLES, interval_ticks=6,
                    final_ack=prev_ack, stop_tick=480)
    finally:
        if proc.poll() is None:
            proc.kill()
        proc.wait()
        reader.join(timeout=2)
        proc.stdout.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", nargs="?", type=Path, default=Path.cwd(), help="Корень RobustToolbox")
    try:
        print(json.dumps(check(parser.parse_args().root.resolve())))
    except Exception as error:
        print(json.dumps(dict(ok=False, error=str(error)), ensure_ascii=False))
        sys.exit(1)
