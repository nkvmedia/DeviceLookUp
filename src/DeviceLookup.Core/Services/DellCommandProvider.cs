using System.Globalization;
using DeviceLookup.Core.Models;

namespace DeviceLookup.Core.Services;

public sealed class DellCommandProvider(Func<string[], CancellationToken, Task<string>> query,
    Func<bool> available) : ILookupProvider
{
    public string Vendor => "Dell";
    public bool IsConfigured => available();

    public Task<DeviceResult> LookupAsync(string serial, CancellationToken ct) =>
        ForBatch([serial], ct).LookupAsync(serial, ct);

    // Per-run batches share one process per 100 distinct tags, including duplicate scan rows.
    public ILookupProvider ForBatch(IEnumerable<string> serials, CancellationToken ct)
    {
        var index = new Dictionary<string, Lazy<Task<Dictionary<string, DeviceResult>>>>();
        foreach (var group in serials.Where(SerialNormalizer.LooksLikeDell).Distinct().Chunk(100))
        {
            var pending = new Lazy<Task<Dictionary<string, DeviceResult>>>(() => Fetch(group, ct));
            foreach (var tag in group) index[tag] = pending;
        }
        return new Batch(this, index);
    }

    private sealed class Batch(DellCommandProvider owner,
        Dictionary<string, Lazy<Task<Dictionary<string, DeviceResult>>>> index) : ILookupProvider
    {
        public string Vendor => "Dell";
        public bool IsConfigured => owner.IsConfigured;

        public async Task<DeviceResult> LookupAsync(string serial, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!index.TryGetValue(serial, out var pending))
                return Error(serial, "Expected a seven-character Dell service tag.");
            var rows = await pending.Value.WaitAsync(ct).ConfigureAwait(false);
            if (!rows.TryGetValue(serial, out var row))
                return Error(serial, "Dell omitted this tag from its report. Retry the lookup.");
            var copy = new DeviceResult();
            copy.ApplyFrom(row);
            return copy;
        }
    }

    private static DeviceResult Error(string tag, string message) => new()
    {
        SerialNumber = tag, Manufacturer = "Dell", Status = LookupStatus.Failed, Error = message
    };

    private async Task<Dictionary<string, DeviceResult>> Fetch(string[] tags, CancellationToken ct)
    {
        try { return Parse(await query(tags, ct).ConfigureAwait(false)); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.Error("Dell Command failed", ex);
            return tags.ToDictionary(t => t, t => Error(t, LenovoProvider.Friendly(ex)));
        }
    }

    public static Dictionary<string, DeviceResult> Parse(string report)
    {
        report = report.TrimStart('\uFEFF');
        var table = CsvService.Parse(report, CsvService.DetectDelimiter(report));
        if (table.Count < 2) throw new InvalidDataException("Dell returned an empty report.");
        var keys = table[0].Select(h => string.Concat(h.Where(char.IsLetterOrDigit)).ToLowerInvariant()).ToArray();
        int Column(params string[] names) => names.Select(n => Array.IndexOf(keys, n)).FirstOrDefault(i => i >= 0, -1);
        int tag = Column("servicetag", "serialnumber", "assetservicetag");
        int product = Column("machinedescription", "systemdescription", "productdescription", "systemmodel", "model", "productname");
        int family = Column("productlinedescription", "lob", "productline", "productid");
        int plan = Column("serviceleveldescription", "servicedescription", "warrantydescription", "servicelevelcode", "servicetype");
        int start = Column("startdate", "warrantystartdate", "entitlementstartdate", "servicestartdate");
        int end = Column("enddate", "warrantyenddate", "entitlementenddate", "serviceenddate", "expirationdate");
        int picture = Column("imageurl", "productimageurl");
        if (tag < 0 || end < 0 || (product < 0 && family < 0))
            throw new InvalidDataException("Unrecognized Dell report. Expected Service Tag, model and warranty end date.");

        var results = new Dictionary<string, DeviceResult>();
        foreach (var row in table.Skip(1))
        {
            string Read(int i) => i >= 0 && i < row.Count ? row[i].Trim() : "";
            var serial = SerialNormalizer.Normalize(Read(tag));
            if (!SerialNormalizer.LooksLikeDell(serial)) continue;
            var model = Read(product);
            if (model == "") model = Read(family);
            var from = Date(Read(start));
            var to = Date(Read(end));
            if (model == "" || to == null || from > to)
            {
                results.TryAdd(serial, Error(serial, "Incomplete Dell model or warranty dates. Retry the lookup."));
                continue;
            }
            if (results.TryGetValue(serial, out var old) && old.WarrantyEnd >= to) continue;
            var result = new DeviceResult
            {
                Manufacturer = "Dell", SerialNumber = serial, Model = model, Product = model,
                WarrantyName = Read(plan), WarrantyStart = from, WarrantyEnd = to, Status = LookupStatus.Found
            };
            if (Uri.TryCreate(Read(picture), UriKind.Absolute, out var image) && image.Scheme == "https"
                && image.Host.EndsWith(".dell.com", StringComparison.OrdinalIgnoreCase)) result.ImageUrl = image.AbsoluteUri;
            results[serial] = result;
        }
        return results;
    }

    private static DateOnly? Date(string value)
    {
        if (value.Length >= 10 && DateOnly.TryParseExact(value[..10], "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso)) return iso;
        return DateTime.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var local)
            || DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out local)
            ? DateOnly.FromDateTime(local) : null;
    }
}
