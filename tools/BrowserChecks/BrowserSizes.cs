using System.IO.Compression;
using System.Text.Json;
using Microsoft.Playwright;

internal static class BrowserSizes
{
    public static async Task<int> CheckSite(string baseUrl)
    {
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        Uri site = new(baseUrl.TrimEnd('/') + "/");
        foreach (string route in new[] { "", "nativeaot/", "netwasm/" })
        {
            IPage page = await browser.NewPageAsync();
            await page.GotoAsync(new Uri(site, route).AbsoluteUri);
            await page.WaitForFunctionAsync("""
                () => {
                    const table = document.querySelector('#comparison table');
                    return table?.rows.length === 4 &&
                        table.rows[1].cells[0].textContent === 'Mono AOT' &&
                        table.rows[2].cells[0].textContent === 'Native AOT' &&
                        table.rows[3].cells[0].textContent === 'NetWasm' &&
                        [...table.rows].slice(1).every(row =>
                            row.cells.length === 5 &&
                            row.cells[1].textContent.includes('MiB') &&
                            row.cells[2].textContent.includes('MiB') &&
                            row.cells[3].textContent.includes('MiB') &&
                            row.cells[4].textContent.includes('ms'));
                }
                """, null, new() { Timeout = 120000 });
            foreach (var (target, label) in new[] { ("", "Mono AOT"), ("nativeaot/", "Native AOT"), ("netwasm/", "NetWasm") })
            {
                if (target == route) continue;
                var link = page.GetByRole(AriaRole.Link, new() { Name = label, Exact = true });
                if (!await link.IsVisibleAsync() || await link.EvaluateAsync<string>("link => link.href") != new Uri(site, target).AbsoluteUri)
                    throw new InvalidOperationException($"{route}: missing or incorrect link to {label}.");
            }
            await page.CloseAsync();
        }
        return 0;
    }

    public static int Write(string site, string measurements)
    {
        string framework = Path.Combine(site, "_framework");
        string nativeAot = Path.Combine(site, "nativeaot", "_framework");
        string netwasm = Path.Combine(site, "netwasm");
        if (!Directory.Exists(framework) || !Directory.Exists(nativeAot) || !Directory.Exists(Path.Combine(netwasm, "browser")))
            throw new DirectoryNotFoundException("All three published browser runtimes are required.");
        static bool Primary(string path) => !path.EndsWith(".br", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".map", StringComparison.OrdinalIgnoreCase);
        static IEnumerable<string> Files(string directory) => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(Primary);
        static string[] DotnetFiles(string directory, string framework) =>
            [.. Files(framework), .. new[] { "index.html", "main.js", "host.js", "style.css", "comparison.js" }
                .Select(file => Path.Combine(directory, file))];
        static long Size(string[] files) => files.Sum(path => new FileInfo(path).Length);
        // Brotli quality 11 with a 24-bit window, as `brotli -q 11 -w 24` writes, so every runtime's
        // compressed footprint is measured the same way regardless of the host's encoding.
        static long BrotliSize(string[] files) => files.Sum(path =>
        {
            byte[] source = File.ReadAllBytes(path);
            byte[] destination = new byte[BrotliEncoder.GetMaxCompressedLength(source.Length)];
            if (!BrotliEncoder.TryCompress(source, destination, out int written, quality: 11, window: 24))
                throw new InvalidOperationException("Brotli compression failed: " + path);
            return (long)written;
        });
        string[] dotnetFiles = DotnetFiles(site, framework);
        string[] nativeAotFiles = DotnetFiles(Path.Combine(site, "nativeaot"), nativeAot);
        string[] netwasmFiles = [.. Files(netwasm)];
        JsonElement render = JsonDocument.Parse(File.ReadAllText(Path.Combine(measurements, "render-comparison.json"))).RootElement;
        var result = new
        {
            measuredAtUtc = DateTimeOffset.UtcNow,
            host = new { os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                processors = Environment.ProcessorCount },
            method = "Release published file footprint and first-load same-origin navigation/resource Performance entries (decodedBodySize) in fresh headless Chromium contexts, raw bytes excluding shared Freedoom assets and comparison data, and the same published files compressed with Brotli quality 11 (24-bit window); 120 consecutive software renders of paused initial E1M1, wall-clock performance.now; median of five samples per runtime.",
            dotnetBytes = Size(dotnetFiles),
            nativeAotBytes = Size(nativeAotFiles),
            netwasmBytes = Size(netwasmFiles),
            dotnetBrotliBytes = BrotliSize(dotnetFiles),
            nativeAotBrotliBytes = BrotliSize(nativeAotFiles),
            netwasmBrotliBytes = BrotliSize(netwasmFiles),
            render,
        };
        File.WriteAllText(Path.Combine(site, "comparison.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
}
