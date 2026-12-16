"""Loopback test of the bridge in PC mode: the board plugged into this computer (its USB serial port
stands in for the flight controller) and reached over Bluetooth LE at the same time.

    python test_bridge.py COM4 [seconds]

Needs: pip install bleak pyserial
"""
import asyncio
import os
import sys
import threading
import time

import serial
from bleak import BleakClient, BleakScanner

NUS = "6e400001-b5a3-f393-e0a9-e50e24dcca9e"
RX = "6e400002-b5a3-f393-e0a9-e50e24dcca9e"
TX = "6e400003-b5a3-f393-e0a9-e50e24dcca9e"


async def main(port, seconds):
    dev = await BleakScanner.find_device_by_filter(
        lambda d, ad: NUS in [u.lower() for u in ad.service_uuids], timeout=15)
    if dev is None:
        sys.exit("no device advertising the Nordic UART service")
    print("found", dev.name, dev.address)

    ser = serial.Serial(port, 115200, timeout=0.05)
    ser.reset_input_buffer()

    got_ble = bytearray()
    async with BleakClient(dev) as client:
        mtu = client.mtu_size
        print("connected, MTU", mtu)
        await client.start_notify(TX, lambda _, data: got_ble.extend(data))
        await asyncio.sleep(0.5)

        # 1. serial -> BLE
        payload = os.urandom(20000)
        start = time.time()
        ser.write(payload)
        while len(got_ble) < len(payload) and time.time() - start < 20:
            await asyncio.sleep(0.05)
        took = time.time() - start
        ok1 = bytes(got_ble[:len(payload)]) == payload
        print(f"FC->app: {len(got_ble)}/{len(payload)} bytes in {took:.2f}s "
              f"({len(got_ble) / took / 1024:.1f} KB/s) {'OK' if ok1 else 'MISMATCH'}")

        # 2. BLE -> serial
        payload2 = os.urandom(8000)
        got_ser = bytearray()
        stop = threading.Event()

        def reader():
            while not stop.is_set():
                got_ser.extend(ser.read(4096))

        t = threading.Thread(target=reader, daemon=True)
        t.start()
        chunk = min(512, max(20, mtu - 3))  # an attribute holds 512 bytes at most
        start = time.time()
        for i in range(0, len(payload2), chunk):
            await client.write_gatt_char(RX, payload2[i:i + chunk], response=False)
        while len(got_ser) < len(payload2) and time.time() - start < 20:
            await asyncio.sleep(0.05)
        took = time.time() - start
        stop.set()
        ok2 = bytes(got_ser[:len(payload2)]) == payload2
        print(f"app->FC: {len(got_ser)}/{len(payload2)} bytes in {took:.2f}s "
              f"({len(got_ser) / took / 1024:.1f} KB/s) {'OK' if ok2 else 'MISMATCH'}")

        # 3. a steady telemetry-like stream for a while
        # (in PC mode the USB serial port has no flow control: offering more than Bluetooth carries
        # overflows the board; a flight controller on the USB host port is held back instead)
        got_ble.clear()
        stream = bytearray()
        start = time.time()
        while time.time() - start < seconds:
            block = os.urandom(500)  # ~ 10 KB/s: a busy MAVLink link
            ser.write(block)
            stream.extend(block)
            await asyncio.sleep(0.05)
        await asyncio.sleep(1.5)
        ok3 = bytes(got_ble) == bytes(stream)
        print(f"steady: {len(got_ble)}/{len(stream)} bytes {'OK' if ok3 else 'MISMATCH'}")

    ser.close()
    sys.exit(0 if ok1 and ok2 and ok3 else 1)


if __name__ == "__main__":
    asyncio.run(main(sys.argv[1] if len(sys.argv) > 1 else "COM4", float(sys.argv[2]) if len(sys.argv) > 2 else 5))
