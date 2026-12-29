using System.Diagnostics;
using System.Security.Cryptography;

namespace DeviceLookup.Core.Services;

/// <summary>Locate the installed utility or prepare a private administrative image on request.</summary>
public sealed class DellCommand(string dataDir)
{
    private const string Name = "DellWarranty-CLI.exe";
    private const string Url = "https://downloads.dell.com/FOLDER12964322M/3/Dell-Command-Integration-Suite-for-System-Center_5FT6F_WIN64_6.6.1_A00_02.EXE";
    private const string Digest = "1C6031CEE38EDFCB1ED0ADD1D947906A33D4C22E5989182D33C3E0E3BCA59B40";
    private const string InnerDigest = "268DD5FABDA39896482217612A8937EEC6EA27A6B851D3C465D49AC387A421A9";
    private readonly string _image = Path.Combine(dataDir, "Dell-6.6.1");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _path;

    public bool Available => Locate() != null;

    private string? Locate()
    {
        if (File.Exists(_path)) return _path;
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            var dir = Environment.GetFolderPath(root);
            if (dir.Length == 0) continue;
            var path = Path.Combine(dir, "Dell", "CommandIntegrationSuite", Name);
            if (File.Exists(path)) return _path = path;
        }
        return _path = Find(_image);
    }

    private static string? Find(string folder) => !Directory.Exists(folder) ? null :
        Directory.EnumerateFiles(folder, Name, new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
        }).FirstOrDefault();

    public async Task PrepareAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Dell Command requires Windows.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Available) return;
            Directory.CreateDirectory(dataDir);
            var work = Directory.CreateDirectory(Path.Combine(dataDir, Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var package = Path.Combine(work, "Dell.exe");
                using var http = new HttpClient { MaxResponseContentBufferSize = 35_000_000 };
                var bytes = await http.GetByteArrayAsync(Url, ct).ConfigureAwait(false);
                Verify(bytes, Digest);
                await File.WriteAllBytesAsync(package, bytes, ct).ConfigureAwait(false);
                var unpack = Directory.CreateDirectory(Path.Combine(work, "setup")).FullName;
                await Run(package, ["/s", "/e=" + unpack], ct).ConfigureAwait(false);
                var setup = Path.Combine(unpack, "DCIS_Setup_6_6_1.exe");
                Verify(await File.ReadAllBytesAsync(setup, ct).ConfigureAwait(false), InnerDigest);
                var image = Path.Combine(work, "image");
                // InstallShield /a extracts the MSI administrative image. Never run a normal installation.
                await Run(setup, ["/s", "/clone_wait", "/a", "/v/qn TARGETDIR=\"" + image + "\""], ct).ConfigureAwait(false);
                if (Find(image) == null) throw new InvalidDataException("Dell's package did not produce the warranty tool.");
                Directory.Move(image, _image);
            }
            finally { Clean(work); }
        }
        finally { _gate.Release(); }
    }

    private static void Verify(byte[] data, string digest)
    {
        if (Convert.ToHexString(SHA256.HashData(data)) != digest)
            throw new InvalidDataException("Dell package checksum mismatch. Setup stopped.");
    }

    public async Task<string> QueryAsync(string[] tags, CancellationToken ct)
    {
        if (tags.Length == 0 || !tags.All(SerialNormalizer.LooksLikeDell))
            throw new InvalidDataException("Expected seven-character Dell service tags.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var exe = Locate() ?? throw new FileNotFoundException("Choose Prepare Dell in Settings first.");
            var work = Directory.CreateTempSubdirectory("DeviceLookup-").FullName;
            try
            {
                var input = Path.Combine(work, "tags.csv");
                var output = Path.Combine(work, "result.csv");
                await File.WriteAllLinesAsync(input, tags, ct).ConfigureAwait(false);
                await Run(exe, ["/I=" + input, "/E=" + output], ct).ConfigureAwait(false);
                if (!File.Exists(output)) throw new InvalidDataException("Dell returned no warranty report. Retry the lookup.");
                return await File.ReadAllTextAsync(output, ct).ConfigureAwait(false);
            }
            finally { Clean(work); }
        }
        finally { _gate.Release(); }
    }

    private static async Task Run(string path, string[] args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(path)
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)!
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Dell tool could not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("Dell Command timed out.");
        }
        if (process.ExitCode != 0) throw new IOException($"Dell tool exited with code {process.ExitCode}.");
    }

    private static void Clean(string dir)
    {
        try { Directory.Delete(dir, true); }
        catch (Exception ex) { AppLogger.Error("Could not remove Dell temporary files", ex); }
    }
}
