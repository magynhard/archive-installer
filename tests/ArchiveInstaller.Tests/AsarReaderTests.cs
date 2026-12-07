using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using ArchiveInstaller.Core;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class AsarReaderTests
{
    private static string BuildAsar(string path, Dictionary<string, byte[]> files)
    {
        var root = new JsonObject();
        using var payload = new MemoryStream();

        foreach (var (rel, bytes) in files)
        {
            var off = payload.Position;
            payload.Write(bytes, 0, bytes.Length);
            var parts = rel.Split('/');
            var current = root;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (current[parts[i]] is not JsonObject dirObj)
                {
                    dirObj = new JsonObject { ["files"] = new JsonObject() };
                    current[parts[i]] = dirObj;
                }

                current = (JsonObject)dirObj["files"]!;
            }

            current[parts[^1]] = new JsonObject
            {
                ["size"] = bytes.Length,
                ["offset"] = off.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
        }

        var jsonStr = new JsonObject { ["files"] = root }.ToJsonString();
        var jsonBytes = Encoding.UTF8.GetBytes(jsonStr);
        var pad = (4 - (jsonBytes.Length % 4)) % 4;
        var headerObjSize = (uint)(jsonBytes.Length + pad + 4);
        var headerSize = headerObjSize + 4;

        using var fs = File.Create(path);
        Span<byte> hdr = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[..4], 4);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[8..12], headerObjSize);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[12..16], (uint)jsonBytes.Length);
        fs.Write(hdr);
        fs.Write(jsonBytes);
        for (var i = 0; i < pad; i++)
        {
            fs.WriteByte(0);
        }

        payload.Position = 0;
        payload.CopyTo(fs);
        return path;
    }

    [Fact]
    public void ExtractsRankedIconsFromElectronAppAsarSkipsNodeModulesAndReadsPackageJson()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var installDir = Path.Combine(dir, "opt", "myelectron");
            var appsDir = Path.Combine(dir, "applications");
            var iconsDir = Path.Combine(dir, "icons");
            Directory.CreateDirectory(Path.Combine(installDir, "resources"));

            var exe = Path.Combine(installDir, "myelectron");
            File.WriteAllText(exe, "\x7fELF" + new string('0', 60));
            TestHelpers.Chmod(exe, 0x1ED);

            var svgData = Encoding.UTF8.GetBytes("""<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64"></svg>""");
            byte[] pngData = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02];
            var pkgJson = Encoding.UTF8.GetBytes("""{"name": "my-electron-wm", "productName": "My Electron App"}""");

            var asarPath = Path.Combine(installDir, "resources", "app.asar");
            BuildAsar(asarPath, new Dictionary<string, byte[]>
            {
                ["package.json"] = pkgJson,
                ["assets/myelectron.svg"] = svgData,
                ["build/icon.png"] = pngData,
                ["node_modules/pkg/graph.svg"] = svgData,
                ["tests/fixture.png"] = pngData,
            });

            var mgr = new DesktopEntryManager(appsDir, iconsDir);
            Assert.Equal("my-electron-wm", mgr.DetectStartupWmClass(installDir, exe, "myelectron"));

            var foundIcons = mgr.FindIcons(installDir, "myelectron");
            Assert.Equal(2, foundIcons.Count);
            Assert.EndsWith("myelectron.svg", foundIcons[0], StringComparison.Ordinal);
            Assert.DoesNotContain(foundIcons, p => p.Contains("graph.svg", StringComparison.Ordinal));
            Assert.DoesNotContain(foundIcons, p => p.Contains("fixture.png", StringComparison.Ordinal));
            Assert.Equal(Encoding.UTF8.GetString(svgData), File.ReadAllText(foundIcons[0]));

            var cfg = new DesktopEntryConfig("My Electron App", exe, foundIcons[0], ["Utility"]);
            var desktopPath = mgr.CreateDesktopEntry("myelectron", installDir, cfg);
            var desktopText = File.ReadAllText(desktopPath);
            Assert.Contains("StartupWMClass=my-electron-wm", desktopText, StringComparison.Ordinal);
            var expectedIcon = Path.Combine(iconsDir, "myelectron.svg");
            Assert.Contains($"Icon={expectedIcon}", desktopText, StringComparison.Ordinal);
            Assert.True(File.Exists(expectedIcon));
            Assert.Equal(Encoding.UTF8.GetString(svgData), File.ReadAllText(expectedIcon));
        });
    }

    [Fact]
    public void ScansCompanionResourcesAsarBundlesWhenAppAsarHasNoIcons()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var installDir = Path.Combine(dir, "opt", "obsidian");
            var appsDir = Path.Combine(dir, "applications");
            var iconsDir = Path.Combine(dir, "icons");
            Directory.CreateDirectory(Path.Combine(installDir, "resources"));

            byte[] pngData = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x10, 0x20];
            var svgData = Encoding.UTF8.GetBytes("""<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16"></svg>""");

            BuildAsar(Path.Combine(installDir, "resources", "app.asar"), new Dictionary<string, byte[]>
            {
                ["package.json"] = Encoding.UTF8.GetBytes("""{"name": "obsidian"}"""),
                ["main.js"] = Encoding.UTF8.GetBytes("console.log('stub')"),
            });
            BuildAsar(Path.Combine(installDir, "resources", "obsidian.asar"), new Dictionary<string, byte[]>
            {
                ["package.json"] = Encoding.UTF8.GetBytes("""{"name": "obsidian-dev"}"""),
                ["icon.png"] = pngData,
                ["lib/pdfjs/images/annotation-note.svg"] = svgData,
                ["public/external-link.svg"] = svgData,
            });

            var mgr = new DesktopEntryManager(appsDir, iconsDir);
            Assert.Equal("obsidian", mgr.DetectStartupWmClass(installDir, null, "obsidian"));

            var foundIcons = mgr.FindIcons(installDir, "obsidian");
            Assert.Equal(2, foundIcons.Count);
            Assert.EndsWith("icon.png", foundIcons[0], StringComparison.Ordinal);
            Assert.DoesNotContain(foundIcons, p => p.Contains("annotation-note.svg", StringComparison.Ordinal));
            Assert.Equal(pngData, File.ReadAllBytes(foundIcons[0]));
        });
    }

    [Fact]
    public void ReturnsNullCleanlyForTruncatedOrMalformedAsarFiles()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var bad = Path.Combine(dir, "app.asar");
            File.WriteAllText(bad, "not-an-asar-file");
            Assert.Null(AsarReader.ReadIndex(bad));
            Assert.Null(AsarReader.ReadText(bad, "package.json"));
            Assert.Empty(AsarReader.ExtractIconCandidates(bad, "bad", Path.Combine(dir, "out")));
        });
    }
}
