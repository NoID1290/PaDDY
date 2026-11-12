const streamDeck = require("@elgato/streamdeck").default;
const net = require("net");

const logger = streamDeck.logger.createScope("PaDDY");

let client = null;
let reconnectTimer = null;
let rxBuffer = "";
let isRecording = false;
let isLiveMic = false;

function scheduleReconnect() {
    if (reconnectTimer) return;
    reconnectTimer = setTimeout(() => {
        reconnectTimer = null;
        connectToPaDDY();
    }, 2000);
}

function connectToPaDDY() {
    if (client) return;
    if (reconnectTimer) {
        clearTimeout(reconnectTimer);
        reconnectTimer = null;
    }

    const socket = new net.Socket();
    client = socket;
    rxBuffer = "";

    socket.on("connect", () => {
        logger.info("Connected to PaDDY");
        // Request initial state or wait for update
    });

    socket.on("data", (data) => {
        rxBuffer += data.toString("utf8");
        let newlineIdx;
        while ((newlineIdx = rxBuffer.indexOf("\n")) !== -1) {
            const line = rxBuffer.slice(0, newlineIdx).trim();
            rxBuffer = rxBuffer.slice(newlineIdx + 1);
            if (!line) continue;
            try {
                const state = JSON.parse(line);
                if (state.type === "padsList") {
                    streamDeck.ui.sendToPropertyInspector({ type: "padsList", pads: state.pads }).catch(e => logger.error("Failed to send to PI", e));
                } else {
                    if (state.isRecording !== undefined) {
                        isRecording = state.isRecording;
                    }
                    if (state.isLiveMic !== undefined) {
                        isLiveMic = state.isLiveMic;
                    }
                    for (const action of activeActions.values()) {
                        if (action.manifestId === "com.paddy.record" && state.isRecording !== undefined) {
                            action.setState(state.isRecording ? 1 : 0).catch(() => {});
                        } else if (action.manifestId === "com.paddy.livemic" && state.isLiveMic !== undefined) {
                            action.setState(state.isLiveMic ? 1 : 0).catch(() => {});
                        }
                    }
                }
            } catch (e) {
                logger.error("Error parsing IPC data", e);
            }
        }
    });

    socket.on("close", () => {
        logger.info("Disconnected from PaDDY");
        if (client === socket) {
            client = null;
        }
        rxBuffer = "";
        scheduleReconnect();
    });

    socket.on("error", (err) => {
        logger.error("IPC Error: " + err.message);
        socket.destroy();
    });

    socket.connect(12900, "127.0.0.1");
}

function sendCommand(cmd, args = {}, action) {
    if (client && !client.destroyed) {
        client.write(JSON.stringify({ command: cmd, ...args }) + "\n");
        if (action) action.showOk();
    } else {
        logger.warn("Not connected to PaDDY");
        if (action) action.showAlert();
    }
}

const activeActions = new Map();

// Global action handlers
streamDeck.actions.onKeyDown((ev) => {
    if (ev.action.manifestId === "com.paddy.record") {
        sendCommand("ToggleRecord", {}, ev.action);
    } else if (ev.action.manifestId === "com.paddy.livemic") {
        sendCommand("ToggleLiveMic", {}, ev.action);
    } else if (ev.action.manifestId === "com.paddy.buffer") {
        sendCommand("TriggerKeyBuffer", {}, ev.action);
    } else if (ev.action.manifestId === "com.paddy.play") {
        const settings = ev.payload.settings || {};
        if (settings.padId) {
            sendCommand("PlayPad", { padId: settings.padId }, ev.action);
        } else {
            ev.action.showAlert();
        }
    }
});

streamDeck.actions.onWillAppear((ev) => {
    activeActions.set(ev.action.id, ev.action);
    if (ev.action.manifestId === "com.paddy.record") {
        ev.action.setState(isRecording ? 1 : 0).catch(() => {});
    } else if (ev.action.manifestId === "com.paddy.livemic") {
        ev.action.setState(isLiveMic ? 1 : 0).catch(() => {});
    }
});

streamDeck.actions.onWillDisappear((ev) => {
    activeActions.delete(ev.action.id);
});

streamDeck.ui.onSendToPlugin((ev) => {
    if (ev.payload && ev.payload.command === "getPads") {
        sendCommand("GetPads", {});
    }
});

streamDeck.system.onApplicationDidLaunch((ev) => {
    if (ev.payload.application === "PaDDY.exe" || ev.payload.application === "NoIDSoftwork.Core.exe") {
        if (!client) connectToPaDDY();
    }
});

connectToPaDDY();
streamDeck.connect();
