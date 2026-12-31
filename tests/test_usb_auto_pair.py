import asyncio
import importlib.util
import json
import os
from pathlib import Path
import unittest

spec=importlib.util.spec_from_file_location("usb_auto_pair",Path(__file__).parents[1]/"usb/auto_pair.py")
module=importlib.util.module_from_spec(spec);spec.loader.exec_module(module)

class FakeAfc:
    def __init__(self):self.files={"/Documents/Native120Runs/original.mp4":b"preserved-original"};self.writes=[]
    async def exists(self,p):return p in self.files
    async def stat(self,p):return {"st_ifmt":"S_IFREG","st_size":len(self.files[p])}
    async def fopen(self,p,mode):
        assert mode == "r"
        return p
    async def fseek(self,handle,offset,whence):
        assert offset == 0 and whence in (os.SEEK_SET,os.SEEK_END)
    async def ftell(self,handle):return len(self.files[handle])
    async def fread(self,handle,size):return self.files[handle][:size]
    async def fclose(self,handle):pass
    async def set_file_contents(self,p,b):self.writes.append(p);self.files[p]=b
    async def rm_single(self,p,force=False):self.writes.append(p);del self.files[p]
    async def rename(self,a,b):self.writes.extend([a,b]);self.files[b]=self.files.pop(a)

class UsbAutoPairTests(unittest.IsolatedAsyncioTestCase):
    def test_direct_requires_distinct_ports_and_a_full_key(self):
        phone = {"direct": {"api": 53111, "mux": 53112, "key": module.base64.b64encode(bytes(32)).decode()}}
        self.assertEqual(module.direct_identity(phone), (53111, 53112, bytes(32)))
        for invalid in ({"api": 53112}, {"mux": 22}, {"api": True}, {"mux": 65536}, {"key": "bad"}):
            self.assertIsNone(module.direct_identity({"direct": {**phone["direct"], **invalid}}))

    async def test_direct_mailbox_accepts_only_current_local_listener(self):
        from unittest.mock import Mock
        phone = {"version": 1, "deviceId": "test", "direct": {
            "api": 52100, "mux": 52101, "key": module.base64.b64encode(bytes(32)).decode()}}
        afc, relay, device = FakeAfc(), Mock(), Mock()
        value = {"version": 2, "deviceId": "test", "server": "https://127.0.0.1:52100"}
        async def exchange(request):
            self.assertEqual(request, {"type": "prepare", "deviceId": "test", "directApi": 52100})
            return {"status": "offer", "directPort": 8766, "connection": value}
        self.assertEqual(await module.deliver(afc, phone, exchange, relay, device), "offer")
        self.assertEqual(json.loads(afc.files[module.CONNECTION]), value)
        for bad in ("https://127.0.0.1:52101", "https://192.168.1.1:52100"):
            value["server"] = bad
            with self.assertRaises(ValueError):
                await module.deliver(afc, phone, exchange, relay, device)
        value["version"] = 3
        with self.assertRaises(ValueError):
            await module.deliver(afc, phone, exchange, relay, device)

    async def test_cable_duplex_disconnect_and_wifi_rejection(self):
        import socket
        peers = asyncio.Queue()
        async def echo(reader, writer):
            try:
                while chunk := await reader.read(8192):
                    writer.write(chunk)
                    await writer.drain()
            finally:
                writer.close()

        class Device:
            devid, serial, connection_type = 5, "fixture", "USB"

            async def connect(self, _port):
                one, two = socket.socketpair()
                peers.put_nowait(two)
                return one

        server = await asyncio.start_server(echo, "127.0.0.33", 0)
        port = server.sockets[0].getsockname()[1]
        relay = module.DirectRelay()
        device = Device()
        key = bytes(range(32))
        try:
            async with server:
                for _ in range(2):
                    relay.update(device, (51111, 52222, key), port)
                    peer = await asyncio.wait_for(peers.get(), 3)
                    reader, writer = await asyncio.open_connection(sock=peer)
                    writer.write(key)
                    self.assertEqual(await asyncio.wait_for(reader.readexactly(32), 3),
                                     module.hmac.digest(key, key, "sha256"))
                    body = bytes(range(256)) * 600
                    writer.write(bytes([1]) + body)
                    await writer.drain()
                    self.assertEqual(await asyncio.wait_for(reader.readexactly(len(body)), 5), body)
                    relay.stop()
                    self.assertEqual(await asyncio.wait_for(reader.read(1), 3), b"")
                    writer.close()
                    await writer.wait_closed()
                    while not peers.empty():
                        peers.get_nowait().close()
                device.connection_type = "Network"
                relay.update(device, (51111, 52222, key), port)
                self.assertFalse(relay.idle)
        finally:
            relay.stop()
            server.close()
            while not peers.empty():
                peers.get_nowait().close()

    async def test_poll_leaves_room_for_retry_inside_usb_lease(self):
        from unittest.mock import patch
        deadlines = []
        async def capture(task, timeout):
            deadlines.append(timeout)
            return await task
        async def visit():
            return "connected"
        with patch.object(module.asyncio, "wait_for", capture):
            for connected in (False, True):
                self.assertEqual(await module.poll_phone(visit, connected), "connected")
        self.assertEqual(deadlines[0], 7)
        self.assertLess(2 + 1 + deadlines[1] + 0.2, 8)

    async def test_deliver_is_atomic_scoped_and_does_not_touch_recordings(self):
        afc=FakeAfc();phone={"version":1,"deviceId":"phone-id"}
        reply={"status":"offer","connection":{"version":1,"deviceId":"phone-id","token":"test-only"}}
        async def exchange(request):self.assertEqual(request["deviceId"],phone["deviceId"]);return reply
        self.assertEqual(await module.deliver(afc,phone,exchange),"offer")
        self.assertEqual(afc.files["/Documents/Native120Runs/original.mp4"],b"preserved-original")
        self.assertTrue(set(afc.writes)<={module.CONNECTION,module.TEMP})
        self.assertNotIn(module.TEMP,afc.files)
        writes=len(afc.writes);await module.deliver(afc,phone,exchange)
        self.assertEqual(len(afc.writes),writes,"identical offer does not churn metadata")
    async def test_connected_or_blocked_phone_never_overwrites_bootstrap(self):
        for state in ["connected","phone-in-use","waiting-network"]:
            afc=FakeAfc()
            async def exchange(request):return {"status":state}
            self.assertEqual(await module.deliver(afc,{"deviceId":"p"},exchange),state)
            self.assertEqual(afc.writes,[])
    async def test_cross_device_offer_is_rejected_before_writing(self):
        afc=FakeAfc()
        async def exchange(request):return {"status":"offer","connection":{"version":1,"deviceId":"other"}}
        with self.assertRaises(ValueError):await module.deliver(afc,{"deviceId":"p"},exchange)
        self.assertEqual(afc.writes,[])
    async def test_identity_is_bounded_and_not_a_path(self):
        self.assertEqual(module.identity(b'{"version":1,"deviceId":"p_1"}')["deviceId"],"p_1")
        for value in [b'{"version":1,"deviceId":"../other"}',b'{"version":2,"deviceId":"p"}',b' '*20000]:
            with self.assertRaises((ValueError,TypeError)):module.identity(value)
    async def test_large_or_nonregular_metadata_is_never_read(self):
        afc=FakeAfc();afc.files[module.IDENTITY]=b'x'*20000
        with self.assertRaises(ValueError):await module.read_small(afc,module.IDENTITY,16384)

lock_spec=importlib.util.spec_from_file_location("usb_lock",Path(__file__).parents[1]/"usb/lock_dependencies.py")
lock_module=importlib.util.module_from_spec(lock_spec);lock_spec.loader.exec_module(lock_module)
locked_requirements=lock_module.locked_requirements


class Mailbox:
    def __init__(self, listed, opened, actual=None):
        self.listed, self.opened, self.actual = listed, opened, actual
        self.reads = []
        self.closed = False

    async def stat(self, _):
        return {"st_ifmt": "S_IFREG", "st_size": self.listed}

    async def fopen(self, _, mode):
        assert mode == "r"
        return 1

    async def fseek(self, handle, offset, whence):
        assert handle == 1 and offset == 0 and whence in (os.SEEK_SET, os.SEEK_END)

    async def ftell(self, _):
        return self.opened

    async def fread(self, _, count):
        self.reads.append(count)
        return bytes(min(count, self.actual))

    async def fclose(self, _):
        self.closed = True


class MailboxTests(unittest.IsolatedAsyncioTestCase):
    async def test_opened_size_cannot_bypass_stat_limit(self):
        mailbox = Mailbox(8, 33)
        with self.assertRaises(ValueError):
            await module.read_small(mailbox, "identity", 32)
        self.assertTrue(mailbox.closed)
        self.assertEqual(mailbox.reads, [])

    async def test_growth_after_size_check_is_bounded_and_rejected(self):
        mailbox = Mailbox(8, 8, actual=100_000)
        with self.assertRaises(ValueError):
            await module.read_small(mailbox, "offer", 32)
        self.assertEqual(mailbox.reads, [33])
        self.assertTrue(mailbox.closed)

    async def test_stable_regular_file(self):
        mailbox = Mailbox(8, 8, actual=8)
        self.assertEqual(await module.read_small(mailbox, "offer", 32), b"\0" * 8)
        self.assertTrue(mailbox.closed)


class DependencyLockTests(unittest.TestCase):
    @staticmethod
    def wheel(name, version):
        return {"metadata": {"name": name, "version": version}, "download_info": {
            "url": f"https://files.pythonhosted.org/packages/{name}.whl",
            "archive_info": {"hashes": {"sha256": "a" * 64}}}}

    def test_transitive_change_changes_lock_and_no_unpinned_fallback(self):
        roots = [self.wheel("Direct", "1.0")]
        lock = locked_requirements({"install": roots + [self.wheel("Transitive", "2.0")]})
        self.assertIn("transitive==2.0 --hash=sha256:", lock)
        self.assertNotEqual(lock, locked_requirements({"install": roots + [self.wheel("Transitive", "2.1")]}))
        untrusted = self.wheel("transitive", "2.1")
        untrusted["download_info"]["url"] = "https://files.pythonhosted.org/packages/transitive.tar.gz"
        with self.assertRaises(ValueError):
            locked_requirements({"install": roots + [untrusted]})


if __name__ == "__main__": unittest.main()
