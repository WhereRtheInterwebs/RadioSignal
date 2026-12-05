// Web Bluetooth relay for setting up a headless probe (Probes page > Set up a probe over Bluetooth).
//
// This only carries bytes: the server (ProbeSetupClient) runs the setup-code exchange and seals every request, so
// nothing readable passes through here. One request at a time: its pieces are written to the request characteristic,
// then the reply is read from the reply characteristic once the probe notifies (or a poll sees) that it is ready.
// The layout matches RadioSignal/Remote/ProbeSetup.cs (ProbeSetupGatt).

const SERVICE = '8d1f0a10-4c3b-4f6e-9a2d-52a1b0c7e301';
const REQUEST = '8d1f0a11-4c3b-4f6e-9a2d-52a1b0c7e301';
const REPLY = '8d1f0a12-4c3b-4f6e-9a2d-52a1b0c7e301';
const PIECE_DATA = 180;
const STATE_READY = 1;
const ANSWER_TIMEOUT_MS = 60000;

let link = null; // { device, request, reply, seq, waiter }

/** True when this browser can do Web Bluetooth here (Chrome or Edge, over HTTPS or on localhost). */
export function supported() {
    return !!navigator.bluetooth && window.isSecureContext;
}

/**
 * The browser only lets a page ask for a Bluetooth device from inside a click, so the button gets a plain listener
 * (a Blazor @onclick reaches the server first and the click would be over by the time it came back).
 */
export function attach(button, dotnet) {
    if (!button || button.dataset.bleAttached) return;
    button.dataset.bleAttached = '1';
    button.addEventListener('click', async () => {
        let device;
        try {
            device = await navigator.bluetooth.requestDevice({ filters: [{ services: [SERVICE] }] });
        } catch (e) {
            // NotFoundError: the chooser was closed without picking one
            await dotnet.invokeMethodAsync('OnConnectFailed', e && e.name === 'NotFoundError' ? '' : describe(e));
            return;
        }
        try {
            await dotnet.invokeMethodAsync('OnConnecting', device.name || 'probe');
            await connect(device, dotnet);
            await dotnet.invokeMethodAsync('OnConnected', device.name || 'probe');
        } catch (e) {
            await disconnect();
            await dotnet.invokeMethodAsync('OnConnectFailed', describe(e));
        }
    });
}

/**
 * Connects to the device's GATT server. Chrome on Windows often fails the first connect to a device it was connected
 * to moments ago (NetworkError, "Connection attempt failed"): the old link is still being torn down. Try again a few
 * times with a pause, which is what the Web Bluetooth samples do too.
 */
async function connectGatt(device) {
    let last;
    for (let attempt = 0; attempt < 4; attempt++) {
        if (attempt > 0) await new Promise(r => setTimeout(r, 1000 * attempt));
        try {
            const server = await device.gatt.connect();
            return await server.getPrimaryService(SERVICE);
        } catch (e) {
            last = e;
            try { device.gatt.disconnect(); } catch { /* not connected */ }
        }
    }
    throw last;
}

async function connect(device, dotnet) {
    await disconnect();
    const service = await connectGatt(device);
    const request = await service.getCharacteristic(REQUEST);
    const reply = await service.getCharacteristic(REPLY);
    const current = { device, request, reply, seq: 0, waiter: null };
    try {
        await reply.startNotifications();
        reply.addEventListener('characteristicvaluechanged', ev => {
            const v = ev.target.value;
            if (v && v.byteLength >= 2 && current.waiter && v.getUint8(0) === current.waiter.seq && v.getUint8(1) === STATE_READY)
                current.waiter.resolve();
        });
    } catch {
        // No notifications on this link: polling the reply still works, just slower
    }
    device.addEventListener('gattserverdisconnected', () => {
        if (link === current) {
            link = null;
            dotnet.invokeMethodAsync('OnDisconnected');
        }
    });
    link = current;
}

/** Sends one request (Uint8Array) and returns the probe's reply (Uint8Array). */
export async function exchange(data) {
    const current = link;
    if (!current) throw new Error('Not connected to the probe.');
    const seq = current.seq = (current.seq % 255) + 1;
    for (const piece of pieces(seq, data))
        await current.request.writeValueWithResponse(piece);

    const deadline = Date.now() + ANSWER_TIMEOUT_MS;
    while (link === current) {
        await new Promise(resolve => {
            const timer = setTimeout(resolve, 500);
            current.waiter = { seq, resolve: () => { clearTimeout(timer); resolve(); } };
        });
        current.waiter = null;
        const v = await current.reply.readValue();
        if (v.byteLength >= 4 && v.getUint8(0) === seq && v.getUint8(1) === STATE_READY) {
            const length = v.getUint16(2, true);
            return new Uint8Array(v.buffer.slice(v.byteOffset + 4, v.byteOffset + 4 + length));
        }
        if (Date.now() > deadline) throw new Error("The probe didn't answer.");
    }
    throw new Error('The Bluetooth link to the probe dropped.');
}

function pieces(seq, data) {
    const result = [];
    let start = 0;
    do {
        const length = Math.min(PIECE_DATA, data.length - start);
        const piece = new Uint8Array(6 + length);
        const view = new DataView(piece.buffer);
        piece[0] = seq;
        view.setUint16(1, data.length, true);
        view.setUint16(3, start, true);
        piece[5] = length;
        piece.set(data.subarray(start, start + length), 6);
        result.push(piece);
        start += length;
    } while (start < data.length);
    return result;
}

export async function disconnect() {
    const current = link;
    link = null;
    try {
        if (current && current.device.gatt.connected) current.device.gatt.disconnect();
    } catch {
        // already gone
    }
}

function describe(e) {
    if (!e) return 'Bluetooth failed.';
    if (e.name === 'NotAllowedError') return 'The browser refused Bluetooth (permission, or the click expired). Try again.';
    if (e.name === 'NetworkError') return "Couldn't connect to the probe over Bluetooth (out of range, or it is busy with another device).";
    return e.message || String(e);
}
