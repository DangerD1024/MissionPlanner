// Mission Planner BLE <-> USB bridge for the ESP32-S3.
//
// Plug the ESP32-S3's native USB port (USB-C to USB-C) into the flight controller: the ESP32 is the
// USB host, opens the flight controller's USB serial port (CDC-ACM, as ArduPilot and PX4 present it)
// and forwards it, both ways, to a Bluetooth LE Nordic UART service. Mission Planner (Windows, Android,
// iPhone) connects to "MP-Bridge-XXXX" over Bluetooth LE.
//
// Plugged into a computer instead, the port stays a USB serial port (for flashing and testing): the
// Bluetooth link is then bridged to that serial port, so a program on the computer can play the
// flight controller (SITL, a log replay).
//
// Status light (a WS2811 on GPIO5 and the board's own RGB LED on GPIO48): red = on; a green flash for
// each MAVLink heartbeat from the flight controller; blue flicker while Bluetooth data flows.
//
// Build: Arduino core for ESP32 3.x or later, board "ESP32S3 Dev Module", USB Mode "Hardware CDC and JTAG",
// USB CDC On Boot "Enabled"; library NimBLE-Arduino 2.x. See README.md.

#include <Arduino.h>
#include <NimBLEDevice.h>
#include "freertos/FreeRTOS.h"
#include "freertos/stream_buffer.h"
#include "usb/usb_host.h"
#include "esp_mac.h"

// ---- Nordic UART service -------------------------------------------------------------------------
static const char *NUS_SERVICE = "6E400001-B5A3-F393-E0A9-E50E24DCCA9E";
static const char *NUS_RX = "6E400002-B5A3-F393-E0A9-E50E24DCCA9E";  // the app writes here
static const char *NUS_TX = "6E400003-B5A3-F393-E0A9-E50E24DCCA9E";  // we notify here

static const size_t TO_BLE_SIZE = 16 * 1024;  // flight controller -> app
static const size_t TO_FC_SIZE = 8 * 1024;    // app -> flight controller
static const size_t USB_CHUNK = 512;          // one bulk transfer (a multiple of 64)

static StreamBufferHandle_t toBle;  // written by the USB side, read by the BLE sender
static StreamBufferHandle_t toFc;   // written by the BLE stack, read by the USB side

static NimBLECharacteristic *txChar;
static volatile bool bleConnected = false;
static volatile uint16_t bleConn = BLE_HS_CONN_HANDLE_NONE;
static volatile uint16_t bleMtu = 23;
static volatile bool fcConnected = false;
static bool pcMode = false;

// counters, shown on the serial console in PC mode and over BLE never
static volatile uint32_t bytesToBle = 0, bytesToFc = 0, droppedToBle = 0, droppedToFc = 0;

// ---- status light ----------------------------------------------------------------------------------
// An external WS2811 (or WS2812) on LED_PIN, and the Super Mini's own WS2812 on GPIO48 showing the same.
static const uint8_t LED_PIN = 5;
// WS2811 chips come wired in different colour orders: if "red" shows green, use LED_COLOR_ORDER_GRB;
// if it shows blue, LED_COLOR_ORDER_BRG
static const rgb_led_color_order_t LED_ORDER = LED_COLOR_ORDER_GRB;
static const uint8_t LED_LEVEL = 160;  // external light, 0-255
static const uint8_t BUILTIN_LED_PIN = 48;
static const uint8_t BUILTIN_LEVEL = 24;  // the board's LED is bright and close

static volatile uint32_t lastHeartbeatMs = 0;  // a MAVLink heartbeat from the flight controller
static volatile uint32_t lastBleDataMs = 0;    // Bluetooth data either way

/// Watches the flight controller's output for MAVLink heartbeats (v1 and v2, checksum checked), so a
/// flash means real MAVLink, not just bytes.
class HeartbeatWatch
{
public:
    void feed(const uint8_t *data, size_t n)
    {
        for (size_t i = 0; i < n; i++)
            byte(data[i]);
    }

private:
    uint8_t buf[280];
    size_t have = 0, need = 0;

    static void crc(uint16_t &c, uint8_t b)
    {
        uint8_t t = b ^ (uint8_t)(c & 0xFF);
        t ^= t << 4;
        c = (c >> 8) ^ ((uint16_t)t << 8) ^ ((uint16_t)t << 3) ^ (t >> 4);
    }

    void byte(uint8_t b)
    {
        if (have == 0)
        {
            if (b == 0xFE || b == 0xFD)
                buf[have++] = b;
            return;
        }

        buf[have++] = b;
        if (have == 2)
        {
            // v1: FE len seq sys comp msg payload crc2; v2: FD len inc cmp seq sys comp msg3 payload crc2
            need = buf[0] == 0xFE ? 6 + b + 2 : 10 + b + 2;
            return;
        }

        if (have == 3 && buf[0] == 0xFD && (b & 0x01))
            need += 13;  // signed
        if (have < need)
            return;

        check();
        have = 0;
    }

    void check()
    {
        bool v1 = buf[0] == 0xFE;
        size_t len = buf[1];
        size_t header = v1 ? 6 : 10;
        uint32_t msg = v1 ? buf[5] : (buf[7] | (buf[8] << 8) | ((uint32_t)buf[9] << 16));
        if (msg != 0 || len > 9)  // HEARTBEAT, 9 bytes (v2 trims trailing zeros)
            return;
        uint16_t c = 0xFFFF;
        for (size_t i = 1; i < header + len; i++)
            crc(c, buf[i]);
        crc(c, 50);  // HEARTBEAT's CRC_EXTRA
        if (buf[header + len] == (c & 0xFF) && buf[header + len + 1] == (c >> 8))
            lastHeartbeatMs = millis();
    }
};

static HeartbeatWatch heartbeat;

static void showColour(uint8_t r, uint8_t g, uint8_t b)
{
    // the same colour on both lights, each at its own brightness
    rgbLedWriteOrdered(LED_PIN, LED_ORDER, r * LED_LEVEL / 255, g * LED_LEVEL / 255, b * LED_LEVEL / 255);
    rgbLedWrite(BUILTIN_LED_PIN, r * BUILTIN_LEVEL / 255, g * BUILTIN_LEVEL / 255, b * BUILTIN_LEVEL / 255);
}

static void ledTask(void *)
{
    // at power-up red, green, blue in turn: both lights must show the same order (if the WS2811 does
    // not, change LED_ORDER)
    showColour(255, 0, 0);
    vTaskDelay(pdMS_TO_TICKS(500));
    showColour(0, 255, 0);
    vTaskDelay(pdMS_TO_TICKS(500));
    showColour(0, 0, 255);
    vTaskDelay(pdMS_TO_TICKS(500));

    uint32_t shown = 0xFFFFFFFF;
    for (;;)
    {
        uint32_t now = millis();
        uint8_t r = 255, g = 0, b = 0;  // on
        if (lastHeartbeatMs != 0 && now - lastHeartbeatMs < 120)
        {
            r = 0;  // heartbeat: a green flash
            g = 255;
        }
        else if (bleConnected && now - lastBleDataMs < 150 && (now / 50) % 2 == 0)
        {
            r = 0;  // Bluetooth data: blue flicker
            b = 255;
        }

        uint32_t colour = (r << 16) | (g << 8) | b;
        if (colour != shown)
        {
            shown = colour;
            showColour(r, g, b);
        }
        vTaskDelay(pdMS_TO_TICKS(20));
    }
}

// ---- Bluetooth LE --------------------------------------------------------------------------------
class ServerCallbacks : public NimBLEServerCallbacks
{
    void onConnect(NimBLEServer *server, NimBLEConnInfo &info) override
    {
        bleConn = info.getConnHandle();
        bleMtu = 23;
        bleConnected = true;
        // 15 ms: the fastest interval iOS accepts; Android and Windows take it too. Long link-layer
        // packets and the 2M radio where the other side has them: several times the throughput
        server->updateConnParams(info.getConnHandle(), 12, 12, 0, 400);
        server->setDataLen(info.getConnHandle(), 251);
        server->updatePhy(info.getConnHandle(), BLE_GAP_LE_PHY_2M_MASK, BLE_GAP_LE_PHY_2M_MASK, 0);
    }

    void onDisconnect(NimBLEServer *, NimBLEConnInfo &, int) override
    {
        bleConnected = false;
        bleConn = BLE_HS_CONN_HANDLE_NONE;
        NimBLEDevice::startAdvertising();
    }

    void onMTUChange(uint16_t mtu, NimBLEConnInfo &) override { bleMtu = mtu; }
};

class RxCallbacks : public NimBLECharacteristicCallbacks
{
    void onWrite(NimBLECharacteristic *c, NimBLEConnInfo &) override
    {
        const NimBLEAttValue &v = c->getValue();
        if (v.size() == 0)
            return;
        size_t sent = xStreamBufferSend(toFc, v.data(), v.size(), 0);
        lastBleDataMs = millis();
        bytesToFc += sent;
        droppedToFc += v.size() - sent;
    }
};

static String deviceName()
{
    uint8_t mac[6];
    esp_read_mac(mac, ESP_MAC_BT);
    char name[32];
    snprintf(name, sizeof name, "MP-Bridge-%02X%02X", mac[4], mac[5]);
    return String(name);
}

static void startBle()
{
    String name = deviceName();
    NimBLEDevice::init(name.c_str());
    NimBLEDevice::setMTU(517);
    NimBLEDevice::setPower(9);  // dBm
    NimBLEDevice::setDefaultPhy(BLE_GAP_LE_PHY_ANY_MASK, BLE_GAP_LE_PHY_ANY_MASK);

    NimBLEServer *server = NimBLEDevice::createServer();
    server->setCallbacks(new ServerCallbacks());
    server->advertiseOnDisconnect(true);

    NimBLEService *service = server->createService(NUS_SERVICE);
    txChar = service->createCharacteristic(NUS_TX, NIMBLE_PROPERTY::NOTIFY);
    NimBLECharacteristic *rx = service->createCharacteristic(NUS_RX, NIMBLE_PROPERTY::WRITE | NIMBLE_PROPERTY::WRITE_NR);
    rx->setCallbacks(new RxCallbacks());
    service->start();

    // the service UUID in the advertisement itself (the apps filter on it; iOS sees nothing else
    // before connecting), the name in the scan response: both together do not fit in 31 bytes
    NimBLEAdvertisementData adv;
    adv.setFlags(BLE_HS_ADV_F_DISC_GEN | BLE_HS_ADV_F_BREDR_UNSUP);
    adv.setCompleteServices(NimBLEUUID(NUS_SERVICE));
    NimBLEAdvertisementData scan;
    scan.setName(name.c_str());

    NimBLEAdvertising *advertising = NimBLEDevice::getAdvertising();
    advertising->setAdvertisementData(adv);
    advertising->setScanResponseData(scan);
    advertising->start();
}

/// Sends what the flight controller said as notifications of up to MTU-3 bytes; holds a chunk and
/// retries while the stack is out of buffers, so nothing is lost while connected.
static void bleSenderTask(void *)
{
    static uint8_t chunk[512];
    size_t have = 0;
    for (;;)
    {
        if (!bleConnected)
        {
            have = 0;
            uint8_t junk[256];
            // nobody listening: keep only fresh data
            while (xStreamBufferReceive(toBle, junk, sizeof junk, 0) > 0)
            {
            }
            vTaskDelay(pdMS_TO_TICKS(20));
            continue;
        }

        // MTU - 3, and never over the 512 bytes an attribute value may have
        size_t max = bleMtu > 3 ? bleMtu - 3 : 20;
        if (max > 512)
            max = 512;
        if (have == 0)
        {
            have = xStreamBufferReceive(toBle, chunk, max, pdMS_TO_TICKS(20));
            if (have > 0 && have < max)
            {
                // MAVLink arrives a packet at a time: wait a moment to fill the notification
                vTaskDelay(pdMS_TO_TICKS(2));
                have += xStreamBufferReceive(toBle, chunk + have, max - have, 0);
            }
        }

        if (have == 0)
            continue;
        if (txChar->notify(chunk, have))
        {
            lastBleDataMs = millis();
            bytesToBle += have;
            have = 0;
        }
        else
        {
            // the stack's buffers are full until the next connection event
            vTaskDelay(1);
        }
    }
}

// ---- USB host: the flight controller's CDC-ACM port ----------------------------------------------
static usb_host_client_handle_t client;
static usb_device_handle_t dev = nullptr;
static volatile uint8_t newDevAddr = 0;
static volatile bool devGone = false;
static uint8_t dataIf = 0xFF, commIf = 0xFF, epIn = 0, epOut = 0;
static usb_transfer_t *inXfer, *outXfer, *ctrlLine, *ctrlCoding;
static volatile bool inBusy = false, outBusy = false;
// the IN transfer waits for room in toBle instead of dropping: the flight controller then sees a full USB
// port and sends less (ArduPilot checks the room before writing), nothing is lost
static volatile bool inWaiting = false;
static volatile int ctrlBusy = 0;

static void clientEvent(const usb_host_client_event_msg_t *msg, void *)
{
    if (msg->event == USB_HOST_CLIENT_EVENT_NEW_DEV)
        newDevAddr = msg->new_dev.address;
    else if (msg->event == USB_HOST_CLIENT_EVENT_DEV_GONE)
        devGone = true;
}

static void inDone(usb_transfer_t *t)
{
    inBusy = false;
    if (t->status == USB_TRANSFER_STATUS_COMPLETED)
    {
        // nobody connected over Bluetooth: dropped (stale telemetry is no use later)
        if (t->actual_num_bytes > 0)
            heartbeat.feed(t->data_buffer, t->actual_num_bytes);
        if (t->actual_num_bytes > 0 && bleConnected)
        {
            size_t sent = xStreamBufferSend(toBle, t->data_buffer, t->actual_num_bytes, 0);
            droppedToBle += t->actual_num_bytes - sent;
        }
    }
    else if (t->status != USB_TRANSFER_STATUS_NO_DEVICE && t->status != USB_TRANSFER_STATUS_CANCELED)
    {
        // a stall or error: clear the endpoint and go on
        if (dev && !devGone)
        {
            usb_host_endpoint_halt(dev, epIn);
            usb_host_endpoint_flush(dev, epIn);
            usb_host_endpoint_clear(dev, epIn);
        }
    }

    if (dev && !devGone && (t->status == USB_TRANSFER_STATUS_COMPLETED || t->status == USB_TRANSFER_STATUS_ERROR ||
                            t->status == USB_TRANSFER_STATUS_STALL || t->status == USB_TRANSFER_STATUS_TIMED_OUT))
        inWaiting = true;  // submitted again by the client task once there is room
}

static void outDone(usb_transfer_t *t)
{
    outBusy = false;
}

static void ctrlDone(usb_transfer_t *t)
{
    ctrlBusy--;
}

/// The first CDC data interface (or, failing that, a vendor interface) with a bulk IN and OUT pair.
static bool findSerialInterface(const usb_config_desc_t *config)
{
    const uint8_t *p = (const uint8_t *)config;
    int total = config->wTotalLength;
    int lastComm = -1;
    int curIf = -1, curAlt = 0, curClass = 0;
    uint8_t in = 0, out = 0;
    int bestIf = -1, bestComm = -1, bestClass = 0;
    uint8_t bestIn = 0, bestOut = 0;

    for (int i = 0; i + 1 < total;)
    {
        int len = p[i];
        int type = p[i + 1];
        if (len < 2 || i + len > total)
            break;
        if (type == USB_B_DESCRIPTOR_TYPE_INTERFACE && len >= 9)
        {
            curIf = p[i + 2];
            curAlt = p[i + 3];
            curClass = p[i + 5];
            in = out = 0;
            if (curClass == 0x02)  // CDC communications: its data interface follows
                lastComm = curIf;
        }
        else if (type == USB_B_DESCRIPTOR_TYPE_ENDPOINT && len >= 7 && curAlt == 0)
        {
            uint8_t addr = p[i + 2];
            if ((p[i + 3] & 0x03) == 0x02)  // bulk
            {
                if (addr & 0x80)
                    in = addr;
                else
                    out = addr;
            }

            if (in && out && (curClass == 0x0A || curClass == 0xFF))
            {
                bool better = bestIf < 0 || (bestClass != 0x0A && curClass == 0x0A);
                if (better)
                {
                    bestIf = curIf;
                    bestClass = curClass;
                    bestIn = in;
                    bestOut = out;
                    bestComm = curClass == 0x0A ? lastComm : -1;
                }
            }
        }
        i += len;
    }

    if (bestIf < 0)
        return false;
    dataIf = bestIf;
    commIf = bestComm < 0 ? 0xFF : bestComm;
    epIn = bestIn;
    epOut = bestOut;
    return true;
}

static void sendLineSetup()
{
    if (commIf == 0xFF)
        return;
    // SET_CONTROL_LINE_STATE: DTR and RTS on (some ports only talk with DTR set)
    usb_setup_packet_t *s = (usb_setup_packet_t *)ctrlLine->data_buffer;
    s->bmRequestType = 0x21;
    s->bRequest = 0x22;
    s->wValue = 0x0003;
    s->wIndex = commIf;
    s->wLength = 0;
    ctrlLine->num_bytes = sizeof(usb_setup_packet_t);
    ctrlLine->device_handle = dev;
    ctrlLine->bEndpointAddress = 0;
    if (usb_host_transfer_submit_control(client, ctrlLine) == ESP_OK)
        ctrlBusy++;

    // SET_LINE_CODING 115200 8N1 (a USB port ignores it; a USB-serial chip needs it)
    s = (usb_setup_packet_t *)ctrlCoding->data_buffer;
    s->bmRequestType = 0x21;
    s->bRequest = 0x20;
    s->wValue = 0;
    s->wIndex = commIf;
    s->wLength = 7;
    uint8_t *d = ctrlCoding->data_buffer + sizeof(usb_setup_packet_t);
    uint32_t baud = 115200;
    memcpy(d, &baud, 4);
    d[4] = 0;  // 1 stop bit
    d[5] = 0;  // no parity
    d[6] = 8;  // 8 data bits
    ctrlCoding->num_bytes = sizeof(usb_setup_packet_t) + 7;
    ctrlCoding->device_handle = dev;
    ctrlCoding->bEndpointAddress = 0;
    if (usb_host_transfer_submit_control(client, ctrlCoding) == ESP_OK)
        ctrlBusy++;
}

static void openDevice(uint8_t addr)
{
    if (usb_host_device_open(client, addr, &dev) != ESP_OK)
    {
        dev = nullptr;
        return;
    }

    const usb_config_desc_t *config;
    if (usb_host_get_active_config_descriptor(dev, &config) != ESP_OK || !findSerialInterface(config) ||
        usb_host_interface_claim(client, dev, dataIf, 0) != ESP_OK)
    {
        usb_host_device_close(client, dev);
        dev = nullptr;
        return;
    }

    devGone = false;
    inWaiting = false;
    xStreamBufferReset(toFc);
    sendLineSetup();
    inXfer->device_handle = dev;
    inXfer->bEndpointAddress = epIn;
    inXfer->num_bytes = USB_CHUNK;
    if (usb_host_transfer_submit(inXfer) == ESP_OK)
        inBusy = true;
    outXfer->device_handle = dev;
    outXfer->bEndpointAddress = epOut;
    fcConnected = true;
}

/// Once the transfers in flight have come back, lets go of a device that has gone.
static void closeDeviceWhenIdle()
{
    if (!dev || inBusy || outBusy || ctrlBusy > 0)
        return;
    usb_host_interface_release(client, dev, dataIf);
    usb_host_device_close(client, dev);
    dev = nullptr;
    devGone = false;
    fcConnected = false;
}

static void usbHostLibTask(void *)
{
    for (;;)
    {
        uint32_t flags;
        usb_host_lib_handle_events(portMAX_DELAY, &flags);
        if (flags & USB_HOST_LIB_EVENT_FLAGS_NO_CLIENTS)
            usb_host_device_free_all();
    }
}

static void usbClientTask(void *)
{
    usb_host_client_config_t config = {};
    config.is_synchronous = false;
    config.max_num_event_msg = 8;
    config.async.client_event_callback = clientEvent;
    config.async.callback_arg = nullptr;
    ESP_ERROR_CHECK(usb_host_client_register(&config, &client));

    usb_host_transfer_alloc(USB_CHUNK, 0, &inXfer);
    usb_host_transfer_alloc(USB_CHUNK, 0, &outXfer);
    usb_host_transfer_alloc(64, 0, &ctrlLine);
    usb_host_transfer_alloc(64, 0, &ctrlCoding);
    inXfer->callback = inDone;
    outXfer->callback = outDone;
    ctrlLine->callback = ctrlDone;
    ctrlCoding->callback = ctrlDone;

    for (;;)
    {
        usb_host_client_handle_events(client, pdMS_TO_TICKS(2));

        if (devGone)
            closeDeviceWhenIdle();
        if (!dev && newDevAddr)
        {
            uint8_t addr = newDevAddr;
            newDevAddr = 0;
            openDevice(addr);
        }

        if (dev && !devGone && inWaiting && !inBusy &&
            (!bleConnected || xStreamBufferSpacesAvailable(toBle) >= USB_CHUNK))
        {
            inWaiting = false;
            if (usb_host_transfer_submit(inXfer) == ESP_OK)
                inBusy = true;
        }

        if (dev && !devGone && !outBusy)
        {
            size_t n = xStreamBufferReceive(toFc, outXfer->data_buffer, USB_CHUNK, 0);
            if (n > 0)
            {
                outXfer->num_bytes = n;
                if (usb_host_transfer_submit(outXfer) == ESP_OK)
                    outBusy = true;
            }
        }
        else if (!dev)
        {
            // no flight controller: what the app sends has nowhere to go
            uint8_t junk[256];
            while (xStreamBufferReceive(toFc, junk, sizeof junk, 0) > 0)
            {
            }
        }
    }
}

static void startUsbHost()
{
    usb_host_config_t config = {};
    config.skip_phy_setup = false;
    config.intr_flags = ESP_INTR_FLAG_LEVEL1;
    ESP_ERROR_CHECK(usb_host_install(&config));
    xTaskCreatePinnedToCore(usbHostLibTask, "usb_lib", 4096, nullptr, 20, nullptr, 1);
    xTaskCreatePinnedToCore(usbClientTask, "usb_cdc", 4096, nullptr, 19, nullptr, 1);
}

// ---- PC mode: bridge to the USB serial (JTAG) port -----------------------------------------------
static void pcBridgeTask(void *)
{
    static uint8_t buf[512];
    for (;;)
    {
        bool idle = true;
        int n = Serial.available();
        if (n > 0)
        {
            n = Serial.read(buf, n > (int)sizeof buf ? sizeof buf : n);
            if (n > 0)
                heartbeat.feed(buf, n);
            // waits for room while connected: the computer's writes are held back, not lost
            if (n > 0 && bleConnected)
                xStreamBufferSend(toBle, buf, n, portMAX_DELAY);
            idle = false;
        }

        size_t m = xStreamBufferReceive(toFc, buf, sizeof buf, 0);
        for (size_t done = 0; done < m;)
        {
            size_t w = Serial.write(buf + done, m - done);
            done += w;
            if (w == 0)
                vTaskDelay(1);
            idle = false;
        }

        if (idle)
            vTaskDelay(1);
    }
}

// ---- start -----------------------------------------------------------------------------------------
void setup()
{
    xTaskCreatePinnedToCore(ledTask, "led", 3072, nullptr, 2, nullptr, 0);
    toBle = xStreamBufferCreate(TO_BLE_SIZE, 1);
    toFc = xStreamBufferCreate(TO_FC_SIZE, 1);

    // plugged into a computer (it sends USB frames): stay a USB serial port; otherwise be the host
    Serial.setRxBufferSize(32768);  // PC mode: the USB serial port drops what does not fit (no flow control)
    Serial.setTxBufferSize(4096);
    Serial.setTxTimeoutMs(0);
    Serial.begin(115200);
    uint32_t start = millis();
    while (millis() - start < 1500 && !Serial.isPlugged())
        delay(10);
    pcMode = Serial.isPlugged();

    startBle();

    if (pcMode)
    {
        xTaskCreatePinnedToCore(pcBridgeTask, "pc_bridge", 4096, nullptr, 5, nullptr, 1);
    }
    else
    {
        Serial.end();
        startUsbHost();
    }

    xTaskCreatePinnedToCore(bleSenderTask, "ble_tx", 4096, nullptr, 6, nullptr, 0);
}

void loop()
{
    vTaskDelay(pdMS_TO_TICKS(1000));
}
