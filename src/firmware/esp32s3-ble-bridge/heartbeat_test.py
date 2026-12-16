"""PC mode: sends a MAVLink 2 HEARTBEAT to the bridge's serial port once a second, as a flight controller
would; the status light flashes green for each one.

    python heartbeat_test.py COM4 [seconds]
"""
import struct
import sys
import time

import serial


def x25(data, crc=0xFFFF):
    for b in data:
        t = b ^ (crc & 0xFF)
        t = (t ^ (t << 4)) & 0xFF
        crc = ((crc >> 8) ^ (t << 8) ^ (t << 3) ^ (t >> 4)) & 0xFFFF
    return crc


def heartbeat(seq):
    # custom_mode, type (2 quadrotor), autopilot (3 ArduPilot), base_mode, system_status (3 standby), version
    payload = struct.pack("<IBBBBB", 0, 2, 3, 0, 3, 3)
    header = bytes([len(payload), 0, 0, seq & 0xFF, 1, 1, 0, 0, 0])
    crc = x25(header + payload)
    crc = x25(bytes([50]), crc)  # HEARTBEAT's CRC_EXTRA
    return b"\xfd" + header + payload + struct.pack("<H", crc)


if __name__ == "__main__":
    port = sys.argv[1] if len(sys.argv) > 1 else "COM4"
    seconds = float(sys.argv[2]) if len(sys.argv) > 2 else 10
    with serial.Serial(port, 115200) as ser:
        for seq in range(int(seconds)):
            ser.write(heartbeat(seq))
            time.sleep(1)
    print("sent", int(seconds), "heartbeats")
