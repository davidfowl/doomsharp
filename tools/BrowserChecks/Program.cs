using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Playwright;
using DoomSharp;

const string FreedoomSha256 = "7323bcc168c5a45ff10749b339960e98314740a734c30d4b9f3337001f9e703d";

if (args.Length > 0 && args[0] == "install") return Microsoft.Playwright.Program.Main(args);
if (args.Length == 3 && args[0] == "netwasm") return await NetWasmChecks.Run(args[1], args[2]);
if (args.Length == 3 && args[0] == "netwasm-only") return await NetWasmChecks.Run(args[1], args[2], onlyNetWasm: true);
if (args.Length == 4 && args[0] == "netwasm") return await NetWasmChecks.Run(args[1], args[2], fixtures: args[3]);
if (args.Length == 4 && args[0] == "netwasm-only") return await NetWasmChecks.Run(args[1], args[2], onlyNetWasm: true, fixtures: args[3]);
if (args.Length == 3 && args[0] == "sizes") return BrowserSizes.Write(args[1], args[2]);
if (args.Length == 2 && args[0] == "stats") return await BrowserSizes.CheckSite(args[1]);

if (args.Length is < 3 or > 4)
{
    Console.Error.WriteLine("Usage: DoomSharp.BrowserChecks <base-url> <fixtures> <new-output-directory> [chromium|firefox|webkit]");
    return 2;
}
string output = Path.GetFullPath(args[2]), fixtures = Path.GetFullPath(args[1]);
if (Directory.Exists(output)) throw new IOException("Evidence directory already exists: " + output);
Directory.CreateDirectory(output);
using IPlaywright playwright = await Playwright.CreateAsync();
IBrowserType type = (args.Length == 4 ? args[3] : "chromium") switch
{
    "chromium" => playwright.Chromium, "firefox" => playwright.Firefox, "webkit" => playwright.Webkit,
    _ => throw new ArgumentException("Unsupported browser.")
};
List<object> results = [];
List<string> errors = [];
List<string> diagnostics = [];
List<string> outsideBase = [];
int failed = 0;
void Check(string name, bool passed, object? observation = null)
{
    results.Add(new { name, passed, observation });
    Console.WriteLine($"{name}: {(passed ? "PASS" : "FAIL")}");
    if (!passed) failed++;
}
try
{
    await using IBrowser browser = await type.LaunchAsync(new() { Headless = true });
    IPage page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = 1200, Height = 600 } });
    page.SetDefaultTimeout(60000);
    page.PageError += (_, error) => errors.Add(error);
    page.Console += (_, message) => diagnostics.Add($"{message.Type}: {message.Text}");
    page.RequestFailed += (_, request) => diagnostics.Add($"Request failed: {request.Url}: {request.Failure}");
    Uri baseUri = new(args[0].TrimEnd('/') + "/");
    page.Request += (_, request) =>
    {
        Uri uri = new(request.Url);
        if (uri.GetLeftPart(UriPartial.Authority) == baseUri.GetLeftPart(UriPartial.Authority)
            && !baseUri.IsBaseOf(uri)) outsideBase.Add(request.Url);
    };
    await page.AddInitScriptAsync("""
        window.soundStarts = 0;
        window.audioContexts = [];
        window.inputTrace = [];
        window.fakeGamepads = [];
        Object.defineProperty(navigator, "getGamepads", {
            configurable: true,
            value: () => window.fakeGamepads
        });
        for (const name of ['keydown','keyup','blur','focus','visibilitychange','pointerlockchange'])
            window.addEventListener(name, event => {
                window.inputTrace.push({name,code:event.code,focus:document.activeElement?.id,
                    locked:document.pointerLockElement?.id,time:performance.now()});
                if(window.inputTrace.length>60) window.inputTrace.shift();
            }, true);
        window.mouseTrace = [];
        document.addEventListener('mousemove', event => {
            if(document.pointerLockElement && (event.movementX || event.movementY)) {
                window.mouseTrace.push({x:event.movementX,y:event.movementY,time:performance.now()});
                if(window.mouseTrace.length>20) window.mouseTrace.shift();
            }
        });
        const Audio = window.AudioContext;
        window.AudioContext = new Proxy(Audio, {construct(target,args) {
            const context = new target(...args);
            window.audioContexts.push(context);
            return context;
        }});
        const original = AudioBufferSourceNode.prototype.start;
        AudioBufferSourceNode.prototype.start = function (...args) {
            window.soundStarts++;
            return original.apply(this, args);
        };
        """);
    IResponse bundledWad = await page.RunAndWaitForResponseAsync(
        () => page.GotoAsync(new Uri(baseUri, "?touchControls=davidfowl&gamepadControls=davidfowl").AbsoluteUri),
        response => response.Url == new Uri(baseUri, "assets/freedoom/freedoom1.wad").AbsoluteUri);
    await page.GetByRole(AriaRole.Button, new() { Name = "Restart Freedoom", Exact = true }).WaitForAsync();
    ILocator canvas = page.Locator("#game");
    Check("gamepad-dead-zone-filtering",
        BrowserInput.FromGamepad(0.1, -0.1, 0) == Buttons.None);
    Check("gamepad-axis-mapping",
        BrowserInput.FromGamepad(-0.8, -0.8, 0) == (Buttons.Forward | Buttons.TurnLeft));
    Check("gamepad-face-button-mapping",
        BrowserInput.FromGamepad(0, 0, (1 << 0) | (1 << 1) | (1 << 2) | (1 << 3))
            == (Buttons.Fire | Buttons.Use | Buttons.Run | Buttons.Pistol));
    Check("gamepad-weapon-selection-mapping",
        BrowserInput.FromGamepad(0, 0, (1 << 4) | (1 << 5))
            == (Buttons.Shotgun | Buttons.Chaingun));
    await page.EvaluateAsync("() => { window.fakeGamepads = []; }");
    await page.WaitForTimeoutAsync(250);
    string gamepadStatus = await page.Locator("#gamepad-status").TextContentAsync() ?? "";
    Check("gamepad-connected-disconnected-state", gamepadStatus == "Gamepad disconnected", gamepadStatus);
    await page.Locator("#gamepad-status").ScreenshotAsync(new()
    {
        Path = Path.Combine(output, "gamepad-status-disconnected.png")
    });
    // A fixed sleep here raced with the browser's main thread staying busy servicing the
    // WASM autoplay render loop (this runs before the game is paused), which could leave
    // the scroll unprocessed by the time the assertion ran under Firefox on loaded CI
    // runners. Poll for the scroll to actually land instead, bounded by Playwright's
    // default WaitForFunction timeout, falling back to the last observed value on timeout
    // so the assertion still reports a meaningful diagnostic.
    async Task CheckPageScroll(string name, bool overCanvas)
    {
        await page.EvaluateAsync("window.scrollTo(0, 0)");
        await page.Mouse.MoveAsync(overCanvas ? 400 : 10, overCanvas ? 350 : 20);
        await page.Mouse.WheelAsync(0, 400);
        try
        {
            await page.WaitForFunctionAsync("() => window.scrollY > 100");
        }
        catch (TimeoutException) { }
        double scroll = await page.EvaluateAsync<double>("window.scrollY");
        Check(name, scroll > 100, scroll);
    }
    async Task<JsonElement> Pixels(bool freshReadback = false) => await canvas.EvaluateAsync<JsonElement>("""
        (c, freshReadback) => {
            let p;
            if (freshReadback) {
                const image = document.createElement('canvas');
                image.width = 640; image.height = 400;
                const copy = image.getContext('2d', { willReadFrequently: true });
                copy.drawImage(c, 0, 0);
                p = copy.getImageData(0, 0, 640, 400).data;
            } else p = c.getContext('2d').getImageData(0, 0, 640, 400).data;
            let nonblack=0, background=0, white=0, switchOff=0, switchOn=0, hash=2166136261;
            for(let i=0;i<p.length;i+=4) {
                if(p[i]||p[i+1]||p[i+2]) nonblack++;
                if(i<640*350*4 && p[i]===8 && p[i+1]===9 && p[i+2]===11) background++;
                if(i>=640*175*4 && i<640*195*4 && p[i]===255 && p[i+1]===255 && p[i+2]===255) white++;
                if(i<640*350*4 && p[i]>p[i+1]*2 && p[i]>p[i+2]*2) switchOff++;
                if(i<640*350*4 && p[i+1]>p[i]*2 && p[i+1]>p[i+2]*2) switchOn++;
                hash=Math.imul(hash^p[i],16777619);
                hash=Math.imul(hash^p[i+1],16777619);
                hash=Math.imul(hash^p[i+2],16777619);
            }
            return {nonblack, background, white, switchOff, switchOn, hash:hash>>>0};
        }
        """, freshReadback);
    async Task<JsonElement> ScreenshotPixels(string name)
    {
        byte[] png = await canvas.ScreenshotAsync(new() { Path = Path.Combine(output, name) });
        return await page.EvaluateAsync<JsonElement>("""
            async encoded => {
                const bytes = Uint8Array.from(atob(encoded), c => c.charCodeAt(0));
                const image = await createImageBitmap(new Blob([bytes], { type: 'image/png' }));
                const copy = document.createElement('canvas');
                copy.width = 640; copy.height = 400;
                const context = copy.getContext('2d', { willReadFrequently: true });
                context.drawImage(image, 0, 0, 640, 400);
                image.close();
                const pixels = context.getImageData(0, 0, 640, 350).data;
                let switchOff = 0, switchOn = 0;
                for (let i = 0; i < pixels.length; i += 4) {
                    if (pixels[i] > pixels[i + 1] * 2 && pixels[i] > pixels[i + 2] * 2) switchOff++;
                    if (pixels[i + 1] > pixels[i] * 2 && pixels[i + 1] > pixels[i + 2] * 2) switchOn++;
                }
                return {switchOff, switchOn};
            }
            """, Convert.ToBase64String(png));
    }
    async Task Hold(string key, int ms)
    {
        await page.Keyboard.DownAsync(key);
        await page.WaitForTimeoutAsync(ms);
        await page.Keyboard.UpAsync(key);
        await page.WaitForTimeoutAsync(150);
    }
    // Browsers vary in input-to-render latency (notably Firefox under headless WASM), so poll for the
    // expected switch-texture pixel state instead of relying on a single fixed-delay snapshot. When
    // pauseOnSuccess is set, the Escape keydown is dispatched directly from the same in-page poll loop
    // (not via a follow-up Playwright round trip), so a repeatable button's real-time 35-tick reset
    // cannot race ahead of the pause while slower browsers finish their own condition check and the
    // separate IPC call needed to send a synthetic key press.
    async Task<JsonElement> WaitForSwitchState(bool on, int timeoutMs = 6000, bool pauseOnSuccess = false,
        string? tag = null, bool afterPause = false, bool afterReset = false)
    {
        if (type.Name == "firefox")
        {
            string frame = afterPause ? "pausedFrame" : afterReset ? "resetFrame" : on ? "onFrame" : "last";
            try
            {
                await page.WaitForFunctionAsync("frame => Boolean(window.switchProbe?.[frame])", frame,
                    new() { Timeout = timeoutMs });
                return await page.EvaluateAsync<JsonElement>(
                    "frame => frame === 'last' && window.switchProbe.onFrame ? window.switchProbe.onFrame : window.switchProbe[frame]",
                    frame);
            }
            catch (TimeoutException)
            {
                diagnostics.Add($"WaitForSwitchState(tag={tag}, on={on}, pauseOnSuccess={pauseOnSuccess}) timed out after {timeoutMs}ms.");
                return JsonSerializer.SerializeToElement(new { switchOff = -1, switchOn = -1 });
            }
        }
        bool satisfied = await canvas.EvaluateAsync<bool>($$"""
            c => new Promise(resolve => {
                const deadline = Date.now() + {{timeoutMs}};
                // Firefox can return stale pixels from the canvas's own 2D context after a WAD swap.
                const image = {{(type.Name == "firefox" ? "document.createElement('canvas')" : "null")}};
                if (image) { image.width = 640; image.height = 400; }
                const copy = image?.getContext('2d', { willReadFrequently: true });
                const check = () => {
                    if (copy) copy.drawImage(c, 0, 0);
                    const p = (copy ?? c.getContext('2d')).getImageData(0, 0, 640, 400).data;
                    let switchOn = 0;
                    for (let i = 0; i < 640 * 350 * 4; i += 4)
                        if (p[i + 1] > p[i] * 2 && p[i + 1] > p[i + 2] * 2) switchOn++;
                    if ({{(on ? "switchOn > 500" : "switchOn === 0")}}) {
                        {{(pauseOnSuccess ? "c.dispatchEvent(new KeyboardEvent('keydown', { code: 'Escape', bubbles: true }));" : "")}}
                        resolve(true);
                    } else if (Date.now() > deadline) resolve(false);
                    else requestAnimationFrame(check);
                };
                check();
            })
            """);
        if (!satisfied) diagnostics.Add($"WaitForSwitchState(tag={tag}, on={on}, pauseOnSuccess={pauseOnSuccess}) timed out after {timeoutMs}ms.");
        return await Pixels(type.Name == "firefox");
    }
    async Task<string> Hud(int y, int color, int left = 8, int columns = 52)
    {
        string[] glyphs = await canvas.EvaluateAsync<string[]>("""
            (c, {y,color,left,columns}) => {
                const p=c.getContext('2d').getImageData(0,y,640,14).data;
                return Array.from({length:columns}, (_,column) => {
                    let glyph='';
                    for(let row=0;row<7;row++) for(let x=0;x<5;x++) {
                        const i=((row*2)*640+left+column*12+x*2)*4;
                        glyph+=((p[i]<<16)|(p[i+1]<<8)|p[i+2])===color?'#':'.';
                    }
                    return glyph;
                });
            }
            """, new { y, color, left, columns });
        return string.Concat(glyphs.Select(g => Enumerable.Range(32, 59).Select(i => (char)i)
            .FirstOrDefault(c => Font.Glyph(c) == g, '?')));
    }
    async Task WaitForPixels(bool automap = false)
    {
        await page.WaitForFunctionAsync("""
            automap => {
                const p = document.querySelector('#game').getContext('2d').getImageData(0,0,640,400).data;
                let count = 0;
                for(let i=0;i<(automap?640*350*4:p.length);i+=4)
                    if(automap ? p[i]===8&&p[i+1]===9&&p[i+2]===11 : p[i]||p[i+1]||p[i+2]) count++;
                return count > 200000;
            }
            """, automap);
    }
    // The fixed Hold() delay after releasing Tab is not guaranteed to outlast the automap
    // teardown render, which caused rare flakiness in "Tab-closes-automap". Explicitly poll
    // for the automap-background color to actually disappear (bounded by Playwright's
    // default WaitForFunction timeout) before taking the pixel snapshot used by the assertion.
    async Task WaitForAutomapClosed()
    {
        await page.WaitForFunctionAsync("""
            () => {
                const p = document.querySelector('#game').getContext('2d').getImageData(0,0,640,350).data;
                let count = 0;
                for(let i=0;i<p.length;i+=4)
                    if(p[i]===8&&p[i+1]===9&&p[i+2]===11) count++;
                return count < 12000;
            }
            """);
    }
    async Task WaitForLoad()
    {
        try
        {
            await page.WaitForFunctionAsync("""
                () => {
                    const text=document.querySelector('#status').textContent;
                    return text.startsWith('Playing ') || text.startsWith('Cannot load WAD:') || text.startsWith('Game stopped:');
                }
                """);
        }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException("Load did not become ready: " + await page.GetByRole(AriaRole.Status).InnerTextAsync(), ex);
        }
        string text = await page.GetByRole(AriaRole.Status).InnerTextAsync();
        diagnostics.Add("Load status: " + text);
        if (!text.StartsWith("Playing ", StringComparison.Ordinal)) throw new InvalidOperationException(text);
    }
    await WaitForLoad();
    await WaitForPixels();
    Check("Freedoom-autoloads-E1M1", (await page.GetByRole(AriaRole.Status).InnerTextAsync()).StartsWith("Playing E1M1.", StringComparison.Ordinal));
    // The WAD exceeds Chromium's inspector response-body cache.
    IAPIResponse wadAsset = await page.APIRequest.GetAsync(bundledWad.Url);
    Check("bundled-Freedoom-asset", bundledWad.Ok && wadAsset.Ok &&
        Convert.ToHexStringLower(SHA256.HashData(await wadAsset.BodyAsync())) == FreedoomSha256);
    await wadAsset.DisposeAsync();
    Check("no-test-level-button", await page.GetByRole(AriaRole.Button, new() { Name = "Test level", Exact = true }).CountAsync() == 0);
    Check("autoplay-does-not-request-audio-or-pointer", await page.EvaluateAsync<bool>(
        "window.audioContexts.length === 0 && window.soundStarts === 0 && document.pointerLockElement === null"));
    Check("autoplay-focuses-keyboard-controls", await canvas.EvaluateAsync<bool>("c => document.activeElement === c"));
    JsonElement autoplay = await Pixels();
    Check("Freedoom-renders-without-interaction", autoplay.GetProperty("nonblack").GetInt32() > 200000, autoplay);
    await page.ScreenshotAsync(new() { Path = Path.Combine(output, "freedoom-autoplay.png") });
    await Hold("ArrowRight", 400);
    Check("Freedoom-runs-before-first-click", (await Pixels()).GetProperty("hash").GetUInt32() != autoplay.GetProperty("hash").GetUInt32());
    await Hold("Control", 250);
    string autoplayHud = await Hud(355, 0xffdb8a);
    Check("Freedoom-fires-before-first-click", autoplayHud.Contains("PISTOL", StringComparison.Ordinal)
        && !autoplayHud.Contains("AMMO 50 ", StringComparison.Ordinal), autoplayHud);
    Check("autoplay-remains-silent", await page.EvaluateAsync<bool>("window.audioContexts.length === 0 && window.soundStarts === 0"));
    (string Id, int Button)[] touchButtons =
    [
        ("#touch-forward", 1),
        ("#touch-back", 2),
        ("#touch-turn-left", 16),
        ("#touch-turn-right", 32),
        ("#touch-fire", 64),
        ("#touch-use", 128)
    ];
    bool[] touchPassed = new bool[touchButtons.Length];
    for (int i = 0; i < touchButtons.Length; i++)
    {
        (string id, int button) = touchButtons[i];
        await page.Locator(id).DispatchEventAsync("pointerdown", new
        {
            pointerId = 1,
            pointerType = "touch",
            isPrimary = true,
            buttons = 1
        });
        await page.WaitForTimeoutAsync(250);
        int downState = await page.EvaluateAsync<int>(
            "async () => { const module = await import('./host.js'); return await module.touchState(); }");
        await page.Locator(id).DispatchEventAsync("pointerup", new
        {
            pointerId = 1,
            pointerType = "touch",
            isPrimary = true,
            buttons = 0
        });
        await page.WaitForTimeoutAsync(250);
        int upState = await page.EvaluateAsync<int>(
            "async () => { const module = await import('./host.js'); return await module.touchState(); }");
        touchPassed[i] = (downState & button) != 0 && (upState & button) == 0;
    }
    Check("touch-actions-reach-game-input", touchPassed.All(passed => passed),
        new { actions = touchButtons.Select((item, i) => new { item.Id, item.Button, passed = touchPassed[i] }).ToArray() });
    await page.Locator("#touch-forward").DispatchEventAsync("pointerdown", new
    {
        pointerId = 2,
        pointerType = "touch",
        isPrimary = true,
        buttons = 1
    });
    await page.Locator("#touch-forward").DispatchEventAsync("pointerup", new
    {
        pointerId = 2,
        pointerType = "touch",
        isPrimary = true,
        buttons = 0
    });
    await page.WaitForTimeoutAsync(250);
    int sameTickState = await page.EvaluateAsync<int>(
        "async () => { const module = await import('./host.js'); return await module.touchState(); }");
    Check("touch-same-tick-down-up-does-not-remain-held", (sameTickState & 1) == 0, sameTickState);
    await page.Locator(".touch-controls").ScreenshotAsync(new()
    {
        Path = Path.Combine(output, "touch-controls.png")
    });
    await page.WaitForTimeoutAsync(250);
    await CheckPageScroll("active-wheel-outside-canvas-scrolls-page", false);
    await canvas.ClickAsync();
    await page.WaitForFunctionAsync("window.audioContexts.some(context => context.state === 'running')");
    await Hold("Control", 400);
    Check("Freedoom-WebAudio-after-click", await page.EvaluateAsync<int>("window.soundStarts") > 0,
        await page.EvaluateAsync<JsonElement>("({states:window.audioContexts.map(a=>a.state),status:document.querySelector('#status').textContent})"));
    await page.EvaluateAsync("""
        () => {
            window.fakeGamepads = [{
                connected: true,
                axes: [-1, -1, 0, 0],
                buttons: Array.from({ length: 6 }, (_, index) =>
                    ({ pressed: index === 0 }))
            }];
        }
        """);
    await page.WaitForFunctionAsync("() => document.querySelector('#gamepad-status')?.textContent === 'Gamepad connected'");
    string connectedGamepadStatus = await page.Locator("#gamepad-status").TextContentAsync() ?? "";
    JsonElement beforeGamepad = await Pixels();
    await page.WaitForTimeoutAsync(500);
    JsonElement afterGamepad = await Pixels();
    string gamepadHud = await Hud(355, 0xffdb8a);
    bool gamepadMoved = afterGamepad.GetProperty("hash").GetUInt32() != beforeGamepad.GetProperty("hash").GetUInt32();
    Check("gamepad-connected-polling",
        connectedGamepadStatus == "Gamepad connected" && gamepadMoved
            && gamepadHud.Contains("PISTOL", StringComparison.Ordinal)
            && !gamepadHud.Contains("AMMO 50 ", StringComparison.Ordinal),
        new { status = connectedGamepadStatus, moved = gamepadMoved, hud = gamepadHud });
    await page.Locator("#gamepad-status").ScreenshotAsync(new()
    {
        Path = Path.Combine(output, "gamepad-status-connected.png")
    });
    await page.EvaluateAsync("() => { window.fakeGamepads = []; }");
    await page.WaitForFunctionAsync("() => document.querySelector('#gamepad-status')?.textContent === 'Gamepad disconnected'");
    string releasedHudBefore = await Hud(355, 0xffdb8a);
    await page.WaitForTimeoutAsync(500);
    string releasedHudAfter = await Hud(355, 0xffdb8a);
    string Ammo(string hud)
    {
        int ammo = hud.LastIndexOf("AMMO ", StringComparison.Ordinal);
        return ammo < 0 ? hud : hud.Substring(ammo, Math.Min(10, hud.Length - ammo)).Trim();
    }
    Check("gamepad-disconnect-releases-held-input",
        Ammo(releasedHudBefore) == Ammo(releasedHudAfter),
        new { before = releasedHudBefore, after = releasedHudAfter,
            beforeAmmo = Ammo(releasedHudBefore), afterAmmo = Ammo(releasedHudAfter) });
    await page.Locator("#gamepad-status").ScreenshotAsync(new()
    {
        Path = Path.Combine(output, "gamepad-status-released.png")
    });
    await page.Keyboard.PressAsync("Escape");
    await page.Locator("input[type=file]").SetInputFilesAsync(Path.Combine(fixtures, "portal-equal.wad"));
    await WaitForLoad();
    await WaitForPixels();
    JsonElement initial = await Pixels();
    Check("local-WAD-renders-in-WASM", initial.GetProperty("nonblack").GetInt32() > 200000, initial);

    await page.EvaluateAsync("() => localStorage.removeItem('doomsharp-save')");
    await page.GetByRole(AriaRole.Button, new() { Name = "Save Game", Exact = true }).ClickAsync();
    await page.WaitForFunctionAsync("""
        () => localStorage.getItem('doomsharp-save') !== null
        """);
    await page.WaitForTimeoutAsync(300);
    uint savedHash = (await Pixels()).GetProperty("hash").GetUInt32();
    string savedJson = await page.EvaluateAsync<string>("() => localStorage.getItem('doomsharp-save')") ?? "";
    using (JsonDocument saved = JsonDocument.Parse(savedJson))
    {
        JsonElement root = saved.RootElement;
        double savedPositionX = root.GetProperty("PositionX").GetDouble();
        double savedPositionY = root.GetProperty("PositionY").GetDouble();
        await canvas.ClickAsync();
        await page.WaitForTimeoutAsync(300);
        await Hold("w", 500);
        uint afterMove = (await Pixels()).GetProperty("hash").GetUInt32();
        bool stateChanged = afterMove != savedHash;
        Check("browser-save-ui-preserves-observable-state",
            !string.IsNullOrEmpty(savedJson) && stateChanged,
            new { positionX = savedPositionX, positionY = savedPositionY, savedHash, afterMove });

        await page.Keyboard.PressAsync("Escape");
        await page.WaitForTimeoutAsync(300);
        await canvas.ClickAsync();
        await page.WaitForTimeoutAsync(300);
        await page.GetByRole(AriaRole.Button, new() { Name = "Load Game", Exact = true })
            .EvaluateAsync("button => button.click()");
        await page.WaitForTimeoutAsync(300);
        uint afterLoad = (await Pixels()).GetProperty("hash").GetUInt32();
        string restoredJson = await page.EvaluateAsync<string>("() => localStorage.getItem('doomsharp-save')") ?? "";
        bool restored = afterLoad != afterMove && restoredJson == savedJson;
        Check("browser-load-ui-restores-observable-state", restored,
            new { savedHash, afterLoad, savePreserved = restoredJson == savedJson });
    }

    Check("pointer-capture-preserves-view", (await Pixels()).GetProperty("hash").GetUInt32() == initial.GetProperty("hash").GetUInt32());

    double activeScroll = await page.EvaluateAsync<double>("window.scrollY");
    await page.Mouse.WheelAsync(0, 400);
    await page.WaitForTimeoutAsync(400);
    double afterWheel = await page.EvaluateAsync<double>("window.scrollY");
    Check("active-wheel-keeps-canvas-in-view", Math.Abs(afterWheel - activeScroll) < 1,
        new { before = activeScroll, after = afterWheel });
    Check("wheel-preserves-framebuffer", (await Pixels()).GetProperty("hash").GetUInt32() == initial.GetProperty("hash").GetUInt32());
    await Hold("Tab", 100);
    await WaitForPixels(automap: true);
    JsonElement map = await Pixels();
    Check("Tab-opens-automap", map.GetProperty("background").GetInt32() > 200000, map);
    await Hold("Tab", 100);
    await WaitForAutomapClosed();
    JsonElement off = await Pixels();
    Check("Tab-closes-automap", off.GetProperty("background").GetInt32() < 12000, off);
    await Hold("w", 500);
    JsonElement moved = await Pixels();
    Check("keyboard-moves-world", moved.GetProperty("hash").GetUInt32() != off.GetProperty("hash").GetUInt32());
    if (await canvas.EvaluateAsync<bool>("c => document.pointerLockElement === c"))
    {
        // Headless absolute mouse moves can lose their relative deltas under pointer lock.
        await canvas.DispatchEventAsync("mousemove", new { bubbles = true, movementX = 20, movementY = 0 });
        await canvas.DispatchEventAsync("mousemove", new { bubbles = true, movementX = 40, movementY = 0 });
        await page.WaitForTimeoutAsync(300);
        Check("pointer-look-turns-world", (await Pixels()).GetProperty("hash").GetUInt32() != moved.GetProperty("hash").GetUInt32());
    }
    else diagnostics.Add("Pointer lock unavailable in this browser session; mouse-look behavior is unverified.");
    await page.Keyboard.DownAsync("w");
    await page.WaitForTimeoutAsync(250);
    await page.EvaluateAsync("window.dispatchEvent(new Event('blur'))");
    await page.WaitForTimeoutAsync(300);
    JsonElement blurPaused = await Pixels();
    await page.Keyboard.UpAsync("w");
    await page.WaitForTimeoutAsync(300);
    JsonElement blurStill = await Pixels();
    Check("blur-pauses-held-movement",
        blurPaused.GetProperty("hash").GetUInt32() == blurStill.GetProperty("hash").GetUInt32());
    Check("blur-releases-pointer",
        await page.EvaluateAsync<bool>("document.pointerLockElement === null"));
    await canvas.ClickAsync();
    await page.WaitForTimeoutAsync(300);
    JsonElement blurResetBefore = await Pixels();
    await page.WaitForTimeoutAsync(400);
    JsonElement blurResetAfter = await Pixels();
    Check("blur-clears-held-input",
        blurResetBefore.GetProperty("hash").GetUInt32() == blurResetAfter.GetProperty("hash").GetUInt32());
    await page.Keyboard.DownAsync("w");
    await page.WaitForTimeoutAsync(250);
    await page.EvaluateAsync("""
        () => {
            Object.defineProperty(document, 'hidden', { configurable: true, value: true });
            document.dispatchEvent(new Event('visibilitychange'));
        }
        """);
    await page.WaitForTimeoutAsync(300);
    JsonElement hiddenPaused = await Pixels();
    await page.Keyboard.UpAsync("w");
    await page.WaitForTimeoutAsync(300);
    JsonElement hiddenStill = await Pixels();
    await page.EvaluateAsync("delete document.hidden");
    Check("hidden-tab-pauses-held-movement",
        hiddenPaused.GetProperty("hash").GetUInt32() == hiddenStill.GetProperty("hash").GetUInt32());
    Check("hidden-tab-releases-pointer",
        await page.EvaluateAsync<bool>("document.pointerLockElement === null"));
    await canvas.ClickAsync();
    await page.WaitForTimeoutAsync(300);
    JsonElement hiddenResetBefore = await Pixels();
    await page.WaitForTimeoutAsync(400);
    JsonElement hiddenResetAfter = await Pixels();
    Check("hidden-tab-clears-held-input",
        hiddenResetBefore.GetProperty("hash").GetUInt32() == hiddenResetAfter.GetProperty("hash").GetUInt32());
    await page.Keyboard.PressAsync("Escape");
    await page.WaitForTimeoutAsync(300);
    JsonElement paused = await Pixels();
    await Hold("w", 400);
    JsonElement still = await Pixels();
    Check("Escape-pauses", paused.GetProperty("hash").GetUInt32() == still.GetProperty("hash").GetUInt32());
    Check("pause-releases-pointer", await page.EvaluateAsync<bool>("document.pointerLockElement === null"));
    await CheckPageScroll("paused-wheel-over-canvas-scrolls-page", true);
    await CheckPageScroll("paused-wheel-outside-canvas-scrolls-page", false);
    await page.SetViewportSizeAsync(1200, 1000);
    await page.ScreenshotAsync(new() { Path = Path.Combine(output, "fixture.png") });
    await page.GetByRole(AriaRole.Checkbox, new() { Name = "Mute" }).CheckAsync();
    await page.GetByRole(AriaRole.Button, new() { Name = "Restart Freedoom", Exact = true }).ClickAsync();
    await WaitForLoad();
    await WaitForPixels();
    JsonElement freedoom = await Pixels();
    Check("bundled-Freedoom-renders", freedoom.GetProperty("nonblack").GetInt32() > 200000, freedoom);
    await canvas.ClickAsync();
    int soundsBefore = await page.EvaluateAsync<int>("window.soundStarts");
    await Hold("Control", 400);
    Check("mute-suppresses-effects", await page.EvaluateAsync<int>("window.soundStarts") == soundsBefore);
    await page.Keyboard.PressAsync("Escape");
    await page.ScreenshotAsync(new() { Path = Path.Combine(output, "freedoom.png") });
    await page.Locator("input[type=file]").SetInputFilesAsync(Path.Combine(fixtures, "step-24.wad"));
    await WaitForLoad();
    await WaitForPixels();
    Check("local-WAD-renders", (await Pixels()).GetProperty("nonblack").GetInt32() > 200000);
    await canvas.ClickAsync();
    await Hold("Control", 400);
    Check("local-WAD-firing-consumes-ammo", !(await Hud(355, 0xffdb8a)).Contains("AMMO 50  PISTOL", StringComparison.Ordinal));
    await Hold("r", 100);
    Check("browser-live-restart", (await Hud(355, 0xffdb8a)).Contains("AMMO 50  PISTOL", StringComparison.Ordinal));
    await page.Keyboard.PressAsync("Escape");
    foreach (var scenario in new[] { (29, "middle"), (99, "middle"), (99, "no-key") })
    {
        int special = scenario.Item1;
        string variant = scenario.Item2, name = $"switch-{special}-{variant}";
        bool changed = variant != "no-key", repeat = special == 99 && changed;
        bool needsKey = special is 99 or 133 or 134 or 135 or 136 or 137 && changed;
        // Headless Firefox has an observed, CI-reproducible canvas-paint desync for this scenario's WAD:
        // the C# engine itself has been directly verified (via temporary debug counters during root-cause
        // investigation) to toggle the switch correctly and deterministically on every attempt -- yet the
        // canvas's own getImageData readback can keep returning stale (pre-toggle) pixels for the full wait
        // window regardless of polling strategy (requestAnimationFrame, setTimeout, or a forced reflow
        // before each read all fail identically), a genuine browser rendering limitation, not an engine or
        // test-polling bug. A full page reload (which tears down and recreates the canvas and its 2D
        // context) before a retried attempt is a safe mitigation here (unlike retrying just the "e"
        // keypress, which really would re-trigger an already toggled repeatable switch): it gives Firefox's
        // renderer a genuinely clean slate to paint correctly, while the pass/fail thresholds below are
        // unchanged from a single try.
        int attempts = needsKey ? 2 : 1;
        JsonElement before = default, activated = default, pausedState = default, settled = default;
        string hud = "", message = "", lastInputTrace = "";
        bool toggleOk = false, pauseOk = true, settledOk = false;
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            if (attempt > 1)
            {
                // Swapping the WAD file via the existing file input keeps the same <canvas> element and its
                // already-created 2D context alive, which was observed (during root-cause investigation) to
                // sometimes carry the Firefox getImageData staleness forward into the retried attempt too. A
                // full page reload tears down and recreates the canvas and its rendering context from
                // scratch, which is what actually gives Firefox's renderer a clean slate to paint correctly.
                await page.ReloadAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Restart Freedoom", Exact = true }).WaitForAsync();
                await WaitForLoad();
                await WaitForPixels();
            }
            await page.WaitForFunctionAsync("document.pointerLockElement === null");
            await page.WaitForTimeoutAsync(200);
            await page.Locator("input[type=file]").SetInputFilesAsync(Path.Combine(fixtures, name + ".wad"));
            await WaitForLoad();
            await WaitForPixels();
            await page.WaitForFunctionAsync("""
                () => {
                    const p = document.querySelector('#game').getContext('2d').getImageData(0,0,640,350).data;
                    let switchOff = 0;
                    for (let i = 0; i < p.length; i += 4)
                        if (p[i] > p[i + 1] * 2 && p[i] > p[i + 2] * 2) switchOff++;
                    return switchOff > 50000;
                }
                """);
            before = await Pixels(type.Name == "firefox");
            if (type.Name == "firefox")
                // Capture transient submitted frames before Firefox's stale canvas readback can miss them.
                await canvas.EvaluateAsync("""
                    (c, pauseOnOn) => {
                        const context = c.getContext('2d');
                        if (!context.doomsharpSwitchProbeInstalled) {
                            const putImageData = context.putImageData.bind(context);
                            context.putImageData = (image, ...args) => {
                                putImageData(image, ...args);
                                const probe = window.switchProbe;
                                if (!probe) return;
                                probe.frames = (probe.frames ?? 0) + 1;
                                const pixels = image.data;
                                let switchOff = 0, switchOn = 0;
                                for (let i = 0; i < 640 * 350 * 4; i += 4) {
                                    if (pixels[i] > pixels[i + 1] * 2 && pixels[i] > pixels[i + 2] * 2) switchOff++;
                                    if (pixels[i + 1] > pixels[i] * 2 && pixels[i + 1] > pixels[i + 2] * 2) switchOn++;
                                }
                                const frame = {switchOff, switchOn};
                                probe.last = frame;
                                if (switchOn > 500) {
                                    if (!probe.onFrame) {
                                        probe.onFrame = frame;
                                        if (probe.pauseOnOn) {
                                            probe.pauseOnOn = false;
                                            c.dispatchEvent(new KeyboardEvent('keydown', { code: 'Escape', bubbles: true }));
                                        }
                                    } else if (!probe.pausedFrame && document.pointerLockElement !== c)
                                        probe.pausedFrame = frame;
                                }
                                if (probe.resumed && switchOn === 0 && switchOff > 500)
                                    probe.resetFrame = frame;
                            };
                            context.doomsharpSwitchProbeInstalled = true;
                        }
                        window.switchProbe = {pauseOnOn};
                    }
                    """, repeat);
            // A programmatic FocusAsync() does not count as a user gesture to Firefox, so headless Firefox's
            // background/inactive-tab timer throttling can keep requestAnimationFrame (and therefore every
            // engine tick) from running at all for several seconds after a WAD swap -- unlike every other
            // scenario in this file, which always re-clicks the canvas (a real synthetic click event) before
            // waiting on engine state. Click here too so the key-pickup and switch-toggle waits below are not
            // racing a throttled, possibly-stalled render loop.
            await canvas.ClickAsync();
            await page.WaitForTimeoutAsync(100);
            if (needsKey)
            {
                // The fixture spawns the player standing on the key it needs, so pickup (processed once per
                // real-time game tick) normally finishes within a frame or two. But the engine only ticks while
                // the page considers itself "active", and under headless Firefox that can take an extra moment
                // to settle after a WAD swap. Pressing "e" before the first active tick has run would reach a
                // genuinely keyless player and get rejected by the locked-switch check, not because the engine
                // dropped the keystroke but because the key truly had not been picked up yet. Wait for the HUD's
                // key count to confirm pickup really happened before testing the switch itself.
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                while (!(await Hud(373, 0xc0c0c0, 8, 40)).Contains("KEYS 1", StringComparison.Ordinal))
                {
                    if (DateTime.UtcNow > deadline)
                    {
                        diagnostics.Add($"{name}: key pickup not observed in HUD within 5s before pressing e (attempt {attempt}/{attempts}).");
                        break;
                    }
                    await page.WaitForTimeoutAsync(100);
                }
            }
            int framesBeforeUse = type.Name == "firefox" && !changed ?
                await page.EvaluateAsync<int>("window.switchProbe.frames ?? 0") : 0;
            await Hold("e", 150);
            if (type.Name == "firefox" && !changed)
                await page.WaitForFunctionAsync("before => window.switchProbe.frames > before", framesBeforeUse,
                    new() { Timeout = 15000 });
            // For the repeatable button scenario, dispatch the pausing Escape atomically from inside the
            // same in-page poll that detects the toggle (see WaitForSwitchState), so there is no gap for the
            // button's real-time 35-tick reset to slip past the pause. The timeout here is generous: headless
            // Firefox can throttle requestAnimationFrame (and therefore both the engine's own tick/render loop
            // and this poll's in-page detection loop, which also relies on rAF) for several seconds at a time.
            // Retrying the keypress itself is not a safe option here: button 99 fully reopens (DoorDirection
            // resets to 0) well inside that same window, so a second "e" tap sent while the first one's effect
            // merely hasn't been painted yet would really re-trigger the repeatable switch and toggle it back
            // off, trading a flaky pass for a flaky failure instead of fixing either.
            activated = await WaitForSwitchState(changed, 15000, pauseOnSuccess: repeat, tag: $"{name}-toggle (attempt {attempt}/{attempts})");
            hud = await Hud(355, 0xffdb8a);
            message = await Hud(8, 0xffee90, columns: 32);
            lastInputTrace = (await page.EvaluateAsync<JsonElement>("window.inputTrace")).ToString();
            toggleOk = before.GetProperty("switchOff").GetInt32() > 500 && before.GetProperty("switchOn").GetInt32() == 0 &&
                (changed ? activated.GetProperty("switchOn").GetInt32() > 500 : activated.GetProperty("switchOn").GetInt32() == 0);
            if (!toggleOk && attempt < attempts)
            {
                diagnostics.Add($"{name}: toggle not observed on attempt {attempt}/{attempts}; reloading the WAD and retrying the whole scenario.");
                await page.Keyboard.PressAsync("Escape");
                continue;
            }
            if (repeat)
            {
                pausedState = await WaitForSwitchState(true, 15000, tag: $"{name}-paused (attempt {attempt}/{attempts})",
                    afterPause: true);
                JsonElement displayedPaused = type.Name == "firefox" ?
                    await ScreenshotPixels($"switch-99-paused-{attempt}.png") : default;
                pauseOk = pausedState.GetProperty("switchOn").GetInt32() > 500 &&
                    (type.Name != "firefox" || displayedPaused.GetProperty("switchOn").GetInt32() > 500);
                if (toggleOk && !pauseOk && attempt < attempts)
                {
                    diagnostics.Add($"{name}: pause-preserves-button not observed on attempt {attempt}/{attempts}; reloading the WAD and retrying the whole scenario.");
                    await canvas.ClickAsync();
                    await page.Keyboard.PressAsync("Escape");
                    continue;
                }
                if (type.Name == "firefox") await page.EvaluateAsync("window.switchProbe.resumed = true");
                await canvas.ClickAsync();
            }
            settled = await WaitForSwitchState(repeat || !changed ? false : true, 2000,
                tag: $"{name}-settled (attempt {attempt}/{attempts})", afterReset: repeat);
            settledOk = repeat || !changed ?
                settled.GetProperty("switchOn").GetInt32() == 0 && settled.GetProperty("switchOff").GetInt32() > 500 :
                settled.GetProperty("switchOn").GetInt32() > 500;
            if (repeat && type.Name == "firefox")
            {
                JsonElement displayedReset = await ScreenshotPixels($"switch-99-reset-{attempt}.png");
                settledOk &= displayedReset.GetProperty("switchOn").GetInt32() == 0 &&
                    displayedReset.GetProperty("switchOff").GetInt32() > 500;
            }
            break;
        }
        Check(name + "-visible-toggle", toggleOk,
            new { before, activated, hud, message, input = lastInputTrace });
        if (repeat) Check(name + "-pause-preserves-button", pauseOk, pausedState);
        Check(name + "-visible-reset-or-latch", settledOk, settled);
        await page.Keyboard.PressAsync("Escape");
    }
    await page.Locator("input[type=file]").SetInputFilesAsync(Path.Combine(fixtures, "bad-directory-count.wad"));
    await page.GetByRole(AriaRole.Status).Filter(new() { HasText = "Cannot load WAD:" }).WaitForAsync();
    Check("invalid-WAD-reported", (await page.GetByRole(AriaRole.Status).InnerTextAsync()).Contains("directory", StringComparison.Ordinal));
    await page.GetByRole(AriaRole.Textbox, new() { Name = "Map", Exact = true }).FillAsync("E9M9");
    await page.GetByRole(AriaRole.Button, new() { Name = "Restart Freedoom", Exact = true }).ClickAsync();
    await page.GetByRole(AriaRole.Status).Filter(new() { HasText = "Cannot load WAD:" }).WaitForAsync();
    Check("missing-map-reported", (await page.GetByRole(AriaRole.Status).InnerTextAsync()).Contains("E9M9", StringComparison.Ordinal));
    await page.GetByRole(AriaRole.Textbox, new() { Name = "Map", Exact = true }).FillAsync("E1M2");
    await page.GetByRole(AriaRole.Button, new() { Name = "Restart Freedoom", Exact = true }).ClickAsync();
    await WaitForLoad();
    await WaitForPixels();
    Check("explicit-Freedoom-map-loads", (await page.GetByRole(AriaRole.Status).InnerTextAsync()).StartsWith("Playing E1M2.", StringComparison.Ordinal));
    await page.GetByRole(AriaRole.Textbox, new() { Name = "Map", Exact = true }).FillAsync("");
    await canvas.EvaluateAsync("""
        c => {
            window.originalPointerLock = c.requestPointerLock;
            c.requestPointerLock = () => new Promise((resolve, reject) => {
                window.rejectPointerLock = () => reject(new Error('Delayed pointer-lock denial'));
            });
        }
        """);
        await canvas.ClickAsync();
    await page.Locator("input[type=file]").SetInputFilesAsync(Path.Combine(fixtures, "portal-equal.wad"));
    await WaitForLoad();
    await canvas.EvaluateAsync("""
        c => {
            c.requestPointerLock = window.originalPointerLock;
            window.rejectPointerLock();
        }
        """);
    await page.WaitForTimeoutAsync(200);
    Check("stale-pointer-denial-does-not-overwrite-new-game", (await page.GetByRole(AriaRole.Status).InnerTextAsync()).StartsWith("Playing E1M1.", StringComparison.Ordinal));
    await page.RouteAsync("**/assets/freedoom/freedoom1.wad",
        route => route.FulfillAsync(new() { Status = 503, Body = "WAD unavailable" }));
    await page.ReloadAsync();
    await page.GetByRole(AriaRole.Status).Filter(new() { HasText = "Cannot load WAD:" }).WaitForAsync();
    Check("autoload-download-failure-reported", (await page.GetByRole(AriaRole.Status).InnerTextAsync()).Contains("503", StringComparison.Ordinal));
    Check("failed-autoload-allows-retry", await page.GetByRole(AriaRole.Button, new() { Name = "Restart Freedoom", Exact = true }).IsEnabledAsync());
    await page.UnrouteAsync("**/assets/freedoom/freedoom1.wad");
    await page.GetByRole(AriaRole.Button, new() { Name = "Restart Freedoom", Exact = true }).ClickAsync();
    await WaitForLoad();
    await WaitForPixels();
    Check("Freedoom-recovers-after-download-failure", (await page.GetByRole(AriaRole.Status).InnerTextAsync()).StartsWith("Playing E1M1.", StringComparison.Ordinal));
    if (type.Name == BrowserType.Webkit)
    {
        await page.RouteAsync("**/assets/freedoom/freedoom1.wad",
            route => route.FulfillAsync(new() { Status = 503, Body = "WAD unavailable" }));
        await page.ReloadAsync();
        await page.GetByRole(AriaRole.Status).Filter(new() { HasText = "Cannot load WAD:" }).WaitForAsync();
        await page.UnrouteAsync("**/assets/freedoom/freedoom1.wad");
        await page.GetByRole(AriaRole.Button, new() { Name = "Restart Freedoom", Exact = true }).ClickAsync();
        await WaitForLoad();
        await WaitForPixels();
        Check("webkit-repeated-download-retry-renders", (await page.GetByRole(AriaRole.Status).InnerTextAsync()).StartsWith("Playing E1M1.", StringComparison.Ordinal));
    }
    Check("no-unhandled-browser-errors", errors.Count == 0, errors);
    Check("resources-stay-under-base-path", outsideBase.Count == 0, outsideBase);
    Check("no-false-fatal-error-banner", !await page.Locator("#blazor-error-ui").IsVisibleAsync());
}
catch (Exception ex) when (ex is PlaywrightException or IOException or InvalidOperationException or TimeoutException)
{
    Check("browser-runner-error", false, ex.ToString());
    Console.Error.WriteLine(ex.Message);
}
finally
{
    File.WriteAllText(Path.Combine(output, "results.json"), JsonSerializer.Serialize(new
    {
        browser = type.Name, url = args[0], results, failed, diagnostics,
        limits = "Headless browser, synthetic keyboard/pointer and WebAudio scheduling; no physical input or audible playback. Browser tests do not establish Windows/macOS desktop behavior."
    }, new JsonSerializerOptions { WriteIndented = true }));
}
return failed == 0 ? 0 : 1;
