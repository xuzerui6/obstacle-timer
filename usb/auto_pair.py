# SPDX-License-Identifier: GPL-3.0-or-later
"""Trusted USB bootstrap courier. Never reads or changes race recordings.

The desktop supplies the connection over private parent/child pipes. The only
phone files touched are the two named bootstrap files in this app's Documents.
Apple USB trust must already exist; this helper never initiates device pairing.
"""
import asyncio
import base64
import hmac
import json
import logging
import os
import re
import socket
import sys
import uuid

def direct_identity(phone):
    value = phone.get("direct")
    if not isinstance(value, dict):
        return None
    api, mux = value.get("api"), value.get("mux")
    if not all(type(i) is int and 1024 <= i <= 65535 for i in (api, mux)) or api == mux:
        return None
    try:
        key = base64.b64decode(value.get("key"), validate=True)
    except (ValueError, TypeError):
        return None
    return (api, mux, key) if len(key) == 32 else None


async def pump(reader, writer):
    while chunk := await reader.read(65536):
        writer.write(chunk)
        await writer.drain()


class DirectRelay:
    """Keep two spare cable channels for URLSession. No LAN listening socket."""
    def __init__(self):
        self.identity = None
        self.active = set()
        self.idle = set()

    def stop(self):
        self.identity = None
        for task in self.active | self.idle:
            task.cancel()
        self.idle.clear()
        self.active.clear()

    def update(self, device, identity, port):
        if not identity or type(port) is not int or not 1 <= port <= 65535 or device.connection_type != "USB":
            self.stop()
            return
        signature = (device.devid, device.serial, identity, port)
        if self.identity != signature:
            self.stop()
            self.identity = signature
        self.fill(device, signature)

    def fill(self, device, signature):
        while self.identity == signature and len(self.idle) < 2 and len(self.active) < 14:
            job = asyncio.create_task(self.channel(device, signature))
            self.idle.add(job)

    async def channel(self, device, signature):
        _, _, (_, mux, key), port = signature
        job = asyncio.current_task()
        writers, tasks = [], []
        raw = None
        try:
            raw = await asyncio.wait_for(device.connect(mux), 5)
            raw.setblocking(False)
            raw.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            phone, to_phone = await asyncio.open_connection(sock=raw)
            raw = None
            writers.append(to_phone)
            challenge = await asyncio.wait_for(phone.readexactly(32), 4)
            to_phone.write(hmac.digest(key, challenge, "sha256"))
            await to_phone.drain()
            if await phone.readexactly(1) != b"\x01" or self.identity != signature:
                return
            self.idle.discard(job)
            self.active.add(job)
            self.fill(device, signature)
            # Fixed, dedicated loopback destination. Kestrel only accepts
            # direct-USB leases here, even for browser/local-viewer routes.
            pc, to_pc = await asyncio.wait_for(asyncio.open_connection("127.0.0.33", port), 4)
            writers.append(to_pc)
            tasks = [asyncio.create_task(pump(phone, to_pc)), asyncio.create_task(pump(pc, to_phone))]
            await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
        except Exception:
            # No credentials, USB identifiers or race data on stdout/stderr.
            # The next successful physical observation will replenish slots.
            pass
        finally:
            self.active.discard(job)
            self.idle.discard(job)
            if raw is not None:
                raw.close()
            for writer in writers:
                writer.close()
            for task in tasks:
                task.cancel()
            if tasks:
                await asyncio.gather(*tasks, return_exceptions=True)


IDENTITY = "/Documents/obstacle-usb-identity.json"
CONNECTION = "/Documents/obstacle-usb-connection.json"
TEMP = "/Documents/obstacle-usb-connection.tmp"
MAXIMUM = 65536


def identity(data):
    if len(data) > 16384:
        raise ValueError("identity-too-large")
    value = json.loads(data)
    if value.get("version") != 1 or not isinstance(value.get("deviceId"), str) or not re.fullmatch(r"[A-Za-z0-9_-]{1,100}", value["deviceId"]):
        raise ValueError("invalid-identity")
    return value


async def read_small(afc, path, maximum=MAXIMUM):
    info = await afc.stat(path)
    if info.get("st_ifmt") != "S_IFREG" or not 0 < int(info["st_size"]) <= maximum:
        raise ValueError("invalid-metadata-file")
    handle = await afc.fopen(path, "r")
    try:
        await afc.fseek(handle, 0, os.SEEK_END)
        size = await afc.ftell(handle)
        if not 0 < size <= maximum or size != int(info["st_size"]):
            raise ValueError("metadata-size-changed")
        await afc.fseek(handle, 0, os.SEEK_SET)
        data = await afc.fread(handle, maximum + 1)
        if len(data) != size:
            raise ValueError("metadata-size-changed")
    finally:
        await afc.fclose(handle)
    return data


async def deliver(afc, phone, exchange, relay=None, device=None):
    request = {"type": "prepare", "deviceId": phone["deviceId"]}
    direct = direct_identity(phone) if relay is not None else None
    if direct:
        request["directApi"] = direct[0]
    reply = await exchange(request)
    if relay is not None:
        relay.update(device, direct, reply.get("directPort") if reply.get("status") in ("offer", "connected") else None)
    if reply.get("status") != "offer":
        return reply.get("status", "retrying")
    value = reply.get("connection") or {}
    version = value.get("version")
    if version not in (1, 2) or value.get("deviceId") != phone["deviceId"]:
        raise ValueError("reply-owner-mismatch")
    if version == 2 and (not direct or value.get("server") != f"https://127.0.0.1:{direct[0]}"):
        raise ValueError("reply-owner-mismatch")
    data = json.dumps(value, separators=(",", ":")).encode()
    if len(data) > MAXIMUM:
        raise ValueError("reply-too-large")
    try:
        if await read_small(afc, CONNECTION) == data:
            return "offer"
    except Exception:
        pass
    await afc.set_file_contents(TEMP, data)
    # AFC rename does not replace an existing destination on every iOS version.
    # A brief absent mailbox is safe; the app never reads the partial temp file.
    if await afc.exists(CONNECTION):
        await afc.rm_single(CONNECTION, force=True)
    await afc.rename(TEMP, CONNECTION)
    return "offer"


def emit(value):
    print(json.dumps(value, separators=(",", ":")), flush=True)


class Parent:
    def __init__(self):
        self.pending = {}
        self.closed = False
    async def read(self):
        try:
            while True:
                line = await asyncio.to_thread(sys.stdin.readline, MAXIMUM + 1)
                if not line or len(line) > MAXIMUM:
                    return
                reply = json.loads(line)
                future = self.pending.get(reply.get("id"))
                if reply.get("type") == "reply" and future and not future.done():
                    future.set_result(reply["data"])
        finally:
            self.closed = True
            for future in self.pending.values():
                if not future.done():future.set_exception(EOFError())
    async def exchange(self, value):
        request_id = uuid.uuid4().hex
        future = asyncio.get_running_loop().create_future()
        self.pending[request_id] = future
        try:
            emit(dict(value, id=request_id))
            return await asyncio.wait_for(future, 5)
        finally:
            self.pending.pop(request_id, None)


# A confirmed USB observation expires after 8 s on the desktop. Leave time
# for a second observation after a stalled enumeration or documents request.
async def poll_phone(operation, connected):
    return await asyncio.wait_for(operation(), 2.5 if connected else 7)


async def run():
    from pymobiledevice3.usbmux import list_devices
    from pymobiledevice3.lockdown import create_using_usbmux
    from pymobiledevice3.services.installation_proxy import InstallationProxyService
    from pymobiledevice3.services.house_arrest import HouseArrestService

    relay = DirectRelay()
    bundle_cache = {}
    parent = Parent()
    reader = asyncio.create_task(parent.read())
    connected = False
    while not parent.closed:
        delay = 2
        try:
            devices = [d for d in await asyncio.wait_for(list_devices(), 1 if connected else 5) if d.connection_type == "USB"]
            if len(devices) != 1:
                relay.stop()
                connected = False
                bundle_cache.clear()
                emit({"type": "status", "code": "multiple-devices" if devices else "waiting-usb"})
            else:
                serial = devices[0].serial
                async def visit():
                    async with await create_using_usbmux(serial=serial, autopair=False, connection_type="USB", label="ObstacleTimerAutoConnect") as lockdown:
                        bundle = bundle_cache.get(serial)
                        if not bundle:
                            async with InstallationProxyService(lockdown) as proxy:
                                apps = await proxy.lookup({"ApplicationType": "User", "ReturnAttributes": ["CFBundleExecutable"]})
                            candidates = [name for name, info in (apps or {}).items() if info.get("CFBundleExecutable") == "Native120Probe"]
                            if len(candidates) != 1:
                                return "waiting-app"
                            bundle = candidates[0]
                            bundle_cache[serial] = bundle
                        async with await HouseArrestService.create(lockdown, bundle, documents_only=True) as afc:
                            if not await afc.exists(IDENTITY):
                                return "waiting-app"
                            phone = identity(await read_small(afc, IDENTITY, 16384))
                            return await deliver(afc, phone, parent.exchange, relay, devices[0])
                code = await poll_phone(visit, connected)
                if code not in ("connected", "offer"):
                    relay.stop()
                connected = code == "connected"
                emit({"type": "status", "code": code})
        except EOFError:
            return
        except Exception as error:
            if connected:
                # Retry the known bundle once without an expensive app lookup.
                delay = 0.2
                connected = False
            else:
                bundle_cache.clear()
                relay.stop()
            name = type(error).__name__
            emit({"type": "status", "code": "trust-required" if any(x in name for x in ("Pair", "Lock", "Password", "Trust")) else "retrying"})
        await asyncio.sleep(delay)


def main():
    logging.disable(logging.CRITICAL)
    os.environ.pop("USBMUXD_SOCKET_ADDRESS", None)  # local Apple USB service only
    if "--self-test" in sys.argv:
        from importlib.metadata import version
        from pymobiledevice3.services.house_arrest import HouseArrestService
        from pymobiledevice3.services.installation_proxy import InstallationProxyService
        from pymobiledevice3.usbmux import list_devices
        actual=version("pymobiledevice3")
        if actual!="11.66.0":raise RuntimeError("USB library version mismatch")
        print(json.dumps({"selfTest": True, "protocol": 1, "usbLibrary": "pymobiledevice3-"+actual}))
        return
    try:
        asyncio.run(run())
    except (EOFError, KeyboardInterrupt, BrokenPipeError):
        pass


if __name__ == "__main__":
    main()
