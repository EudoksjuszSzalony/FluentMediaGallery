using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace FluentMediaGallery.Core;

public sealed record NasCursor(string Mapping, string Stream, long Sequence);
public sealed record NasWorkerMapping(string Endpoint, string RootId)
{
    public Uri Validate()
    {
        if (!Uri.TryCreate(Endpoint.Trim(), UriKind.Absolute, out var u) ||
            (u.Scheme != "https" && !(u.Scheme == "http" && u.IsLoopback)) ||
            u.UserInfo.Length != 0 || u.Query.Length != 0 || u.Fragment.Length != 0 ||
            u.AbsolutePath != "/" || string.IsNullOrWhiteSpace(RootId) || RootId.Length > 48 ||
            RootId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-'))
            throw new ArgumentException("Użyj HTTPS lub lokalnego tunelu HTTP, oraz identyfikatora źródła NAS.");
        return u;
    }
    public string Key => Validate().AbsoluteUri + "|" + RootId;
}

public sealed class NasWorkerSync(LibraryDatabase database)
{
    // Reject redirects and use OS certificate trust, never bypass validation.
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 8 * 1024 * 1024 };

    public static string MapPath(string root, string relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.Length > 32760 || relative.Contains('\\'))
            throw new InvalidDataException("Nieprawidłowa ścieżka NAS.");
        var parts = relative.Split('/');
        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                part.Any(c => c < 32 || "<>:\"|?*".Contains(c)))
                throw new InvalidDataException("Ścieżka NAS nie jest bezpieczną nazwą Windows.");
            string stem = part.Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "NUL" or "PRN" or "AUX" ||
                (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                 "123456789¹²³".Contains(stem[3])))
                throw new InvalidDataException("Zastrzeżona nazwa Windows.");
        }
        var full = Path.GetFullPath(Path.Combine(root, string.Join(Path.DirectorySeparatorChar, parts)));
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Ścieżka poza źródłem.");
        return full;
    }

    private static async Task<JsonDocument> GetAsync(Uri uri, string token, string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Brak tokenu API NAS.");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(uri, query));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await Http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Conflict)
            throw new InvalidOperationException("NAS zmienił indeks w trakcie synchronizacji; ponowię.");
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
    }

    private static string Text(JsonElement value, string name) =>
        value.GetProperty(name).GetString() ?? throw new InvalidDataException("Brak pola " + name);
    private static long Number(JsonElement v, string name) => v.GetProperty(name).GetInt64();
    private static string E(string str) => Uri.EscapeDataString(str);
    private static void Envelope(JsonElement value, string stream)
    {
        if (Number(value,"protocol") != 1 || Text(value,"stream") != stream)
            throw new InvalidDataException("Zmiana protokołu lub strumienia NAS.");
    }

    private static async Task VerifyRootAsync(LibrarySource source, string identity, CancellationToken ct)
    {
        await ForegroundMediaPriority.WaitAsync(ct);
        // Same marker exists in the exact SMB root and worker bind mount.
        // Never allow a wrong/offline source to receive a manifest's missing flags.
        var marker = (await File.ReadAllTextAsync(Path.Combine(source.Root, ".fmg-root-id"), ct)).Trim();
        if (string.IsNullOrEmpty(identity) || marker != identity)
            throw new InvalidDataException("Znacznik źródła SMB nie odpowiada workerowi NAS.");
    }

    private static MediaFile FileFrom(JsonElement item, string path)
    {
        var kind = MediaFormats.Identify(path) ?? throw new InvalidDataException("Nieznany format NAS.");
        long size = Number(item,"size");
        long ticks = checked(DateTime.UnixEpoch.Ticks + Number(item,"mtime_ns") / 100);
        if (size < 0 || ticks < 0 || ticks > DateTime.MaxValue.Ticks) throw new InvalidDataException("Nieprawidłowe metadane.");
        return new MediaFile(path, Path.GetFileName(path), kind, size, ticks);
    }

    public async Task<ScanResult> CheckAsync(LibrarySource source, NasWorkerMapping mapping, string token,
        CancellationToken ct, IProgress<ScanActivity>? activity = null, bool forceManifest = false)
    {
        var uri = mapping.Validate();
        await ForegroundMediaPriority.WaitAsync(ct);
        using var status = await GetAsync(uri,token,"/v1/status",ct);
        var value = status.RootElement;
        string stream = Text(value,"stream");
        Envelope(value,stream);
        long head = Number(value,"head");
        if (head < 0 || string.IsNullOrEmpty(stream)) throw new InvalidDataException("Błędny status NAS.");
        var root = value.GetProperty("roots").EnumerateArray().SingleOrDefault(r => Text(r,"id") == mapping.RootId);
        if (root.ValueKind == JsonValueKind.Undefined) throw new InvalidOperationException("Nieznane źródło NAS.");
        if (Number(root,"complete") != 1)
            return new ScanResult(source.Id,0,0,false,true,RequiresReconcile:true);
        string identity = Text(root,"identity");
        await VerifyRootAsync(source,identity,ct);
        var cursor = await database.GetNasCursorAsync(source.Id,ct);
        if (forceManifest || cursor is null || cursor.Mapping != mapping.Key || cursor.Stream != stream || cursor.Sequence > head)
            return await ManifestAsync(source,mapping,token,uri,stream,head,identity,Number(root,"count"),ct,activity);
        if (cursor.Sequence == head) return new ScanResult(source.Id,0,0,true,true);
        using var page = await GetAsync(uri,token,$"/v1/events?stream={E(stream)}&after={cursor.Sequence}&limit=1000",ct);
        var body = page.RootElement;
        Envelope(body,stream);
        long seq=cursor.Sequence;
        var updates = new Dictionary<string,MediaFile?>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in body.GetProperty("events").EnumerateArray())
        {
            long next=Number(item,"seq");
            if (next<=seq || next>Number(body,"head")) throw new InvalidDataException("Niespójna kolejność dziennika NAS.");
            seq=next;
            if (Text(item,"root") != mapping.RootId) continue;
            var op=Text(item,"op");
            if (op=="reconcile_required" || op=="reconciled")
                return await ManifestAsync(source,mapping,token,uri,stream,head,identity,Number(root,"count"),ct,activity);
            if (op is not ("upsert" or "delete")) throw new InvalidDataException("Nieznane zdarzenie NAS.");
            string path=MapPath(source.Root,Text(item,"path"));
            updates[path]=op=="upsert"? FileFrom(item,path):null;
        }
        if (seq<=cursor.Sequence || Number(body,"next")!=seq)
            throw new InvalidDataException("Niespójny kursor NAS.");
        // Deletions use targeted SMB confirmation, not File.Exists (which suppresses access errors).
        var missing=new List<string>();
        foreach (var item in updates.Where(x=>x.Value is null))
        {
            await ForegroundMediaPriority.WaitAsync(ct);
            try { _=File.GetAttributes(item.Key); }
            catch (FileNotFoundException) { missing.Add(item.Key); }
            catch (DirectoryNotFoundException) { missing.Add(item.Key); }
        }
        await VerifyRootAsync(source,identity,ct);
        var (changed,removed)=await database.ApplyNasBatchAsync(source.Id,new(mapping.Key,stream,seq),
            updates.Values.OfType<MediaFile>().ToArray(),missing,ct);
        await database.SetSourceStateAsync(source.Id,true,null,true,ct);
        return new ScanResult(source.Id,updates.Count,0,true,true,changed,removed);
    }

    private async Task<ScanResult> ManifestAsync(LibrarySource source,NasWorkerMapping mapping,string token,Uri uri,
        string stream,long head,string identity,long count,CancellationToken ct,IProgress<ScanActivity>? activity)
    {
        var files=new Dictionary<string,MediaFile>(StringComparer.OrdinalIgnoreCase);
        string after="";
        while (true)
        {
            await ForegroundMediaPriority.WaitAsync(ct);
            using var page=await GetAsync(uri,token,$"/v1/manifest?stream={E(stream)}&root={E(mapping.RootId)}&at={head}&after={E(after)}&limit=2000",ct);
            var body=page.RootElement;
            Envelope(body,stream);
            if (Number(body,"head")!=head || Text(body,"root")!=mapping.RootId)
                throw new InvalidDataException("Manifest NAS zmienił się.");
            string? last=null;
            foreach (var item in body.GetProperty("files").EnumerateArray())
            {
                last=Text(item,"path");
                var path=MapPath(source.Root,last);
                if (!files.TryAdd(path,FileFrom(item,path))) throw new InvalidDataException("Duplikat ścieżki NAS.");
            }
            activity?.Report(new ScanActivity(source.Root,source.Root,"NAS: manifest",files.Count));
            var next=body.GetProperty("next");
            if (next.ValueKind==JsonValueKind.Null)
            {
                if (last!=null) throw new InvalidDataException("Niespójna końcówka manifestu.");
                break;
            }
            var nextPath=next.GetString();
            if (last==null || nextPath!=last || nextPath==after) throw new InvalidDataException("Niespójna strona manifestu.");
            after=nextPath!;
        }
        if (files.Count!=count) throw new InvalidDataException("Niepełny manifest NAS.");
        await VerifyRootAsync(source,identity,ct);
        var snapshot=await database.GetActiveScanSnapshotAsync(source.Id,ct);
        var missing=snapshot.Keys.Where(p=>!files.ContainsKey(p)).ToArray();
        var changedFiles=files.Values.Where(f=>!snapshot.TryGetValue(f.FullPath,out var old) ||
            old.Kind!=f.Kind || old.Size!=f.Size || Math.Abs(old.ModifiedTicks-f.LastWriteUtcTicks)>1 ||
            old.Name!=f.Name).ToArray();
        await ForegroundMediaPriority.WaitAsync(ct);
        var result=await database.ApplyNasBatchAsync(source.Id,new(mapping.Key,stream,head),changedFiles,missing,ct);
        await database.SetSourceStateAsync(source.Id,true,null,true,ct);
        return new ScanResult(source.Id,files.Count,0,true,true,result.Changed,result.Missing);
    }
}
