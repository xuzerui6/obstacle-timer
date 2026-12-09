import asyncio
import importlib.util
import json
from pathlib import Path
import unittest

spec=importlib.util.spec_from_file_location("usb_auto_pair",Path(__file__).parents[1]/"usb/auto_pair.py")
module=importlib.util.module_from_spec(spec);spec.loader.exec_module(module)

class FakeAfc:
    def __init__(self):self.files={"/Documents/Native120Runs/original.mp4":b"preserved-original"};self.writes=[]
    async def exists(self,p):return p in self.files
    async def stat(self,p):return {"st_ifmt":"S_IFREG","st_size":len(self.files[p])}
    async def get_file_contents(self,p):return self.files[p]
    async def set_file_contents(self,p,b):self.writes.append(p);self.files[p]=b
    async def rm_single(self,p,force=False):self.writes.append(p);del self.files[p]
    async def rename(self,a,b):self.writes.extend([a,b]);self.files[b]=self.files.pop(a)

class UsbAutoPairTests(unittest.IsolatedAsyncioTestCase):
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

if __name__=='__main__':unittest.main()
