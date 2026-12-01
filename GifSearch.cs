using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace HubScreen;

/// <summary>The GIF services HubScreen can search. Both need the user's own free API key.</summary>
public enum GifProvider { Klipy, Giphy }

/// <summary>One GIF found online.</summary>
public sealed record GifResult(GifProvider Source, string Id, string Title, string PreviewUrl, string FullUrl, string Credit, int PreviewW = 0, int PreviewH = 0);

/// <summary>
/// GIF search through KLIPY and GIPHY, each with a key the user gets for free from the service and pastes
/// into the search bar. Tenor's API was shut down by Google in June 2026; sites without an API aren't scraped.
/// KLIPY asks for "Search KLIPY" as the search box placeholder, GIPHY for "Powered by GIPHY" next to results,
/// and both for results to be shown as returned, one service at a time.
/// </summary>
public static class GifSearch
{
    const long MaxGifBytes = 15L * 1024 * 1024;
    const int PerPage = 24;

    public static readonly string[] Popular =
        ["cat", "dog", "dance", "space", "pixel art", "fire", "rain", "ocean", "neon", "retro", "loading", "fireworks"];

    const string UserAgent = "HubScreen/1.2 (+https://github.com/toasty-wheeler/HubScreen)";

    /// <summary>
    /// One GET through Windows' WinHTTP. Not HttpClient: api.giphy.com answers every .NET Framework
    /// HttpClient/HttpWebRequest request with an empty 403 (its CDN blocks that TLS client), while
    /// WinHTTP, curl and browsers get through.
    /// </summary>
    static Task<(int Status, string Reason, byte[] Body)> Get(string url, CancellationToken ct) => Task.Run(() =>
    {
        var type = Type.GetTypeFromProgID("WinHttp.WinHttpRequest.5.1", true)!;
        object req = Activator.CreateInstance(type)!;
        object? Call(string name, params object[] args) => type.InvokeMember(name, BindingFlags.InvokeMethod, null, req, args);
        object? Prop(string name) => type.InvokeMember(name, BindingFlags.GetProperty, null, req, null);
        try
        {
            using var reg = ct.Register(() => { try { Call("Abort"); } catch { } });
            Call("Open", "GET", url, false);
            Call("SetTimeouts", 10000, 15000, 15000, 30000);
            Call("SetRequestHeader", "User-Agent", UserAgent);
            Call("Send");
            ct.ThrowIfCancellationRequested();
            int status = Convert.ToInt32(Prop("Status"));
            string reason = Prop("StatusText") as string ?? "";
            byte[] body = Prop("ResponseBody") as byte[] ?? [];
            return (status, reason, body);
        }
        catch (TargetInvocationException ex) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException((ex.InnerException?.Message ?? ex.Message).Trim());
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        finally { Marshal.ReleaseComObject(req); }
    }, ct);

    public static string Name(GifProvider p) => p == GifProvider.Klipy ? "KLIPY" : "GIPHY";

    /// <summary>Brand colours: KLIPY yellow, GIPHY purple.</summary>
    public static Color Brand(GifProvider p) => p == GifProvider.Klipy ? Color.FromArgb(0xF8, 0xDC, 0x3B) : Color.FromArgb(0x99, 0x33, 0xFF);
    public static Color OnBrand(GifProvider p) => p == GifProvider.Klipy ? Color.FromArgb(0x1C, 0x1C, 0x1E) : Color.White;

    /// <summary>Where the user makes a free key.</summary>
    public static string KeyPage(GifProvider p) => p == GifProvider.Klipy ? "https://partner.klipy.com/" : "https://developers.giphy.com/dashboard/?create=true";

    // ---- keys: kept per user in HKCU\Software\HubScreen; the self-test keeps them in memory instead
    static readonly string? testApi = Environment.GetEnvironmentVariable("HUBSCREEN_TEST_GIFAPI") is { Length: > 0 } t ? t.TrimEnd('/') + "/" : null;
    static readonly Dictionary<GifProvider, string> testKeys = [];
    static string KeyValue(GifProvider p) => p == GifProvider.Klipy ? "KlipyKey" : "GiphyKey";

    public static string? GetKey(GifProvider p)
    {
        if (testApi != null) return testKeys.TryGetValue(p, out var k) ? k : null;
        return Registry.GetValue(@"HKEY_CURRENT_USER\Software\HubScreen", KeyValue(p), null) as string is { Length: > 0 } v ? v.Trim() : null;
    }

    public static void SetKey(GifProvider p, string? value)
    {
        value = value?.Trim();
        if (testApi != null)
        {
            if (string.IsNullOrEmpty(value)) testKeys.Remove(p); else testKeys[p] = value!;
            return;
        }
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\HubScreen");
        if (string.IsNullOrEmpty(value)) key.DeleteValue(KeyValue(p), false);
        else key.SetValue(KeyValue(p), value!);
    }

    /// <summary>One page of results (1, 2, …) from one service, in the order the service gave them.</summary>
    public static Task<(List<GifResult> Results, bool More)> Find(GifProvider p, string query, int page, CancellationToken ct)
    {
        string key = GetKey(p) ?? throw new InvalidOperationException($"paste a {Name(p)} API key in the search bar first");
        return Find(p, key, query, page, PerPage, ct);
    }

    /// <summary>Checks a key with one small search; returns null when it works, otherwise why not.</summary>
    public static async Task<string?> TestKey(GifProvider p, string key, CancellationToken ct)
    {
        try { await Find(p, key, "hello", 1, p == GifProvider.Klipy ? 8 : 1, ct); return null; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Short(ex); }
    }

    static Task<(List<GifResult>, bool)> Find(GifProvider p, string key, string query, int page, int perPage, CancellationToken ct) =>
        p == GifProvider.Klipy ? FromKlipy(query, page, perPage, key, ct) : FromGiphy(query, page, perPage, key, ct);

    public static string Short(Exception ex) => ex.Message;

    /// <summary>API calls made so far (the self-test checks that reopening the results doesn't search again).</summary>
    public static int ApiCalls;

    static async Task<Dictionary<string, object>> GetJson(string url, CancellationToken ct)
    {
        Interlocked.Increment(ref ApiCalls);
        // a page of results is a few hundred KB of JSON: parse it off the UI thread, or scrolling hitches when the next page arrives
        var (code, reason, body) = await Get(url, ct).ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(body);
        Dictionary<string, object>? root = null;
        try { root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(text) as Dictionary<string, object>; } catch { }
        if (code is >= 200 and < 300 && root != null) return root;
        // KLIPY: {"result":false,"errors":{"message":[…]}}; GIPHY: {"meta":{"msg":…}} or {"message":…}
        string msg = (At(root, "errors", "message") is object[] arr && arr.Length > 0 ? Str(arr[0]) : "")
                     is { Length: > 0 } m1 ? m1 : Str(At(root, "meta", "msg")) is { Length: > 0 } m2 ? m2 : Str(At(root, "message"));
        if (code == 429) throw new InvalidOperationException("too many searches for this key, try again later");
        if (code is 401 or 403 || msg.IndexOf("key", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new InvalidOperationException("the API key was refused" + (msg.Length > 0 ? $" ({msg.TrimEnd('.')})" : ""));
        throw new InvalidOperationException(msg.Length > 0 ? msg : $"the service answered {code} {reason}".Trim());
    }

    static object? At(object? o, params string[] path)
    {
        foreach (var p in path) o = o is Dictionary<string, object> d && d.TryGetValue(p, out var v) ? v : null;
        return o;
    }

    static string Str(object? o) => o?.ToString() ?? "";
    static long Num(object? o) => o is int i ? i : o is long l ? l : o is decimal m ? (long)m : long.TryParse(o?.ToString(), out var n) ? n : 0;
    static IEnumerable<Dictionary<string, object>> Items(object? o) => (o as object[] ?? (o as System.Collections.ArrayList)?.ToArray() ?? []).OfType<Dictionary<string, object>>();

    static string KlipyBase => testApi != null ? testApi + "klipy/" : "https://api.klipy.com/";
    static string GiphyBase => testApi != null ? testApi + "giphy/" : "https://api.giphy.com/";

    static async Task<(List<GifResult>, bool)> FromKlipy(string q, int page, int perPage, string key, CancellationToken ct)
    {
        var url = $"{KlipyBase}api/v1/{Uri.EscapeDataString(key)}/gifs/search?q={Uri.EscapeDataString(q)}&page={page}&per_page={perPage}"
                + "&content_filter=medium&format_filter=gif";
        var root = await GetJson(url, ct);
        if (At(root, "result") is false) throw new InvalidOperationException("KLIPY couldn't search right now");
        var list = new List<GifResult>();
        foreach (var r in Items(At(root, "data", "data")))
        {
            if (Str(At(r, "type")) is { Length: > 0 } type && type != "gif") continue;   // ads or other kinds of items
            string preview = Str(At(r, "file", "sm", "gif", "url"));
            // the biggest rendition that isn't huge: the hub screen is only 320 pixels wide anyway
            string full = new[] { "hd", "md", "sm" }
                .Select(s => (Url: Str(At(r, "file", s, "gif", "url")), Size: Num(At(r, "file", s, "gif", "size"))))
                .FirstOrDefault(x => x.Url.Length > 0 && x.Size <= MaxGifBytes).Url ?? "";
            if (full.Length == 0) full = preview;
            if (full.Length == 0) continue;
            list.Add(new GifResult(GifProvider.Klipy, Str(At(r, "id")), Str(At(r, "title")), preview.Length > 0 ? preview : full, full, "via KLIPY",
                (int)Num(At(r, "file", "sm", "gif", "width")), (int)Num(At(r, "file", "sm", "gif", "height"))));
        }
        return (list, At(root, "data", "has_next") is true);
    }

    static async Task<(List<GifResult>, bool)> FromGiphy(string q, int page, int perPage, string key, CancellationToken ct)
    {
        int offset = (page - 1) * perPage;
        var url = $"{GiphyBase}v1/gifs/search?api_key={Uri.EscapeDataString(key)}&q={Uri.EscapeDataString(q)}&limit={perPage}&offset={offset}&rating=pg-13";
        var root = await GetJson(url, ct);
        var list = new List<GifResult>();
        foreach (var r in Items(At(root, "data")))
        {
            string full = Str(At(r, "images", "original", "url"));
            string preview = Str(At(r, "images", "fixed_width", "url"));
            if (full.Length == 0) full = preview;
            if (full.Length == 0) continue;
            if (Num(At(r, "images", "original", "size")) > MaxGifBytes && Str(At(r, "images", "downsized", "url")) is { Length: > 0 } d) full = d;
            string user = Str(At(r, "username"));
            list.Add(new GifResult(GifProvider.Giphy, Str(At(r, "id")), Str(At(r, "title")), preview.Length > 0 ? preview : full, full,
                "via GIPHY" + (user.Length > 0 ? $" · @{user}" : ""),
                (int)Num(At(r, "images", "fixed_width", "width")), (int)Num(At(r, "images", "fixed_width", "height"))));
        }
        long total = Num(At(root, "pagination", "total_count"));
        return (list, offset + list.Count < total);
    }

    public static async Task<byte[]> Download(string url, CancellationToken ct)
    {
        var (code, reason, body) = await Get(url, ct);
        if (code is < 200 or >= 300) throw new InvalidOperationException($"the download failed ({code} {reason})".Replace(" )", ")"));
        if (body.Length > MaxGifBytes) throw new InvalidOperationException("the GIF is over 15 MB");
        return body;
    }

    /// <summary>Where picked GIFs are kept so the album can reload them (e.g. for another screen size).</summary>
    public static string SaveFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HubScreen", "GIF search");

    public static async Task<string> Save(GifResult r, CancellationToken ct)
    {
        Directory.CreateDirectory(SaveFolder);
        string name = new string((r.Title.Length > 0 ? r.Title : "gif").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim();
        if (name.Length > 60) name = name.Substring(0, 60).Trim();
        string id = new string(r.Id.Where(char.IsLetterOrDigit).ToArray());
        string path = Path.Combine(SaveFolder, $"{name} ({Name(r.Source).ToLowerInvariant()} {id}).gif");
        if (!File.Exists(path))
        {
            var bytes = await Download(r.FullUrl, ct);
            File.WriteAllBytes(path, bytes);
        }
        return path;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

    /// <summary>Grey placeholder text in an empty text box (EM_SETCUEBANNER), shown even while it has focus.</summary>
    public static void SetCue(TextBox box, string text)
    {
        if (box.IsHandleCreated) SendMessage(box.Handle, 0x1501, (IntPtr)1, text);
        else box.HandleCreated += (_, _) => SendMessage(box.Handle, 0x1501, (IntPtr)1, text);
    }
}

