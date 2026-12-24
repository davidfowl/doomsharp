using System.Buffers.Binary;
using System.Runtime.InteropServices.JavaScript;
using DoomSharp;

[System.Runtime.Versioning.SupportedOSPlatform("browser")]
static partial class BrowserExports
{
    static readonly Renderer Renderer = new();
    static readonly Renderer BenchmarkRenderer = new();
    static readonly Input Input = new();
    static readonly Queue<(Buttons Button, bool Down, bool Touch)> InputEvents = new();
    static readonly byte[] Rgba = new byte[640 * 400 * 4];
    static readonly Queue<byte[]> Sounds = new();
    static readonly Dictionary<string, byte[]?> SoundCache = new(StringComparer.Ordinal);
    static readonly Dictionary<string, byte[]?> MusicCache = new(StringComparer.Ordinal);
    static bool musicChanged, muted;
    static string? musicLumpName;
    static Game? game;
    static Game? benchmarkGame;
    static Buttons keyboardHeld, gamepadHeld, touchHeld;
    static double previous = -1, accumulator;

    static void Main() { }

    [JSImport("saveGame", "host")]
    private static partial void SaveToStorage(string json);

    [JSImport("loadGame", "host")]
    private static partial string? LoadFromStorage();

    [JSExport]
    public static void Unload()
    {
        game = null;
        benchmarkGame = null;
        Array.Clear(Rgba);
        Sounds.Clear(); SoundCache.Clear(); MusicCache.Clear();
        musicChanged = false; musicLumpName = null;
        ResetInput();
    }

    // Returns the selected map, or throws with a message suitable for "Cannot load WAD: ...".
    [JSExport]
    public static string Start(byte[] bytes, string map)
    {
        Unload();
        Wad wad = new(bytes);
        string selected = string.IsNullOrWhiteSpace(map) ?
            wad.Maps.FirstOrDefault() ?? throw new InvalidDataException("WAD contains no classic maps.") :
            map.Trim().ToUpperInvariant();
        Game next = new(wad, selected);
        Game benchmark = new(wad, selected);
        next.PlaySound = QueueSound;
        next.PlayMusic = name => { musicLumpName = name; musicChanged = true; };
        next.SaveGame = SaveToStorage;
        next.LoadGame = LoadFromStorage;
        game = next;
        benchmarkGame = benchmark;
        next.StartMusic();
        return selected;
    }

    static void QueueSound(string name)
    {
        if (muted) return;
        if (!SoundCache.TryGetValue(name, out byte[]? bytes))
        {
            short[]? samples = game!.Assets.Sound(name);
            bytes = samples == null ? null : Pcm(samples);
            if (bytes == null) Console.Error.WriteLine($"Missing sound DS{name}; this effect cannot be played.");
            SoundCache[name] = bytes;
        }
        if (bytes != null) Sounds.Enqueue(bytes);
    }

    static byte[] Pcm(short[] samples)
    {
        byte[] bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), samples[i]);
        return bytes;
    }

    [JSExport]
    public static void TriggerSave()
    {
        if (game is not null && game.Health > 0 && !game.Finished)
            SaveToStorage(game.Save());
    }

    [JSExport]
    public static string? TriggerLoad()
    {
        if (game is null) return null;
        string? json = LoadFromStorage();
        if (json is null) return "No save game.";
        return game.TryLoad(json, out string? error) ? "GAME LOADED" : $"LOAD FAILED: {error}";
    }

    [JSExport]
    public static int Benchmark(int frames)
    {
        if (benchmarkGame == null || frames < 1 || frames > 1000) throw new ArgumentOutOfRangeException(nameof(frames));
        int checksum = 0;
        for (int i = 0; i < frames; i++)
        {
            BenchmarkRenderer.Render(benchmarkGame);
            checksum = unchecked(checksum * 31 + BenchmarkRenderer.Pixels[(i * 7919) % BenchmarkRenderer.Pixels.Length]);
        }
        return checksum;
    }

    [JSExport]
    public static void Mute(bool value)
    {
        muted = value;
        if (muted) { Sounds.Clear(); musicChanged = false; }
        else if (musicLumpName != null) musicChanged = true; // resend so host.js redecodes and restarts the track
    }

    [JSExport]
    public static int SoundSampleRate() => Assets.SoundSampleRate;

    [JSExport]
    public static byte[] NextSound() => Sounds.Count == 0 ? [] : Sounds.Dequeue();

    [JSExport]
    public static void ClearSounds() => Sounds.Clear();

    // "\0" means unchanged; "" means stop.
    [JSExport]
    public static string NextMusic()
    {
        if (!musicChanged) return "\0";
        musicChanged = false;
        return muted ? "" : musicLumpName ?? "";
    }

    [JSExport]
    public static byte[] MusicBytes()
    {
        if (musicLumpName == null || muted || game == null) return [];
        if (!MusicCache.TryGetValue(musicLumpName, out byte[]? bytes))
        {
            short[]? samples = game.Assets.Music(musicLumpName);
            bytes = samples == null ? null : Pcm(samples);
            if (bytes == null) Console.Error.WriteLine($"Missing or unsupported music {musicLumpName}; no track will play.");
            MusicCache[musicLumpName] = bytes;
        }
        return bytes ?? [];
    }

    [JSExport]
    public static byte[] Frame(double milliseconds, double mouseX, bool active,
        bool gamepadConnected, double gamepadHorizontal, double gamepadVertical, int gamepadButtons)
    {
        Game? frameGame = game;
        if (frameGame == null) return Rgba;
        if (active)
        {
            gamepadHeld = gamepadConnected ?
                BrowserInput.FromGamepad(gamepadHorizontal, gamepadVertical, gamepadButtons) :
                Buttons.None;
            Input.Held = keyboardHeld | gamepadHeld | touchHeld;
            if (previous >= 0) accumulator += Math.Clamp((milliseconds - previous) / 1000, 0, .25);
            Input.MouseX += mouseX;
            while (accumulator >= 1.0 / 35)
            {
                while (InputEvents.TryDequeue(out var next))
                {
                    if (next.Touch)
                    {
                        if (next.Down) touchHeld |= next.Button;
                        else touchHeld &= ~next.Button;
                    }
                    else
                    {
                        if (next.Down) keyboardHeld |= next.Button;
                        else keyboardHeld &= ~next.Button;
                    }
                    Input.Held = keyboardHeld | gamepadHeld | touchHeld;
                }
                frameGame.Tick(Input, 1.0 / 35);
                accumulator -= 1.0 / 35;
            }
            previous = milliseconds;
        }
        else ResetInput();
        Renderer.Render(frameGame);
        for (int i = 0; i < Renderer.Pixels.Length; i++)
        {
            int color = Renderer.Pixels[i];
            Rgba[i * 4] = (byte)(color >> 16);
            Rgba[i * 4 + 1] = (byte)(color >> 8);
            Rgba[i * 4 + 2] = (byte)color;
            Rgba[i * 4 + 3] = 255;
        }
        return Rgba;
    }

    [JSExport]
    public static void Key(string code, bool down)
    {
        Buttons button = BrowserInput.FromCode(code);
        if (button != Buttons.None) InputEvents.Enqueue((button, down, false));
    }

    [JSExport]
    public static void Touch(string button, bool down) =>
        InputEvents.Enqueue((Enum.Parse<Buttons>(button), down, true));

    [JSExport]
    public static int TouchState() => (int)Input.Held;

    [JSExport]
    public static void ResetInput()
    {
        Input.Held = Buttons.None;
        keyboardHeld = Buttons.None;
        gamepadHeld = Buttons.None;
        touchHeld = Buttons.None;
        InputEvents.Clear();
        Input.MouseX = 0;
        previous = -1;
        accumulator = 0;
    }
}
