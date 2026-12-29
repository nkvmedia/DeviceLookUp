using System.Diagnostics;
using DeviceLookup.Core.Models;

namespace DeviceLookup.Core.Services;

/// <summary>Picks the right vendor, uses the cache, and falls back between vendors in Auto mode.</summary>
public sealed class DeviceLookupService : ILookupService
{
    private readonly ILookupProvider _lenovo;
    private readonly ILookupProvider _dell;
    private readonly Func<AppSettings> _settings;
    private readonly ILookupProvider? _command;
    private readonly ResultCache? _cache;

    public DeviceLookupService(ILookupProvider lenovo, ILookupProvider dell, Func<AppSettings> settings, ResultCache? cache, ILookupProvider? command = null)
    {
        _lenovo = lenovo;
        _dell = dell;
        _settings = settings;
        _cache = cache;
        _command = command;
    }

    private bool UseCommand => _settings().DellMode == DellMode.PublicOnly ||
        (_settings().DellMode == DellMode.ApiPreferred && !_dell.IsConfigured && _command != null);

    public ILookupService ForBulk(IEnumerable<string> inputs, VendorChoice vendor, CancellationToken ct)
    {
        if (vendor == VendorChoice.Lenovo || !_settings().DellEnabled || !UseCommand ||
            _command is not DellCommandProvider command) return this;
        var tags = inputs.Select(SerialNormalizer.Normalize).Where(t => !Cached(t, vendor, out _));
        return new DeviceLookupService(_lenovo, _dell, _settings, _cache, command.ForBatch(tags, ct));
    }

    private bool Cached(string serial, VendorChoice vendor, out DeviceResult result)
    {
        var s = _settings();
        result = null!;
        return s.UseCache && _cache != null && _cache.TryGet(serial, s.CacheDays, out result)
            && result.WarrantyNote != "Unavailable"
            && (result.Manufacturer == "Dell" ? s.DellEnabled : s.LenovoEnabled)
            && (vendor == VendorChoice.Auto || result.Manufacturer == vendor.ToString());
    }

    public void FlushCache() => _cache?.Flush();

    public async Task<DeviceResult> LookupAsync(string input, VendorChoice vendor, CancellationToken ct)
    {
        var serial = SerialNormalizer.Normalize(input);
        var sw = Stopwatch.StartNew();
        var result = await LookupCoreAsync(serial, vendor, ct).ConfigureAwait(false);
        sw.Stop();
        result.LookupTime = DateTime.Now;
        result.Duration = sw.Elapsed;
        return result;
    }

    private async Task<DeviceResult> LookupCoreAsync(string serial, VendorChoice vendor, CancellationToken ct)
    {
        var s = _settings();
        if (!SerialNormalizer.IsValid(serial))
            return Fail(serial, "", "That doesn't look like a serial number or service tag.");

        ct.ThrowIfCancellationRequested();
        if (Cached(serial, vendor, out var cached)) return cached;
        if (!s.DellEnabled && !s.LenovoEnabled)
            return Fail(serial, "", "Enable a manufacturer in Settings.");

        var commandMode = UseCommand;
        var dell = commandMode ? _command ?? _dell : _dell;
        var order = new List<ILookupProvider>();
        switch (vendor)
        {
            case VendorChoice.Lenovo: order.Add(_lenovo); break;
            case VendorChoice.Dell: order.Add(dell); break;
            default:
                if (SerialNormalizer.LooksLikeDell(serial)) { order.Add(dell); order.Add(_lenovo); }
                else { order.Add(_lenovo); order.Add(dell); }
                break;
        }

        DeviceResult? firstFailure = null;
        var skippedDell = false;
        foreach (var provider in order)
        {
            var isDell = provider == dell;
            if (!(isDell ? s.DellEnabled : s.LenovoEnabled))
            {
                if (vendor != VendorChoice.Auto) return Fail(serial, provider.Vendor, $"{provider.Vendor} lookup is turned off in Settings.");
                continue;
            }
            if (isDell && commandMode)
            {
                if (!SerialNormalizer.LooksLikeDell(serial) && vendor == VendorChoice.Auto) continue;
                if (_command?.IsConfigured != true)
                {
                    firstFailure ??= Fail(serial, "Dell", "Choose Prepare Dell in Settings to use Dell Command without API credentials.");
                    continue;
                }
            }
            if (!provider.IsConfigured)
            {
                if (vendor != VendorChoice.Auto)
                    return Fail(serial, provider.Vendor, "Dell API credentials are not set. Add them in Settings.");
                skippedDell = true;
                continue;
            }

            var r = await provider.LookupAsync(serial, ct).ConfigureAwait(false);
            if (r.Status == LookupStatus.Found)
            {
                if (s.UseCache && r.WarrantyNote != "Unavailable" && r.Error.Length == 0) _cache?.Store(r);
                return r;
            }
            if (r.Status == LookupStatus.Failed) firstFailure ??= r;
        }

        if (firstFailure != null) return firstFailure;
        var nf = new DeviceResult { SerialNumber = serial, Manufacturer = "Unknown", Status = LookupStatus.NotFound };
        nf.Error = skippedDell && SerialNormalizer.LooksLikeDell(serial)
            ? "Not found at Lenovo. This looks like a Dell service tag. Add Dell API credentials in Settings to check Dell."
            : "Serial number not found.";
        return nf;
    }

    private static DeviceResult Fail(string serial, string vendor, string message) => new()
    {
        SerialNumber = serial, Manufacturer = vendor, Status = LookupStatus.Failed, Error = message
    };
}
