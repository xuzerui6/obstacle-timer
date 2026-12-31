"""Exercise the real Apple Network.framework relay, including a cable change."""
import base64
import hashlib
import hmac
import json
import socket
import subprocess
import sys


def exact(s, count):
    result = bytearray()
    while len(result) < count:
        data = s.recv(count - len(result))
        assert data
        result.extend(data)
    return bytes(result)


with subprocess.Popen([sys.argv[1]], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as fixture:
    try:
        config = json.loads(fixture.stdout.readline())
        key = base64.b64decode(config["key"])

        def connect(name):
            return socket.create_connection(("127.0.0.1", config[name]), 5)

        def cable():
            c = connect("mux")
            c.sendall(hmac.digest(key, exact(c, 32), hashlib.sha256))
            return c

        with connect("mux") as invalid:
            exact(invalid, 32)
            invalid.sendall(bytes(32))
            assert not invalid.recv(1)
        with cable() as unused:
            pass
        import time
        time.sleep(0.5)
        for i in range(3):
            with cable() as peer, connect("api") as phone:
                assert exact(peer, 1) == b"\x01"
                payload = bytes(range(256)) * 385
                phone.sendall(payload)
                assert exact(peer, len(payload)) == payload
                peer.sendall(payload)
                assert exact(phone, len(payload)) == payload
        with cable() as peer:
            fixture.stdin.write(b"probe\n")
            fixture.stdin.flush()
            assert exact(peer, 1) == bytes([2])
            request = exact(peer, 288)
            assert request.startswith(b"session|epoch|probe|")
            assert hmac.compare_digest(request[256:], hmac.digest(b"fixture", request[:256], "sha256"))
            body = b"{}".ljust(512)
            peer.sendall(body[:15])
            peer.sendall(body[15:] + hmac.digest(b"fixture", body, "sha256"))
            import select
            assert select.select([fixture.stdout], [], [], 5)[0] and fixture.stdout.readline().strip() == b"reply-ok"
        print("USB relay rejected invalid proof, recovered and passed duplex payloads")
    finally:
        fixture.terminate()
