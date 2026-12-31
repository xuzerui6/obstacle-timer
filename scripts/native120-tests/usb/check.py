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


with subprocess.Popen([sys.argv[1]], stdout=subprocess.PIPE) as fixture:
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
        print("USB relay rejected invalid proof, recovered and passed duplex payloads")
    finally:
        fixture.terminate()
