# ESP32-S3 Bluetooth LE ↔ USB bridge

Connects Mission Planner to a flight controller's USB port over Bluetooth LE. The ESP32-S3's native
USB port is the USB **host**: a USB-C to USB-C cable goes from it to the flight controller, whose USB
serial port (CDC-ACM, as ArduPilot and PX4 present it) is forwarded both ways to a Bluetooth LE
Nordic UART service. Mission Planner 3 on Windows, Android and iPhone finds it as **MP-Bridge-XXXX**.

The ESP32-S3 has Bluetooth LE only (no classic Bluetooth serial / SPP), which is also all an iPhone
lets an app use.

## Wiring and power

- **Data:** the ESP32-S3 **native USB** port (GPIO19/20; on DevKitC-1 the port marked *USB*, not
  *UART*) → the flight controller's USB port.
- **Power:** a USB host has to supply 5 V on VBUS, and a USB-C to USB-C cable carries no power by
  itself between two boards that are both "devices". Either
  - power the flight controller from its battery/BEC (it does not need USB power to talk USB), and
    power the ESP32 from 5 V too (its 5V pin, or its second *UART* USB port); or
  - feed 5 V to VBUS of the ESP32's native port (DevKitC-1: bridge the *USB-OTG* solder jumper so
    its 5V rail reaches that port).
- After the flight controller resets (bootloader, then firmware), the bridge reconnects by itself.

## Status light

A WS2811 (or WS2812) on **GPIO5** and the board's own RGB LED (GPIO48 on the ESP32-S3 Super Mini)
show the same thing:

| Light | Means |
|---|---|
| red, green, blue in turn at power-up | colour check: both lights must show this order |
| red, steady | powered |
| green flash (about once a second) | a MAVLink heartbeat from the flight controller (checksum checked) |
| blue flicker | Bluetooth data moving (either way) |

Wiring (ESP32-S3 Super Mini):

| WS2811 | Super Mini |
|---|---|
| DIN (data in) | **5** (GPIO5), through a 220–470 Ω resistor close to the LED |
| GND | **GND** (shared with the LED's supply) |
| +5V (5 V pixel) | **5V** — the same 5 V that powers the board |
| +12V (12 V WS2811 strip) | a 12 V supply; only GND and DIN go to the board |

The data line is 3.3 V: most WS2811 read it fine at 5 V supply; if one flickers or shows wrong colours,
power it through a diode (≈4.3 V) or add a 74AHCT1G125 level shifter. If its colours come in a different
order at the power-up check, change `LED_ORDER` (e.g. `LED_COLOR_ORDER_GRB` when red shows green).

## Power (ESP32-S3 Super Mini)

- **5V pin:** 4.5–5.5 V, e.g. from the flight controller's BEC (about 150 mA with Bluetooth, plus the LED).
- **B+ / B−:** a single LiPo cell (3.0–4.2 V) instead. Never 5 V or 2S there.
- The 5V pin feeds the USB connector's VBUS only one way (a diode), so powering the board from its pin
  gives the flight controller no USB power. Most flight controllers on their own battery talk USB without
  it; one that does not needs that diode bridged (then never plug the board into a computer while its
  5V pin is powered).

## Modes

At power-up the bridge looks at its native USB port for 1.5 s:
- **a computer is there** (USB frames arrive): it stays a USB serial port, so it can be flashed and
  tested. The Bluetooth link is then bridged to that serial port: a program on the computer can play
  the flight controller (`test_bridge.py`, SITL via a serial↔TCP bridge).
- **otherwise**: it becomes the USB host for the flight controller.

To flash it again later, plug it into the computer with nothing else powering it: it comes up as a USB
serial port as before. If the computer does not see it (it was already powered from its 5V pin, so it
became the USB host), hold **BOOT** while plugging it in: the chip's own bootloader always shows up. After
flashing from there, start the firmware with the `esptool … --after watchdog-reset` line above (or
unplug and plug it in again).

## Build and flash

Arduino CLI with the ESP32 core 3.x and NimBLE-Arduino 2.x:

```
arduino-cli config add board_manager.additional_urls https://raw.githubusercontent.com/espressif/arduino-esp32/gh-pages/package_esp32_index.json
arduino-cli core install esp32:esp32
arduino-cli lib install NimBLE-Arduino
arduino-cli compile --fqbn esp32:esp32:esp32s3:USBMode=hwcdc,CDCOnBoot=cdc src/firmware/esp32s3-ble-bridge
arduino-cli upload  --fqbn esp32:esp32:esp32s3:USBMode=hwcdc,CDCOnBoot=cdc -p COM4 src/firmware/esp32s3-ble-bridge
esptool --port COM4 --before no-reset --after watchdog-reset --no-stub chip-id
```

The last line starts the new firmware: over the S3's own USB port the reset after flashing can leave
the chip in its bootloader (it then neither advertises nor answers). Unplugging and plugging it in again
does the same. A Windows path with non-ASCII letters (a OneDrive *Документы* folder) breaks the build:
`arduino-cli config set directories.user C:/Users/<you>/Arduino` before installing the library.

(Arduino IDE: board *ESP32S3 Dev Module*, *USB Mode: Hardware CDC and JTAG*, *USB CDC On Boot:
Enabled*.)

## Data flow

- Flight controller → app: notifications of up to 512 bytes (MTU − 3, an attribute holds 512 at most);
  when Bluetooth falls behind, the USB transfer waits, so the flight controller is held back rather than
  data dropped. With nobody connected over Bluetooth its output is discarded.
- App → flight controller: writes without response, up to 512 bytes each.
- The link asks for a 15 ms connection interval, long link-layer packets and the 2M radio: measured
  15–30 KB/s each way with Windows, far above a MAVLink link's needs.

## Connecting

- **Windows:** the Bluetooth button next to *Refresh ports* (or *Scan Bluetooth LE…* in the port list) ›
  MP-Bridge-XXXX › Connect. It then stays in the port list.
- **Android / iPhone:** Link › Bluetooth › MP-Bridge-XXXX.

## Test (PC mode)

```
pip install bleak pyserial
python src/firmware/esp32s3-ble-bridge/test_bridge.py COM4
```

Sends data both ways between the serial port and Bluetooth, then a steady 10 KB/s stream, and checks
it all arrives intact. (In PC mode the USB serial port has no flow control: offering more than Bluetooth
carries overflows the board; a flight controller on the USB host port is held back instead.)

With SITL: relay SITL's TCP port 5760 to COM4 and connect Mission Planner to MP-Bridge-XXXX over
Bluetooth: it connects and downloads ArduCopter's 1370 parameters in about 1.5 s.
