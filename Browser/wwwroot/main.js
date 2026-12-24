import { dotnet } from "./_framework/dotnet.js";
import * as host from "./host.js";

const status = document.querySelector("#status");
const controls = ["restart", "wad", "save", "load", "benchmark"].map(id => document.getElementById(id));
const setLoading = loading => controls.forEach(control => control.disabled = loading);

let app;
try {
    const runtime = await dotnet.create();
    runtime.setModuleImports("host", { saveGame: host.saveGame, loadGame: host.loadGame });
    app = (await runtime.getAssemblyExports(runtime.getConfig().mainAssemblyName)).BrowserExports;
} catch (error) {
    status.textContent = `Cannot start the C# WebAssembly runtime: ${error.message}`;
    throw error;
}
const sampleRate = app.SoundSampleRate();

let gamepadStatus = null;
if (host.gamepadControlsEnabled()) {
    gamepadStatus = document.querySelector("#gamepad-template").content.firstElementChild.cloneNode(true);
    document.querySelector("#game").after(gamepadStatus);
}
if (host.touchControlsEnabled()) {
    const touch = document.querySelector("#touch-template").content.firstElementChild.cloneNode(true);
    for (const button of touch.querySelectorAll("button")) {
        const name = button.dataset.button;
        button.addEventListener("pointerdown", () => app.Touch(name, true));
        for (const release of ["pointerup", "pointercancel", "pointerleave"])
            button.addEventListener(release, () => app.Touch(name, false));
    }
    (gamepadStatus ?? document.querySelector("#game")).after(touch);
}

let audioError = null;
function frame(time, mouseX, active, gamepadConnected, gamepadX, gamepadY, gamepadButtons) {
    if (gamepadStatus) gamepadStatus.textContent = gamepadConnected ? "Gamepad connected" : "Gamepad disconnected";
    const pixels = app.Frame(time, mouseX, active, gamepadConnected, gamepadX, gamepadY, gamepadButtons);
    try {
        for (let sound = app.NextSound(); sound.length; sound = app.NextSound())
            host.playSound(sound, sampleRate);
        const music = app.NextMusic();
        if (music !== "\0") {
            if (music) host.playMusic(music, app.MusicBytes(), sampleRate);
            else host.stopMusic();
        }
    } catch (error) {
        app.ClearSounds();
        if (audioError !== error.message) {
            audioError = error.message;
            status.textContent = `Audio failed: ${error.message.split("\n")[0]}. Select Mute to continue without effects.`;
            console.error(status.textContent);
        }
    }
    return pixels;
}

// host.js is shared with the NetWasm host and talks to .NET through this adapter.
const bridge = {
    async invokeMethodAsync(method, ...args) {
        switch (method) {
            case "Frame": return frame(...args);
            case "Key": return app.Key(...args);
            case "ResetInput": return app.ResetInput();
            case "TouchState": return app.TouchState();
            case "Benchmark": return app.Benchmark(...args);
            case "HostError": status.textContent = args[0]; return;
            default: throw new Error(`Unknown host method: ${method}`);
        }
    },
};
host.initialize(bridge);

async function loadWad(read) {
    setLoading(true);
    status.textContent = "Loading WAD...";
    app.Unload();
    try {
        const map = app.Start(await read(), document.querySelector("#map").value);
        host.start();
        status.textContent = `Playing ${map}. Click the game to enable sound and mouse capture.`;
    } catch (error) {
        status.textContent = `Cannot load WAD: ${error.message}`;
        console.error(status.textContent);
    } finally {
        setLoading(false);
    }
}

function loadFreedoom() {
    return loadWad(async () => {
        const response = await fetch("assets/freedoom/freedoom1.wad");
        if (!response.ok)
            throw new Error(`Response status code does not indicate success: ${response.status} (${response.statusText}).`);
        return new Uint8Array(await response.arrayBuffer());
    });
}

document.querySelector("#restart").addEventListener("click", loadFreedoom);
document.querySelector("#wad").addEventListener("change", event => {
    const file = event.target.files[0];
    if (!file) return;
    return loadWad(async () => {
        const limit = 64 * 1024 * 1024;
        if (file.size > limit) throw new Error(`Supplied file with size ${file.size} bytes exceeds the maximum of ${limit} bytes.`);
        return new Uint8Array(await file.arrayBuffer());
    });
});
document.querySelector("#mute").addEventListener("change", event => {
    app.Mute(event.target.checked);
    if (event.target.checked) host.stopMusic();
});
document.querySelector("#save").addEventListener("click", () => app.TriggerSave());
document.querySelector("#load").addEventListener("click", () => {
    const result = app.TriggerLoad();
    if (result !== null) status.textContent = result;
});
document.querySelector("#benchmark").addEventListener("click", async () => {
    const [milliseconds, checksum] = await host.benchmark(bridge, 120);
    status.textContent = `120 software renders: ${milliseconds.toFixed(1)} ms (checksum ${checksum}). Reload to benchmark the initial scene.`;
});

status.textContent = "Loading Freedoom...";
await loadFreedoom();
